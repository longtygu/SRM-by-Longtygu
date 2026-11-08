using Dapper;
using SRM_by_Longtygu.Database;
using SRM_by_Longtygu.Helpers;
using SRM_by_Longtygu.Repositories;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SRM_by_Longtygu.Services
{
    public enum BackupSection { Software, Resources, Presets, Drivers, Settings }

    public enum RestoreMode { Merge, Overwrite }

    public class SectionBackupRequest
    {
        public BackupSection Section { get; set; }
        public bool IncludeFiles { get; set; }
    }

    public class SectionEstimate
    {
        public BackupSection Section { get; set; }
        public bool Available { get; set; }
        public long Rows { get; set; }
        public int FileCount { get; set; }
        public long FileBytes { get; set; }
    }

    public class BackupProgress
    {
        public int Percent { get; set; }
        public string Text { get; set; }
    }

    public class BackupSectionInfo
    {
        public BackupSection Section { get; set; }
        public bool Available { get; set; }
        public bool HasFiles { get; set; }
        public long Rows { get; set; }
        public int FileCount { get; set; }
        public long FileBytes { get; set; }
        public string Note { get; set; }
    }

    // Một bản sao lưu đã được mở (zip mới, zip đầy đủ kiểu cũ hoặc file .db kiểu cũ). Dispose để xóa thư mục tạm.
    public class BackupContents : IDisposable
    {
        public string SourcePath { get; set; }
        public string ZipPath { get; set; }
        public string DbPath { get; set; }
        public string TempDir { get; set; }
        public bool IsLegacy { get; set; }
        public bool IsDbOnly { get; set; }
        public int FormatVersion { get; set; }
        public string AppVersion { get; set; }
        public string CreatedText { get; set; }
        public List<BackupSectionInfo> Sections { get; } = new List<BackupSectionInfo>();

        public void Dispose()
        {
            try
            {
                if (!string.IsNullOrEmpty(TempDir) && Directory.Exists(TempDir)) Directory.Delete(TempDir, true);
            }
            catch { }
        }
    }

    public class PreviewRow
    {
        public BackupSection Section { get; set; }
        public string SectionName { get; set; }
        public string Item { get; set; }
        public long BackupCount { get; set; }
        public long ToAdd { get; set; }
        public long ToOverwrite { get; set; }
        public long ToSkip { get; set; }
        public long Dropped { get; set; }
        public long ToDelete { get; set; }
        public string Note { get; set; }
    }

    public class RestoreResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public string Message { get; set; }
        public string AutoBackupPath { get; set; }
        public bool SettingsChanged { get; set; }
        public int FilesCopied { get; set; }
        public long BytesCopied { get; set; }
        public List<PreviewRow> Lines { get; } = new List<PreviewRow>();
        public List<string> Warnings { get; } = new List<string>();
    }

    public interface ISectionBackupService
    {
        Task<List<SectionEstimate>> EstimateAsync();

        // Sao lưu các mục đã chọn vào một file .zip (ghi thẳng vào zip, không qua thư mục tạm cho file lớn).
        Task CreateBackupAsync(string destinationZip, IList<SectionBackupRequest> requests, IProgress<BackupProgress> progress, CancellationToken cancellationToken);

        // Mở bản sao lưu để đọc: zip mới (có manifest.json), zip đầy đủ kiểu cũ hoặc file .db kiểu cũ.
        Task<BackupContents> OpenBackupAsync(string path);

        // Chỉ ĐỌC: tính trước sẽ thêm / ghi đè / bỏ qua bao nhiêu mục. Không thay đổi dữ liệu.
        Task<List<PreviewRow>> BuildPreviewAsync(BackupContents backup, IList<BackupSection> sections, RestoreMode mode, bool mirror);

        // Khôi phục thật các mục đã chọn: tự sao lưu dữ liệu hiện tại -> ghi CSDL trong MỘT giao dịch -> chép file;
        // lỗi hoặc hủy thì hoàn tác cả CSDL lẫn file đã chép.
        Task<RestoreResult> RestoreAsync(BackupContents backup, IList<BackupSection> sections, RestoreMode mode, IProgress<BackupProgress> progress, CancellationToken cancellationToken);
    }

    public class SectionBackupService : ISectionBackupService
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private const string ManifestName = "manifest.json";
        private const string DbEntryName = "db/library.db";
        private const string SettingsEntryName = "settings/settings.json";

        private readonly ILogService _log;
        private readonly IDatabaseSchemaMigrator _migrator;

        public SectionBackupService(ILogService log, IDatabaseSchemaMigrator migrator)
        {
            _log = log;
            _migrator = migrator;
        }

        // CSDL có thể thiếu bảng/cột do migrator thêm (ví dụ sau khi "Làm sạch hệ thống" hoặc khôi phục bản cũ).
        // Chạy migrator (idempotent) trước mọi thao tác để mọi bảng của mã hiện tại đều tồn tại.
        private void EnsureSchema()
        {
            _migrator.EnsureSchemaAsync().GetAwaiter().GetResult();
        }

        // ===================== Tiện ích chung =====================

        private static string LiveDbPath()
        {
            return new SQLiteConnectionStringBuilder(DatabaseBootstrapper.GetConnectionString()).DataSource;
        }

        private static SQLiteConnection OpenLive()
        {
            var connection = new SQLiteConnection(DatabaseBootstrapper.GetConnectionString());
            connection.Open();
            return connection;
        }

        private static string SectionKey(BackupSection section)
        {
            return section.ToString().ToLowerInvariant();
        }

        public static string SectionName(BackupSection section)
        {
            return Loc.T("Backup2_Sec" + section.ToString());
        }

        private static string[] TablesOf(BackupSection section)
        {
            switch (section)
            {
                case BackupSection.Software: return new[] { "Software", "SoftwareVersion" };
                case BackupSection.Resources: return new[] { "ResourceFiles", "SoftwareResourceMapping" };
                case BackupSection.Presets: return new[] { "Presets", "PresetSoftwareMapping" };
                case BackupSection.Drivers: return new[] { "DriverPackages" };
                default: return new string[0];
            }
        }

        private static bool TableExists(SQLiteConnection c, string schema, string table)
        {
            return c.ExecuteScalar<long>("SELECT COUNT(*) FROM " + schema + ".sqlite_master WHERE type='table' AND name=@T", new { T = table }) > 0;
        }

        private static bool ColumnExists(SQLiteConnection c, string schema, string table, string column)
        {
            return c.ExecuteScalar<long>("SELECT COUNT(*) FROM pragma_table_info(@T, @S) WHERE lower(name) = lower(@C)", new { T = table, S = schema, C = column }) > 0;
        }

        private static long Count(SQLiteConnection c, string sql, object args = null)
        {
            return c.ExecuteScalar<long>(sql, args);
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
        }

        private static string ToAbsolute(string path)
        {
            return Path.IsPathRooted(path) ? path : Path.Combine(BaseDir, path);
        }

        // Đường dẫn file -> tên entry trong zip ("files/<đường dẫn tương đối so với thư mục app>"); null nếu nằm ngoài thư mục app
        private static string ToEntryName(string absolutePath)
        {
            string relative = Path.GetRelativePath(BaseDir, absolutePath);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return null;
            return "files/" + relative.Replace('\\', '/');
        }

        private static List<string> ExpandPath(string path)
        {
            var result = new List<string>();
            try
            {
                string absolute = ToAbsolute(path);
                if (File.Exists(absolute))
                    result.Add(absolute);
                else if (Directory.Exists(absolute))
                    result.AddRange(Directory.EnumerateFiles(absolute, "*", SearchOption.AllDirectories));
            }
            catch { /* thư mục không đọc được: bỏ qua */ }
            return result;
        }

        // Các file thuộc một mục (lấy từ CSDL hiện tại): file bộ cài, thư mục tài nguyên, gói driver
        private static List<(string Abs, string Entry)> SectionFiles(BackupSection section, SQLiteConnection live)
        {
            var result = new List<(string Abs, string Entry)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void Add(string abs)
            {
                string entry = ToEntryName(abs);
                if (entry != null && seen.Add(entry)) result.Add((abs, entry));
            }

            try
            {
                switch (section)
                {
                    case BackupSection.Software:
                        foreach (var p in live.Query<string>("SELECT FilePath FROM SoftwareVersion WHERE FilePath IS NOT NULL AND FilePath <> ''").ToList())
                            foreach (var f in ExpandPath(p)) Add(f);
                        break;

                    case BackupSection.Resources:
                        foreach (var p in live.Query<string>("SELECT FolderPath FROM ResourceFiles WHERE FolderPath IS NOT NULL AND FolderPath <> ''").ToList())
                        {
                            string folderName = new DirectoryInfo(p).Name;
                            string dir = Path.Combine(BaseDir, "Library", "Resources", folderName);
                            foreach (var f in ExpandPath(dir)) Add(f);
                        }
                        break;

                    case BackupSection.Drivers:
                        foreach (var p in live.Query<string>("SELECT FileName FROM DriverPackages WHERE FileName IS NOT NULL AND FileName <> ''").ToList())
                        {
                            string file = Path.Combine(BaseDir, "Library", "Drivers", Path.GetFileName(p));
                            foreach (var f in ExpandPath(file)) Add(f);
                        }
                        break;
                }
            }
            catch (SQLiteException)
            {
                // bảng chưa tồn tại (CSDL cũ): coi như không có file
            }
            return result;
        }

        // Icon của phần mềm / tài nguyên / preset (nhỏ) luôn được kèm theo để danh sách khôi phục không mất hình
        private static List<(string Abs, string Entry)> IconFiles(IEnumerable<BackupSection> sections, SQLiteConnection live)
        {
            var result = new List<(string Abs, string Entry)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queries = new List<string>();
            foreach (var s in sections)
            {
                if (s == BackupSection.Software) queries.Add("SELECT IconPath FROM Software WHERE IconPath IS NOT NULL AND IconPath <> ''");
                if (s == BackupSection.Resources) queries.Add("SELECT IconPath FROM ResourceFiles WHERE IconPath IS NOT NULL AND IconPath <> ''");
                if (s == BackupSection.Presets) queries.Add("SELECT IconPath FROM Presets WHERE IconPath IS NOT NULL AND IconPath <> ''");
            }

            foreach (var q in queries)
            {
                List<string> paths;
                try { paths = live.Query<string>(q).ToList(); }
                catch (SQLiteException) { continue; }

                foreach (var p in paths)
                {
                    try
                    {
                        string abs = ToAbsolute(p);
                        if (!File.Exists(abs)) continue;
                        string entry = ToEntryName(abs);
                        if (entry != null && seen.Add(entry)) result.Add((abs, entry));
                    }
                    catch { }
                }
            }
            return result;
        }

        private static long SumSizes(IEnumerable<(string Abs, string Entry)> files)
        {
            long total = 0;
            foreach (var f in files)
            {
                try { total += new FileInfo(f.Abs).Length; } catch { }
            }
            return total;
        }

        // ===================== Ước lượng =====================

        public Task<List<SectionEstimate>> EstimateAsync()
        {
            return Task.Run(() =>
            {
                EnsureSchema();
                var list = new List<SectionEstimate>();
                using (var live = OpenLive())
                {
                    foreach (BackupSection section in Enum.GetValues(typeof(BackupSection)))
                    {
                        var estimate = new SectionEstimate { Section = section };
                        if (section == BackupSection.Settings)
                        {
                            string settings = Path.Combine(BaseDir, "settings.json");
                            estimate.Available = File.Exists(settings);
                            estimate.Rows = estimate.Available ? 1 : 0;
                            estimate.FileCount = 0;
                            estimate.FileBytes = 0;
                        }
                        else
                        {
                            string table = TablesOf(section)[0];
                            estimate.Available = TableExists(live, "main", table);
                            if (estimate.Available)
                            {
                                estimate.Rows = Count(live, "SELECT COUNT(*) FROM " + table);
                                var files = SectionFiles(section, live);
                                estimate.FileCount = files.Count;
                                estimate.FileBytes = SumSizes(files);
                            }
                        }
                        list.Add(estimate);
                    }
                }
                return list;
            });
        }

        // ===================== Tạo bản sao lưu =====================

        public Task CreateBackupAsync(string destinationZip, IList<SectionBackupRequest> requests, IProgress<BackupProgress> progress, CancellationToken cancellationToken)
        {
            return Task.Run(() => CreateBackup(destinationZip, requests, progress, cancellationToken), cancellationToken);
        }

        private void Report(IProgress<BackupProgress> progress, int percent, string text)
        {
            progress?.Report(new BackupProgress { Percent = Math.Max(0, Math.Min(100, percent)), Text = text });
        }

        private void CreateBackup(string destinationZip, IList<SectionBackupRequest> requests, IProgress<BackupProgress> progress, CancellationToken ct)
        {
            if (requests == null || requests.Count == 0) throw new InvalidOperationException(Loc.T("Backup2_ErrNoSection"));
            if (string.IsNullOrWhiteSpace(destinationZip)) throw new InvalidOperationException(Loc.T("Backup2_ErrDestination"));

            EnsureSchema();
            string destDir = Path.GetDirectoryName(Path.GetFullPath(destinationZip));
            Directory.CreateDirectory(destDir);

            string tempDir = Path.Combine(Path.GetTempPath(), "SRM-bkcreate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string partial = Path.GetFullPath(destinationZip) + ".partial";

            try
            {
                var sections = requests.Select(r => r.Section).Distinct().ToList();
                bool softwareSelected = sections.Contains(BackupSection.Software);
                bool needSoftwareKeys = !softwareSelected && (sections.Contains(BackupSection.Resources) || sections.Contains(BackupSection.Presets));

                // 1) Gom danh sách file và dung lượng
                Report(progress, 1, Loc.T("Backup2_ProgDb"));
                var fileList = new List<(string Abs, string Entry, BackupSection Section)>();
                var manifestSections = new List<object>();
                string dbPath = Path.Combine(tempDir, "library.db");
                bool anyDbSection = sections.Any(s => s != BackupSection.Settings);

                using (var live = OpenLive())
                {
                    foreach (var request in requests.GroupBy(r => r.Section).Select(g => g.First()))
                    {
                        long rows = 0;
                        var files = new List<(string Abs, string Entry)>();
                        if (request.Section == BackupSection.Settings)
                        {
                            rows = File.Exists(Path.Combine(BaseDir, "settings.json")) ? 1 : 0;
                        }
                        else
                        {
                            string firstTable = TablesOf(request.Section)[0];
                            if (TableExists(live, "main", firstTable))
                                rows = Count(live, "SELECT COUNT(*) FROM " + firstTable);
                            if (request.IncludeFiles) files.AddRange(SectionFiles(request.Section, live));
                        }

                        foreach (var f in files) fileList.Add((f.Abs, f.Entry, request.Section));
                        manifestSections.Add(new
                        {
                            name = SectionKey(request.Section),
                            rows,
                            includesFiles = request.IncludeFiles && request.Section != BackupSection.Settings && request.Section != BackupSection.Presets,
                            fileCount = files.Count,
                            fileBytes = SumSizes(files)
                        });
                    }

                    foreach (var icon in IconFiles(sections, live))
                    {
                        if (!fileList.Any(f => string.Equals(f.Entry, icon.Entry, StringComparison.OrdinalIgnoreCase)))
                            fileList.Add((icon.Abs, icon.Entry, BackupSection.Software));
                    }

                    // 2) Tạo CSDL con chỉ chứa bảng của các mục đã chọn
                    if (anyDbSection) BuildSubsetDatabase(live, dbPath, sections, needSoftwareKeys);
                }

                long fileBytes = SumSizes(fileList.Select(f => (f.Abs, f.Entry)));
                long dbBytes = anyDbSection && File.Exists(dbPath) ? new FileInfo(dbPath).Length : 0;
                long totalBytes = fileBytes + dbBytes + 1024 * 1024;

                // 3) Kiểm tra chỗ trống / FAT32 (file zip là một file duy nhất)
                DiskSpaceGuard.EnsureCanStore(destDir, totalBytes);

                // 4) Ghi thẳng vào zip (file bộ cài đã nén sẵn nên lưu không nén lại)
                long done = 0;
                int lastPercent = -1;
                var buffer = new byte[1 << 20];

                void OnBytes(long n, string text)
                {
                    done += n;
                    int percent = totalBytes <= 0 ? 0 : (int)Math.Min(98, 2 + (done * 96 / totalBytes));
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        Report(progress, percent, text);
                    }
                }

                if (File.Exists(partial)) File.Delete(partial);
                using (var fs = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                {
                    if (anyDbSection)
                        AddFileEntry(zip, dbPath, DbEntryName, CompressionLevel.Optimal, buffer, n => OnBytes(n, Loc.T("Backup2_ProgDb")), ct);

                    if (sections.Contains(BackupSection.Settings))
                    {
                        string settings = Path.Combine(BaseDir, "settings.json");
                        if (File.Exists(settings))
                            AddFileEntry(zip, settings, SettingsEntryName, CompressionLevel.Optimal, buffer, n => OnBytes(n, Loc.T("Backup2_ProgDb")), ct);
                    }

                    foreach (var f in fileList)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!File.Exists(f.Abs)) continue;
                        string label = string.Format(Loc.T("Backup2_ProgFiles"), Path.GetFileName(f.Abs));
                        AddFileEntry(zip, f.Abs, f.Entry, CompressionLevel.NoCompression, buffer, n => OnBytes(n, label), ct);
                    }

                    Report(progress, 99, Loc.T("Backup2_ProgManifest"));
                    WriteManifest(zip, manifestSections, needSoftwareKeys);
                }

                if (File.Exists(destinationZip)) File.Delete(destinationZip);
                File.Move(partial, destinationZip);
                Report(progress, 100, Loc.T("Backup2_ProgManifest"));
                _log?.LogInfo("Đã sao lưu theo mục: " + destinationZip + " (" + string.Join(", ", sections) + ")");
            }
            catch
            {
                try { if (File.Exists(partial)) File.Delete(partial); } catch { }
                throw;
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private static void AddFileEntry(ZipArchive zip, string absolutePath, string entryName, CompressionLevel level, byte[] buffer, Action<long> onBytes, CancellationToken ct)
        {
            var entry = zip.CreateEntry(entryName, level);
            try { entry.LastWriteTime = File.GetLastWriteTime(absolutePath); } catch { }

            using (var input = new FileStream(absolutePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 20, FileOptions.SequentialScan))
            using (var output = entry.Open())
            {
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                    onBytes(read);
                }
            }
        }

        private static void BuildSubsetDatabase(SQLiteConnection live, string dbPath, IList<BackupSection> sections, bool needSoftwareKeys)
        {
            SQLiteConnection.CreateFile(dbPath);
            using (var subset = new SQLiteConnection("Data Source=" + dbPath + ";Version=3;"))
            {
                subset.Open();
                subset.Execute("ATTACH DATABASE @Live AS live", new { Live = LiveDbPath() });

                foreach (var section in sections)
                {
                    foreach (var table in TablesOf(section))
                    {
                        string create = subset.ExecuteScalar<string>("SELECT sql FROM live.sqlite_master WHERE type='table' AND name=@N", new { N = table });
                        if (string.IsNullOrEmpty(create)) continue;
                        subset.Execute(create);
                        subset.Execute("INSERT INTO main.\"" + table + "\" SELECT * FROM live.\"" + table + "\"");
                    }
                }

                if (needSoftwareKeys)
                {
                    // Mục Phần mềm không được chọn: chỉ lưu "khóa" (Id + Tên, Id + Phiên bản) để dựng lại liên kết khi khôi phục
                    subset.Execute("CREATE TABLE Software (Id INTEGER, Name TEXT)");
                    subset.Execute("INSERT INTO main.Software SELECT Id, Name FROM live.Software");
                    subset.Execute("CREATE TABLE SoftwareVersion (Id INTEGER, SoftwareId INTEGER, Version TEXT)");
                    subset.Execute("INSERT INTO main.SoftwareVersion SELECT Id, SoftwareId, Version FROM live.SoftwareVersion");
                }

                subset.Execute("DETACH DATABASE live");
            }
            SQLiteConnection.ClearAllPools();
        }

        private static void WriteManifest(ZipArchive zip, List<object> sections, bool keysOnlySoftware)
        {
            var manifest = new
            {
                format = "srm-backup",
                formatVersion = 2,
                appVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "",
                createdUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                sections,
                keyTables = keysOnlySoftware ? new[] { "software" } : new string[0]
            };
            string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            var entry = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
            using (var writer = new StreamWriter(entry.Open(), new System.Text.UTF8Encoding(false)))
            {
                writer.Write(json);
            }
        }

        // ===================== Mở bản sao lưu =====================

        public Task<BackupContents> OpenBackupAsync(string path)
        {
            return Task.Run(() => OpenBackup(path));
        }

        private BackupContents OpenBackup(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                throw new FileNotFoundException(Loc.T("Backup2_ErrNotFound"));

            var contents = new BackupContents { SourcePath = path };
            contents.TempDir = Path.Combine(Path.GetTempPath(), "SRM-bk-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(contents.TempDir);
            contents.DbPath = Path.Combine(contents.TempDir, "library.db");

            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();

                if (ext == ".db" || ext == ".sqlite" || ext == ".sqlite3")
                {
                    contents.IsLegacy = true;
                    contents.IsDbOnly = true;
                    contents.CreatedText = File.GetLastWriteTime(path).ToString("dd/MM/yyyy HH:mm");
                    File.Copy(path, contents.DbPath, true);
                    FillLegacySections(contents, null);
                    return contents;
                }

                if (ext != ".zip") throw new InvalidOperationException(Loc.T("Backup2_ErrFormat"));

                contents.ZipPath = path;
                using (var zip = ZipFile.OpenRead(path))
                {
                    var manifestEntry = zip.GetEntry(ManifestName);
                    JsonDocument manifest = null;
                    if (manifestEntry != null)
                    {
                        try
                        {
                            using (var stream = manifestEntry.Open())
                                manifest = JsonDocument.Parse(stream);
                        }
                        catch { manifest = null; }
                    }

                    if (manifest != null && JsonText(manifest.RootElement, "format") == "srm-backup")
                    {
                        using (manifest)
                        {
                            var dbEntry = zip.GetEntry(DbEntryName);
                            if (dbEntry != null) dbEntry.ExtractToFile(contents.DbPath, true);
                            FillSectionsFromManifest(contents, manifest.RootElement, zip, dbEntry != null);
                        }
                        return contents;
                    }
                    manifest?.Dispose();

                    // Bản sao lưu đầy đủ kiểu cũ: CSDL (*.db) nằm ở gốc zip, kèm thư mục Data/ và Library/
                    var legacyDb = zip.Entries.FirstOrDefault(e =>
                    {
                        string name = e.FullName.Replace('\\', '/');
                        return !name.Contains("/") && name.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
                    });
                    if (legacyDb == null) throw new InvalidOperationException(Loc.T("Backup2_ErrNoDb"));

                    contents.IsLegacy = true;
                    contents.CreatedText = File.GetLastWriteTime(path).ToString("dd/MM/yyyy HH:mm");
                    legacyDb.ExtractToFile(contents.DbPath, true);
                    FillLegacySections(contents, zip);
                }
                return contents;
            }
            catch
            {
                contents.Dispose();
                throw;
            }
        }

        private static string JsonText(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(name, out var prop)
                   && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }

        private static long JsonLong(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(name, out var prop)
                   && prop.ValueKind == JsonValueKind.Number
                   && prop.TryGetInt64(out var value)
                ? value
                : 0;
        }

        private void FillSectionsFromManifest(BackupContents contents, JsonElement root, ZipArchive zip, bool hasDb)
        {
            contents.FormatVersion = (int)JsonLong(root, "formatVersion");
            contents.AppVersion = JsonText(root, "appVersion") ?? "";
            contents.CreatedText = JsonText(root, "createdUtc") ?? "";

            var listed = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("sections", out var sections) && sections.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in sections.EnumerateArray())
                {
                    string name = JsonText(s, "name");
                    if (!string.IsNullOrEmpty(name)) listed[name] = s;
                }
            }

            bool hasSettingsEntry = zip.GetEntry(SettingsEntryName) != null;

            foreach (BackupSection section in Enum.GetValues(typeof(BackupSection)))
            {
                var info = new BackupSectionInfo { Section = section };
                if (listed.TryGetValue(SectionKey(section), out var element))
                {
                    info.Rows = JsonLong(element, "rows");
                    info.FileCount = (int)JsonLong(element, "fileCount");
                    info.FileBytes = JsonLong(element, "fileBytes");
                    info.HasFiles = element.TryGetProperty("includesFiles", out var inc) && inc.ValueKind == JsonValueKind.True;

                    if (section == BackupSection.Settings)
                        info.Available = hasSettingsEntry;
                    else
                        info.Available = hasDb && TablesOf(section).All(t => DbHasTable(contents.DbPath, t));
                }
                if (!info.Available) info.Note = Loc.T("Backup2_NoteNotInBackup");
                contents.Sections.Add(info);
            }
        }

        private void FillLegacySections(BackupContents contents, ZipArchive zip)
        {
            foreach (BackupSection section in Enum.GetValues(typeof(BackupSection)))
            {
                var info = new BackupSectionInfo { Section = section };

                if (section == BackupSection.Settings)
                {
                    info.Available = false;
                    info.Note = Loc.T("Backup2_NoteNoSettings");
                    contents.Sections.Add(info);
                    continue;
                }

                string[] tables = TablesOf(section);
                info.Available = tables.All(t => DbHasTable(contents.DbPath, t));
                if (!info.Available)
                {
                    info.Note = Loc.T("Backup2_NoteNoTable");
                    contents.Sections.Add(info);
                    continue;
                }

                info.Rows = DbCount(contents.DbPath, tables[0]);

                string prefix = null;
                if (section == BackupSection.Software) prefix = "Data/";
                else if (section == BackupSection.Resources) prefix = "Library/Resources/";
                else if (section == BackupSection.Drivers) prefix = "Library/Drivers/";

                if (zip != null && prefix != null)
                {
                    foreach (var e in zip.Entries)
                    {
                        string name = e.FullName.Replace('\\', '/');
                        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !name.EndsWith("/"))
                        {
                            info.FileCount++;
                            info.FileBytes += e.Length;
                        }
                    }
                    info.HasFiles = info.FileCount > 0;
                }
                if (contents.IsDbOnly) info.Note = Loc.T("Backup2_NoteDbOnly");
                contents.Sections.Add(info);
            }
        }

        private static bool DbHasTable(string dbPath, string table)
        {
            using (var c = new SQLiteConnection("Data Source=" + dbPath + ";Version=3;Read Only=True;"))
            {
                c.Open();
                return TableExists(c, "main", table);
            }
        }

        private static long DbCount(string dbPath, string table)
        {
            using (var c = new SQLiteConnection("Data Source=" + dbPath + ";Version=3;Read Only=True;"))
            {
                c.Open();
                return Count(c, "SELECT COUNT(*) FROM " + table);
            }
        }

        // ===================== Khôi phục thật =====================

        private sealed class FileJournal
        {
            public readonly List<string> Created = new List<string>();
            public readonly List<(string Target, string Prev)> Replaced = new List<(string Target, string Prev)>();
            public int Count;
            public long Bytes;
        }

        private sealed class RestoreContext
        {
            public SQLiteConnection Db;
            public System.Data.IDbTransaction Tx;
            public BackupContents Backup;
            public ZipArchive Zip;
            public Dictionary<string, ZipArchiveEntry> Entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            public bool Overwrite;
            public FileJournal Journal = new FileJournal();
            public RestoreResult Result;
            public IProgress<BackupProgress> Progress;
            public CancellationToken Ct;
            public long EstimatedBytes = 1;
            public byte[] Buffer = new byte[1 << 20];
            public Dictionary<long, long> SoftwareMap = new Dictionary<long, long>();   // Id trong bản sao lưu -> Id hiện tại
            public Dictionary<long, long> VersionMap = new Dictionary<long, long>();
            public Dictionary<long, long> ResourceMap = new Dictionary<long, long>();
            public Dictionary<long, long> PresetMap = new Dictionary<long, long>();
            public HashSet<long> NewPresets = new HashSet<long>();
            public bool SoftwareMapBuilt;
            public bool VersionMapBuilt;
        }

        public Task<RestoreResult> RestoreAsync(BackupContents backup, IList<BackupSection> sections, RestoreMode mode, IProgress<BackupProgress> progress, CancellationToken cancellationToken)
        {
            return Task.Run(() => Restore(backup, sections, mode, progress, cancellationToken));
        }

        private RestoreResult Restore(BackupContents backup, IList<BackupSection> sections, RestoreMode mode, IProgress<BackupProgress> progress, CancellationToken ct)
        {
            var result = new RestoreResult();
            if (backup == null || sections == null || sections.Count == 0)
            {
                result.Message = Loc.T("Backup2_ErrNoSection");
                return result;
            }

            bool overwrite = mode == RestoreMode.Overwrite;
            var chosen = sections.Distinct()
                .Where(s => backup.Sections.Any(i => i.Section == s && i.Available))
                .ToList();

            if (!overwrite && chosen.Remove(BackupSection.Settings))
                result.Warnings.Add(Loc.T("Backup2_NoteSettingsOverwriteOnly"));

            if (chosen.Count == 0)
            {
                result.Message = Loc.T("Backup2_ErrNoSection");
                return result;
            }

            var ctx = new RestoreContext { Backup = backup, Overwrite = overwrite, Result = result, Progress = progress, Ct = ct };
            ZipArchive zip = null;
            try
            {
                // 1) Điểm quay lại: sao lưu dữ liệu hiện tại của các mục sắp bị ảnh hưởng (chỉ dữ liệu, không kèm file lớn)
                EnsureSchema();
                Report(progress, 1, Loc.T("Backup2_ProgAuto"));
                string autoPath = Path.Combine(BaseDir, "Backups", "AutoBeforeRestore_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip");
                var autoRequests = chosen.Select(s => new SectionBackupRequest { Section = s, IncludeFiles = false }).ToList();
                CreateBackup(autoPath, autoRequests, null, ct);
                result.AutoBackupPath = autoPath;

                // 2) Kiểm tra chỗ trống cho file sẽ chép
                long estimate = backup.Sections.Where(i => chosen.Contains(i.Section) && i.HasFiles).Sum(i => i.FileBytes);
                ctx.EstimatedBytes = Math.Max(1, estimate);
                EnsureFreeSpace(BaseDir, estimate + 16L * 1024 * 1024);

                if (backup.ZipPath != null)
                {
                    zip = ZipFile.OpenRead(backup.ZipPath);
                    ctx.Zip = zip;
                    foreach (var e in zip.Entries)
                        ctx.Entries[e.FullName.Replace('\\', '/')] = e;
                }

                // 3) Ghi CSDL trong một giao dịch; file được chép ngay trong lúc đó (hoàn tác được)
                using (var db = OpenLive())
                {
                    ctx.Db = db;
                    db.Execute("PRAGMA busy_timeout = 15000");
                    db.Execute("ATTACH DATABASE @P AS bk", new { P = backup.DbPath });
                    try
                    {
                        using (var tx = db.BeginTransaction())
                        {
                            ctx.Tx = tx;
                            try
                            {
                                if (chosen.Contains(BackupSection.Software)) RestoreSoftware(ctx);
                                if (chosen.Contains(BackupSection.Resources)) RestoreResources(ctx);
                                if (chosen.Contains(BackupSection.Presets)) RestorePresets(ctx);
                                if (chosen.Contains(BackupSection.Drivers)) RestoreDrivers(ctx);
                                if (chosen.Contains(BackupSection.Settings)) RestoreSettings(ctx);

                                ct.ThrowIfCancellationRequested();
                                tx.Commit();
                            }
                            catch
                            {
                                try { tx.Rollback(); } catch { }
                                throw;
                            }
                        }
                    }
                    finally
                    {
                        try { db.Execute("DETACH DATABASE bk"); } catch { }
                    }
                }

                // 4) Thành công: bỏ các file .srm-prev (bản cũ bị thay thế)
                foreach (var r in ctx.Journal.Replaced)
                {
                    try { if (File.Exists(r.Prev)) File.Delete(r.Prev); } catch { }
                }

                result.FilesCopied = ctx.Journal.Count;
                result.BytesCopied = ctx.Journal.Bytes;
                result.Success = true;
                Report(progress, 100, Loc.T("Backup2_ProgManifest"));
                _log?.LogWarning("Đã khôi phục theo mục (" + (overwrite ? "ghi đè" : "gộp") + "): " + string.Join(", ", chosen) + " từ " + backup.SourcePath);
                return result;
            }
            catch (OperationCanceledException)
            {
                RevertFiles(ctx.Journal);
                result.Cancelled = true;
                result.Message = Loc.T("Backup2_RestoreCanceled");
                return result;
            }
            catch (Exception ex)
            {
                RevertFiles(ctx.Journal);
                result.Message = ex.Message;
                _log?.LogError("Khôi phục theo mục thất bại", ex);
                return result;
            }
            finally
            {
                zip?.Dispose();
                SQLiteConnection.ClearAllPools();
            }
        }

        private static void RevertFiles(FileJournal journal)
        {
            foreach (var created in journal.Created)
            {
                try { if (File.Exists(created)) File.Delete(created); } catch { }
            }
            foreach (var r in journal.Replaced)
            {
                try
                {
                    if (File.Exists(r.Prev))
                    {
                        if (File.Exists(r.Target)) File.Delete(r.Target);
                        File.Move(r.Prev, r.Target);
                    }
                }
                catch { }
            }
        }

        private static void EnsureFreeSpace(string dir, long bytes)
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir)));
            long free = drive.AvailableFreeSpace;
            if (free < bytes)
                throw new IOException(string.Format(Loc.T("Backup2_ErrNoSpace"), drive.Name, FormatBytes(bytes), FormatBytes(free)));
        }

        // ----- Tiện ích dòng dữ liệu -----

        private static List<IDictionary<string, object>> Rows(RestoreContext x, string sql, object args = null)
        {
            return x.Db.Query(sql, args, x.Tx).Select(r => (IDictionary<string, object>)r).ToList();
        }

        private static List<string> Columns(RestoreContext x, string schema, string table)
        {
            return x.Db.Query<string>("SELECT name FROM pragma_table_info(@T, @S)", new { T = table, S = schema }, x.Tx).ToList();
        }

        // Cột có ở CẢ bảng hiện tại lẫn bảng trong bản sao lưu (bản sao lưu cũ có thể thiếu cột)
        private static List<string> CommonColumns(RestoreContext x, string table, params string[] exclude)
        {
            var live = Columns(x, "main", table);
            var bk = Columns(x, "bk", table);
            return live.Where(c => bk.Contains(c, StringComparer.OrdinalIgnoreCase) && !exclude.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        private static string Str(IDictionary<string, object> row, string column)
        {
            return row.TryGetValue(column, out var v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : null;
        }

        private static long Num(IDictionary<string, object> row, string column)
        {
            return row.TryGetValue(column, out var v) && v != null ? Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture) : 0;
        }

        private static long InsertRow(RestoreContext x, string table, IList<string> columns, IDictionary<string, object> row, IDictionary<string, object> overrides = null)
        {
            var parameters = new DynamicParameters();
            var names = new List<string>();
            var holders = new List<string>();
            foreach (var column in columns)
            {
                object value;
                if (overrides != null && overrides.ContainsKey(column)) value = overrides[column];
                else row.TryGetValue(column, out value);
                names.Add("\"" + column + "\"");
                holders.Add("@p_" + column);
                parameters.Add("p_" + column, value);
            }
            x.Db.Execute("INSERT INTO main.\"" + table + "\" (" + string.Join(",", names) + ") VALUES (" + string.Join(",", holders) + ")", parameters, x.Tx);
            return x.Db.ExecuteScalar<long>("SELECT last_insert_rowid()", null, x.Tx);
        }

        private static void UpdateRow(RestoreContext x, string table, IList<string> columns, IDictionary<string, object> row, long id, IDictionary<string, object> overrides = null)
        {
            if (columns.Count == 0) return;
            var parameters = new DynamicParameters();
            var sets = new List<string>();
            foreach (var column in columns)
            {
                object value;
                if (overrides != null && overrides.ContainsKey(column)) value = overrides[column];
                else row.TryGetValue(column, out value);
                sets.Add("\"" + column + "\" = @p_" + column);
                parameters.Add("p_" + column, value);
            }
            parameters.Add("RowId", id);
            x.Db.Execute("UPDATE main.\"" + table + "\" SET " + string.Join(", ", sets) + " WHERE Id = @RowId", parameters, x.Tx);
        }

        private static void Delete(RestoreContext x, string table, long id)
        {
            x.Db.Execute("DELETE FROM main.\"" + table + "\" WHERE Id = @Id", new { Id = id }, x.Tx);
        }

        private static PreviewRow Line(RestoreContext x, BackupSection section, string itemKey, long backupCount)
        {
            var line = new PreviewRow
            {
                Section = section,
                SectionName = SectionName(section),
                Item = Loc.T(itemKey),
                BackupCount = backupCount
            };
            x.Result.Lines.Add(line);
            return line;
        }

        // ----- Chép file từ bản sao lưu (có nhật ký để hoàn tác) -----

        private static string NormalizeRelative(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                string relative = Path.IsPathRooted(path) ? Path.GetRelativePath(BaseDir, path) : path;
                if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return null;
                return relative.Replace('\\', '/').TrimStart('/');
            }
            catch { return null; }
        }

        private static string EntryPrefix(RestoreContext x)
        {
            return x.Backup.IsLegacy ? "" : "files/";
        }

        // Chép một file hoặc cả thư mục (relative so với thư mục app) từ bản sao lưu vào đúng chỗ
        private void RestorePath(RestoreContext x, string relative)
        {
            if (x.Zip == null || string.IsNullOrEmpty(relative)) return;

            string name = EntryPrefix(x) + relative;
            if (x.Entries.TryGetValue(name, out var single))
            {
                RestoreEntry(x, single, Path.Combine(BaseDir, relative.Replace('/', '\\')));
                return;
            }

            string folderPrefix = name.TrimEnd('/') + "/";
            foreach (var pair in x.Entries.Where(e => e.Key.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase) && !e.Key.EndsWith("/")).ToList())
            {
                string rel = pair.Key.Substring(EntryPrefix(x).Length);
                RestoreEntry(x, pair.Value, Path.Combine(BaseDir, rel.Replace('/', '\\')));
            }
        }

        private void RestoreEntry(RestoreContext x, ZipArchiveEntry entry, string targetAbsolute)
        {
            x.Ct.ThrowIfCancellationRequested();

            string target = Path.GetFullPath(targetAbsolute);
            string root = Path.GetFullPath(BaseDir).TrimEnd('\\') + "\\";
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return; // không bao giờ ghi ra ngoài thư mục app

            bool exists = File.Exists(target);
            if (exists && !x.Overwrite) return;
            if (exists)
            {
                var info = new FileInfo(target);
                if (info.Length == entry.Length && Math.Abs((info.LastWriteTimeUtc - entry.LastWriteTime.UtcDateTime).TotalSeconds) < 3) return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target));
            string temp = target + ".srm-new";
            using (var input = entry.Open())
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                int read;
                while ((read = input.Read(x.Buffer, 0, x.Buffer.Length)) > 0)
                {
                    x.Ct.ThrowIfCancellationRequested();
                    output.Write(x.Buffer, 0, read);
                    x.Journal.Bytes += read;
                    int percent = (int)Math.Min(97, 5 + x.Journal.Bytes * 90 / x.EstimatedBytes);
                    Report(x.Progress, percent, string.Format(Loc.T("Backup2_ProgFilesRestore"), Path.GetFileName(target)));
                }
            }
            try { File.SetLastWriteTime(temp, entry.LastWriteTime.DateTime); } catch { }

            if (exists)
            {
                string prev = target + ".srm-prev";
                if (File.Exists(prev)) File.Delete(prev);
                File.Move(target, prev);
                x.Journal.Replaced.Add((target, prev));
            }
            File.Move(temp, target);
            if (!exists) x.Journal.Created.Add(target);
            x.Journal.Count++;
        }

        private void RestoreIcon(RestoreContext x, string iconPath)
        {
            string relative = NormalizeRelative(iconPath);
            if (relative != null) RestorePath(x, relative);
        }

        // ----- Bảng ánh xạ Id (bản sao lưu -> hiện tại) cho phần mềm/phiên bản khi mục Phần mềm không được khôi phục -----

        private void EnsureSoftwareMap(RestoreContext x)
        {
            if (x.SoftwareMapBuilt) return;
            x.SoftwareMapBuilt = true;

            var live = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Rows(x, "SELECT Id, Name FROM main.Software"))
            {
                string name = Str(r, "Name");
                if (name != null && !live.ContainsKey(name)) live[name] = Num(r, "Id");
            }
            foreach (var b in Rows(x, "SELECT Id, Name FROM bk.Software"))
            {
                long id = Num(b, "Id");
                string name = Str(b, "Name");
                if (name != null && !x.SoftwareMap.ContainsKey(id) && live.TryGetValue(name, out var liveId))
                    x.SoftwareMap[id] = liveId;
            }
        }

        private void EnsureVersionMap(RestoreContext x)
        {
            if (x.VersionMapBuilt) return;
            x.VersionMapBuilt = true;
            EnsureSoftwareMap(x);

            var live = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Rows(x, "SELECT Id, SoftwareId, Version FROM main.SoftwareVersion"))
            {
                string key = Num(r, "SoftwareId") + "|" + Str(r, "Version");
                if (!live.ContainsKey(key)) live[key] = Num(r, "Id");
            }
            foreach (var b in Rows(x, "SELECT Id, SoftwareId, Version FROM bk.SoftwareVersion"))
            {
                long id = Num(b, "Id");
                if (x.VersionMap.ContainsKey(id)) continue;
                if (!x.SoftwareMap.TryGetValue(Num(b, "SoftwareId"), out var liveSoftware)) continue;
                if (live.TryGetValue(liveSoftware + "|" + Str(b, "Version"), out var liveVersion)) x.VersionMap[id] = liveVersion;
            }
        }

        // ----- Mục Phần mềm -----

        private void RestoreSoftware(RestoreContext x)
        {
            Report(x.Progress, 5, SectionName(BackupSection.Software));

            var softwareColumns = CommonColumns(x, "Software", "Id");
            var versionColumns = CommonColumns(x, "SoftwareVersion", "Id", "SoftwareId");

            var backupSoftware = Rows(x, "SELECT * FROM bk.Software");
            var software = Line(x, BackupSection.Software, "Backup2_ItemSoftware", backupSoftware.Count);

            var live = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var liveRows = Rows(x, "SELECT Id, Name FROM main.Software");
            foreach (var r in liveRows)
            {
                string name = Str(r, "Name");
                if (name != null && !live.ContainsKey(name)) live[name] = Num(r, "Id");
            }

            var keepNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in backupSoftware)
            {
                x.Ct.ThrowIfCancellationRequested();
                string name = Str(b, "Name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                keepNames.Add(name);

                if (live.TryGetValue(name, out var liveId))
                {
                    if (x.Overwrite)
                    {
                        UpdateRow(x, "Software", softwareColumns, b, liveId);
                        RestoreIcon(x, Str(b, "IconPath"));
                        software.ToOverwrite++;
                    }
                    else
                    {
                        software.ToSkip++;
                    }
                    x.SoftwareMap[Num(b, "Id")] = liveId;
                }
                else
                {
                    long id = InsertRow(x, "Software", softwareColumns, b);
                    live[name] = id;
                    x.SoftwareMap[Num(b, "Id")] = id;
                    RestoreIcon(x, Str(b, "IconPath"));
                    software.ToAdd++;
                }
            }
            x.SoftwareMapBuilt = true;

            // Phiên bản
            var backupVersions = TableExists(x.Db, "bk", "SoftwareVersion") ? Rows(x, "SELECT * FROM bk.SoftwareVersion") : new List<IDictionary<string, object>>();
            var versions = Line(x, BackupSection.Software, "Backup2_ItemVersions", backupVersions.Count);

            var liveVersions = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in Rows(x, "SELECT Id, SoftwareId, Version FROM main.SoftwareVersion"))
            {
                string key = Num(r, "SoftwareId") + "|" + Str(r, "Version");
                if (!liveVersions.ContainsKey(key)) liveVersions[key] = Num(r, "Id");
            }

            var keepVersionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var bv in backupVersions)
            {
                x.Ct.ThrowIfCancellationRequested();
                if (!x.SoftwareMap.TryGetValue(Num(bv, "SoftwareId"), out var liveSoftware)) { versions.Dropped++; continue; }

                string key = liveSoftware + "|" + Str(bv, "Version");
                keepVersionKeys.Add(key);

                if (liveVersions.TryGetValue(key, out var liveVersionId))
                {
                    if (x.Overwrite)
                    {
                        UpdateRow(x, "SoftwareVersion", versionColumns, bv, liveVersionId);
                        RestoreVersionFiles(x, Str(bv, "FilePath"));
                        versions.ToOverwrite++;
                    }
                    else
                    {
                        versions.ToSkip++;
                    }
                    x.VersionMap[Num(bv, "Id")] = liveVersionId;
                }
                else
                {
                    var overrides = new Dictionary<string, object> { { "SoftwareId", liveSoftware } };
                    var cols = new List<string>(versionColumns) { "SoftwareId" };
                    long id = InsertRow(x, "SoftwareVersion", cols, bv, overrides);
                    liveVersions[key] = id;
                    x.VersionMap[Num(bv, "Id")] = id;
                    RestoreVersionFiles(x, Str(bv, "FilePath"));
                    versions.ToAdd++;
                }
            }
            x.VersionMapBuilt = true;

            if (x.Overwrite)
            {
                // Ghi đè = thay thế hoàn toàn: phiên bản của phần mềm có trong bản sao lưu nhưng không có phiên bản này sẽ bị xóa
                var backupSoftwareIds = new HashSet<long>(x.SoftwareMap.Values);
                foreach (var r in Rows(x, "SELECT Id, SoftwareId, Version FROM main.SoftwareVersion"))
                {
                    long softwareId = Num(r, "SoftwareId");
                    if (!backupSoftwareIds.Contains(softwareId)) continue;
                    string key = softwareId + "|" + Str(r, "Version");
                    if (!keepVersionKeys.Contains(key))
                    {
                        Delete(x, "SoftwareVersion", Num(r, "Id"));
                        versions.ToDelete++;
                    }
                }

                // Phần mềm chỉ có ở máy này: xóa (các liên kết preset/tài nguyên gắn với nó mất theo, vì khóa ngoại CASCADE)
                foreach (var r in liveRows)
                {
                    string name = Str(r, "Name");
                    if (name != null && !keepNames.Contains(name))
                    {
                        Delete(x, "Software", Num(r, "Id"));
                        software.ToDelete++;
                    }
                }
                if (software.ToDelete > 0)
                    x.Result.Warnings.Add(string.Format(Loc.T("Backup2_WarnFilesKept"), software.ToDelete));
            }
        }

        private void RestoreVersionFiles(RestoreContext x, string filePath)
        {
            string relative = NormalizeRelative(filePath);
            if (relative == null)
            {
                if (!string.IsNullOrWhiteSpace(filePath))
                    x.Result.Warnings.Add(string.Format(Loc.T("Backup2_WarnPathOutside"), filePath));
                return;
            }
            if (x.Backup.Sections.Any(i => i.Section == BackupSection.Software && i.HasFiles))
                RestorePath(x, relative);
        }

        // ----- Mục Tài nguyên -----

        private void RestoreResources(RestoreContext x)
        {
            Report(x.Progress, 5, SectionName(BackupSection.Resources));

            var columns = CommonColumns(x, "ResourceFiles", "Id", "FolderPath");
            var backupResources = Rows(x, "SELECT * FROM bk.ResourceFiles");
            var resources = Line(x, BackupSection.Resources, "Backup2_ItemResources", backupResources.Count);
            bool hasFiles = x.Backup.Sections.Any(i => i.Section == BackupSection.Resources && i.HasFiles);

            var live = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var liveRows = Rows(x, "SELECT Id, Name, FileName FROM main.ResourceFiles");
            foreach (var r in liveRows)
            {
                string key = (Str(r, "Name") ?? "") + "|" + (Str(r, "FileName") ?? "");
                if (!live.ContainsKey(key)) live[key] = Num(r, "Id");
            }

            var keepKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var folderColumns = new List<string>(columns) { "FolderPath" };
            foreach (var b in backupResources)
            {
                x.Ct.ThrowIfCancellationRequested();
                string key = (Str(b, "Name") ?? "") + "|" + (Str(b, "FileName") ?? "");
                keepKeys.Add(key);

                string folderName = string.IsNullOrWhiteSpace(Str(b, "FolderPath")) ? null : new DirectoryInfo(Str(b, "FolderPath")).Name;
                string newFolder = folderName == null ? null : Path.Combine(BaseDir, "Library", "Resources", folderName);
                var overrides = new Dictionary<string, object> { { "FolderPath", newFolder } };

                if (live.TryGetValue(key, out var liveId))
                {
                    if (x.Overwrite)
                    {
                        UpdateRow(x, "ResourceFiles", folderColumns, b, liveId, overrides);
                        if (hasFiles && folderName != null) RestorePath(x, "Library/Resources/" + folderName);
                        RestoreIcon(x, Str(b, "IconPath"));
                        resources.ToOverwrite++;
                    }
                    else
                    {
                        resources.ToSkip++;
                    }
                    x.ResourceMap[Num(b, "Id")] = liveId;
                }
                else
                {
                    long id = InsertRow(x, "ResourceFiles", folderColumns, b, overrides);
                    live[key] = id;
                    x.ResourceMap[Num(b, "Id")] = id;
                    if (hasFiles && folderName != null) RestorePath(x, "Library/Resources/" + folderName);
                    RestoreIcon(x, Str(b, "IconPath"));
                    resources.ToAdd++;
                }
            }

            if (x.Overwrite)
            {
                foreach (var r in liveRows)
                {
                    string key = (Str(r, "Name") ?? "") + "|" + (Str(r, "FileName") ?? "");
                    if (!keepKeys.Contains(key))
                    {
                        Delete(x, "ResourceFiles", Num(r, "Id"));
                        resources.ToDelete++;
                    }
                }
                if (resources.ToDelete > 0)
                    x.Result.Warnings.Add(string.Format(Loc.T("Backup2_WarnFoldersKept"), resources.ToDelete));
            }

            // Liên kết phần mềm - tài nguyên (dựng lại theo tên phần mềm + khóa tài nguyên)
            if (!TableExists(x.Db, "bk", "SoftwareResourceMapping")) return;
            EnsureSoftwareMap(x);

            var backupLinks = Rows(x, "SELECT * FROM bk.SoftwareResourceMapping");
            var links = Line(x, BackupSection.Resources, "Backup2_ItemResourceLinks", backupLinks.Count);

            var target = new HashSet<string>();
            foreach (var l in backupLinks)
            {
                if (x.SoftwareMap.TryGetValue(Num(l, "SoftwareId"), out var sw) && x.ResourceMap.TryGetValue(Num(l, "ResourceId"), out var rs))
                    target.Add(sw + "|" + rs);
                else
                    links.Dropped++;
            }

            var existing = new Dictionary<string, (long Sw, long Rs)>();
            foreach (var l in Rows(x, "SELECT SoftwareId, ResourceId FROM main.SoftwareResourceMapping"))
                existing[Num(l, "SoftwareId") + "|" + Num(l, "ResourceId")] = (Num(l, "SoftwareId"), Num(l, "ResourceId"));

            foreach (var key in target)
            {
                if (existing.ContainsKey(key)) { links.ToSkip++; continue; }
                var parts = key.Split('|');
                x.Db.Execute("INSERT INTO main.SoftwareResourceMapping (SoftwareId, ResourceId) VALUES (@S, @R)",
                    new { S = long.Parse(parts[0]), R = long.Parse(parts[1]) }, x.Tx);
                links.ToAdd++;
            }

            if (x.Overwrite)
            {
                foreach (var pair in existing)
                {
                    if (target.Contains(pair.Key)) continue;
                    x.Db.Execute("DELETE FROM main.SoftwareResourceMapping WHERE SoftwareId=@S AND ResourceId=@R",
                        new { S = pair.Value.Sw, R = pair.Value.Rs }, x.Tx);
                    links.ToDelete++;
                }
            }
        }

        // ----- Mục Preset -----

        private void RestorePresets(RestoreContext x)
        {
            Report(x.Progress, 5, SectionName(BackupSection.Presets));

            var columns = CommonColumns(x, "Presets", "Id");
            var backupPresets = Rows(x, "SELECT * FROM bk.Presets");
            var presets = Line(x, BackupSection.Presets, "Backup2_ItemPresets", backupPresets.Count);

            var live = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var liveRows = Rows(x, "SELECT Id, Name FROM main.Presets");
            foreach (var r in liveRows)
            {
                string name = Str(r, "Name");
                if (name != null && !live.ContainsKey(name)) live[name] = Num(r, "Id");
            }

            var keepNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var matchedPresetIds = new HashSet<long>();
            foreach (var b in backupPresets)
            {
                x.Ct.ThrowIfCancellationRequested();
                string name = Str(b, "Name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                keepNames.Add(name);

                if (live.TryGetValue(name, out var liveId))
                {
                    if (x.Overwrite)
                    {
                        UpdateRow(x, "Presets", columns, b, liveId);
                        RestoreIcon(x, Str(b, "IconPath"));
                        presets.ToOverwrite++;
                    }
                    else
                    {
                        presets.ToSkip++;
                    }
                    x.PresetMap[Num(b, "Id")] = liveId;
                    matchedPresetIds.Add(liveId);
                }
                else
                {
                    long id = InsertRow(x, "Presets", columns, b);
                    live[name] = id;
                    x.PresetMap[Num(b, "Id")] = id;
                    x.NewPresets.Add(id);
                    RestoreIcon(x, Str(b, "IconPath"));
                    presets.ToAdd++;
                }
            }

            if (x.Overwrite)
            {
                foreach (var r in liveRows)
                {
                    string name = Str(r, "Name");
                    if (name != null && !keepNames.Contains(name))
                    {
                        Delete(x, "Presets", Num(r, "Id"));
                        presets.ToDelete++;
                    }
                }
            }

            // Phần mềm trong preset (dựng lại theo tên phần mềm / phiên bản)
            if (!TableExists(x.Db, "bk", "PresetSoftwareMapping")) return;
            EnsureSoftwareMap(x);
            EnsureVersionMap(x);

            bool hasVersionColumn = Columns(x, "main", "PresetSoftwareMapping").Contains("VersionId", StringComparer.OrdinalIgnoreCase);
            bool backupHasVersion = Columns(x, "bk", "PresetSoftwareMapping").Contains("VersionId", StringComparer.OrdinalIgnoreCase);

            var backupLinks = Rows(x, "SELECT * FROM bk.PresetSoftwareMapping");
            var links = Line(x, BackupSection.Presets, "Backup2_ItemPresetLinks", backupLinks.Count);

            // gom liên kết đích theo preset hiện tại
            var targets = new Dictionary<long, List<(long Sw, long? Ver)>>();
            foreach (var l in backupLinks)
            {
                if (!x.PresetMap.TryGetValue(Num(l, "PresetId"), out var presetId)
                    || !x.SoftwareMap.TryGetValue(Num(l, "SoftwareId"), out var softwareId))
                {
                    links.Dropped++;
                    continue;
                }

                long? versionId = null;
                if (backupHasVersion && l.TryGetValue("VersionId", out var rawVersion) && rawVersion != null)
                {
                    long bkVersion = Convert.ToInt64(rawVersion, System.Globalization.CultureInfo.InvariantCulture);
                    if (x.VersionMap.TryGetValue(bkVersion, out var mapped)) versionId = mapped;
                    else x.Result.Warnings.Add(string.Format(Loc.T("Backup2_WarnVersionFallback"), softwareId));
                }

                if (!targets.TryGetValue(presetId, out var list))
                {
                    list = new List<(long Sw, long? Ver)>();
                    targets[presetId] = list;
                }
                if (!list.Any(t => t.Sw == softwareId)) list.Add((softwareId, versionId));
            }

            foreach (var pair in targets)
            {
                long presetId = pair.Key;
                bool isNew = x.NewPresets.Contains(presetId);

                if (!isNew && !x.Overwrite)
                {
                    links.ToSkip += pair.Value.Count;   // Gộp: preset đã có giữ nguyên cả danh sách phần mềm
                    continue;
                }

                if (!isNew)
                {
                    // Ghi đè preset đã có: thay toàn bộ danh sách phần mềm
                    links.ToDelete += x.Db.Execute("DELETE FROM main.PresetSoftwareMapping WHERE PresetId=@P", new { P = presetId }, x.Tx);
                    links.ToOverwrite += pair.Value.Count;
                }
                else
                {
                    links.ToAdd += pair.Value.Count;
                }

                foreach (var t in pair.Value)
                {
                    if (hasVersionColumn)
                        x.Db.Execute("INSERT INTO main.PresetSoftwareMapping (PresetId, SoftwareId, VersionId) VALUES (@P, @S, @V)",
                            new { P = presetId, S = t.Sw, V = t.Ver }, x.Tx);
                    else
                        x.Db.Execute("INSERT INTO main.PresetSoftwareMapping (PresetId, SoftwareId) VALUES (@P, @S)",
                            new { P = presetId, S = t.Sw }, x.Tx);
                }
            }

            if (x.Overwrite)
            {
                // Preset trùng tên nhưng bản sao lưu không có liên kết nào: danh sách phần mềm bị làm rỗng
                foreach (var presetId in matchedPresetIds)
                {
                    if (targets.ContainsKey(presetId)) continue;
                    links.ToDelete += x.Db.Execute("DELETE FROM main.PresetSoftwareMapping WHERE PresetId=@P", new { P = presetId }, x.Tx);
                }
            }
        }

        // ----- Mục Kho driver -----

        private void RestoreDrivers(RestoreContext x)
        {
            Report(x.Progress, 5, SectionName(BackupSection.Drivers));

            var columns = CommonColumns(x, "DriverPackages", "Id");
            var backupDrivers = Rows(x, "SELECT * FROM bk.DriverPackages");
            var drivers = Line(x, BackupSection.Drivers, "Backup2_ItemDrivers", backupDrivers.Count);
            bool hasFiles = x.Backup.Sections.Any(i => i.Section == BackupSection.Drivers && i.HasFiles);

            var live = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var liveRows = Rows(x, "SELECT Id, Sha256 FROM main.DriverPackages");
            foreach (var r in liveRows)
            {
                string sha = Str(r, "Sha256");
                if (!string.IsNullOrEmpty(sha) && !live.ContainsKey(sha)) live[sha] = Num(r, "Id");
            }

            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var b in backupDrivers)
            {
                x.Ct.ThrowIfCancellationRequested();
                string sha = Str(b, "Sha256") ?? "";
                if (sha.Length > 0) keep.Add(sha);
                string fileName = Str(b, "FileName");

                if (sha.Length > 0 && live.TryGetValue(sha, out var liveId))
                {
                    if (x.Overwrite)
                    {
                        UpdateRow(x, "DriverPackages", columns, b, liveId);
                        if (hasFiles && !string.IsNullOrEmpty(fileName)) RestorePath(x, "Library/Drivers/" + Path.GetFileName(fileName));
                        drivers.ToOverwrite++;
                    }
                    else
                    {
                        drivers.ToSkip++;
                    }
                }
                else
                {
                    long id = InsertRow(x, "DriverPackages", columns, b);
                    if (sha.Length > 0) live[sha] = id;
                    if (hasFiles && !string.IsNullOrEmpty(fileName)) RestorePath(x, "Library/Drivers/" + Path.GetFileName(fileName));
                    drivers.ToAdd++;
                }
            }

            if (x.Overwrite)
            {
                foreach (var r in liveRows)
                {
                    string sha = Str(r, "Sha256") ?? "";
                    if (sha.Length == 0 || !keep.Contains(sha))
                    {
                        Delete(x, "DriverPackages", Num(r, "Id"));
                        drivers.ToDelete++;
                    }
                }
            }
        }

        // ----- Mục Cài đặt (chỉ ghi đè) -----

        private void RestoreSettings(RestoreContext x)
        {
            var line = Line(x, BackupSection.Settings, "Backup2_ItemSettings", 1);
            if (!x.Entries.TryGetValue(SettingsEntryName, out var entry)) { line.Dropped = 1; return; }

            RestoreEntry(x, entry, Path.Combine(BaseDir, "settings.json"));
            line.ToOverwrite = 1;
            x.Result.SettingsChanged = true;
        }

        // ===================== Xem trước khôi phục (chỉ đọc) =====================

        public Task<List<PreviewRow>> BuildPreviewAsync(BackupContents backup, IList<BackupSection> sections, RestoreMode mode, bool mirror)
        {
            return Task.Run(() => BuildPreview(backup, sections, mode, mirror));
        }

        private List<PreviewRow> BuildPreview(BackupContents backup, IList<BackupSection> sections, RestoreMode mode, bool mirror)
        {
            var rows = new List<PreviewRow>();
            if (backup == null) return rows;
            EnsureSchema();

            bool softwareSelected = sections.Contains(BackupSection.Software)
                                    && backup.Sections.Any(s => s.Section == BackupSection.Software && s.Available);
            // Ghi đè = thay thế hoàn toàn dữ liệu của mục đã chọn bằng bản sao lưu: mục chỉ có ở máy hiện tại sẽ bị xóa
            bool deleteExtra = mode == RestoreMode.Overwrite;

            using (var c = OpenLive())
            {
                c.Execute("ATTACH DATABASE @P AS bk", new { P = backup.DbPath });
                try
                {
                    foreach (var section in sections)
                    {
                        var info = backup.Sections.FirstOrDefault(s => s.Section == section);
                        if (info == null || !info.Available)
                        {
                            rows.Add(new PreviewRow
                            {
                                Section = section,
                                SectionName = SectionName(section),
                                Item = SectionName(section),
                                Note = Loc.T("Backup2_NoteNotInBackup")
                            });
                            continue;
                        }

                        List<PreviewRow> part;
                        switch (section)
                        {
                            case BackupSection.Software: part = PreviewSoftware(c, mode, deleteExtra); break;
                            case BackupSection.Resources: part = PreviewResources(c, mode, deleteExtra, softwareSelected); break;
                            case BackupSection.Presets: part = PreviewPresets(c, mode, deleteExtra, softwareSelected); break;
                            case BackupSection.Drivers: part = PreviewDrivers(c, mode, deleteExtra); break;
                            default: part = PreviewSettings(mode); break;
                        }

                        if (part.Count > 0 && section != BackupSection.Settings)
                        {
                            string fileNote = info.HasFiles
                                ? string.Format(Loc.T("Backup2_NoteFiles"), info.FileCount, FormatBytes(info.FileBytes))
                                : Loc.T("Backup2_NoteNoFiles");
                            part[0].Note = string.IsNullOrEmpty(part[0].Note) ? fileNote : fileNote + "; " + part[0].Note;
                        }
                        rows.AddRange(part);
                    }
                }
                finally
                {
                    try { c.Execute("DETACH DATABASE bk"); } catch { }
                }
            }
            return rows;
        }

        private static PreviewRow NewRow(BackupSection section, string itemKey, long total, long matched, RestoreMode mode)
        {
            var row = new PreviewRow
            {
                Section = section,
                SectionName = SectionName(section),
                Item = Loc.T(itemKey),
                BackupCount = total,
                ToAdd = total - matched
            };
            if (mode == RestoreMode.Merge) row.ToSkip = matched;
            else row.ToOverwrite = matched;
            return row;
        }

        private static List<PreviewRow> PreviewSoftware(SQLiteConnection c, RestoreMode mode, bool deleteExtra)
        {
            var rows = new List<PreviewRow>();

            long total = Count(c, "SELECT COUNT(*) FROM bk.Software");
            long matched = Count(c, "SELECT COUNT(*) FROM bk.Software b WHERE EXISTS (SELECT 1 FROM main.Software m WHERE m.Name = b.Name COLLATE NOCASE)");
            var software = NewRow(BackupSection.Software, "Backup2_ItemSoftware", total, matched, mode);
            if (deleteExtra)
            {
                const string removedSoftware = "SELECT m.Id FROM main.Software m WHERE NOT EXISTS (SELECT 1 FROM bk.Software b WHERE b.Name = m.Name COLLATE NOCASE)";
                software.ToDelete = Count(c, "SELECT COUNT(*) FROM (" + removedSoftware + ")");

                // Liên kết (preset, tài nguyên) gắn với phần mềm bị xóa sẽ mất theo, trừ khi cũng khôi phục các mục đó
                long affected = Count(c, "SELECT COUNT(*) FROM main.PresetSoftwareMapping WHERE SoftwareId IN (" + removedSoftware + ")")
                              + Count(c, "SELECT COUNT(*) FROM main.SoftwareResourceMapping WHERE SoftwareId IN (" + removedSoftware + ")");
                if (affected > 0)
                    software.Note = string.Format(Loc.T("Backup2_NoteCascade"), affected);
            }
            rows.Add(software);

            if (TableExists(c, "bk", "SoftwareVersion"))
            {
                long vTotal = Count(c, "SELECT COUNT(*) FROM bk.SoftwareVersion");
                const string joinMatched = @"
                    FROM bk.SoftwareVersion bv
                    JOIN bk.Software bs ON bs.Id = bv.SoftwareId
                    JOIN main.Software ms ON ms.Name = bs.Name COLLATE NOCASE
                    JOIN main.SoftwareVersion mv ON mv.SoftwareId = ms.Id AND mv.Version = bv.Version COLLATE NOCASE";
                long vMatched = Count(c, "SELECT COUNT(*) " + joinMatched);
                var versions = NewRow(BackupSection.Software, "Backup2_ItemVersions", vTotal, vMatched, mode);

                if (ColumnExists(c, "bk", "SoftwareVersion", "SHA256") && ColumnExists(c, "main", "SoftwareVersion", "SHA256"))
                {
                    long different = Count(c, "SELECT COUNT(*) " + joinMatched + @"
                        WHERE bv.SHA256 IS NOT NULL AND mv.SHA256 IS NOT NULL AND lower(bv.SHA256) <> lower(mv.SHA256)");
                    if (different > 0) versions.Note = string.Format(Loc.T("Backup2_NoteDiffSha"), different);
                }

                if (deleteExtra)
                {
                    versions.ToDelete = Count(c, @"SELECT COUNT(*) FROM main.SoftwareVersion mv
                        JOIN main.Software ms ON ms.Id = mv.SoftwareId
                        WHERE EXISTS (SELECT 1 FROM bk.Software bs WHERE bs.Name = ms.Name COLLATE NOCASE)
                          AND NOT EXISTS (SELECT 1 FROM bk.SoftwareVersion bv JOIN bk.Software bs ON bs.Id = bv.SoftwareId
                                          WHERE bs.Name = ms.Name COLLATE NOCASE AND bv.Version = mv.Version COLLATE NOCASE)");
                }
                rows.Add(versions);
            }
            return rows;
        }

        private static List<PreviewRow> PreviewResources(SQLiteConnection c, RestoreMode mode, bool deleteExtra, bool softwareSelected)
        {
            var rows = new List<PreviewRow>();

            long total = Count(c, "SELECT COUNT(*) FROM bk.ResourceFiles");
            long matched = Count(c, @"SELECT COUNT(*) FROM bk.ResourceFiles b WHERE EXISTS (SELECT 1 FROM main.ResourceFiles m
                WHERE lower(IFNULL(m.Name,'')) = lower(IFNULL(b.Name,'')) AND lower(IFNULL(m.FileName,'')) = lower(IFNULL(b.FileName,'')))");
            var resources = NewRow(BackupSection.Resources, "Backup2_ItemResources", total, matched, mode);
            if (deleteExtra)
            {
                resources.ToDelete = Count(c, @"SELECT COUNT(*) FROM main.ResourceFiles m WHERE NOT EXISTS (SELECT 1 FROM bk.ResourceFiles b
                    WHERE lower(IFNULL(m.Name,'')) = lower(IFNULL(b.Name,'')) AND lower(IFNULL(m.FileName,'')) = lower(IFNULL(b.FileName,'')))");
            }
            rows.Add(resources);

            if (TableExists(c, "bk", "SoftwareResourceMapping") && TableExists(c, "bk", "Software"))
            {
                long linksTotal = Count(c, "SELECT COUNT(*) FROM bk.SoftwareResourceMapping");
                long resolvable = Count(c, @"SELECT COUNT(*) FROM bk.SoftwareResourceMapping m
                    JOIN bk.Software bs ON bs.Id = m.SoftwareId
                    JOIN bk.ResourceFiles br ON br.Id = m.ResourceId
                    WHERE (@Sel = 1 OR EXISTS (SELECT 1 FROM main.Software ms WHERE ms.Name = bs.Name COLLATE NOCASE))",
                    new { Sel = softwareSelected ? 1 : 0 });
                long existing = Count(c, @"SELECT COUNT(*) FROM bk.SoftwareResourceMapping m
                    JOIN bk.Software bs ON bs.Id = m.SoftwareId
                    JOIN bk.ResourceFiles br ON br.Id = m.ResourceId
                    JOIN main.Software ms ON ms.Name = bs.Name COLLATE NOCASE
                    JOIN main.ResourceFiles mr ON lower(IFNULL(mr.Name,'')) = lower(IFNULL(br.Name,'')) AND lower(IFNULL(mr.FileName,'')) = lower(IFNULL(br.FileName,''))
                    JOIN main.SoftwareResourceMapping mm ON mm.SoftwareId = ms.Id AND mm.ResourceId = mr.Id");

                rows.Add(new PreviewRow
                {
                    Section = BackupSection.Resources,
                    SectionName = SectionName(BackupSection.Resources),
                    Item = Loc.T("Backup2_ItemResourceLinks"),
                    BackupCount = linksTotal,
                    ToAdd = Math.Max(0, resolvable - existing),
                    ToSkip = Math.Min(existing, resolvable),
                    Dropped = linksTotal - resolvable,
                    ToDelete = deleteExtra ? ResourceLinksToDelete(c) : 0
                });
            }
            return rows;
        }

        private static List<PreviewRow> PreviewPresets(SQLiteConnection c, RestoreMode mode, bool deleteExtra, bool softwareSelected)
        {
            var rows = new List<PreviewRow>();

            long total = Count(c, "SELECT COUNT(*) FROM bk.Presets");
            long matched = Count(c, "SELECT COUNT(*) FROM bk.Presets b WHERE EXISTS (SELECT 1 FROM main.Presets m WHERE m.Name = b.Name COLLATE NOCASE)");
            var presets = NewRow(BackupSection.Presets, "Backup2_ItemPresets", total, matched, mode);
            if (deleteExtra)
                presets.ToDelete = Count(c, "SELECT COUNT(*) FROM main.Presets m WHERE NOT EXISTS (SELECT 1 FROM bk.Presets b WHERE b.Name = m.Name COLLATE NOCASE)");
            rows.Add(presets);

            if (TableExists(c, "bk", "PresetSoftwareMapping") && TableExists(c, "bk", "Software"))
            {
                long linksTotal = Count(c, "SELECT COUNT(*) FROM bk.PresetSoftwareMapping");
                const string resolvableFrom = @"
                    FROM bk.PresetSoftwareMapping m
                    JOIN bk.Presets bp ON bp.Id = m.PresetId
                    JOIN bk.Software bs ON bs.Id = m.SoftwareId
                    WHERE (@Sel = 1 OR EXISTS (SELECT 1 FROM main.Software ms WHERE ms.Name = bs.Name COLLATE NOCASE))";
                var args = new { Sel = softwareSelected ? 1 : 0 };

                long resolvable = Count(c, "SELECT COUNT(*) " + resolvableFrom, args);
                long inNewPresets = Count(c, "SELECT COUNT(*) " + resolvableFrom
                    + " AND NOT EXISTS (SELECT 1 FROM main.Presets mp WHERE mp.Name = bp.Name COLLATE NOCASE)", args);
                long inMatchedPresets = resolvable - inNewPresets;

                var links = new PreviewRow
                {
                    Section = BackupSection.Presets,
                    SectionName = SectionName(BackupSection.Presets),
                    Item = Loc.T("Backup2_ItemPresetLinks"),
                    BackupCount = linksTotal,
                    ToAdd = inNewPresets,
                    Dropped = linksTotal - resolvable,
                    ToDelete = deleteExtra ? PresetLinksToDelete(c) : 0
                };
                if (mode == RestoreMode.Merge) links.ToSkip = inMatchedPresets;
                else links.ToOverwrite = inMatchedPresets;
                rows.Add(links);
            }
            return rows;
        }

        // Liên kết phần mềm - tài nguyên hiện có mà bản sao lưu KHÔNG có (sẽ bị xóa khi ghi đè mục Tài nguyên)
        private static long ResourceLinksToDelete(SQLiteConnection c)
        {
            long all = Count(c, "SELECT COUNT(*) FROM main.SoftwareResourceMapping");
            long same = Count(c, @"SELECT COUNT(*) FROM main.SoftwareResourceMapping mm
                JOIN main.Software ms ON ms.Id = mm.SoftwareId
                JOIN main.ResourceFiles mr ON mr.Id = mm.ResourceId
                WHERE EXISTS (SELECT 1 FROM bk.SoftwareResourceMapping m
                    JOIN bk.Software bs ON bs.Id = m.SoftwareId
                    JOIN bk.ResourceFiles br ON br.Id = m.ResourceId
                    WHERE bs.Name = ms.Name COLLATE NOCASE
                      AND lower(IFNULL(br.Name,'')) = lower(IFNULL(mr.Name,''))
                      AND lower(IFNULL(br.FileName,'')) = lower(IFNULL(mr.FileName,'')))");
            return Math.Max(0, all - same);
        }

        // Liên kết phần mềm trong preset hiện có mà bản sao lưu KHÔNG có (sẽ bị xóa khi ghi đè mục Preset)
        private static long PresetLinksToDelete(SQLiteConnection c)
        {
            long all = Count(c, "SELECT COUNT(*) FROM main.PresetSoftwareMapping");
            long same = Count(c, @"SELECT COUNT(*) FROM main.PresetSoftwareMapping mm
                JOIN main.Presets mp ON mp.Id = mm.PresetId
                JOIN main.Software ms ON ms.Id = mm.SoftwareId
                WHERE EXISTS (SELECT 1 FROM bk.PresetSoftwareMapping m
                    JOIN bk.Presets bp ON bp.Id = m.PresetId
                    JOIN bk.Software bs ON bs.Id = m.SoftwareId
                    WHERE bp.Name = mp.Name COLLATE NOCASE AND bs.Name = ms.Name COLLATE NOCASE)");
            return Math.Max(0, all - same);
        }

        private static List<PreviewRow> PreviewDrivers(SQLiteConnection c, RestoreMode mode, bool deleteExtra)
        {
            long total = Count(c, "SELECT COUNT(*) FROM bk.DriverPackages");
            long matched = Count(c, @"SELECT COUNT(*) FROM bk.DriverPackages b WHERE EXISTS (SELECT 1 FROM main.DriverPackages m
                WHERE lower(IFNULL(m.Sha256,'')) = lower(IFNULL(b.Sha256,'')) AND IFNULL(b.Sha256,'') <> '')");
            var row = NewRow(BackupSection.Drivers, "Backup2_ItemDrivers", total, matched, mode);
            if (deleteExtra)
            {
                row.ToDelete = Count(c, @"SELECT COUNT(*) FROM main.DriverPackages m WHERE NOT EXISTS (SELECT 1 FROM bk.DriverPackages b
                    WHERE lower(IFNULL(m.Sha256,'')) = lower(IFNULL(b.Sha256,'')))");
            }
            return new List<PreviewRow> { row };
        }

        private static List<PreviewRow> PreviewSettings(RestoreMode mode)
        {
            var row = new PreviewRow
            {
                Section = BackupSection.Settings,
                SectionName = SectionName(BackupSection.Settings),
                Item = Loc.T("Backup2_ItemSettings"),
                BackupCount = 1
            };
            if (mode == RestoreMode.Overwrite)
            {
                row.ToOverwrite = 1;
            }
            else
            {
                row.ToSkip = 1;
                row.Note = Loc.T("Backup2_NoteSettingsOverwriteOnly");
            }
            return new List<PreviewRow> { row };
        }
    }
}
