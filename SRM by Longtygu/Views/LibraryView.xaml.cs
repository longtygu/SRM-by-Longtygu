using System;
using System.IO;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace SRM_by_Longtygu.Views
{
    // BỘ CHUYỂN ĐỔI ĐƯỜNG DẪN ẢNH TỪ DB RA GIAO DIỆN
    

    public partial class LibraryView : UserControl
    {
        public LibraryView()
        {
            InitializeComponent();
        }

        // Cuộn lồng nhau: DataGrid/ScrollViewer con không được "nuốt" bánh xe chuột của danh sách ngoài,
        // nếu không con lăn sẽ kẹt khi chuột đang nằm trên khay chi tiết.
        private void NestedGrid_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            ForwardWheelToParent(sender as System.Windows.UIElement, e);
        }

        private void ReadmeScroll_PreviewMouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (sender is ScrollViewer sv && sv.ScrollableHeight > 0)
            {
                bool atTop = sv.VerticalOffset <= 0;
                bool atBottom = sv.VerticalOffset >= sv.ScrollableHeight;
                // Readme còn cuộn được theo hướng đang quay thì để nó tự xử lý
                if (!((e.Delta > 0 && atTop) || (e.Delta < 0 && atBottom))) return;
            }
            ForwardWheelToParent(sender as System.Windows.UIElement, e);
        }

        private static void ForwardWheelToParent(System.Windows.UIElement source, System.Windows.Input.MouseWheelEventArgs e)
        {
            if (source == null || e.Handled) return;
            e.Handled = true;
            var parent = System.Windows.Media.VisualTreeHelper.GetParent(source) as System.Windows.UIElement;
            if (parent == null) return;
            var forwarded = new System.Windows.Input.MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = System.Windows.UIElement.MouseWheelEvent,
                Source = source
            };
            parent.RaiseEvent(forwarded);
        }

        private void DataGrid_Sorting(object sender, DataGridSortingEventArgs e)
        {
            e.Handled = true;
            string columnProperty = e.Column.SortMemberPath;

            if (DataContext is ViewModels.LibraryViewModel vm)
            {
                vm.GroupOrSortBy(columnProperty);
            }
        }
    }
}