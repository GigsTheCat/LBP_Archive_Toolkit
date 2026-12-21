using LbpArchiveToolkit.ViewModels;
using System.Windows;

namespace LbpArchiveToolkit
{
    public partial class HeartedCreatorsWindow : Window
    {
        public HeartedCreatorsWindow(IViewService viewService)
        {
            InitializeComponent();
            LbpArchiveToolkit.Utils.CreatorPreviewBehavior.SetViewService(this, viewService);
            var viewModel = new HeartedCreatorsWindowViewModel(viewService);
            
            // Allow the ViewModel to close this window using the delegate
            viewModel.RequestClose += () => this.Close();
            DataContext = viewModel;

        }

        
            

        protected override void OnClosed(System.EventArgs e)
        {
            (DataContext as HeartedCreatorsWindowViewModel)?.Cleanup();
            base.OnClosed(e);
        }
    }
}
