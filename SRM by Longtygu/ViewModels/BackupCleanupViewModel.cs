using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SRM_by_Longtygu.ViewModels
{
    public enum BackupFileKind { AutoBeforeRestore, SectionBackup, LegacyFull, LegacyDb, Leftover }

    // Một loại file sao lưu trong thư mục Backups
    public class CleanupCategory : ViewModelBase
    {
        public BackupFileKind Kind { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }

        private int _count;
        public int Count
        {
            get => _count;
            set
            {
                if (SetProperty(ref _count, value))
                {
                    OnPropertyChanged(nameof(HasFiles));
                    OnPropertyChanged(nameof(SummaryText));
                }
            }
        }

        private long _bytes;
        public long Bytes
        {
            get => _bytes;
            set
            {
                if (SetProperty(ref _bytes, value))
                    OnPropertyChanged(nameof(SummaryText));
            }
        }

        private bool _selected;
        public bool Selected
        {
            get => _selected;
            set => SetProperty(ref _selected, value);
        }

        public bool HasFiles => Count > 0;

        public string SummaryText => Count == 0
            ? Loc.T("Backup2_CleanNone")
            : string.Format(Loc.T("Backup2_CleanCount"), Count, BackupCleanupViewModel.FormatBytes(Bytes));
    }

    // Thẻ "Dọn dẹp file sao lưu": quét thư mục Backups, chọn loại cần xóa, xác nhận 2 lần rồi xóa vĩnh viễn
    public class BackupCleanupViewModel : ViewModelBase
    {
        private readonly ILogService _log;
        private List<(string Path, BackupFileKind Kind, long Size, DateTime Modified)> _files =
            new List<(string Path, BackupFileKind Kind, long Size, DateTime Modified)>();

        public ObservableCollection<CleanupCategory> Categories { get; } = new ObservableCollection<CleanupCategory>();

        // Giữ lại file mới nhất của mỗi loại (không áp dụng cho file dở dang)
        private bool _keepNewest = true;
        public bool KeepNewest
        {
            get => _keepNewest;
            set => SetProperty(ref _keepNewest, value);
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            private set => SetProperty(ref _isBusy, value);
        }

        private string _statusText = "";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public ICommand RescanCommand { get; }
        public ICommand CleanCommand { get; }
        public ICommand OpenFolderCommand { get; }

        private static string BackupsDir => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Backups");

        public BackupCleanupViewModel(ILogService log)
        {
            _log = log;

            AddCategory(BackupFileKind.AutoBeforeRestore, "Backup2_CatAuto", "Backup2_CatAutoDesc", true);
            AddCategory(BackupFileKind.SectionBackup, "Backup2_CatSection", "Backup2_CatSectionDesc", false);
            AddCategory(BackupFileKind.LegacyFull, "Backup2_CatLegacyFull", "Backup2_CatLegacyFullDesc", false);
            AddCategory(BackupFileKind.LegacyDb, "Backup2_CatLegacyDb", "Backup2_CatLegacyDbDesc", false);
            AddCategory(BackupFileKind.Leftover, "Backup2_CatLeftover", "Backup2_CatLeftoverDesc", true);

            RescanCommand = new RelayCommand(_ => Rescan(), _ => !IsBusy);
            CleanCommand = new RelayCommand(async _ => await CleanAsync(), _ => !IsBusy);
            OpenFolderCommand = new RelayCommand(_ => OpenFolder());

            Rescan();
        }

        private void AddCategory(BackupFileKind kind, string nameKey, string descriptionKey, bool selected)
        {
            Categories.Add(new CleanupCategory
            {
                Kind = kind,
                Name = Loc.T(nameKey),
                Description = Loc.T(descriptionKey),
                Selected = selected
            });
        }

        private static BackupFileKind? Classify(string fileName)
        {
            string lower = fileName.ToLowerInvariant();
            string ext = Path.GetExtension(lower);

            if (ext == ".partial" || ext == ".srm-new" || ext == ".srm-prev") return BackupFileKind.Leftover;
            if (ext == ".zip")
            {
                if (lower.StartsWith("autobeforerestore_", StringComparison.Ordinal)) return BackupFileKind.AutoBeforeRestore;
                if (lower.StartsWith("srm_backup_", StringComparison.Ordinal)) return BackupFileKind.SectionBackup;
                return BackupFileKind.LegacyFull;
            }
            if (ext == ".db" || ext == ".sqlite" || ext == ".sqlite3") return BackupFileKind.LegacyDb;
            return null;   // file khác trong Backups: không liệt kê, không bao giờ xóa
        }

        public void Rescan()
        {
            _files = new List<(string Path, BackupFileKind Kind, long Size, DateTime Modified)>();
            try
            {
                if (Directory.Exists(BackupsDir))
                {
                    foreach (var path in Directory.EnumerateFiles(BackupsDir))
                    {
                        var kind = Classify(Path.GetFileName(path));
                        if (kind == null) continue;
                        try
                        {
                            var info = new FileInfo(path);
                            _files.Add((path, kind.Value, info.Length, info.LastWriteTime));
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
            }

            foreach (var category in Categories)
            {
                var items = _files.Where(f => f.Kind == category.Kind).ToList();
                category.Count = items.Count;
                category.Bytes = items.Sum(f => f.Size);
                if (items.Count == 0) category.Selected = false;
            }
        }

        // Danh sách file sẽ xóa theo lựa chọn hiện tại
        private List<(string Path, BackupFileKind Kind, long Size, DateTime Modified)> BuildTargets()
        {
            var targets = new List<(string Path, BackupFileKind Kind, long Size, DateTime Modified)>();
            foreach (var category in Categories.Where(c => c.Selected && c.Count > 0))
            {
                var list = _files.Where(f => f.Kind == category.Kind).OrderByDescending(f => f.Modified).ToList();
                if (KeepNewest && category.Kind != BackupFileKind.Leftover) list = list.Skip(1).ToList();
                targets.AddRange(list);
            }
            return targets;
        }

        private async Task CleanAsync()
        {
            string title = Loc.T("Backup2_CleanTitle");
            Rescan();

            var targets = BuildTargets();
            if (targets.Count == 0)
            {
                StatusText = Loc.T("Backup2_CleanNothing");
                MessageBox.Show(StatusText, title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            long totalBytes = targets.Sum(t => t.Size);
            var detail = new StringBuilder();
            foreach (var category in Categories)
            {
                var part = targets.Where(t => t.Kind == category.Kind).ToList();
                if (part.Count > 0)
                    detail.AppendLine("- " + category.Name + ": " + string.Format(Loc.T("Backup2_CleanCount"), part.Count, FormatBytes(part.Sum(p => p.Size))));
            }

            // Xác nhận lần 1: nêu rõ sẽ xóa gì (mặc định "Không")
            string first = string.Format(Loc.T("Backup2_CleanConfirm1"), targets.Count, FormatBytes(totalBytes), detail.ToString().TrimEnd());
            if (MessageBox.Show(first, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            // Xác nhận lần 2
            string second = string.Format(Loc.T("Backup2_CleanConfirm2"), targets.Count);
            if (MessageBox.Show(second, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            IsBusy = true;
            int deleted = 0;
            int failed = 0;
            long freed = 0;
            try
            {
                string root = Path.GetFullPath(BackupsDir).TrimEnd('\\') + "\\";
                await Task.Run(() =>
                {
                    foreach (var target in targets)
                    {
                        try
                        {
                            string full = Path.GetFullPath(target.Path);
                            // chỉ xóa file nằm trực tiếp trong thư mục Backups của app
                            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) { failed++; continue; }
                            if (!File.Exists(full)) continue;
                            File.Delete(full);
                            deleted++;
                            freed += target.Size;
                        }
                        catch
                        {
                            failed++;
                        }
                    }
                });
            }
            finally
            {
                IsBusy = false;
            }

            _log?.LogWarning("Dọn dẹp file sao lưu: đã xóa " + deleted + " file, giải phóng " + FormatBytes(freed) + ", lỗi " + failed);
            Rescan();

            StatusText = string.Format(Loc.T("Backup2_CleanDone"), deleted, FormatBytes(freed))
                         + (failed > 0 ? " " + string.Format(Loc.T("Backup2_CleanFailed"), failed) : "");
            MessageBox.Show(StatusText, title, MessageBoxButton.OK, failed > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }

        private void OpenFolder()
        {
            try
            {
                if (!Directory.Exists(BackupsDir))
                {
                    StatusText = Loc.T("Backup2_CleanNoFolder");
                    return;
                }
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + BackupsDir + "\"") { UseShellExecute = true });
            }
            catch { }
        }

        public static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
        }
    }
}
