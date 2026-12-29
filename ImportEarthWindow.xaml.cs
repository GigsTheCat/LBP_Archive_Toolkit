using LbpArchiveToolkit.Services;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace LbpArchiveToolkit
{
    public partial class ImportEarthWindow : Window
    {
        private readonly byte[] _rawPlanetBytes;
        private readonly string _creatorHandle;
        private readonly HttpClient _httpClient;
        private readonly List<Rpcs3ProfileTarget> _profiles;
        private CancellationTokenSource? _importCts;

        public PlanetImportResult? ImportResult { get; private set; }

        public ImportEarthWindow(
            IReadOnlyList<Rpcs3ProfileTarget> profiles,
            byte[] rawPlanetBytes,
            string creatorHandle,
            HttpClient httpClient)
        {
            InitializeComponent();

            _profiles = new List<Rpcs3ProfileTarget>(profiles);
            _rawPlanetBytes = rawPlanetBytes ?? throw new ArgumentNullException(nameof(rawPlanetBytes));
            _creatorHandle = creatorHandle ?? string.Empty;
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

            txtName.Text = string.IsNullOrWhiteSpace(_creatorHandle)
                ? "Imported Earth"
                : $"{_creatorHandle}'s Earth";
            txtDescription.Text = string.IsNullOrWhiteSpace(_creatorHandle)
                ? "Imported from LBP Archive Toolkit."
                : $"Imported from {_creatorHandle}'s Earth via LBP Archive Toolkit.";

            cmbProfiles.ItemsSource = _profiles;
            if (_profiles.Count > 0)
                cmbProfiles.SelectedIndex = 0;

            UpdateWarningText();
        }

        private void CmbProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateWarningText();
        }

        private void UpdateWarningText()
        {
            if (cmbProfiles.SelectedItem is not Rpcs3ProfileTarget target)
            {
                btnImport.IsEnabled = false;
                txtWarning.Text = "No valid LBP2 or LBP3 save profiles were found in your RPCS3 folder.";
                return;
            }

            string? compat = Rpcs3PlanetImporter.CheckRevisionCompatibilityWarning(_rawPlanetBytes, target);
            bool running = Rpcs3PlanetImporter.IsRpcs3Running();

            if (!string.IsNullOrEmpty(compat))
            {
                txtWarning.Text = compat;
                btnImport.IsEnabled = !compat.Contains("cannot be loaded cleanly", StringComparison.OrdinalIgnoreCase);
            }
            else if (running)
            {
                txtWarning.Text = "RPCS3 is currently running. Please close RPCS3 before importing to avoid overwriting or corrupting your save.";
                btnImport.IsEnabled = true;
            }
            else
            {
                txtWarning.Text = $"Target: {target.BigfartPath}\nClose RPCS3 before importing. Backup will be saved in USRDIR\\earthviewer_backups\\.";
                btnImport.IsEnabled = true;
            }
        }

        private async void BtnImport_Click(object sender, RoutedEventArgs e)
        {
            if (cmbProfiles.SelectedItem is not Rpcs3ProfileTarget target)
                return;

            string planetName = txtName.Text.Trim();
            if (string.IsNullOrWhiteSpace(planetName))
                planetName = "Imported Earth";

            btnImport.IsEnabled = false;
            cmbProfiles.IsEnabled = false;
            txtName.IsEnabled = false;
            txtDescription.IsEnabled = false;
            chkBackup.IsEnabled = false;
            txtStatus.Visibility = Visibility.Visible;
            txtStatus.Text = "Starting import...";

            _importCts?.Cancel();
            _importCts?.Dispose();
            _importCts = new CancellationTokenSource();

            var progress = new Progress<string>(msg => txtStatus.Text = msg);
            try
            {
                var result = await Rpcs3PlanetImporter.ImportEarthAsync(
                    new PlanetImportRequest(
                        target,
                        _rawPlanetBytes,
                        planetName,
                        txtDescription.Text.Trim(),
                        _creatorHandle,
                        CreateBackup: chkBackup.IsChecked != false),
                    _httpClient,
                    _importCts.Token,
                    progress);

                ImportResult = result;
                if (result.Success)
                {
                    string extra = result.BackupPath != null
                        ? $"\n\nBackup saved to:\n{result.BackupPath}"
                        : string.Empty;
                    CustomDialog.Show(
                        this,
                        $"{result.Message}{extra}\n\nOpen {target.GameLabel} and check My Planets → My Earths.",
                        "Earth Imported",
                        isYesNo: false);
                    DialogResult = true;
                    Close();
                }
                else
                {
                    txtStatus.Text = result.Message;
                    CustomDialog.Show(this, result.Message, "Import Failed", isYesNo: false);
                    RestoreInputs();
                }
            }
            catch (OperationCanceledException)
            {
                txtStatus.Text = "Import cancelled.";
                RestoreInputs();
            }
            catch (Exception ex)
            {
                LogManager.Log("ImportEarthWindow.BtnImport_Click", ex);
                txtStatus.Text = $"Import failed: {ex.Message}";
                CustomDialog.Show(this, $"Import failed: {ex.Message}", "Import Error", isYesNo: false);
                RestoreInputs();
            }
        }

        private void RestoreInputs()
        {
            cmbProfiles.IsEnabled = true;
            txtName.IsEnabled = true;
            txtDescription.IsEnabled = true;
            chkBackup.IsEnabled = true;
            UpdateWarningText();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            _importCts?.Cancel();
            DialogResult = false;
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            _importCts?.Cancel();
            _importCts?.Dispose();
            _importCts = null;
            base.OnClosed(e);
        }
    }
}
