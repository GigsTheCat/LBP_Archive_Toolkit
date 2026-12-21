using System.Windows;
using LbpArchiveToolkit.ViewModels;

namespace LbpArchiveToolkit
{
    public partial class DownloadsWindow : Window
    {
        public DownloadsWindow(ViewModels.IViewService viewService)
        {
            InitializeComponent();
            DataContext = new DownloadsWindowViewModel(viewService);
        }

    }
}
