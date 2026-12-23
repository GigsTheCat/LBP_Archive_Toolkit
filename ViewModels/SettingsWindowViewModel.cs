using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Services;
using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Input;

namespace LbpArchiveToolkit.ViewModels
{
    public class SettingsWindowViewModel : ViewModelBase
    {
        private readonly IViewService _viewService;
        private bool _isInitialized;
        private bool _promptedForDb;

        public Action<bool>? RequestClose { get; set; }

        // --- Properties ---

        public string DatabasePath
        {
            get;
            set
            {
                if (SetProperty(ref field, value))
                {
                    UpdateRamUsageText();
                    if (_isInitialized) CheckDbFeatures(value);
                }
            }
        } = "";

        public string BackupDirectory { get; set => SetProperty(ref field, value); } = "";
        public string LocalArchivePath { get; set => SetProperty(ref field, value); } = "";
        public string Rpcs3GameDataPath { get; set => SetProperty(ref field, value); } = "";
        public string Lbp1GamePath { get; set => SetProperty(ref field, value); } = "";
        public string Lbp2GamePath { get; set => SetProperty(ref field, value); } = "";
        public string Lbp3GamePath { get; set => SetProperty(ref field, value); } = "";
        public string GameDataStatusText { get; set => SetProperty(ref field, value); } = "";
        public string DownloadServer { get; set => SetProperty(ref field, value); } = "zaprit";
        public string MaxParallelDownloads { get; set => SetProperty(ref field, value); } = "10";

        public ObservableCollection<KeyValuePair<string, string>> AvailableThemes { get; } = new();
        public KeyValuePair<string, string> SelectedTheme
        {
            get;
            set
            {
                if (SetProperty(ref field, value) && _isInitialized)
                {
                    _viewService.ApplyTheme(value.Key);
                }
            }
        }

        public ObservableCollection<string> AvailableRegions { get; } = new() { "US (NTSC-U)", "EU (PAL)", "JP (NTSC-J)" };
        
        public string SelectedRegion { get; set => SetProperty(ref field, value); } = "EU (PAL)";

        // PS3/PS4 forced backups are mutually exclusive (SaveDataBuilder lets PS4 override PS3),
        // so enabling one clears the other.
        private bool _forceLbp3Backups;
        private bool _forceLbp3Ps4Backups;

        public bool ForceLbp3Backups
        {
            get => _forceLbp3Backups;
            set
            {
                if (SetProperty(ref _forceLbp3Backups, value) && value)
                {
                    ForceLbp3Ps4Backups = false;
                }
            }
        }

        public bool ForceLbp3Ps4Backups
        {
            get => _forceLbp3Ps4Backups;
            set
            {
                if (SetProperty(ref _forceLbp3Ps4Backups, value) && value)
                {
                    ForceLbp3Backups = false;
                }
            }
        }
        public bool Lbp2BetaToRetail { get; set => SetProperty(ref field, value); }
        public bool UseMemoryMappedIO { get; set => SetProperty(ref field, value); }
        public bool LoadDbIntoRam { get; set => SetProperty(ref field, value); }
        public bool ShowExtractionSuccessPrompt { get; set => SetProperty(ref field, value); }
        public bool EnableAutocomplete { get; set => SetProperty(ref field, value); }
        public string RamUsageText { get; set => SetProperty(ref field, value); } = "Load entire DB into RAM (Extreme speed, requires free RAM based on DB size)";

        // --- Commands ---

        public ICommand BrowseDbCommand { get; }
        public ICommand BrowseBackupCommand { get; }
        public ICommand DetectRpcs3Command { get; }
        public ICommand BrowseLocalArchiveCommand { get; }
        public ICommand BrowseRpcs3GameDataCommand { get; }
        public ICommand DetectRpcs3GameDataCommand { get; }
        public ICommand BrowseLbp1GameCommand { get; }
        public ICommand BrowseLbp2GameCommand { get; }
        public ICommand BrowseLbp3GameCommand { get; }
        public ICommand ForgetLevelsCommand { get; }
        public ICommand ResetDefaultsCommand { get; }
        public ICommand SaveCommand { get; }
        public ICommand CancelCommand { get; }

