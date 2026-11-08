using SRM_by_Longtygu.ViewModels;
using System.ComponentModel;
using System.Windows;

namespace SRM_by_Longtygu.Views
{
    public partial class SectionBackupWindow : Window
    {
        public SectionBackupWindow()
        {
            InitializeComponent();
            Closing += OnClosing;
        }

        // Đang sao lưu thì không cho đóng cửa sổ (phải bấm Hủy trước)
        private void OnClosing(object sender, CancelEventArgs e)
        {
            if ((DataContext as SectionBackupViewModel)?.IsRunning == true) e.Cancel = true;
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
