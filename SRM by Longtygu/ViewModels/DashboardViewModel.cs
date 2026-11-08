using LiveCharts;
using LiveCharts.Wpf;
using SRM_by_Longtygu.Commands;
using SRM_by_Longtygu.Models;
using SRM_by_Longtygu.Repositories;
using SRM_by_Longtygu.Services;
using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Management;
using System.Collections.Generic;

namespace SRM_by_Longtygu.ViewModels
{
    public class DashboardViewModel : ViewModelBase
    {
        private readonly ISoftwareRepository _softwareRepo;
        private readonly ISoftwareVersionRepository _versionRepo;
        private readonly IDashboardService _dashboardService;
        private readonly IResourceFileRepository _resourceRepo;

        public ObservableCollection<Software> RecentSoftwares { get; } = new ObservableCollection<Software>();
        public ObservableCollection<CategoryStat> CategoryStats { get; } = new ObservableCollection<CategoryStat>();

        // BỔ SUNG: Collection chứa thống kê dung lượng danh mục
        public ObservableCollection<CategoryStorageModel> CategoryStorageStats { get; } = new ObservableCollection<CategoryStorageModel>();

        private double _usedPercentage;
        public double UsedPercentage { get => _usedPercentage; set => SetProperty(ref _usedPercentage, value); }

        private SeriesCollection _categoryPieSeries;
        public SeriesCollection CategoryPieSeries { get => _categoryPieSeries; set => SetProperty(ref _categoryPieSeries, value); }

