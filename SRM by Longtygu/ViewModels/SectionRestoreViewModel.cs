using Microsoft.Win32;
using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Services;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SRM_by_Longtygu.ViewModels
{
    // Một dòng trong danh sách "mục có thể khôi phục"
    public class RestoreSectionItem : ViewModelBase
    {
        public BackupSection Section { get; set; }
        public string Name { get; set; }
        public bool Available { get; set; }
        public string InfoText { get; set; }

        private bool _selected;
        public bool Selected
        {
            get => _selected;
            set => SetProperty(ref _selected, value);
        }
    }

    // Cửa sổ "Khôi phục theo mục" - bản 1: đọc bản sao lưu và XEM TRƯỚC (chưa ghi dữ liệu)
    public class SectionRestoreViewModel : ViewModelBase, IDisposable
    {
        private readonly ISectionBackupService _service;
        private readonly IBusyService _busy;
        private readonly ILogService _log;
        private BackupContents _contents;

        public ObservableCollection<RestoreSectionItem> Sections { get; } = new ObservableCollection<RestoreSectionItem>();
        public ObservableCollection<PreviewRow> PreviewRows { get; } = new ObservableCollection<PreviewRow>();

        private string _backupPath = "";
        public string BackupPath
        {
            get => _backupPath;
            set => SetProperty(ref _backupPath, value);
        }

        private string _backupInfo = "";
        public string BackupInfo
        {
            get => _backupInfo;
            set => SetProperty(ref _backupInfo, value);
        }

        private bool _isMerge = true;
        public bool IsMerge
        {
            get => _isMerge;
            set
            {
                if (SetProperty(ref _isMerge, value))
                {
                    if (value) Mirror = false;
                    OnPropertyChanged(nameof(IsOverwrite));
                    OnPropertyChanged(nameof(CanMirror));
                }
            }
        }

        public bool IsOverwrite
        {
            get => !_isMerge;
            set => IsMerge = !value;
        }

        public bool CanMirror => IsOverwrite;

        private bool _mirror;
        public bool Mirror
        {
            get => _mirror;
            set => SetProperty(ref _mirror, value);
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                    OnPropertyChanged(nameof(CanPreview));
            }
        }

        public bool CanPreview => !IsBusy && _contents != null;

        private string _statusText = "";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public ICommand BrowseCommand { get; }
        public ICommand PreviewCommand { get; }

        public SectionRestoreViewModel(ISectionBackupService service, IBusyService busy, ILogService log)
        {
            _service = service;
            _busy = busy;
            _log = log;

            BrowseCommand = new RelayCommand(async _ => await BrowseAsync(), _ => !IsBusy);
            PreviewCommand = new RelayCommand(async _ => await PreviewAsync(), _ => CanPreview);
        }

        private async Task BrowseAsync()
        {
            var dialog = new OpenFileDialog
            {
                Title = Loc.T("Backup2_OpenTitle"),
                Filter = "SRM backup (*.zip;*.db)|*.zip;*.db|All files (*.*)|*.*"
            };
            if (dialog.ShowDialog() != true) return;

            BackupPath = dialog.FileName;
            await OpenAsync(dialog.FileName);
        }

        private async Task OpenAsync(string path)
        {
            IsBusy = true;
            StatusText = Loc.T("Backup2_Opening");
            PreviewRows.Clear();
            Sections.Clear();
            BackupInfo = "";
            try
            {
                _contents?.Dispose();
                _contents = null;

                using (_busy.Begin(Loc.T("Backup2_Opening")))
                {
                    _contents = await _service.OpenBackupAsync(path);
                }

                if (_contents.IsDbOnly)
                    BackupInfo = string.Format(Loc.T("Backup2_InfoLegacyDb"), _contents.CreatedText);
                else if (_contents.IsLegacy)
                    BackupInfo = string.Format(Loc.T("Backup2_InfoLegacy"), _contents.CreatedText);
                else
                    BackupInfo = string.Format(Loc.T("Backup2_InfoNew"), _contents.FormatVersion, _contents.AppVersion, _contents.CreatedText);

                foreach (var info in _contents.Sections)
                {
                    string detail;
                    if (!info.Available)
                        detail = info.Note;
                    else if (info.HasFiles)
                        detail = string.Format(Loc.T("Backup2_InfoRowsFiles"), info.Rows, info.FileCount, FormatBytes(info.FileBytes))
                                 + (string.IsNullOrEmpty(info.Note) ? "" : " - " + info.Note);
                    else
                        detail = string.Format(Loc.T("Backup2_InfoRows"), info.Rows)
                                 + (string.IsNullOrEmpty(info.Note) ? "" : " - " + info.Note);

                    Sections.Add(new RestoreSectionItem
                    {
                        Section = info.Section,
                        Name = SectionBackupService.SectionName(info.Section),
                        Available = info.Available,
                        InfoText = detail,
                        Selected = info.Available
                    });
                }
                StatusText = "";
            }
            catch (Exception ex)
            {
                _contents?.Dispose();
                _contents = null;
                StatusText = ex.Message;
                _log?.LogWarning("Mở bản sao lưu thất bại: " + path + " - " + ex.Message);
                MessageBox.Show(ex.Message, Loc.T("Backup2_RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(CanPreview));
            }
        }

        private async Task PreviewAsync()
        {
            if (_contents == null) return;

            var chosen = Sections.Where(s => s.Selected && s.Available).Select(s => s.Section).ToList();
            if (chosen.Count == 0)
            {
                MessageBox.Show(Loc.T("Backup2_ErrNoSection"), Loc.T("Backup2_RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            IsBusy = true;
            StatusText = Loc.T("Backup2_Previewing");
            PreviewRows.Clear();
            try
            {
                var mode = IsMerge ? RestoreMode.Merge : RestoreMode.Overwrite;
                var rows = await _service.BuildPreviewAsync(_contents, chosen, mode, Mirror && IsOverwrite);
                foreach (var row in rows) PreviewRows.Add(row);
                StatusText = string.Format(Loc.T("Backup2_PreviewDone"), rows.Count);
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
                _log?.LogError("Xem trước khôi phục thất bại", ex);
                MessageBox.Show(ex.Message, Loc.T("Backup2_RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsBusy = false;
            }
        }

        public void Dispose()
        {
            _contents?.Dispose();
            _contents = null;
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
