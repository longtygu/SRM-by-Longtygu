using System;

namespace SRM_by_Longtygu.Models
{
    // Một gói driver trong kho (file .zip nằm ở Library\Drivers + một dòng trong bảng DriverPackages)
    public class DriverPackage
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string DeviceClass { get; set; }
        public string Manufacturer { get; set; }
        public string Version { get; set; }
        public string DriverDate { get; set; }       // yyyy-MM-dd (có thể rỗng)
        public string InfName { get; set; }
        public string Architecture { get; set; }     // X64 / Arm64 ... (rỗng nếu không rõ)
        public string HardwareIds { get; set; }      // nhiều ID nối bằng "; "
        public bool IsSigned { get; set; }           // theo manifest.json lúc sao lưu
        public string FileName { get; set; }         // tên file .zip trong Library\Drivers
        public long SizeBytes { get; set; }
        public string Sha256 { get; set; }
        public DateTime AddedDate { get; set; }
        public DateTime? LastInstalledDate { get; set; }

        public string SizeText => FormatSize(SizeBytes);
        public string AddedDateText => AddedDate == DateTime.MinValue ? "" : AddedDate.ToString("dd/MM/yyyy HH:mm");
        public string LastInstalledText => LastInstalledDate.HasValue ? LastInstalledDate.Value.ToString("dd/MM/yyyy HH:mm") : "";
        public string SignedText => IsSigned ? Loc.T("Driver_Yes") : Loc.T("Driver_No");

        private static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.##", System.Globalization.CultureInfo.InvariantCulture) + " " + units[i];
        }
    }
}
