using System;

namespace SRM_by_Longtygu.Models
{
    // Một driver đang cài trên máy (đọc từ WMI Win32_PnPSignedDriver)
    public class DriverInfo
    {
        public string DeviceName { get; set; }
        public string Manufacturer { get; set; }
        public string DriverProvider { get; set; }
        public string DriverVersion { get; set; }
        public DateTime? DriverDate { get; set; }
        public string DeviceClass { get; set; }
        public string InfName { get; set; }
        public string Signer { get; set; }
        public bool IsSigned { get; set; }
        public string HardwareId { get; set; }

        // oemNN.inf = gói driver bên thứ ba nằm trong Driver Store (sao lưu/cài lại được); còn lại là driver có sẵn của Windows
        public bool IsThirdParty { get; set; }

        public string DriverDateText => DriverDate.HasValue ? DriverDate.Value.ToString("dd/MM/yyyy") : "";
        public string SourceText => IsThirdParty ? "OEM" : "Windows";
        public string SignedText => IsSigned ? Loc.T("Driver_Yes") : Loc.T("Driver_No");
    }
}
