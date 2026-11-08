using SRM_by_Longtygu.ViewModels;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;

namespace SRM_by_Longtygu.Views
{
    public partial class BackupCenterView : UserControl
    {
        public BackupCenterView()
        {
            InitializeComponent();
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        private SettingsViewModel _logSource;

        // Khung log nằm trong trang này: tự cuộn xuống dòng log mới nhất
        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Unsubscribe();
            _logSource = (e.NewValue as BackupCenterViewModel)?.Legacy;
            if (_logSource != null) _logSource.OperationLogs.CollectionChanged += OnLogChanged;
        }

        private void Unsubscribe()
        {
            if (_logSource != null)
            {
                _logSource.OperationLogs.CollectionChanged -= OnLogChanged;
                _logSource = null;
            }
        }

        private void OnLogChanged(object sender, NotifyCollectionChangedEventArgs args)
        {
            if (args.Action == NotifyCollectionChangedAction.Add && args.NewItems != null && args.NewItems.Count > 0)
                LogConsole.ScrollIntoView(args.NewItems[args.NewItems.Count - 1]);
        }

        // Rời trang: xóa thư mục tạm đã giải nén từ bản sao lưu đang mở
        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            (DataContext as BackupCenterViewModel)?.Restore?.Dispose();
            Unsubscribe();
        }

        // Bảng xem trước nằm trong ScrollViewer của trang: chuyển con lăn chuột lên trang để cuộn mượt
        private void Grid_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (e.Handled) return;
            var source = sender as UIElement;
            var parent = source == null ? null : System.Windows.Media.VisualTreeHelper.GetParent(source) as UIElement;
            if (parent == null) return;

            e.Handled = true;
            var forwarded = new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = source
            };
            parent.RaiseEvent(forwarded);
        }
    }
}
