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

        }


        protected override void OnClosed(System.EventArgs e)
        {
            (DataContext as HeartedLevelsWindowViewModel)?.Cleanup();
            base.OnClosed(e);
        }
    }
}
