using Microsoft.Win32;
using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Models;
using SRM_by_Longtygu.Repositories;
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
    // Trang Driver - Pha 2: kho driver (nhập gói .zip/thư mục, cài lại từ kho, xóa khỏi kho).
    // Là ViewModel con của DriverViewModel (thuộc tính Library).
    public class DriverLibraryViewModel : ViewModelBase
    {
        private readonly IDriverService _service;
        private readonly IDriverPackageRepository _repository;
        private readonly IBusyService _busy;
        private readonly ILogService _log;
        private readonly List<DriverPackage> _all = new List<DriverPackage>();
        private List<DriverPackage> _selected = new List<DriverPackage>();

        public ObservableCollection<DriverPackage> Packages { get; } = new ObservableCollection<DriverPackage>();

        private bool _isProfessionalMode;
        public bool IsProfessionalMode
        {
            get => _isProfessionalMode;
            set { if (SetProperty(ref _isProfessionalMode, value)) OnPropertyChanged(nameof(SelectedHint)); }
        }

        // Chỉ dùng được ở chế độ chuyên nghiệp: bỏ bước tạo điểm khôi phục (sau cảnh báo)
        private bool _skipRestorePoint;
        public bool SkipRestorePoint
        {
            get => _skipRestorePoint;
            set => SetProperty(ref _skipRestorePoint, value);
        }

        private string _searchText = "";
        public string SearchText
        {
            get => _searchText;
            set { if (SetProperty(ref _searchText, value)) ApplyFilter(); }
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanAct));
                    OnPropertyChanged(nameof(CanInstall));
                    OnPropertyChanged(nameof(CanRemove));
                }
            }
        }

        public bool CanAct => !IsBusy;
        public bool CanInstall => CanAct && _selected.Count == 1;
        public bool CanRemove => CanAct && _selected.Count > 0;

        private string _statusText = "";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public string SummaryText =>
            string.Format(T("Driver_LibSummary", "{0} gói trong kho, tổng {1}"), _all.Count, FormatBytes(_all.Sum(p => p.SizeBytes)));

        public string SelectedHint => _selected.Count == 0
            ? T("Driver_LibSelectHint", "Chọn một gói để cài lại (cài từng gói một); chọn nhiều gói để xóa khỏi kho.")
            : string.Format(T("Driver_LibSelected", "Đã chọn {0} gói."), _selected.Count);

        public ICommand ImportCommand { get; }
        public ICommand ImportFolderCommand { get; }
        public ICommand InstallCommand { get; }
        public ICommand RemoveCommand { get; }
        public ICommand OpenFolderCommand { get; }

        public DriverLibraryViewModel(IDriverService service, IDriverPackageRepository repository, IBusyService busy, ILogService log)
        {
            _service = service;
            _repository = repository;
            _busy = busy;
            _log = log;

            ImportCommand = new RelayCommand(async _ => await ImportFilesAsync());
            ImportFolderCommand = new RelayCommand(async _ => await ImportFolderAsync());
            InstallCommand = new RelayCommand(async _ => await InstallSelectedAsync());
            RemoveCommand = new RelayCommand(_ => RemoveSelected());
            OpenFolderCommand = new RelayCommand(_ => OpenFolder());

            Reload();
        }

        public void Reload()
        {
            try
            {
                _all.Clear();
                _all.AddRange(_repository.GetAll().OrderBy(p => p.Name).ThenBy(p => p.Version));
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
            }
            ApplyFilter();
        }

        private void ApplyFilter()
        {
            string q = (SearchText ?? "").Trim();
            IEnumerable<DriverPackage> rows = _all;
            if (q.Length > 0)
            {
                rows = rows.Where(p => ContainsText(p.Name, q) || ContainsText(p.DeviceClass, q) || ContainsText(p.Manufacturer, q)
                    || ContainsText(p.Version, q) || ContainsText(p.InfName, q) || ContainsText(p.HardwareIds, q));
            }

            Packages.Clear();
            foreach (var p in rows) Packages.Add(p);
            OnPropertyChanged(nameof(SummaryText));
        }

        private static bool ContainsText(string s, string q)
        {
            return !string.IsNullOrEmpty(s) && s.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public void UpdateSelection(IList items)
        {
            _selected = (items ?? new List<DriverPackage>()).OfType<DriverPackage>().ToList();
            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(CanRemove));
            OnPropertyChanged(nameof(SelectedHint));
        }

        private async Task ImportFilesAsync()
        {
            var dlg = new OpenFileDialog
            {
                Title = T("Driver_ImportTitle", "Chọn gói driver (.zip) cần nhập vào kho"),
                Filter = "Driver package (*.zip)|*.zip",
                Multiselect = true
            };
            if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
                await ImportPathsAsync(dlg.FileNames);
        }

        private async Task ImportFolderAsync()
        {
            var dlg = new OpenFolderDialog
            {
                Title = T("Driver_ImportFolderTitle", "Chọn thư mục driver (chứa file .inf) cần nhập vào kho")
            };
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
                await ImportPathsAsync(new[] { dlg.FolderName });
        }

        private async Task ImportPathsAsync(IEnumerable<string> paths)
        {
            int ok = 0;
            var errors = new List<string>();

            IsBusy = true;
            try
            {
                using (_busy.Begin(T("Driver_Importing", "Đang nhập vào kho driver...")))
                {
                    StatusText = T("Driver_Importing", "Đang nhập vào kho driver...");
                    foreach (var path in paths)
                    {
                        try
                        {
                            await _service.ImportPackageAsync(path, IsProfessionalMode);
                            ok++;
                        }
                        catch (Exception ex)
                        {
                            errors.Add(Path.GetFileName(path.TrimEnd('\\', '/')) + ": " + ex.Message);
                            _log?.LogWarning("Nhập gói driver thất bại: " + path + " - " + ex.Message);
                        }
                    }
                }
            }
            finally
            {
                IsBusy = false;
            }

            Reload();
            StatusText = string.Format(T("Driver_ImportDone", "Đã nhập {0} gói vào kho."), ok);
            if (errors.Count > 0)
                MessageBox.Show(string.Join("\n", errors), T("Driver_Title", "Driver"), MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private async Task InstallSelectedAsync()
        {
            var package = _selected.FirstOrDefault();
            if (package == null) return;

            bool pro = IsProfessionalMode;
            bool skipRestore = pro && SkipRestorePoint;
            string title = T("Driver_Title", "Driver");

            string message = string.Format(
                T("Driver_ConfirmInstall", "Cài driver \"{0}\" (phiên bản {1})?\n\nApp sẽ tạo điểm khôi phục trước (cần quyền Quản trị, UAC hiện một lần). Nếu không tạo được điểm khôi phục thì sẽ KHÔNG cài."),
                package.Name, package.Version);
            if (skipRestore)
                message = string.Format(
                    T("Driver_ConfirmInstallNoRestore", "Cài driver \"{0}\" (phiên bản {1})?\n\nCẢNH BÁO: bạn đã chọn bỏ qua điểm khôi phục. Nếu driver gây lỗi sẽ không có điểm để quay lại."),
                    package.Name, package.Version);

            if (MessageBox.Show(message, title, MessageBoxButton.YesNo, skipRestore ? MessageBoxImage.Warning : MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            DriverActionResult result;
            IsBusy = true;
            try
            {
                using (_busy.Begin(T("Driver_Installing", "Đang cài driver (tạo điểm khôi phục trước)...")))
                {
                    StatusText = T("Driver_Installing", "Đang cài driver (tạo điểm khôi phục trước)...");
                    result = await _service.InstallPackageAsync(package, pro, skipRestore);
                }
            }
            finally
            {
                IsBusy = false;
            }

            if (result.Cancelled)
            {
                StatusText = result.Message;
                return;
            }

            if (!result.Success)
            {
                StatusText = T("Driver_InstallFailed", "Cài driver không thành công.");
                string detail = result.Message ?? StatusText;
                if (pro && !string.IsNullOrWhiteSpace(result.LogTail))
                    detail += "\n\n" + result.LogTail;
                MessageBox.Show(detail, title, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            _repository.MarkInstalled(package.Id, DateTime.Now);
            Reload();

            string done = string.Format(T("Driver_InstallDone", "Đã cài driver \"{0}\" (phiên bản {1})."), package.Name, package.Version);
            if (result.RestorePointCreated)
                done += "\n" + T("Driver_RestoreCreated", "Đã tạo điểm khôi phục trước khi cài.");
            if (result.RebootRequired)
                done += "\n" + T("Driver_RebootNeeded", "Cần khởi động lại máy để hoàn tất.");
            StatusText = done.Replace("\n", " ");
            MessageBox.Show(done, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void RemoveSelected()
        {
            if (_selected.Count == 0) return;
            string title = T("Driver_Title", "Driver");

            string message = _selected.Count == 1
                ? string.Format(T("Driver_ConfirmRemoveLib", "Xóa gói \"{0}\" khỏi kho? File .zip trong Library\\Drivers cũng sẽ bị xóa (không ảnh hưởng driver đang cài trên máy)."), _selected[0].Name)
                : string.Format(T("Driver_ConfirmRemoveLibMany", "Xóa {0} gói khỏi kho? Các file .zip trong Library\\Drivers cũng sẽ bị xóa (không ảnh hưởng driver đang cài trên máy)."), _selected.Count);

            if (MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            int removed = 0;
            foreach (var package in _selected.ToList())
            {
                try
                {
                    _service.DeletePackageFile(package);
                    _repository.Delete(package.Id);
                    removed++;
                }
                catch (Exception ex)
                {
                    _log?.LogWarning("Xóa gói driver khỏi kho thất bại: " + package.Name + " - " + ex.Message);
                }
            }

            Reload();
            StatusText = string.Format(T("Driver_RemoveLibDone", "Đã xóa {0} gói khỏi kho."), removed);
        }

        private void OpenFolder()
        {
            try
            {
                Directory.CreateDirectory(_service.DriversFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + _service.DriversFolder + "\"") { UseShellExecute = true });
            }
            catch { }
        }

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
