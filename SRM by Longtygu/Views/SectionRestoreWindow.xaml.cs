using System;
using System.Windows;

namespace SRM_by_Longtygu.Views
{
    public partial class SectionRestoreWindow : Window
    {
        public SectionRestoreWindow()
        {
            InitializeComponent();
            Closed += OnClosed;
        }

        // Xóa thư mục tạm đã giải nén từ bản sao lưu
        private void OnClosed(object sender, EventArgs e)
        {
            (DataContext as IDisposable)?.Dispose();
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
