using Microsoft.Win32;
using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Services;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SRM_by_Longtygu.ViewModels
{
    // Một dòng trong danh sách "mục cần sao lưu"
    public class BackupSectionItem : ViewModelBase
    {
        public BackupSection Section { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public bool CanIncludeFiles { get; set; }

        private bool _selected = true;
        public bool Selected
        {
            get => _selected;
            set => SetProperty(ref _selected, value);
        }

        private bool _includeFiles = true;
        public bool IncludeFiles
        {
            get => _includeFiles;
            set => SetProperty(ref _includeFiles, value);
        }

        private bool _available = true;
        public bool Available
        {
            get => _available;
            set => SetProperty(ref _available, value);
        }

        private string _infoText = "";
        public string InfoText
        {
            get => _infoText;
            set => SetProperty(ref _infoText, value);
        }
    }

    // Cửa sổ "Sao lưu theo mục"
    public class SectionBackupViewModel : ViewModelBase
    {
        private readonly ISectionBackupService _service;
        private readonly IBusyService _busy;
        private readonly ILogService _log;
        private CancellationTokenSource _cts;

        public ObservableCollection<BackupSectionItem> Items { get; } = new ObservableCollection<BackupSectionItem>();

        private string _destinationPath = "";
        public string DestinationPath
        {
            get => _destinationPath;
            set
            {
                if (SetProperty(ref _destinationPath, value))
                    OnPropertyChanged(nameof(CanStart));
            }
        }

        private bool _isRunning;
        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    OnPropertyChanged(nameof(IsIdle));
                    OnPropertyChanged(nameof(CanStart));
                }
            }
        }

        public bool IsIdle => !IsRunning;
        public bool CanStart => !IsRunning && !string.IsNullOrWhiteSpace(DestinationPath);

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
        public ICommand StartCommand { get; }
        public ICommand CancelCommand { get; }

        public SectionBackupViewModel(ISectionBackupService service, IBusyService busy, ILogService log)
        {
            _service = service;
            _busy = busy;
            _log = log;

            AddItem(BackupSection.Software, "Backup2_DescSoftware", true);
            AddItem(BackupSection.Resources, "Backup2_DescResources", true);
            AddItem(BackupSection.Presets, "Backup2_DescPresets", false);
            AddItem(BackupSection.Drivers, "Backup2_DescDrivers", true);
            AddItem(BackupSection.Settings, "Backup2_DescSettings", false);

            DestinationPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Backups",
                "SRM_Backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip");

            BrowseCommand = new RelayCommand(_ => Browse(), _ => IsIdle);
            StartCommand = new RelayCommand(async _ => await StartAsync(), _ => CanStart);
            CancelCommand = new RelayCommand(_ => _cts?.Cancel(), _ => IsRunning);

            _ = LoadEstimatesAsync();
        }

        private void AddItem(BackupSection section, string descriptionKey, bool canIncludeFiles)
        {
            Items.Add(new BackupSectionItem
            {
                Section = section,
                Name = SectionBackupService.SectionName(section),
                Description = Loc.T(descriptionKey),
                CanIncludeFiles = canIncludeFiles,
                IncludeFiles = canIncludeFiles
            });
        }

        private async Task LoadEstimatesAsync()
        {
            try
            {
                var estimates = await _service.EstimateAsync();
                foreach (var estimate in estimates)
                {
                    var item = Items.FirstOrDefault(i => i.Section == estimate.Section);
                    if (item == null) continue;

                    item.Available = estimate.Available;
                    if (!estimate.Available)
                    {
                        item.Selected = false;
                        item.InfoText = Loc.T("Backup2_InfoUnavailable");
                    }
                    else if (estimate.FileCount > 0)
                    {
                        item.InfoText = string.Format(Loc.T("Backup2_InfoRowsFiles"), estimate.Rows, estimate.FileCount, FormatBytes(estimate.FileBytes));
                    }
                    else
                    {
                        item.InfoText = string.Format(Loc.T("Backup2_InfoRows"), estimate.Rows);
                    }
                }
            }
            catch (Exception ex)
            {
                StatusText = ex.Message;
            }
        }

        private void Browse()
        {
            var dialog = new SaveFileDialog
            {
                Title = Loc.T("Backup2_SaveTitle"),
                Filter = "SRM backup (*.zip)|*.zip",
                FileName = Path.GetFileName(DestinationPath),
                OverwritePrompt = true
            };
            string dir = Path.GetDirectoryName(DestinationPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dialog.InitialDirectory = dir;
            if (dialog.ShowDialog() == true) DestinationPath = dialog.FileName;
        }

        private async Task StartAsync()
        {
            var requests = Items
                .Where(i => i.Selected && i.Available)
                .Select(i => new SectionBackupRequest { Section = i.Section, IncludeFiles = i.CanIncludeFiles && i.IncludeFiles })
                .ToList();

            string title = Loc.T("Backup2_BackupTitle");
            if (requests.Count == 0)
            {
                MessageBox.Show(Loc.T("Backup2_NothingSelected"), title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            IsRunning = true;
            ProgressPercent = 0;
            _cts = new CancellationTokenSource();
            var progress = new Progress<BackupProgress>(p =>
            {
                ProgressPercent = p.Percent;
                StatusText = p.Text;
            });

            try
            {
                using (_busy.Begin(Loc.T("Backup2_Running")))
                {
                    StatusText = Loc.T("Backup2_Running");
                    await _service.CreateBackupAsync(DestinationPath, requests, progress, _cts.Token);
                }

                long size = File.Exists(DestinationPath) ? new FileInfo(DestinationPath).Length : 0;
                ProgressPercent = 100;
                StatusText = string.Format(Loc.T("Backup2_Done"), DestinationPath, FormatBytes(size));
                MessageBox.Show(StatusText, title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (OperationCanceledException)
            {
                ProgressPercent = 0;
                StatusText = Loc.T("Backup2_Canceled");
            }
            catch (Exception ex)
            {
                ProgressPercent = 0;
                StatusText = string.Format(Loc.T("Backup2_Failed"), ex.Message);
                _log?.LogError("Sao lưu theo mục thất bại", ex);
                MessageBox.Show(StatusText, title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsRunning = false;
                _cts?.Dispose();
                _cts = null;
            }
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
