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

        }

        private void LvBackups_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (DataContext is BackupManagerWindowViewModel vm)
            {
                vm.InvalidateCommands();
            }
        }

        
            

        protected override void OnClosed(System.EventArgs e)
        {
            (DataContext as BackupManagerWindowViewModel)?.Cleanup();
            base.OnClosed(e);
        }
    }
}
