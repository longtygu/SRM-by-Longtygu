using SRM_by_Longtygu.Services;

namespace SRM_by_Longtygu.ViewModels
{
    // Trang "Sao lưu & Khôi phục" (một tab riêng trong Cài đặt)
    public class BackupCenterViewModel : ViewModelBase
    {
        public SectionBackupViewModel Backup { get; }
        public RestorePanelViewModel Restore { get; }

        // Các nút sao lưu/khôi phục kiểu cũ (toàn bộ) và Làm sạch hệ thống vẫn nằm ở SettingsViewModel
        public SettingsViewModel Legacy { get; }

        // Dọn dẹp file sao lưu trong thư mục Backups
        public BackupCleanupViewModel Cleanup { get; }

        public BackupCenterViewModel(SectionBackupViewModel backup, RestorePanelViewModel restore, SettingsViewModel legacy, BackupCleanupViewModel cleanup)
        {
            Backup = backup;
            Restore = restore;
            Legacy = legacy;
            Cleanup = cleanup;
        }
    }
}
