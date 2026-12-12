using LbpArchiveToolkit.ViewModels;
using System.Windows;

namespace LbpArchiveToolkit
{
    public partial class BackupManagerWindow : Window
    {
        public BackupManagerWindow(IViewService viewService)
        {
            InitializeComponent();
            LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(this, viewService);
            DataContext = new BackupManagerWindowViewModel(viewService);

            LbpArchiveToolkit.Utils.BorderlessWindowFix.Apply(this);
        }

        private void LvBackups_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (DataContext is BackupManagerWindowViewModel vm)
            {
                vm.InvalidateCommands();
            }
        }

        private void TitleBar_Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        
        private void TitleBar_Maximize_Click(object sender, RoutedEventArgs e) 
            => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            
        private void TitleBar_Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(System.EventArgs e)
        {
            (DataContext as BackupManagerWindowViewModel)?.Cleanup();
            base.OnClosed(e);
        }
    }
}