        public SettingsWindowViewModel(IViewService viewService) : base(viewService)
        {
            _viewService = viewService;

            BrowseDbCommand = new RelayCommand(_ => ExecuteBrowseDb());
            BrowseBackupCommand = new RelayCommand(_ => ExecuteBrowseBackup());
            DetectRpcs3Command = new RelayCommand(_ => ExecuteDetectRpcs3());
            BrowseLocalArchiveCommand = new RelayCommand(_ => ExecuteBrowseLocalArchive());
            BrowseRpcs3GameDataCommand = new RelayCommand(_ => ExecuteBrowseRpcs3GameData());
            DetectRpcs3GameDataCommand = new RelayCommand(_ => ExecuteDetectRpcs3GameData());
            BrowseLbp1GameCommand = new RelayCommand(_ => ExecuteBrowseLbpGame(1));
            BrowseLbp2GameCommand = new RelayCommand(_ => ExecuteBrowseLbpGame(2));
            BrowseLbp3GameCommand = new RelayCommand(_ => ExecuteBrowseLbpGame(3));
            ForgetLevelsCommand = new RelayCommand(_ => ExecuteForgetLevels());
            ResetDefaultsCommand = new RelayCommand(_ => ExecuteResetDefaults());
            SaveCommand = new AsyncRelayCommand(_ => ExecuteSaveAsync(), onError: ex => _viewService.Alert($"Failed to save settings:\n{ex.Message}", "Error"));
            CancelCommand = new RelayCommand(_ => ExecuteCancel());

            LoadConfigToUI();
            _isInitialized = true;
        }

        private void LoadConfigToUI()
        {
            DatabasePath = ConfigManager.DatabasePath;
            BackupDirectory = ConfigManager.BackupDirectory;
            LocalArchivePath = ConfigManager.LocalArchivePath;
            Rpcs3GameDataPath = ConfigManager.Rpcs3GameDataPath;
            Lbp1GamePath = ConfigManager.Lbp1GamePath;
            Lbp2GamePath = ConfigManager.Lbp2GamePath;
            Lbp3GamePath = ConfigManager.Lbp3GamePath;
            GameDataStatusText = GameDataService.IsConfigured
                ? "Configured (indexes lazily when loading an in-game icon)"
                : "Optional: point to your own RPCS3 / LBP game dump to show in-game icons.";
            DownloadServer = ConfigManager.DownloadServer;
            MaxParallelDownloads = ConfigManager.MaxParallelDownloads.ToString();
            ForceLbp3Backups = ConfigManager.ForceLbp3Backups;
            ForceLbp3Ps4Backups = ConfigManager.ForceLbp3Ps4Backups;
            // Normalize legacy configs that had both enabled: PS4 wins (matches SaveDataBuilder precedence).
            if (_forceLbp3Ps4Backups)
            {
                ForceLbp3Backups = false;
            }
            Lbp2BetaToRetail = ConfigManager.Lbp2BetaToRetail;
            UseMemoryMappedIO = ConfigManager.UseMemoryMappedIO;
            LoadDbIntoRam = ConfigManager.LoadDbIntoRam;
            ShowExtractionSuccessPrompt = ConfigManager.ShowExtractionSuccessPrompt;
            EnableAutocomplete = ConfigManager.EnableAutocomplete;

            AvailableThemes.Clear();
            foreach (var theme in _viewService.AvailableThemes)
            {
                AvailableThemes.Add(theme);
                if (theme.Key == ConfigManager.Theme)
                {
                    SelectedTheme = theme;
                }
            }

            var matchingRegion = AvailableRegions.FirstOrDefault(r => r.StartsWith(ConfigManager.GameRegion));
            if (matchingRegion != null)
            {
                SelectedRegion = matchingRegion;
            }

            UpdateRamUsageText();
        }

