using LbpArchiveToolkit.ViewModels;
using System;
using System.Windows;
using System.Windows.Input;

namespace LbpArchiveToolkit
{
    public partial class EarthViewerWindow : Window
    {
        private readonly EarthViewerViewModel _viewModel;
        private readonly IViewService _viewService;

        public EarthViewerWindow(string creatorHandle, IViewService viewService, int initialGameFilterIndex = 0)
        {
            InitializeComponent();

            _viewService = viewService;
            _viewModel = new EarthViewerViewModel(creatorHandle, viewService, initialGameFilterIndex);
            _viewModel.RequestImportPlanet += OnRequestImportPlanet;
            _viewModel.RequestClose += Close;
            DataContext = _viewModel;

            earthViewportControl.BadgeClicked += OnBadgeClicked;
            earthViewportControl.AttachViewModel(_viewModel);

            Loaded += async (_, _) =>
            {
                await _viewModel.LoadAsync();
            };
        }

        private void OnBadgeClicked(Models.EarthSlotItem slot)
        {
            lstSlots.ScrollIntoView(slot);
        }

        private void LstSlots_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (_viewModel.SelectedSlot != null)
                earthViewportControl.FocusSlot(_viewModel.SelectedSlot);
        }

        private void OnRequestImportPlanet(byte[] rawPlanetBytes, string creatorHandle)
        {
            var profiles = Services.Rpcs3PlanetImporter.DetectAvailableProfiles();
            if (profiles.Count == 0)
            {
                CustomDialog.Show(
                    this,
                    "No LBP2 or LBP3 RPCS3 save profiles (bigfart*) were found.\n\nSet your RPCS3 folder in Settings first, and make sure you have launched LBP2 or LBP3 at least once.",
                    "RPCS3 Save Not Found",
                    isYesNo: false);
                return;
            }

            var dlg = new ImportEarthWindow(profiles, rawPlanetBytes, creatorHandle, _viewService.HttpClient)
            {
                Owner = this
            };
            if (dlg.ShowDialog() == true && dlg.ImportResult?.Success == true)
            {
                _viewModel.StatusText = dlg.ImportResult.Message;
            }
        }

        private void BtnResetView_Click(object sender, RoutedEventArgs e)
        {
            earthViewportControl.ResetView();
        }

        protected override void OnClosed(EventArgs e)
        {
            _viewModel.RequestImportPlanet -= OnRequestImportPlanet;
            _viewModel.RequestClose -= Close;
            earthViewportControl.BadgeClicked -= OnBadgeClicked;
            earthViewportControl.Dispose();
            _viewModel.Cleanup();
            base.OnClosed(e);
        }
    }
}
