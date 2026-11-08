using SRM_by_Longtygu.Models;
using SRM_by_Longtygu.Repositories;
using System.Security.Cryptography;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Management;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SRM_by_Longtygu.Services
{
    public class DriverExportResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public string Destination { get; set; }
        public int PackageCount { get; set; }
        public long TotalBytes { get; set; }
        public string Message { get; set; }
    }

    public class DriverActionResult
    {
        public bool Success { get; set; }
        public bool Cancelled { get; set; }
        public bool RebootRequired { get; set; }
        public bool RestorePointCreated { get; set; }
        public string Message { get; set; }
        public string LogTail { get; set; }
    }

    public interface IDriverService
    {
        bool IsAdministrator();

        // Đọc danh sách driver đang cài (không cần quyền Admin)
        Task<List<DriverInfo>> GetInstalledDriversAsync();

        // Sao lưu driver bên thứ ba ra thư mục đích bằng pnputil /export-driver (cần quyền Admin: tự xin UAC).
        // infName = null -> sao lưu tất cả gói bên thứ ba; hoặc "oemNN.inf" -> sao lưu đúng một gói.
        Task<DriverExportResult> ExportDriversAsync(string destinationFolder, string infName);

        // Đóng gói driver lẻ: mỗi gói bên thứ ba (oemNN.inf) được xuất ra một thư mục riêng kèm manifest.json,
        // tùy chọn nén thành .zip. Cả lô chỉ xin UAC một lần.
        Task<DriverExportResult> ExportPackagesAsync(string destinationFolder, IList<DriverInfo> drivers, bool zip, bool keepFolders);

        // ===== Pha 2: kho driver =====
        string DriversFolder { get; }

        // Nhập .zip hoặc thư mục (có manifest.json) vào kho Library\Drivers và ghi CSDL.
        // allowWithoutManifest (chế độ chuyên nghiệp): cho nhập gói không có manifest, đọc tạm thông tin từ file .inf.
        Task<DriverPackage> ImportPackageAsync(string sourcePath, bool allowWithoutManifest);

        // Cài gói từ kho: kiểm tra toàn vẹn (SHA256) -> [chế độ thường: chữ ký + kiến trúc] -> tạo điểm khôi phục -> pnputil /add-driver /install.
        // Cả quy trình chạy trong một tiến trình nâng quyền duy nhất (một lần UAC).
        Task<DriverActionResult> InstallPackageAsync(DriverPackage package, bool professionalMode, bool skipRestorePoint);

        // Chuyên nghiệp: gỡ một gói driver bên thứ ba khỏi Driver Store (pnputil /delete-driver oemNN.inf /uninstall).
        Task<DriverActionResult> RemoveInstalledDriverAsync(string infName, bool skipRestorePoint);

        // Xóa file .zip của gói khỏi thư mục kho (chỉ khi nằm đúng trong Library\Drivers).
        bool DeletePackageFile(DriverPackage package);
    }

    public class DriverService : IDriverService
    {
        private static readonly Regex OemInf = new Regex(@"^oem\d+\.inf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly IDriverPackageRepository _packages;
        private readonly ILogService _log;

        public DriverService(IDriverPackageRepository packages, ILogService log)
        {
            _packages = packages;
            _log = log;
        }

        public string DriversFolder => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Library", "Drivers");

        public bool IsAdministrator()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch { return false; }
        }

        public Task<List<DriverInfo>> GetInstalledDriversAsync()
        {
            return Task.Run(() =>
            {
                var list = new List<DriverInfo>();
                using (var searcher = new ManagementObjectSearcher(
                    "SELECT DeviceName, Manufacturer, DriverProviderName, DriverVersion, DriverDate, DeviceClass, InfName, Signer, IsSigned, HardWareID FROM Win32_PnPSignedDriver"))
                using (var results = searcher.Get())
                {
                    foreach (ManagementBaseObject obj in results)
                    {
                        try
                        {
                            string name = Convert.ToString(obj["DeviceName"]);
                            string version = Convert.ToString(obj["DriverVersion"]);
                            if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(version)) continue;

                            DateTime? date = null;
                            string rawDate = Convert.ToString(obj["DriverDate"]);
                            if (!string.IsNullOrEmpty(rawDate))
                            {
                                try { date = ManagementDateTimeConverter.ToDateTime(rawDate); } catch { }
                            }

                            string inf = Convert.ToString(obj["InfName"]) ?? "";
                            list.Add(new DriverInfo
                            {
                                DeviceName = name ?? "",
                                Manufacturer = Convert.ToString(obj["Manufacturer"]) ?? "",
                                DriverProvider = Convert.ToString(obj["DriverProviderName"]) ?? "",
                                DriverVersion = version ?? "",
                                DriverDate = date,
                                DeviceClass = Convert.ToString(obj["DeviceClass"]) ?? "",
                                InfName = inf,
                                Signer = Convert.ToString(obj["Signer"]) ?? "",
                                IsSigned = obj["IsSigned"] is bool signed && signed,
                                HardwareId = Convert.ToString(obj["HardWareID"]) ?? "",
                                IsThirdParty = OemInf.IsMatch(inf)
                            });
                        }
                        catch { /* bỏ qua một dòng WMI lỗi, không làm hỏng cả danh sách */ }
                        finally { obj.Dispose(); }
                    }
                }
                return list;
            });
        }

        public async Task<DriverExportResult> ExportDriversAsync(string destinationFolder, string infName)
        {
            var result = new DriverExportResult { Destination = destinationFolder };

            if (string.IsNullOrWhiteSpace(destinationFolder))
            {
                result.Message = Loc.T("Driver_ErrNoFolder");
                return result;
            }
            if (infName != null && !OemInf.IsMatch(infName))
            {
                result.Message = Loc.T("Driver_ErrOnlyOem");
                return result;
            }

            string dest;
            try { dest = Path.GetFullPath(destinationFolder).TrimEnd('\\'); }
            catch (Exception ex) { result.Message = ex.Message; return result; }

            // Đường dẫn được đưa vào dòng lệnh cmd: chặn ký tự có thể bị cmd diễn giải (%, ", ^, &)
            if (dest.IndexOfAny(new[] { '%', '"', '^', '&' }) >= 0)
            {
                result.Message = Loc.T("Driver_ErrBadPath");
                return result;
            }

            try
            {
                Directory.CreateDirectory(dest);
                string log = Path.Combine(dest, "export.log");
                string pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");
                string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                string target = infName ?? "*";

                // cmd /c ""pnputil" /export-driver * "dest" > "log" 2>&1"  (ghi log để đọc lại sau khi tiến trình nâng quyền kết thúc)
                string args = "/c \"\"" + pnputil + "\" /export-driver " + target + " \"" + dest + "\" > \"" + log + "\" 2>&1\"";

                var psi = new ProcessStartInfo
                {
                    FileName = cmd,
                    Arguments = args,
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                if (!IsAdministrator()) psi.Verb = "runas";

                int exitCode = await Task.Run(() =>
                {
                    using (var p = Process.Start(psi))
                    {
                        if (p == null) return -1;
                        p.WaitForExit();
                        return p.ExitCode;
                    }
                });

                result.PackageCount = Directory.GetDirectories(dest).Length;
                result.TotalBytes = SafeDirectoryBytes(dest);

                string logText = "";
                try { if (File.Exists(log)) logText = File.ReadAllText(log).Trim(); } catch { }

                result.Success = exitCode == 0 && result.PackageCount > 0;
                if (!result.Success)
                {
                    if (logText.Length > 400) logText = logText.Substring(logText.Length - 400);
                    result.Message = string.Format(Loc.T("Driver_ErrPnputil"), exitCode) + (logText.Length > 0 ? "\n" + logText : "");
                }
                return result;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                result.Cancelled = true;
                result.Message = Loc.T("Driver_UacCancelled");
                return result;
            }
            catch (Exception ex)
            {
                result.Message = ex.Message;
                return result;
            }
        }

        public async Task<DriverExportResult> ExportPackagesAsync(string destinationFolder, IList<DriverInfo> drivers, bool zip, bool keepFolders)
        {
            var result = new DriverExportResult { Destination = destinationFolder };

            if (string.IsNullOrWhiteSpace(destinationFolder))
            {
                result.Message = Loc.T("Driver_ErrNoFolder");
                return result;
            }

            // Gom theo gói: nhiều thiết bị có thể dùng chung một gói oemNN.inf
            var groups = (drivers ?? new List<DriverInfo>())
                .Where(d => d != null && d.IsThirdParty && OemInf.IsMatch(d.InfName ?? ""))
                .GroupBy(d => d.InfName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (groups.Count == 0)
            {
                result.Message = Loc.T("Driver_ErrNoPackage");
                return result;
            }

            string dest;
            try { dest = Path.GetFullPath(destinationFolder).TrimEnd('\\'); }
            catch (Exception ex) { result.Message = ex.Message; return result; }

            try
            {
                Directory.CreateDirectory(dest);
                string log = Path.Combine(dest, "export.log");
                string script = Path.Combine(dest, "export.ps1");
                string pnputil = Path.Combine(Environment.SystemDirectory, "pnputil.exe");

                // Một script PowerShell (UTF-8 có BOM, an toàn với đường dẫn có dấu) chạy tuần tự các lệnh xuất từng gói
                var sb = new StringBuilder();
                sb.AppendLine("$ErrorActionPreference = 'Continue'");
                foreach (var g in groups)
                {
                    string folder = Path.Combine(dest, Path.GetFileNameWithoutExtension(g.Key));
                    Directory.CreateDirectory(folder); // tạo trước bằng quyền người dùng để người dùng vẫn sở hữu thư mục
                    sb.AppendLine("& " + PsQuote(pnputil) + " /export-driver " + PsQuote(g.Key) + " " + PsQuote(folder) + " *>> " + PsQuote(log));
                }
                File.WriteAllText(script, sb.ToString(), new UTF8Encoding(true));

                var psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                if (!IsAdministrator()) psi.Verb = "runas";

                await Task.Run(() =>
                {
                    using (var p = Process.Start(psi))
                    {
                        if (p != null) p.WaitForExit();
                    }
                });

                int ok = 0;
                long bytes = 0;
                var failed = new List<string>();
                foreach (var g in groups)
                {
                    string folder = Path.Combine(dest, Path.GetFileNameWithoutExtension(g.Key));
                    try
                    {
                        bool hasFiles = Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Any();
                        if (!hasFiles) { failed.Add(g.Key); continue; }

                        WriteManifest(folder, g.Key, g.ToList());

                        if (zip)
                        {
                            string zipPath = UniquePath(Path.Combine(dest, BuildPackageName(g.First()) + ".zip"));
                            ZipFile.CreateFromDirectory(folder, zipPath, CompressionLevel.Optimal, false);
                            bytes += new FileInfo(zipPath).Length;
                            if (!keepFolders)
                            {
                                try { Directory.Delete(folder, true); } catch { }
                            }
                            else
                            {
                                // giữ thư mục: tính thêm dung lượng thư mục
                            }
                        }
                        else
                        {
                            bytes += SafeDirectoryBytes(folder);
                        }
                        ok++;
                    }
                    catch
                    {
                        failed.Add(g.Key);
                    }
                }

                result.PackageCount = ok;
                result.TotalBytes = bytes;
                result.Success = ok > 0;
                if (failed.Count > 0)
                    result.Message = string.Format(Loc.T("Driver_ErrSomeFailed"), failed.Count, string.Join(", ", failed));
                return result;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                result.Cancelled = true;
                result.Message = Loc.T("Driver_UacCancelled");
                return result;
            }
            catch (Exception ex)
            {
                result.Message = ex.Message;
                return result;
            }
        }

        // manifest.json: thông tin để sau này nhập lại vào kho driver / cài lại đúng gói
        private static void WriteManifest(string folder, string infName, List<DriverInfo> devices)
        {
            try
            {
                var first = devices[0];
                var manifest = new
                {
                    schema = 1,
                    infName,
                    driverVersion = first.DriverVersion,
                    driverDate = first.DriverDate?.ToString("yyyy-MM-dd"),
                    manufacturer = first.Manufacturer,
                    provider = first.DriverProvider,
                    deviceClass = first.DeviceClass,
                    signer = first.Signer,
                    isSigned = first.IsSigned,
                    exportedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    osVersion = Environment.OSVersion.Version.ToString(),
                    architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
                    devices = devices.Select(d => new { name = d.DeviceName, hardwareId = d.HardwareId }).ToList()
                };
                string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
                File.WriteAllText(Path.Combine(folder, "manifest.json"), json, new UTF8Encoding(false));
            }
            catch { /* thiếu manifest không làm hỏng gói đã xuất */ }
        }

        private static string BuildPackageName(DriverInfo d)
        {
            string raw = (string.IsNullOrWhiteSpace(d.DeviceName) ? "driver" : d.DeviceName) + "_" + d.DriverVersion + "_" + Path.GetFileNameWithoutExtension(d.InfName);
            foreach (char c in Path.GetInvalidFileNameChars()) raw = raw.Replace(c, '_');
            raw = raw.Trim().TrimEnd('.');
            return raw.Length > 100 ? raw.Substring(0, 100) : raw;
        }

        private static string UniquePath(string path)
        {
            if (!File.Exists(path)) return path;
            string dir = Path.GetDirectoryName(path);
            string name = Path.GetFileNameWithoutExtension(path);
            string ext = Path.GetExtension(path);
            for (int i = 2; i < 1000; i++)
            {
                string candidate = Path.Combine(dir, name + " (" + i + ")" + ext);
                if (!File.Exists(candidate)) return candidate;
            }
            return path;
        }

        private static string PsQuote(string s)
        {
            return "'" + (s ?? "").Replace("'", "''") + "'";
        }

        public async Task<DriverPackage> ImportPackageAsync(string sourcePath, bool allowWithoutManifest)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
                throw new InvalidOperationException(Loc.T("Driver_ErrImportNoSource"));

            bool isFolder = Directory.Exists(sourcePath);
            bool isZip = File.Exists(sourcePath) && string.Equals(Path.GetExtension(sourcePath), ".zip", StringComparison.OrdinalIgnoreCase);
            if (!isFolder && !isZip)
                throw new InvalidOperationException(Loc.T("Driver_ErrImportFormat"));

            Directory.CreateDirectory(DriversFolder);

            string zipPath = sourcePath;
            string tempZip = null;
            try
            {
                if (isFolder)
                {
                    // Thư mục -> nén thành .zip để kho chỉ chứa một kiểu định dạng
                    tempZip = Path.Combine(Path.GetTempPath(), "SRM-import-" + Guid.NewGuid().ToString("N") + ".zip");
                    string folderPath = sourcePath;
                    string tempTarget = tempZip;
                    await Task.Run(() => ZipFile.CreateFromDirectory(folderPath, tempTarget, CompressionLevel.Optimal, false));
                    zipPath = tempZip;
                }

                string fallbackName = isFolder ? new DirectoryInfo(sourcePath).Name : Path.GetFileNameWithoutExtension(sourcePath);
                string readPath = zipPath;
                var package = await Task.Run(() => ReadPackageMetadata(readPath, fallbackName, allowWithoutManifest));

                if (_packages.FindBySha256(package.Sha256) != null)
                    throw new InvalidOperationException(Loc.T("Driver_ErrDuplicate"));

                string targetName = BuildStoreFileName(package);
                string targetPath = UniquePath(Path.Combine(DriversFolder, targetName));
                File.Copy(zipPath, targetPath, false);

                package.FileName = Path.GetFileName(targetPath);
                package.AddedDate = DateTime.Now;
                try
                {
                    package.Id = _packages.Add(package);
                }
                catch
                {
                    try { File.Delete(targetPath); } catch { }
                    throw;
                }
                return package;
            }
            finally
            {
                if (tempZip != null)
                {
                    try { File.Delete(tempZip); } catch { }
                }
            }
        }

        private static DriverPackage ReadPackageMetadata(string zipPath, string fallbackName, bool allowWithoutManifest)
        {
            var package = new DriverPackage
            {
                Name = fallbackName,
                DeviceClass = "",
                Manufacturer = "",
                Version = "",
                DriverDate = "",
                InfName = "",
                Architecture = "",
                HardwareIds = ""
            };
            bool hasManifest = false;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                var infEntries = archive.Entries
                    .Where(e => e.FullName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (infEntries.Count == 0)
                    throw new InvalidOperationException(Loc.T("Driver_ErrNoInf"));

                var manifestEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(Path.GetFileName(e.FullName), "manifest.json", StringComparison.OrdinalIgnoreCase));
                if (manifestEntry != null)
                {
                    try
                    {
                        using (var stream = manifestEntry.Open())
                        using (var doc = JsonDocument.Parse(stream))
                        {
                            var root = doc.RootElement;
                            package.InfName = JsonString(root, "infName") ?? Path.GetFileName(infEntries[0].FullName);
                            package.Version = JsonString(root, "driverVersion") ?? "";
                            package.DriverDate = JsonString(root, "driverDate") ?? "";
                            package.Manufacturer = JsonString(root, "manufacturer") ?? "";
                            package.DeviceClass = JsonString(root, "deviceClass") ?? "";
                            package.Architecture = JsonString(root, "architecture") ?? "";
                            package.IsSigned = root.TryGetProperty("isSigned", out var signedProp) && signedProp.ValueKind == JsonValueKind.True;

                            if (root.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array)
                            {
                                var names = new List<string>();
                                var hardwareIds = new List<string>();
                                foreach (var device in devices.EnumerateArray())
                                {
                                    string deviceName = JsonString(device, "name");
                                    string hardwareId = JsonString(device, "hardwareId");
                                    if (!string.IsNullOrWhiteSpace(deviceName)) names.Add(deviceName);
                                    if (!string.IsNullOrWhiteSpace(hardwareId)) hardwareIds.Add(hardwareId);
                                }
                                if (names.Count > 0)
                                    package.Name = names.Count == 1 ? names[0] : names[0] + " (+" + (names.Count - 1) + ")";
                                package.HardwareIds = string.Join("; ", hardwareIds.Distinct());
                            }
                            hasManifest = true;
                        }
                    }
                    catch
                    {
                        hasManifest = false;
                    }
                }

                if (!hasManifest)
                {
                    if (!allowWithoutManifest)
                        throw new InvalidOperationException(Loc.T("Driver_ErrNoManifest"));

                    // Không có manifest (chế độ chuyên nghiệp): đọc tạm phiên bản/ngày/lớp từ file .inf đầu tiên
                    package.InfName = Path.GetFileName(infEntries[0].FullName);
                    try
                    {
                        using (var stream = infEntries[0].Open())
                        using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                        {
                            var head = new StringBuilder();
                            for (int i = 0; i < 400; i++)
                            {
                                string line = reader.ReadLine();
                                if (line == null) break;
                                head.AppendLine(line);
                            }
                            string text = head.ToString();

                            var ver = Regex.Match(text, @"DriverVer\s*=\s*(\d{1,2})/(\d{1,2})/(\d{4})\s*,\s*([\d.]+)", RegexOptions.IgnoreCase);
                            if (ver.Success)
                            {
                                package.DriverDate = ver.Groups[3].Value + "-" + ver.Groups[1].Value.PadLeft(2, '0') + "-" + ver.Groups[2].Value.PadLeft(2, '0');
                                package.Version = ver.Groups[4].Value;
                            }
                            var cls = Regex.Match(text, @"^\s*Class\s*=\s*([^\s;]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                            if (cls.Success) package.DeviceClass = cls.Groups[1].Value;
                        }
                    }
                    catch { /* không đọc được .inf: giữ thông tin trống, vẫn nhập được ở chế độ chuyên nghiệp */ }
                }
            }

            var fileInfo = new FileInfo(zipPath);
            package.SizeBytes = fileInfo.Length;
            package.Sha256 = ComputeSha256(zipPath);
            return package;
        }

        private static string JsonString(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object
                   && element.TryGetProperty(name, out var prop)
                   && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        }

        private static string ComputeSha256(string path)
        {
            using (var stream = File.OpenRead(path))
            using (var sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string BuildStoreFileName(DriverPackage package)
        {
            string raw = (string.IsNullOrWhiteSpace(package.Name) ? "driver" : package.Name)
                         + "_" + (string.IsNullOrWhiteSpace(package.Version) ? "unknown" : package.Version);
            foreach (char c in Path.GetInvalidFileNameChars()) raw = raw.Replace(c, '_');
            raw = raw.Trim().TrimEnd('.');
            if (raw.Length > 100) raw = raw.Substring(0, 100);
            return raw + ".zip";
        }

        public async Task<DriverActionResult> InstallPackageAsync(DriverPackage package, bool professionalMode, bool skipRestorePoint)
        {
            var result = new DriverActionResult();
            if (package == null || string.IsNullOrWhiteSpace(package.FileName))
            {
                result.Message = Loc.T("Driver_ErrNoPackage");
                return result;
            }

            string zipPath = Path.Combine(DriversFolder, package.FileName);
            if (!File.Exists(zipPath))
            {
                result.Message = string.Format(Loc.T("Driver_ErrPackageMissing"), package.FileName);
                return result;
            }

            // 1) Toàn vẹn: SHA256 của file trong kho phải khớp lúc nhập
            string sha = await Task.Run(() => ComputeSha256(zipPath));
            if (!string.IsNullOrEmpty(package.Sha256) && !string.Equals(sha, package.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                result.Message = Loc.T("Driver_ErrHashMismatch");
                return result;
            }

            // 2) Chế độ thường: chỉ cài gói có chữ ký (theo manifest) và đúng kiến trúc máy
            if (!professionalMode)
            {
                if (!package.IsSigned)
                {
                    result.Message = Loc.T("Driver_ErrNotSigned");
                    return result;
                }

                string machineArch = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString();
                if (!string.IsNullOrEmpty(package.Architecture)
                    && !string.Equals(package.Architecture, machineArch, StringComparison.OrdinalIgnoreCase))
                {
                    result.Message = string.Format(Loc.T("Driver_ErrArch"), package.Architecture, machineArch);
                    return result;
                }
            }

            bool requireSigned = !professionalMode;
            bool createRestore = !(professionalMode && skipRestorePoint);

            string work = Path.Combine(Path.GetTempPath(), "SRM-drv-" + Guid.NewGuid().ToString("N"));
            try
            {
                string extractDir = Path.Combine(work, "pkg");
                Directory.CreateDirectory(extractDir);
                string zipToExtract = zipPath;
                await Task.Run(() => ZipFile.ExtractToDirectory(zipToExtract, extractDir));

                string log = Path.Combine(work, "install.log");
                string script = Path.Combine(work, "install.ps1");
                File.WriteAllText(script, BuildInstallScript(extractDir, log, requireSigned, createRestore), new UTF8Encoding(true));

                try
                {
                    await RunElevatedScriptAsync(script);
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    result.Cancelled = true;
                    result.Message = Loc.T("Driver_UacCancelled");
                    return result;
                }

                string logText = "";
                try { if (File.Exists(log)) logText = File.ReadAllText(log); } catch { }
                result.LogTail = Tail(logText, 1500);

                if (logText.Contains("SRM:SIGNATURE_BAD"))
                {
                    result.Message = Loc.T("Driver_ErrSignature");
                    return result;
                }
                if (logText.Contains("SRM:RESTORE_FAIL"))
                {
                    result.Message = Loc.T("Driver_ErrRestorePoint");
                    return result;
                }
                result.RestorePointCreated = logText.Contains("SRM:RESTORE_OK");

                var m = Regex.Match(logText, @"SRM:INSTALL_EXIT (-?\d+)");
                if (!m.Success)
                {
                    result.Message = Loc.T("Driver_ErrNoResult");
                    return result;
                }

                int code = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (code == 0 || code == 3010)
                {
                    result.Success = true;
                    result.RebootRequired = code == 3010;
                }
                else
                {
                    result.Message = string.Format(Loc.T("Driver_ErrInstallCode"), code);
                }
                _log?.LogInfo("Cài gói driver \"" + package.Name + "\" " + package.Version + " -> mã " + code);
                return result;
            }
            catch (Exception ex)
            {
                result.Message = ex.Message;
                return result;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }

        public async Task<DriverActionResult> RemoveInstalledDriverAsync(string infName, bool skipRestorePoint)
        {
            var result = new DriverActionResult();
            if (string.IsNullOrWhiteSpace(infName) || !OemInf.IsMatch(infName))
            {
                result.Message = Loc.T("Driver_ErrRemoveOnlyOem");
                return result;
            }

            string work = Path.Combine(Path.GetTempPath(), "SRM-drv-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(work);
                string log = Path.Combine(work, "remove.log");
                string script = Path.Combine(work, "remove.ps1");
                File.WriteAllText(script, BuildRemoveScript(infName, log, !skipRestorePoint), new UTF8Encoding(true));

                try
                {
                    await RunElevatedScriptAsync(script);
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    result.Cancelled = true;
                    result.Message = Loc.T("Driver_UacCancelled");
                    return result;
                }

                string logText = "";
                try { if (File.Exists(log)) logText = File.ReadAllText(log); } catch { }
                result.LogTail = Tail(logText, 1500);

                if (logText.Contains("SRM:RESTORE_FAIL"))
                {
                    result.Message = Loc.T("Driver_ErrRestorePoint");
                    return result;
                }
                result.RestorePointCreated = logText.Contains("SRM:RESTORE_OK");

                var m = Regex.Match(logText, @"SRM:REMOVE_EXIT (-?\d+)");
                if (!m.Success)
                {
                    result.Message = Loc.T("Driver_ErrNoResult");
                    return result;
                }

                int code = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                if (code == 0 || code == 3010)
                {
                    result.Success = true;
                    result.RebootRequired = code == 3010;
                }
                else
                {
                    result.Message = string.Format(Loc.T("Driver_ErrRemoveCode"), code);
                }
                _log?.LogWarning("Gỡ gói driver " + infName + " -> mã " + code);
                return result;
            }
            catch (Exception ex)
            {
                result.Message = ex.Message;
                return result;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }

        public bool DeletePackageFile(DriverPackage package)
        {
            try
            {
                if (package == null || string.IsNullOrWhiteSpace(package.FileName)) return false;
                string root = Path.GetFullPath(DriversFolder).TrimEnd('\\') + "\\";
                string target = Path.GetFullPath(Path.Combine(DriversFolder, package.FileName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
                if (File.Exists(target)) File.Delete(target);
                return true;
            }
            catch { return false; }
        }

        private async Task<int> RunElevatedScriptAsync(string script)
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                Arguments = "-NoProfile -ExecutionPolicy Bypass -File \"" + script + "\"",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            if (!IsAdministrator()) psi.Verb = "runas";

            return await Task.Run(() =>
            {
                using (var p = Process.Start(psi))
                {
                    if (p == null) return -1;
                    p.WaitForExit();
                    return p.ExitCode;
                }
            });
        }

        // Khối tạo điểm khôi phục dùng chung cho cài và gỡ. Windows mặc định chỉ cho tạo 1 điểm/24 giờ:
        // script đặt tạm SystemRestorePointCreationFrequency = 0 rồi KHÔI PHỤC lại giá trị cũ ngay sau đó (finally).
        // Chỉ khi thật sự có điểm khôi phục MỚI xuất hiện thì mới đi tiếp, nếu không thì dừng (mã 21).
        private static string BuildRestoreBlock(bool createRestore)
        {
            if (!createRestore) return "W 'SRM:RESTORE_SKIPPED'\r\n";

            return @"
$key = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore'
$name = 'SystemRestorePointCreationFrequency'
$old = $null
try { $old = (Get-ItemProperty -Path $key -Name $name -ErrorAction Stop).$name } catch { }
$before = @(Get-ComputerRestorePoint -ErrorAction SilentlyContinue | ForEach-Object { $_.SequenceNumber })
try {
    Set-ItemProperty -Path $key -Name $name -Value 0 -Type DWord -ErrorAction Stop
    Checkpoint-Computer -Description 'SRM - truoc khi thay doi driver' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop
} catch {
    W ('SRM:RESTORE_ERROR ' + $_.Exception.Message)
} finally {
    if ($null -eq $old) { Remove-ItemProperty -Path $key -Name $name -ErrorAction SilentlyContinue }
    else { Set-ItemProperty -Path $key -Name $name -Value $old -Type DWord -ErrorAction SilentlyContinue }
}
$added = @(Get-ComputerRestorePoint -ErrorAction SilentlyContinue | Where-Object { $before -notcontains $_.SequenceNumber })
if ($added.Count -eq 0) { W 'SRM:RESTORE_FAIL'; exit 21 }
W 'SRM:RESTORE_OK'
";
        }

        private static string BuildInstallScript(string extractDir, string log, bool requireSigned, bool createRestore)
        {
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine("$log = " + PsQuote(log));
            sb.AppendLine("function W($t) { Add-Content -LiteralPath $log -Value $t -Encoding UTF8 }");
            sb.AppendLine("$work = " + PsQuote(extractDir));

            if (requireSigned)
            {
                sb.AppendLine(@"
$cats = @(Get-ChildItem -LiteralPath $work -Recurse -Filter *.cat -ErrorAction SilentlyContinue)
$bad = @($cats | Where-Object { (Get-AuthenticodeSignature -LiteralPath $_.FullName).Status -ne 'Valid' })
if ($cats.Count -eq 0 -or $bad.Count -gt 0) { W 'SRM:SIGNATURE_BAD'; exit 20 }
W 'SRM:SIGNATURE_OK'
");
            }

            sb.AppendLine(BuildRestoreBlock(createRestore));
            sb.AppendLine("$o = & " + PsQuote(Path.Combine(Environment.SystemDirectory, "pnputil.exe")) + " /add-driver ($work + '\\*.inf') /subdirs /install 2>&1");
            sb.AppendLine("$code = $LASTEXITCODE");
            sb.AppendLine("W (($o | Out-String))");
            sb.AppendLine("W ('SRM:INSTALL_EXIT ' + $code)");
            return sb.ToString();
        }

        private static string BuildRemoveScript(string infName, string log, bool createRestore)
        {
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Continue'");
            sb.AppendLine("$log = " + PsQuote(log));
            sb.AppendLine("function W($t) { Add-Content -LiteralPath $log -Value $t -Encoding UTF8 }");
            sb.AppendLine(BuildRestoreBlock(createRestore));
            sb.AppendLine("$o = & " + PsQuote(Path.Combine(Environment.SystemDirectory, "pnputil.exe")) + " /delete-driver " + PsQuote(infName) + " /uninstall 2>&1");
            sb.AppendLine("$code = $LASTEXITCODE");
            sb.AppendLine("W (($o | Out-String))");
            sb.AppendLine("W ('SRM:REMOVE_EXIT ' + $code)");
            return sb.ToString();
        }

        private static string Tail(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            text = text.Trim();
            return text.Length > max ? text.Substring(text.Length - max) : text;
        }

        private static long SafeDirectoryBytes(string dir)
        {
            long total = 0;
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    try { total += f.Length; } catch { }
                }
            }
            catch { }
            return total;
        }
    }
}