        private void UpdateRamUsageText()
        {
            if (File.Exists(DatabasePath))
            {
                try
                {
                    var fileInfo = new FileInfo(DatabasePath);
                    double gbSize = fileInfo.Length / (1024.0 * 1024.0 * 1024.0);
                    RamUsageText = $"Load entire DB into RAM (Extreme speed, requires ~{gbSize:F1} GB free RAM)";
                }
                catch
                {
                    RamUsageText = "Load entire DB into RAM (Extreme speed, requires free RAM based on DB size)";
                }
            }
            else
            {
                RamUsageText = "Load entire DB into RAM (Extreme speed, requires free RAM based on DB size)";
            }
        }

        private void CheckDbFeatures(string dbPath)
        {
            if (_promptedForDb || !File.Exists(dbPath)) return;

            try
            {
                var connStringBuilder = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false };
                using var conn = new SqliteConnection(connStringBuilder.ConnectionString);
                conn.Open();

                using var cmdFts = new SqliteCommand("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='slot_fts'", conn);
                bool hasFts = Convert.ToInt32(cmdFts.ExecuteScalar()) > 0;

                using var cmdContrib = new SqliteCommand("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='level_contributors'", conn);
                bool hasContrib = Convert.ToInt32(cmdContrib.ExecuteScalar()) > 0;

                using var cmdCompletion = new SqliteCommand("SELECT count(*) FROM pragma_table_info('slot') WHERE name='completionCount' OR name='completions'", conn);
                bool hasCompletion = Convert.ToInt32(cmdCompletion.ExecuteScalar()) > 0;

                using var cmdObjOrigins = new SqliteCommand("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='object_origins'", conn);
                bool hasObjOrigins = Convert.ToInt32(cmdObjOrigins.ExecuteScalar()) > 0;

                if (!hasFts || !hasContrib || !hasCompletion || !hasObjOrigins)
                {
                    _promptedForDb = true;

                    var missing = new List<string>();
                    if (!hasFts) missing.Add("• FTS5 Hardware Acceleration (Slower searches)");
                    if (!hasContrib) missing.Add("• Contributor Data (Contributor features disabled)");
                    if (!hasCompletion) missing.Add("• Level Completion Statistics (Completion counts won't be shown)");
                    if (!hasObjOrigins) missing.Add("• Object Origins (Object usage lookups disabled)");

                    string msg = $"The selected database is an older version and lacks the following features:\n\n{string.Join("\n", missing)}\n\nWould you like to download the newer version from archive.org to enable these features?";

                    bool download = _viewService.Confirm(msg, "Outdated Database");
                    if (download)
                    {
                        _viewService.OpenUrl("https://archive.org/download/ultimatefastdry");
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("SettingsWindowViewModel.CheckDbFeatures", ex);
            }
        }

        private void ExecuteBrowseDb()
        {
            string? fileName = _viewService.ShowOpenFileDialog("Database Files (*.db)|*.db|All Files (*.*)|*.*", "Select dry.db file");
            if (fileName != null) DatabasePath = fileName;
        }

        private void ExecuteBrowseBackup()
        {
            string? folderName = _viewService.ShowOpenFolderDialog("Select Backup Directory");
            if (folderName != null) BackupDirectory = folderName;
        }

        private void ExecuteDetectRpcs3()
        {
            // 1. Primary Strategy: Check if RPCS3 is actively running
            try
            {
                var processes = Process.GetProcessesByName("rpcs3");
                foreach (var process in processes)
                {
                    string? exePath = process.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        string? baseDir = Path.GetDirectoryName(exePath);
                        if (!string.IsNullOrEmpty(baseDir) && TrySetRpcs3BackupDir(baseDir))
                        {
                            return; // Found the active instance!
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("SettingsWindowViewModel.ExecuteDetectRpcs3.RunningProcess", ex);
            }

            // 2. Fallback Strategy: Scan common installation drives/folders (OS Agnostic)
            var basePaths = new List<string>();
            
            try 
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
                {
                    basePaths.Add(d.RootDirectory.FullName);
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Games"));
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Emulators"));
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Program Files"));
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Program Files (x86)"));
                }
            } 
            catch (Exception ex)
            {
                LogManager.Log("SettingsWindowViewModel.ExecuteDetectRpcs3.EnumerateDrives", ex);
            }

            string homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            
            // Standard Linux Paths
            if (!string.IsNullOrEmpty(homeFolder))
            {
                basePaths.Add(Path.Combine(homeFolder, ".config"));
                basePaths.Add(Path.Combine(homeFolder, ".var", "app", "net.rpcs3.RPCS3", "config"));
            }

            foreach (var basePath in basePaths)
            {
                if (!Directory.Exists(basePath)) continue;

                try
                {
                    // Find any folder containing "rpcs3" (case insensitive)
                    var rpcs3Dirs = Directory.GetDirectories(basePath, "*rpcs3*", SearchOption.TopDirectoryOnly);
                    foreach (var rpcs3Dir in rpcs3Dirs)
                    {
                        if (TrySetRpcs3BackupDir(rpcs3Dir))
                        {
                            return; // Found a valid installation!
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogManager.Log($"SettingsWindowViewModel.ExecuteDetectRpcs3.ScanPath ({basePath})", ex);
                }
            }

            _viewService.Alert("Could not automatically find an RPCS3 installation. Please browse manually.", "Not Found");
        }

        private bool TrySetRpcs3BackupDir(string rpcs3Dir)
        {
            try
            {
                string homePath = Path.Combine(rpcs3Dir, "dev_hdd0", "home");
                if (Directory.Exists(homePath))
                {
                    foreach (var userDir in Directory.GetDirectories(homePath))
                    {
                        string savedata = Path.Combine(userDir, "savedata");
                        if (Directory.Exists(savedata))
                        {
                            BackupDirectory = savedata;
                            _viewService.Alert($"Found RPCS3 save directory at:\n{savedata}", "Success");
                            return true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogManager.Log($"SettingsWindowViewModel.TrySetRpcs3BackupDir ({rpcs3Dir})", ex);
            }
            return false;
        }

        private void ExecuteBrowseLocalArchive()
        {
            string? folderName = _viewService.ShowOpenFolderDialog("Select Local Archive Directory");
            if (folderName != null) LocalArchivePath = folderName;
        }

        private void ExecuteBrowseRpcs3GameData()
        {
            string? folderName = _viewService.ShowOpenFolderDialog("Select RPCS3 Root Folder (containing dev_hdd0)");
            if (folderName == null) return;

            Rpcs3GameDataPath = folderName;
            var detected = GameDataService.DetectLbpFoldersInRpcs3(folderName);
            if (string.IsNullOrWhiteSpace(Lbp1GamePath) && detected.Lbp1Path != null) Lbp1GamePath = detected.Lbp1Path;
            if (string.IsNullOrWhiteSpace(Lbp2GamePath) && detected.Lbp2Path != null) Lbp2GamePath = detected.Lbp2Path;
            if (string.IsNullOrWhiteSpace(Lbp3GamePath) && detected.Lbp3Path != null) Lbp3GamePath = detected.Lbp3Path;
            UpdateGameDataPreviewStatus();
        }

        private void ExecuteDetectRpcs3GameData()
        {
            string? foundRoot = FindRpcs3RootDirectory();
            if (foundRoot == null)
            {
                _viewService.Alert("Could not automatically find an RPCS3 installation. Please browse manually.", "Not Found");
                return;
            }

            Rpcs3GameDataPath = foundRoot;
            var detected = GameDataService.DetectLbpFoldersInRpcs3(foundRoot);
            if (detected.Lbp1Path != null) Lbp1GamePath = detected.Lbp1Path;
            if (detected.Lbp2Path != null) Lbp2GamePath = detected.Lbp2Path;
            if (detected.Lbp3Path != null) Lbp3GamePath = detected.Lbp3Path;
            UpdateGameDataPreviewStatus();

            var foundGames = new List<string>();
            if (detected.Lbp1Path != null) foundGames.Add($"LBP1: {detected.Lbp1Path}");
            if (detected.Lbp2Path != null) foundGames.Add($"LBP2: {detected.Lbp2Path}");
            if (detected.Lbp3Path != null) foundGames.Add($"LBP3: {detected.Lbp3Path}");

            string message = foundGames.Count > 0
                ? $"Found RPCS3 at:\n{foundRoot}\n\nDetected game/patch folders:\n{string.Join("\n", foundGames)}\n\nTip: If you use disc dumps stored outside dev_hdd0, browse to them below so patches can layer on top."
                : $"Found RPCS3 at:\n{foundRoot}\n\nNo LBP folders with .map/.farc files were detected inside dev_hdd0/game. You can still browse to your disc dumps manually below.";
            _viewService.Alert(message, "RPCS3 Detected");
        }

        private void ExecuteBrowseLbpGame(int gameVersion)
        {
            string? folderName = _viewService.ShowOpenFolderDialog($"Select LBP{gameVersion} Game Folder (or PS3_GAME / USRDIR)");
            if (folderName == null) return;

            switch (gameVersion)
            {
                case 1: Lbp1GamePath = folderName; break;
                case 2: Lbp2GamePath = folderName; break;
                case 3: Lbp3GamePath = folderName; break;
            }
            UpdateGameDataPreviewStatus();
        }

        private void UpdateGameDataPreviewStatus()
        {
            bool any = !string.IsNullOrWhiteSpace(Rpcs3GameDataPath) ||
                       !string.IsNullOrWhiteSpace(Lbp1GamePath) ||
                       !string.IsNullOrWhiteSpace(Lbp2GamePath) ||
                       !string.IsNullOrWhiteSpace(Lbp3GamePath);
            GameDataStatusText = any
                ? "Save settings to apply. Indexes .map/.farc files lazily (read-only, no .edat/DLC decryption)."
                : "Optional: point to your own RPCS3 / LBP game dump to show in-game icons.";
        }

        private static string? FindRpcs3RootDirectory()
        {
            try
            {
                foreach (var process in Process.GetProcessesByName("rpcs3"))
                {
                    string? exePath = process.MainModule?.FileName;
                    string? baseDir = !string.IsNullOrEmpty(exePath) ? Path.GetDirectoryName(exePath) : null;
                    if (!string.IsNullOrEmpty(baseDir) && Directory.Exists(Path.Combine(baseDir, "dev_hdd0", "game")))
                        return baseDir;
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("SettingsWindowViewModel.FindRpcs3RootDirectory.RunningProcess", ex);
            }

            var basePaths = new List<string>();
            try
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady))
                {
                    basePaths.Add(d.RootDirectory.FullName);
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Games"));
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Emulators"));
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Program Files"));
                    basePaths.Add(Path.Combine(d.RootDirectory.FullName, "Program Files (x86)"));
                }
            }
            catch (Exception ex)
            {
                LogManager.Log("SettingsWindowViewModel.FindRpcs3RootDirectory.EnumerateDrives", ex);
            }

            string homeFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.Desktop));
            basePaths.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            if (!string.IsNullOrEmpty(homeFolder))
            {
                basePaths.Add(Path.Combine(homeFolder, ".config"));
                basePaths.Add(Path.Combine(homeFolder, ".var", "app", "net.rpcs3.RPCS3", "config"));
            }

            foreach (var basePath in basePaths)
            {
                if (!Directory.Exists(basePath)) continue;
                try
                {
                    foreach (var rpcs3Dir in Directory.GetDirectories(basePath, "*rpcs3*", SearchOption.TopDirectoryOnly))
                    {
                        if (Directory.Exists(Path.Combine(rpcs3Dir, "dev_hdd0", "game")))
                            return rpcs3Dir;
                    }
                }
                catch (Exception ex)
                {
                    LogManager.Log($"SettingsWindowViewModel.FindRpcs3RootDirectory.ScanPath ({basePath})", ex);
                }
            }

            return null;
        }

        private void ExecuteForgetLevels()
        {
            bool result = _viewService.Confirm("Are you sure you want to forget all saved levels?\nThis takes effect immediately and cannot be undone.", "Forget Saved Levels");
            if (result)
            {
                _viewService.ClearSavedLevels();
                _viewService.Alert("All saved levels have been cleared.", "Success");
            }
        }

        private void ExecuteResetDefaults()
        {
            bool result = _viewService.Confirm("Reset all configuration fields to their default values?\n(You still need to click 'Save Settings' to apply this change.)", "Reset to Default");
            if (result)
            {
                DatabasePath = "dry.db";
                BackupDirectory = "backups";
                LocalArchivePath = "";
                Rpcs3GameDataPath = "";
                Lbp1GamePath = "";
                Lbp2GamePath = "";
                Lbp3GamePath = "";
                UpdateGameDataPreviewStatus();
                DownloadServer = "zaprit";
                MaxParallelDownloads = "10";
                ForceLbp3Backups = false;
                ForceLbp3Ps4Backups = false;
                Lbp2BetaToRetail = true;
                UseMemoryMappedIO = false;
                LoadDbIntoRam = false;
                ShowExtractionSuccessPrompt = true;
                EnableAutocomplete = true;
                SelectedRegion = AvailableRegions.FirstOrDefault(r => r.StartsWith("EU")) ?? "EU (PAL)";
            }
        }

        private async Task ExecuteSaveAsync()
        {
            if (!int.TryParse(MaxParallelDownloads, out int threads) || threads < 1 || threads > 10)
            {
                _viewService.Alert("Max Parallel Downloads must be an integer between 1 and 10.", "Error");
                return;
            }

            if (!string.Equals(ConfigManager.LocalArchivePath, LocalArchivePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ConfigManager.DownloadServer, DownloadServer, StringComparison.OrdinalIgnoreCase))
            {
                AssetDownloader.InvalidateLayoutCache();
            }

            if (!string.Equals(ConfigManager.Rpcs3GameDataPath, Rpcs3GameDataPath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ConfigManager.Lbp1GamePath, Lbp1GamePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ConfigManager.Lbp2GamePath, Lbp2GamePath, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ConfigManager.Lbp3GamePath, Lbp3GamePath, StringComparison.OrdinalIgnoreCase))
            {
                GameDataService.InvalidateCache();
            }

            ConfigManager.DatabasePath = DatabasePath;
            ConfigManager.BackupDirectory = BackupDirectory;
            ConfigManager.LocalArchivePath = LocalArchivePath;
            ConfigManager.Rpcs3GameDataPath = Rpcs3GameDataPath;
            ConfigManager.Lbp1GamePath = Lbp1GamePath;
            ConfigManager.Lbp2GamePath = Lbp2GamePath;
            ConfigManager.Lbp3GamePath = Lbp3GamePath;
            ConfigManager.DownloadServer = DownloadServer;
            ConfigManager.MaxParallelDownloads = threads;
            ConfigManager.ForceLbp3Backups = ForceLbp3Backups;
            ConfigManager.ForceLbp3Ps4Backups = ForceLbp3Ps4Backups;
            ConfigManager.Lbp2BetaToRetail = Lbp2BetaToRetail;
            ConfigManager.UseMemoryMappedIO = UseMemoryMappedIO;
            ConfigManager.LoadDbIntoRam = LoadDbIntoRam;
            ConfigManager.ShowExtractionSuccessPrompt = ShowExtractionSuccessPrompt;
            ConfigManager.EnableAutocomplete = EnableAutocomplete;
            ConfigManager.Theme = SelectedTheme.Key ?? "DefaultTheme";
            ConfigManager.GameRegion = SelectedRegion.Substring(0, 2);

            await ConfigManager.SaveConfigAsync();
            RequestClose?.Invoke(true);
        }

        private void ExecuteCancel() => RequestClose?.Invoke(false);
    }
}