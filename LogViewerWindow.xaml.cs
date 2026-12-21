using LbpArchiveToolkit.ViewModels;
using System.Windows;
using System.Windows.Controls;

namespace LbpArchiveToolkit
{
    public partial class LogViewerWindow : Window
    {
        public LogViewerWindow(IViewService viewService)
        {
            InitializeComponent();
            DataContext = new LogViewerWindowViewModel(viewService);

        }


        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(System.EventArgs e)
        {
            (DataContext as LogViewerWindowViewModel)?.Cleanup();
            base.OnClosed(e);
        }

        // This stays in code-behind because view-scroll manipulation breaks MVVM pattern if placed in ViewModel
        private void TxtLogDisplay_TextChanged(object sender, TextChangedEventArgs e)
        {
            txtLogDisplay.ScrollToEnd();
        }
    }
}
