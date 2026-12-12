using LbpArchiveToolkit.ViewModels;
using System.Windows;

namespace LbpArchiveToolkit
{
    public partial class HeartedLevelsWindow : Window
    {
        public HeartedLevelsWindow(IViewService viewService)
        {
            InitializeComponent();
            LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(this, viewService);
            DataContext = new HeartedLevelsWindowViewModel(viewService);

            LbpArchiveToolkit.Utils.BorderlessWindowFix.Apply(this);
        }

        private void TitleBar_Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void TitleBar_Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        private void TitleBar_Close_Click(object sender, RoutedEventArgs e) => Close();

        protected override void OnClosed(System.EventArgs e)
        {
            (DataContext as HeartedLevelsWindowViewModel)?.Cleanup();
            base.OnClosed(e);
        }
    }
}