using Microsoft.Win32;
using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Services;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SRM_by_Longtygu.ViewModels
{
    // Phần "Khôi phục" của trang Sao lưu & Khôi phục: mở bản sao lưu -> chọn mục + chế độ -> xem trước -> khôi phục thật
    public class RestorePanelViewModel : ViewModelBase, IDisposable
    {
        private readonly ISectionBackupService _service;
        private readonly IBusyService _busy;
        private readonly ILogService _log;
        private BackupContents _contents;
        private CancellationTokenSource _cts;
        private string _previewKey = "";

        public ObservableCollection<RestoreSectionItem> Sections { get; } = new ObservableCollection<RestoreSectionItem>();
        public ObservableCollection<PreviewRow> PreviewRows { get; } = new ObservableCollection<PreviewRow>();
        public ObservableCollection<string> ResultLines { get; } = new ObservableCollection<string>();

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
                    OnPropertyChanged(nameof(IsOverwrite));
                    OnSelectionChanged();
                }
            }
        }

        public bool IsOverwrite
        {
            get => !_isMerge;
            set => IsMerge = !value;
        }

        private bool _isBusy;
        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanPreview));
                    OnPropertyChanged(nameof(CanRestore));
                    OnPropertyChanged(nameof(CanBrowse));
                }
            }
        }

        private bool _isRestoring;
        public bool IsRestoring
        {
            get => _isRestoring;
            private set => SetProperty(ref _isRestoring, value);
        }

        public bool CanBrowse => !IsBusy;
        public bool CanPreview => !IsBusy && _contents != null && AnyChosen();
        public bool CanRestore => !IsBusy && _contents != null && AnyChosen();

        private double _progressPercent;
        public double ProgressPercent
        {
            get => _progressPercent;
            set => SetProperty(ref _progressPercent, value);
        }

        private string _statusText = "";
        public string StatusText
        {
            get => _statusText;
            set => SetProperty(ref _statusText, value);
        }

        public ICommand BrowseCommand { get; }
        public ICommand PreviewCommand { get; }
        public ICommand RestoreCommand { get; }
        public ICommand CancelCommand { get; }

        public RestorePanelViewModel(ISectionBackupService service, IBusyService busy, ILogService log)
        {
            _service = service;
            _busy = busy;
            _log = log;

            BrowseCommand = new RelayCommand(async _ => await BrowseAsync(), _ => CanBrowse);
            PreviewCommand = new RelayCommand(async _ => await PreviewAsync(), _ => CanPreview);
            RestoreCommand = new RelayCommand(async _ => await RestoreAsync(), _ => CanRestore);
            CancelCommand = new RelayCommand(_ => _cts?.Cancel(), _ => IsRestoring);
        }

        private bool AnyChosen()
        {
            return Sections.Any(s => s.Selected && s.Available);
        }

        private System.Collections.Generic.List<BackupSection> Chosen()
        {
            return Sections.Where(s => s.Selected && s.Available).Select(s => s.Section).ToList();
        }

        // Đổi mục hoặc chế độ -> bản xem trước cũ không còn đúng
        private void OnSelectionChanged()
        {
            _previewKey = "";
            OnPropertyChanged(nameof(CanPreview));
            OnPropertyChanged(nameof(CanRestore));
        }

        private string CurrentKey()
        {
            return string.Join(",", Chosen().OrderBy(s => s)) + "|" + (IsMerge ? "merge" : "overwrite");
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
            ResultLines.Clear();
            foreach (var old in Sections) old.PropertyChanged -= OnItemChanged;
            Sections.Clear();
            BackupInfo = "";
            _previewKey = "";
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

                    var item = new RestoreSectionItem
                    {
                        Section = info.Section,
                        Name = SectionBackupService.SectionName(info.Section),
                        Available = info.Available,
                        InfoText = detail,
                        Selected = info.Available
                    };
                    item.PropertyChanged += OnItemChanged;
                    Sections.Add(item);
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
                OnPropertyChanged(nameof(CanRestore));
            }
        }

        private void OnItemChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(RestoreSectionItem.Selected)) OnSelectionChanged();
        }

        private async Task PreviewAsync()
        {
            if (_contents == null) return;
            var chosen = Chosen();
            if (chosen.Count == 0)
            {
                MessageBox.Show(Loc.T("Backup2_ErrNoSection"), Loc.T("Backup2_RestoreTitle"), MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            IsBusy = true;
            StatusText = Loc.T("Backup2_Previewing");
            PreviewRows.Clear();
            ResultLines.Clear();
            try
            {
                var mode = IsMerge ? RestoreMode.Merge : RestoreMode.Overwrite;
                var rows = await _service.BuildPreviewAsync(_contents, chosen, mode, false);
                foreach (var row in rows) PreviewRows.Add(row);
                _previewKey = CurrentKey();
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

        private async Task RestoreAsync()
        {
            if (_contents == null) return;
            var chosen = Chosen();
            string title = Loc.T("Backup2_RestoreTitle");

            if (chosen.Count == 0)
            {
                MessageBox.Show(Loc.T("Backup2_ErrNoSection"), title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Phải xem trước đúng lựa chọn hiện tại rồi mới được khôi phục
            if (_previewKey != CurrentKey())
            {
                MessageBox.Show(Loc.T("Backup2_PreviewFirst"), title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool overwrite = IsOverwrite;
            string names = string.Join(", ", chosen.Select(SectionBackupService.SectionName));

            if (!overwrite)
            {
                if (MessageBox.Show(Loc.T("Backup2_ConfirmMerge"), title, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
            }
            else
            {
                long toDelete = PreviewRows.Sum(r => r.ToDelete);
                long toOverwrite = PreviewRows.Sum(r => r.ToOverwrite);
                long toAdd = PreviewRows.Sum(r => r.ToAdd);

                string first = string.Format(Loc.T("Backup2_ConfirmOverwrite1"), names, toDelete, toOverwrite, toAdd);
                if (MessageBox.Show(first, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                if (MessageBox.Show(Loc.T("Backup2_ConfirmOverwrite2"), title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
            }

            IsBusy = true;
            IsRestoring = true;
            ProgressPercent = 0;
            ResultLines.Clear();
            _cts = new CancellationTokenSource();
            var progress = new Progress<BackupProgress>(p =>
            {
                ProgressPercent = p.Percent;
                StatusText = p.Text;
            });

            RestoreResult result;
            try
            {
                using (_busy.Begin(Loc.T("Backup2_RestoreRunning")))
                {
                    StatusText = Loc.T("Backup2_RestoreRunning");
                    result = await _service.RestoreAsync(_contents, chosen, overwrite ? RestoreMode.Overwrite : RestoreMode.Merge, progress, _cts.Token);
                }
            }
            finally
            {
                IsRestoring = false;
                IsBusy = false;
                _cts?.Dispose();
                _cts = null;
            }

            if (result.Cancelled)
            {
                ProgressPercent = 0;
                StatusText = Loc.T("Backup2_RestoreCanceled");
                return;
            }

            if (!result.Success)
            {
                ProgressPercent = 0;
                StatusText = string.Format(Loc.T("Backup2_RestoreFailed"), result.Message);
                MessageBox.Show(StatusText, title, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            ProgressPercent = 100;
            foreach (var line in result.Lines)
            {
                ResultLines.Add(string.Format(Loc.T("Backup2_ResultLine"),
                    line.SectionName, line.Item, line.ToAdd, line.ToOverwrite, line.ToSkip, line.ToDelete, line.Dropped));
            }
            if (result.FilesCopied > 0)
                ResultLines.Add(string.Format(Loc.T("Backup2_ResultFiles"), result.FilesCopied, FormatBytes(result.BytesCopied)));
            if (!string.IsNullOrEmpty(result.AutoBackupPath))
                ResultLines.Add(string.Format(Loc.T("Backup2_ResultAuto"), result.AutoBackupPath));
            if (result.SettingsChanged)
                ResultLines.Add(Loc.T("Backup2_ResultRestart"));
            foreach (var warning in result.Warnings.Distinct())
                ResultLines.Add("! " + warning);

            StatusText = Loc.T("Backup2_RestoreDone");
            PreviewRows.Clear();
            _previewKey = "";
            OnPropertyChanged(nameof(CanRestore));
            MessageBox.Show(Loc.T("Backup2_RestoreDone") + "\n\n" + string.Join("\n", ResultLines), title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public void Dispose()
        {
            _cts?.Cancel();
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
