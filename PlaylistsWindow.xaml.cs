using LbpArchiveToolkit.ViewModels;
using System.Windows;

namespace LbpArchiveToolkit
{
    public partial class PlaylistsWindow : Window
    {
        public PlaylistsWindow(IViewService viewService)
        {
            InitializeComponent();
            LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(this, viewService);
            DataContext = new PlaylistsWindowViewModel(viewService);

        }


        protected override void OnClosed(System.EventArgs e)
        {
            (DataContext as PlaylistsWindowViewModel)?.Cleanup();
            base.OnClosed(e);
        }
    }
}