        private static readonly Brush[] PieColors = new Brush[]
        {
            new SolidColorBrush(Color.FromRgb(0x00, 0x7A, 0xCC)), // xanh dương
            new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50)), // xanh lá
            new SolidColorBrush(Color.FromRgb(0xFF, 0x98, 0x00)), // cam
            new SolidColorBrush(Color.FromRgb(0xE9, 0x1E, 0x63)), // hồng
            new SolidColorBrush(Color.FromRgb(0x9C, 0x27, 0xB0)), // tím
            new SolidColorBrush(Color.FromRgb(0x00, 0xBC, 0xD4)), // xanh ngọc
            new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x07)), // vàng
        };

        private void BuildCategoryPieChart()
        {
            var series = new SeriesCollection();
            int i = 0;
            foreach (var cat in CategoryStats)
            {
                series.Add(new PieSeries
                {
                    Title = cat.CategoryName,
                    Values = new ChartValues<int> { cat.Count },
                    Fill = PieColors[i % PieColors.Length],
                    DataLabels = true,
                    Stroke = Brushes.Transparent,
                    StrokeThickness = 0
                });
                i++;
            }
            CategoryPieSeries = series;
        }

        // Các biến đếm
        private int _totalSoftwares; public int TotalSoftwares { get => _totalSoftwares; set => SetProperty(ref _totalSoftwares, value); }
        private int _totalVersions; public int TotalVersions { get => _totalVersions; set => SetProperty(ref _totalVersions, value); }
        private int _totalCategories; public int TotalCategories { get => _totalCategories; set => SetProperty(ref _totalCategories, value); }

        // Các biến Text phụ trợ
        private string _categorySubtitle; public string CategorySubtitle { get => _categorySubtitle; set => SetProperty(ref _categorySubtitle, value); }
        private string _usedStorageText; public string UsedStorageText { get => _usedStorageText; set => SetProperty(ref _usedStorageText, value); }
        private string _totalStorageText; public string TotalStorageText { get => _totalStorageText; set => SetProperty(ref _totalStorageText, value); }
        private string _freeStorageText; public string FreeStorageText { get => _freeStorageText; set => SetProperty(ref _freeStorageText, value); }

        // BỔ SUNG: Tổng dung lượng tài nguyên
        private string _totalResourceSize = "0 MB";
        public string TotalResourceSize { get => _totalResourceSize; set => SetProperty(ref _totalResourceSize, value); }

        public class CategoryStat
        {
            public string CategoryName { get; set; }
            public int Count { get; set; }
        }

        // BỔ SUNG: Model cho ListBox thống kê dung lượng
        public class CategoryStorageModel
        {
            public string CategoryName { get; set; }
            public string CategorySize { get; set; }
            public long SizeBytes { get; set; } // Dùng để sắp xếp logic ngầm
        }

        public DashboardViewModel(IDashboardService dashboardService, ISoftwareRepository softwareRepo, ISoftwareVersionRepository versionRepo, IResourceFileRepository resourceRepo)
        {
            _resourceRepo = resourceRepo;
            _softwareRepo = softwareRepo;
            _versionRepo = versionRepo;
            _dashboardService = dashboardService;

            _ = LoadDashboardDataAsync();
            _ = LoadHardwareInfoAsync();
        }

        private async Task LoadDashboardDataAsync()
        {
            try
            {
                var softwares = await _softwareRepo.GetAllAsync();
                var versions = await _versionRepo.GetAllAsync();

                // Chạy tính toán nặng trên luồng nền để tránh đơ UI
                await Task.Run(() =>
                {
                    long totalResourceBytes = 0;
                    var categoryStorageTemp = new List<CategoryStorageModel>();

                    if (softwares != null && softwares.Any())
                    {
                        var grouped = softwares.GroupBy(s => SRM_by_Longtygu.Services.CategoryCatalog.Display(string.IsNullOrWhiteSpace(s.Category) ? SRM_by_Longtygu.Services.CategoryCatalog.OtherStored : s.Category));

                        foreach (var group in grouped)
                        {
                            long categoryBytes = 0;

                            // Tính dung lượng từng phần mềm trong danh mục
                            foreach (var sw in group)
                            {
                                // LƯU Ý: Giả sử models Version của bạn có thuộc tính SoftwareId và FilePath
                                // Nếu bạn lưu dung lượng sẵn trong Database (vd: ver.FileSize) thì cộng thẳng ver.FileSize vào categoryBytes
                                var swVersions = versions?.Where(v => v.SoftwareId == sw.Id);
                                if (swVersions != null)
                                {
                                    foreach (var ver in swVersions)
                                    {
                                        categoryBytes += GetVersionBytes(ver);
                                    }
                                }
                            }

                            totalResourceBytes += categoryBytes;

                            // Chỉ thêm vào List nếu danh mục đó có dung lượng
                            if (categoryBytes > 0)
                            {
                                categoryStorageTemp.Add(new CategoryStorageModel
                                {
                                    CategoryName = group.Key,
                                    SizeBytes = categoryBytes,
                                    CategorySize = FormatSize(categoryBytes)
                                });
                            }
                        }
                    }

                    // Cộng thêm tài nguyên (ISO, Driver, DLL...): trước đây Dashboard bỏ sót hoàn toàn bảng này
                    try
                    {
                        var resources = _resourceRepo?.GetAll();
                        if (resources != null)
                        {
                            foreach (var res in resources)
                            {
                                long resBytes = GetResourceBytes(res);
                                if (resBytes <= 0) continue;

                                totalResourceBytes += resBytes;
                                string resCat = SRM_by_Longtygu.Services.CategoryCatalog.Display(string.IsNullOrWhiteSpace(res.Category) ? SRM_by_Longtygu.Services.CategoryCatalog.OtherStored : res.Category);
                                var existing = categoryStorageTemp.FirstOrDefault(c => c.CategoryName == resCat);
                                if (existing != null)
                                {
                                    existing.SizeBytes += resBytes;
                                    existing.CategorySize = FormatSize(existing.SizeBytes);
                                }
                                else
                                {
                                    categoryStorageTemp.Add(new CategoryStorageModel
                                    {
                                        CategoryName = resCat,
                                        SizeBytes = resBytes,
                                        CategorySize = FormatSize(resBytes)
                                    });
                                }
                            }
                        }
                    }
                    catch { /* Lỗi đọc tài nguyên không được làm hỏng Dashboard */ }

                    // Sắp xếp danh mục từ dung lượng lớn nhất đến nhỏ nhất
                    categoryStorageTemp = categoryStorageTemp.OrderByDescending(x => x.SizeBytes).ToList();

                    // Cập nhật lại UI thông qua Dispatcher
                    Application.Current.Dispatcher.Invoke(() =>
                    {
                        TotalSoftwares = softwares?.Count() ?? 0;
                        TotalVersions = versions?.Count() ?? 0;
                        TotalCategories = softwares?.Where(s => !string.IsNullOrWhiteSpace(s.Category)).Select(s => s.Category).Distinct().Count() ?? 0;

                        CategorySubtitle = Loc.F("Dashboard_0Software1Categories", TotalSoftwares, TotalCategories);
                        TotalResourceSize = FormatSize(totalResourceBytes);

                        RecentSoftwares.Clear();
                        if (softwares != null)
                        {
                            foreach (var item in softwares.OrderByDescending(s => s.Id).Take(10))
                                RecentSoftwares.Add(item);
                        }

                        CategoryStats.Clear();
                        if (softwares != null && softwares.Any())
                        {
                            var grouped = softwares.GroupBy(s => SRM_by_Longtygu.Services.CategoryCatalog.Display(string.IsNullOrWhiteSpace(s.Category) ? SRM_by_Longtygu.Services.CategoryCatalog.OtherStored : s.Category));
                            foreach (var group in grouped)
                                CategoryStats.Add(new CategoryStat { CategoryName = group.Key, Count = group.Count() });
                        }
                        else CategoryStats.Add(new CategoryStat { CategoryName = Loc.T("Dashboard_LibraryIsEmpty"), Count = 0 });

                        CategoryStorageStats.Clear();
                        foreach (var item in categoryStorageTemp)
                        {
                            CategoryStorageStats.Add(item);
                        }

                        BuildCategoryPieChart();

                        // 4. Tính toán Storage phân vùng cài đặt phần mềm
                        var drive = DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady && d.Name == Path.GetPathRoot(AppDomain.CurrentDomain.BaseDirectory));
                        if (drive != null)
                        {
                            double totalGb = drive.TotalSize / (1024.0 * 1024 * 1024);
                            double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024 * 1024);
                            double usedGb = totalGb - freeGb;

                            UsedStorageText = $"{Math.Round(usedGb, 1)} GB";
                            TotalStorageText = $"/ {Math.Round(totalGb, 1)} GB";
                            FreeStorageText = Loc.F("Dashboard_Free0GB", Math.Round(freeGb, 1));
                            UsedPercentage = (usedGb / totalGb) * 100;
                        }
                    });
                });
            }
            catch (Exception ex)
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    MessageBox.Show(Loc.F("Dashboard_ErrorLoadingDashboard0", ex.Message), Loc.T("Common_Error"), MessageBoxButton.OK, MessageBoxImage.Error);
                });
            }
        }

        // Dung lượng 1 phiên bản phần mềm: ưu tiên FileSize đã lưu trong CSDL; thiếu thì đo trực tiếp
        // (đường dẫn tương đối được ghép với thư mục chạy app, không phụ thuộc thư mục làm việc).
        private static long GetVersionBytes(SoftwareVersion ver)
        {
            if (ver == null) return 0;
            if (ver.FileSize > 0) return ver.FileSize;
            if (string.IsNullOrWhiteSpace(ver.FilePath)) return 0;
            try
            {
                string path = Path.IsPathRooted(ver.FilePath)
                    ? ver.FilePath
                    : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ver.FilePath);
                if (File.Exists(path)) return new FileInfo(path).Length;
                if (Directory.Exists(path)) return GetDirectoryBytes(path);
            }
            catch { }
            return 0;
        }

        // Dung lượng 1 tài nguyên: đo thật trên ổ đĩa (Library\Resources\<tên thư mục>);
        // không thấy thì dùng chuỗi Size đã lưu (vd "5.73 MB", "19.12 MB (14 file)").
        private static long GetResourceBytes(ResourceFile res)
        {
            if (res == null) return 0;
            try
            {
                if (!string.IsNullOrWhiteSpace(res.FolderPath))
                {
                    string folderName = new DirectoryInfo(res.FolderPath).Name;
                    string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Library", "Resources", folderName);
                    if (Directory.Exists(dir))
                    {
                        long bytes = GetDirectoryBytes(dir);
                        if (bytes > 0) return bytes;
                    }
                }
            }
            catch { }
            return ParseSizeText(res.Size);
        }

        private static long GetDirectoryBytes(string dir)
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

        private static long ParseSizeText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            var m = System.Text.RegularExpressions.Regex.Match(text, @"(\d+(?:[.,]\d+)?)\s*(TB|GB|MB|KB|B)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!m.Success) return 0;
            if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double value)) return 0;
            double unit;
            switch (m.Groups[2].Value.ToUpperInvariant())
            {
                case "TB": unit = 1099511627776d; break;
                case "GB": unit = 1073741824d; break;
                case "MB": unit = 1048576d; break;
                case "KB": unit = 1024d; break;
                default: unit = 1d; break;
            }
            return (long)(value * unit);
        }

        // ================= HÀM TIỆN ÍCH =================
        // Chuyển đổi Bytes sang định dạng dễ đọc (KB, MB, GB)
        private string FormatSize(long bytes)
        {
            string[] suffixes = { "B", "KB", "MB", "GB", "TB", "PB" };
            int counter = 0;
            decimal number = (decimal)bytes;
            while (Math.Round(number / 1024) >= 1)
            {
                number = number / 1024;
                counter++;
            }
            return string.Format("{0:n1} {1}", number, suffixes[counter]);
        }

        // ================= BIẾN GIAO DIỆN PHẦN CỨNG =================
        private string _driveModel = Loc.T("Dashboard_ScanningHardware");
        public string DriveModel { get => _driveModel; set => SetProperty(ref _driveModel, value); }

        private string _driveType = "N/A";
        public string DriveType { get => _driveType; set => SetProperty(ref _driveType, value); }

        private string _driveFirmware = "N/A";
        public string DriveFirmware { get => _driveFirmware; set => SetProperty(ref _driveFirmware, value); }

        private string _driveHealth = "N/A";
        public string DriveHealth { get => _driveHealth; set => SetProperty(ref _driveHealth, value); }

        private async Task LoadHardwareInfoAsync()
        {
            try
            {
                string tModel = Loc.T("Dashboard_NoDriveFound"), tType = "N/A", tFw = "N/A", tHealth = "N/A";

                await Task.Run(() =>
                {
                    // Xác định ổ đĩa logic (vd: "D:") nơi app đang được cài / chạy
                    string driveLetter = Path.GetPathRoot(AppDomain.CurrentDomain.BaseDirectory)?.TrimEnd('\\');

                    if (string.IsNullOrEmpty(driveLetter))
                        return;

                    try
                    {
                        // Bước 1: Logical Disk -> Partition chứa nó
                        using (var partSearcher = new ManagementObjectSearcher(
                            $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{driveLetter}'}} WHERE AssocClass = Win32_LogicalDiskToPartition"))
                        {
                            foreach (ManagementObject partition in partSearcher.Get())
                            {
                                // Bước 2: Partition -> Disk Drive vật lý tương ứng
                                using (var diskSearcher = new ManagementObjectSearcher(
                                    $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partition["DeviceID"]}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition"))
                                {
                                    foreach (ManagementObject disk in diskSearcher.Get())
                                    {
                                        tModel = disk["Model"]?.ToString() ?? "Unknown Model";

                                        string interfaceType = disk["InterfaceType"]?.ToString() ?? "";
                                        string mediaType = disk["MediaType"]?.ToString() ?? "";

                                        bool isUsb = interfaceType.Equals("USB", StringComparison.OrdinalIgnoreCase);

                                        if (isUsb)
                                            tType = "USB (Removable)";
                                        else if (mediaType.IndexOf("Fixed", StringComparison.OrdinalIgnoreCase) >= 0)
                                            tType = "SSD / NVMe";
                                        else
                                            tType = string.IsNullOrEmpty(mediaType) ? interfaceType : mediaType;

                                        tFw = disk["FirmwareRevision"]?.ToString() ?? "N/A";

                                        string status = disk["Status"]?.ToString() ?? "OK";
                                        tHealth = (status == "OK") ? Loc.T("Dashboard_GoodSMA") : Loc.T("Dashboard_WarningDataError");

                                        break; // chỉ lấy ổ vật lý đầu tiên khớp với partition này
                                    }
                                }
                                break; // logical disk chỉ thuộc 1 partition, không cần lặp tiếp
                            }
                        }
                    }
                    catch
                    {
                        // Nếu truy vấn ASSOCIATORS lỗi (thiếu quyền, WMI lỗi...), giữ giá trị mặc định
                    }
                });

                DriveModel = tModel;
                DriveType = tType;
                DriveFirmware = tFw;
                DriveHealth = tHealth;
            }
            catch
            {
                DriveModel = Loc.T("Dashboard_HardwareAccessPermissionErro");
                DriveType = Loc.T("Dashboard_RequiresRunAsAdmin");
            }
        }
    }
}