using SRM_by_Longtygu.ViewModels;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace SRM_by_Longtygu.Views
{
    public partial class DriverView : UserControl
    {
        public DriverView()
        {
            InitializeComponent();
            DataContextChanged += OnDataContextChanged;
        }

        private void PackageGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            (DataContext as DriverViewModel)?.Library?.UpdateSelection(PackageGrid.SelectedItems);
        }

        // DataGrid chọn nhiều dòng: SelectedItems không binding được nên đẩy sang ViewModel ở đây
        private void DriverGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            (DataContext as DriverViewModel)?.UpdateSelection(DriverGrid.SelectedItems);
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.OldValue is INotifyPropertyChanged oldVm) oldVm.PropertyChanged -= OnViewModelPropertyChanged;
            if (e.NewValue is INotifyPropertyChanged newVm) newVm.PropertyChanged += OnViewModelPropertyChanged;
            ApplyMode();
        }

        private void OnViewModelPropertyChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DriverViewModel.IsProfessionalMode)) ApplyMode();
        }

        // Cột chi tiết (INF, ký số, đơn vị ký, Hardware ID) chỉ hiện ở chế độ chuyên nghiệp.
        // Cột DataGrid không nằm trong visual tree nên không binding Visibility trực tiếp được.
        private void ApplyMode()
        {
            var vm = DataContext as DriverViewModel;
            var vis = vm != null && vm.IsProfessionalMode ? Visibility.Visible : Visibility.Collapsed;
            ColInf.Visibility = vis;
            ColSigned.Visibility = vis;
            ColSigner.Visibility = vis;
            ColHwid.Visibility = vis;
            ColPkgInf.Visibility = vis;
            ColPkgSha.Visibility = vis;
        }
    }
}
