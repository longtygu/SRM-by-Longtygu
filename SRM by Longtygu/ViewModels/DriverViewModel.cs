using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Models;
using SRM_by_Longtygu.Services;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SRM_by_Longtygu.ViewModels
{
    // Trang "Driver" - Pha 1: xem driver đang cài + sao lưu (xuất) driver bên thứ ba.
    // Hai chế độ: Thường (đơn giản, ít rủi ro) và Chuyên nghiệp (thêm cột chi tiết, sao lưu từng gói, chọn thư mục đích).
    public class DriverViewModel : ViewModelBase
    {
        private readonly IDriverService _service;
        private readonly IBusyService _busy;
        private readonly IDialogService _dialog;
        private readonly List<DriverInfo> _all = new List<DriverInfo>();

        // Nhớ lựa chọn giữa các lần chuyển trang (ViewModel được tạo mới mỗi lần)
        private static bool _proModeRemembered;
        private static string _backupRootRemembered;

        public ObservableCollection<DriverInfo> Drivers { get; } = new ObservableCollection<DriverInfo>();

        private DriverInfo _selectedDriver;
        public DriverInfo SelectedDriver
        {
            get => _selectedDriver;
            set
            {
                if (SetProperty(ref _selectedDriver, value))
                    OnPropertyChanged(nameof(CanExportSelected));
            }
        }

        private bool _isProfessionalMode = _proModeRemembered;
        public bool IsProfessionalMode
        {
            get => _isProfessionalMode;
            set
            {
                if (SetProperty(ref _isProfessionalMode, value))
                {
                    _proModeRemembered = value;
                    Library.IsProfessionalMode = value;
                    OnPropertyChanged(nameof(CanRemoveInstalled));
                    OnPropertyChanged(nameof(ModeDescription));
                    OnPropertyChanged(nameof(CanExportSelected));
                }
            }
        }

        private bool _thirdPartyOnly = true;
        public bool ThirdPartyOnly
        {
            get => _thirdPartyOnly;
            set { if (SetProperty(ref _thirdPartyOnly, value)) ApplyFilter(); }
        }

        private string _searchText = "";
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (SetProperty(ref _searchText, value))
                {
                    ApplyFilter();
                    Library.SearchText = value;
                }
            }
        }

        private bool _isLoading;
        public bool IsLoading
        {
            get => _isLoading;
            set { if (SetProperty(ref _isLoading, value)) OnPropertyChanged(nameof(CanAct)); }
        }

        private bool _isExporting;
        public bool IsExporting
        {
            get => _isExporting;
            set
            {
                if (SetProperty(ref _isExporting, value))
                {
                    OnPropertyChanged(nameof(CanAct));
                    OnPropertyChanged(nameof(CanExportSelected));
                    OnPropertyChanged(nameof(CanRemoveInstalled));
                }
            }
        }

        public bool CanAct => !IsLoading && !IsExporting;
        public bool CanExportSelected => CanAct && SelectedOemCount > 0;

        // Danh sách dòng đang chọn (DataGrid chọn nhiều dòng; View đẩy vào qua UpdateSelection)
        private List<DriverInfo> _selectedDrivers = new List<DriverInfo>();

        public int SelectedOemCount => _selectedDrivers
            .Where(d => d.IsThirdParty)
            .Select(d => d.InfName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        public string SelectedHint => SelectedOemCount > 0
            ? string.Format(T("Driver_SelectedHint", "Đã chọn {0} gói driver có thể sao lưu"), SelectedOemCount)
            : T("Driver_SelectHintNone", "Chọn một hoặc nhiều dòng có nguồn OEM để sao lưu riêng (giữ Ctrl/Shift để chọn nhiều).");

        private bool _zipPackages = true;
        public bool ZipPackages
        {
            get => _zipPackages;
            set => SetProperty(ref _zipPackages, value);
        }

        private bool _keepLooseFolders;
        public bool KeepLooseFolders
        {
            get => _keepLooseFolders;
            set => SetProperty(ref _keepLooseFolders, value);
        }

        public void UpdateSelection(IList items)
        {
            _selectedDrivers = (items ?? new List<DriverInfo>()).OfType<DriverInfo>().ToList();
            OnPropertyChanged(nameof(SelectedOemCount));
            OnPropertyChanged(nameof(SelectedHint));
            OnPropertyChanged(nameof(CanExportSelected));
            OnPropertyChanged(nameof(CanRemoveInstalled));
        }

        private string _statusText = "";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        private string _lastBackupFolder = "";
        public string LastBackupFolder
        {
            get => _lastBackupFolder;
            set { if (SetProperty(ref _lastBackupFolder, value)) OnPropertyChanged(nameof(HasLastBackup)); }
        }
        public bool HasLastBackup => !string.IsNullOrEmpty(LastBackupFolder) && Directory.Exists(LastBackupFolder);

        public string BackupRoot
        {
            get => _backupRootRemembered ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Drivers");
            set
            {
                _backupRootRemembered = value;
                OnPropertyChanged();
            }
        }

        public string SummaryText =>
            string.Format(T("Driver_Summary", "Hiển thị {0} / {1} driver (bên thứ ba: {2})"),
                Drivers.Count, _all.Count, _all.Count(d => d.IsThirdParty));

        public string ModeDescription => IsProfessionalMode
            ? T("Driver_ModeProDesc", "Chế độ chuyên nghiệp: thêm cột chi tiết (INF, chữ ký, Hardware ID), sao lưu từng gói và chọn thư mục đích.")
            : T("Driver_ModeNormalDesc", "Chế độ thường: xem driver và sao lưu toàn bộ driver bên thứ ba chỉ bằng một nút.");

        public string AdminHint => _service.IsAdministrator()
            ? T("Driver_AdminYes", "App đang chạy với quyền Quản trị.")
            : T("Driver_AdminNo", "Sao lưu cần quyền Quản trị: Windows sẽ hiện hộp thoại UAC một lần khi bạn bấm sao lưu.");

        public ICommand RefreshCommand { get; }
        public ICommand ExportAllCommand { get; }
        public ICommand ExportSelectedCommand { get; }
        public ICommand BrowseFolderCommand { get; }
        public ICommand OpenBackupFolderCommand { get; }

        // ===== Pha 2: kho driver =====
        public DriverLibraryViewModel Library { get; }

        private bool _showLibrary;
        public bool ShowLibrary
        {
            get => _showLibrary;
            set
            {
                if (SetProperty(ref _showLibrary, value))
                    OnPropertyChanged(nameof(ShowInstalled));
            }
        }

        public bool ShowInstalled
        {
            get => !_showLibrary;
            set => ShowLibrary = !value;
        }

        public ICommand RemoveInstalledCommand { get; }
        public bool CanRemoveInstalled => IsProfessionalMode && CanAct && SelectedOemInfs().Count == 1;

        public DriverViewModel(IDriverService service, IBusyService busy, IDialogService dialog, DriverLibraryViewModel library)
        {
            _service = service;
            _busy = busy;
            _dialog = dialog;
            Library = library;
            Library.IsProfessionalMode = _isProfessionalMode;

            RefreshCommand = new RelayCommand(async _ => await LoadAsync());
            ExportAllCommand = new RelayCommand(async _ => await ExportAsync(null));
            ExportSelectedCommand = new RelayCommand(async _ => await ExportSelectedAsync());
            BrowseFolderCommand = new RelayCommand(_ => BrowseFolder());
            OpenBackupFolderCommand = new RelayCommand(_ => OpenBackupFolder());
            RemoveInstalledCommand = new RelayCommand(async _ => await RemoveInstalledAsync());

            StatusText = T("Driver_Loading", "Đang đọc danh sách driver...");
            _ = LoadAsync();
        }

        public async Task LoadAsync()
        {
            IsLoading = true;
            StatusText = T("Driver_Loading", "Đang đọc danh sách driver...");
            try
            {
                var list = await _service.GetInstalledDriversAsync();
                _all.Clear();
                _all.AddRange(list.OrderBy(d => d.DeviceClass).ThenBy(d => d.DeviceName));
                ApplyFilter();
                StatusText = string.Format(T("Driver_Loaded", "Đã đọc {0} driver."), _all.Count);
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
            }
            finally
            {
                IsLoading = false;
            }
        }

        private void ApplyFilter()
        {
            string q = (SearchText ?? "").Trim();
            IEnumerable<DriverInfo> rows = _all;
            if (ThirdPartyOnly) rows = rows.Where(d => d.IsThirdParty);
            if (q.Length > 0)
            {
                rows = rows.Where(d => ContainsText(d.DeviceName, q) || ContainsText(d.Manufacturer, q)
                    || ContainsText(d.DeviceClass, q) || ContainsText(d.InfName, q) || ContainsText(d.DriverVersion, q));
            }

            Drivers.Clear();
            foreach (var d in rows) Drivers.Add(d);
            OnPropertyChanged(nameof(SummaryText));
        }

        private static bool ContainsText(string s, string q)
        {
            return !string.IsNullOrEmpty(s) && s.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private async Task ExportAsync(string infName)
        {
            string tag = infName == null ? "all" : Path.GetFileNameWithoutExtension(infName);
            string folder = Path.Combine(BackupRoot, "Backup-" + tag + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));

            DriverExportResult result;
            IsExporting = true;
            try
            {
                using (_busy.Begin(T("Driver_Exporting", "Đang sao lưu driver...")))
                {
                    StatusText = T("Driver_Exporting", "Đang sao lưu driver...");
                    result = await _service.ExportDriversAsync(folder, infName);
                }
            }
            finally
            {
                IsExporting = false;
            }

            if (result.Cancelled)
            {
                StatusText = result.Message;
                return;
            }

            if (!result.Success)
            {
                StatusText = T("Driver_ExportFailed", "Sao lưu không thành công.");
                _dialog.ShowMessage(result.Message ?? StatusText, T("Driver_Title", "Driver"));
                return;
            }

            LastBackupFolder = result.Destination;
            StatusText = string.Format(T("Driver_ExportDone", "Đã sao lưu {0} gói driver ({1}) vào: {2}"),
                result.PackageCount, FormatBytes(result.TotalBytes), result.Destination);
            _dialog.ShowMessage(StatusText, T("Driver_Title", "Driver"));
        }

        // Đóng gói + sao lưu từng gói driver đang chọn (một hoặc nhiều)
        private async Task ExportSelectedAsync()
        {
            var picked = _selectedDrivers.Where(d => d.IsThirdParty).ToList();
            if (picked.Count == 0) return;

            var infs = picked.Select(d => d.InfName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string tag = infs.Count == 1 ? Path.GetFileNameWithoutExtension(infs[0]) : "selected";
            string folder = Path.Combine(BackupRoot, "Backup-" + tag + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));

            DriverExportResult result;
            IsExporting = true;
            try
            {
                using (_busy.Begin(T("Driver_Exporting", "Đang sao lưu driver...")))
                {
                    StatusText = T("Driver_Exporting", "Đang sao lưu driver...");
                    result = await _service.ExportPackagesAsync(folder, picked, ZipPackages, IsProfessionalMode && KeepLooseFolders);
                }
            }
            finally
            {
                IsExporting = false;
            }

            if (result.Cancelled)
            {
                StatusText = result.Message;
                return;
            }

            if (!result.Success)
            {
                StatusText = T("Driver_ExportFailed", "Sao lưu không thành công.");
                _dialog.ShowMessage(result.Message ?? StatusText, T("Driver_Title", "Driver"));
                return;
            }

            LastBackupFolder = result.Destination;
            StatusText = string.Format(T("Driver_ExportDone", "Đã sao lưu {0} gói driver ({1}) vào: {2}"),
                result.PackageCount, FormatBytes(result.TotalBytes), result.Destination);
            string message = StatusText + (string.IsNullOrEmpty(result.Message) ? "" : "\n\n" + result.Message);
            _dialog.ShowMessage(message, T("Driver_Title", "Driver"));
        }

        private List<string> SelectedOemInfs()
        {
            return _selectedDrivers
                .Where(d => d.IsThirdParty)
                .Select(d => d.InfName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Chuyên nghiệp: gỡ một gói driver bên thứ ba khỏi Driver Store (dùng để hạ cấp). Xác nhận 2 lần; luôn tạo điểm khôi phục.
        private async Task RemoveInstalledAsync()
        {
            var infs = SelectedOemInfs();
            if (infs.Count != 1) return;

            string inf = infs[0];
            string title = T("Driver_Title", "Driver");
            string devices = string.Join(", ", _selectedDrivers.Where(d => d.IsThirdParty).Select(d => d.DeviceName).Distinct().Take(5));

            string first = string.Format(
                T("Driver_ConfirmRemoveInstalled1", "Gỡ gói driver {0} khỏi máy?\n\nThiết bị liên quan: {1}\n\nThiết bị sẽ quay về driver khác (hoặc driver có sẵn của Windows)."),
                inf, devices);
            if (MessageBox.Show(first, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            string second = string.Format(
                T("Driver_ConfirmRemoveInstalled2", "XÁC NHẬN LẦN CUỐI: gỡ {0}. App sẽ tạo điểm khôi phục trước. Tiếp tục?"),
                inf);
            if (MessageBox.Show(second, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            DriverActionResult result;
            IsExporting = true;
            try
            {
                using (_busy.Begin(T("Driver_Removing", "Đang gỡ gói driver...")))
                {
                    StatusText = T("Driver_Removing", "Đang gỡ gói driver...");
                    result = await _service.RemoveInstalledDriverAsync(inf, false);
                }
            }
            finally
            {
                IsExporting = false;
            }

            if (result.Cancelled)
            {
                StatusText = result.Message;
                return;
            }

            if (!result.Success)
            {
                StatusText = T("Driver_RemoveFailed", "Gỡ gói driver không thành công.");
                string detail = (result.Message ?? StatusText) + (string.IsNullOrWhiteSpace(result.LogTail) ? "" : "\n\n" + result.LogTail);
                MessageBox.Show(detail, title, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            string done = string.Format(T("Driver_RemoveDone", "Đã gỡ gói driver {0} khỏi máy."), inf);
            if (result.RebootRequired)
                done += "\n" + T("Driver_RebootNeeded", "Cần khởi động lại máy để hoàn tất.");
            StatusText = done.Replace("\n", " ");
            MessageBox.Show(done, title, MessageBoxButton.OK, MessageBoxImage.Information);
            await LoadAsync();
        }

        private void BrowseFolder()
        {
            try
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = T("Driver_ChooseFolder", "Chọn thư mục lưu bản sao lưu driver"),
                    InitialDirectory = Directory.Exists(BackupRoot) ? BackupRoot : AppDomain.CurrentDomain.BaseDirectory
                };
                if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
                    BackupRoot = dlg.FolderName;
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
            }
        }

        private void OpenBackupFolder()
        {
            try
            {
                string target = HasLastBackup ? LastBackupFolder : (Directory.Exists(BackupRoot) ? BackupRoot : null);
                if (target == null) return;
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + target + "\"") { UseShellExecute = true });
            }
            catch { }
        }

        // Lấy chữ theo ngôn ngữ; chưa có khóa trong từ điển thì dùng chữ dự phòng
        private static string T(string key, string fallback)
        {
            string text = Loc.T(key);
            return string.IsNullOrEmpty(text) || string.Equals(text, key, StringComparison.Ordinal) ? fallback : text;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
        }
    }
}
