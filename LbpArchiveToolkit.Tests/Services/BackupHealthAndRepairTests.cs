using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.Services;

// Serial with the other "ConfigManager" suites: AssetDownloader owns process-wide static
// rate-limit state, and these tests mutate the shared ConfigManager/AppData state.
[Collection("ConfigManager")]
public class BackupHealthAndRepairTests : IDisposable
{
    private readonly string _tempDir;

    public BackupHealthAndRepairTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_HealthTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        AssetDownloader.CleanupLocalArchives();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode status, byte[]? body)> _responses;

        public StubHttpMessageHandler(Dictionary<string, (HttpStatusCode status, byte[]? body)> responses)
        {
            _responses = responses;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string hash = request.RequestUri!.ToString().Split('/')[^1];
            if (_responses.TryGetValue(hash, out var entry))
            {
                var msg = new HttpResponseMessage(entry.status);
                if (entry.body != null) msg.Content = new ByteArrayContent(entry.body);
                return Task.FromResult(msg);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class ProgressCollector : IProgress<(int processed, int total, string message)>
    {
        private readonly object _lock = new();
        private readonly List<(int processed, int total)> _reports = new();

        public int MaxTotalObserved
        {
            get { lock (_lock) return _reports.Count == 0 ? 0 : _reports.Max(r => r.total); }
        }

        public void Report((int processed, int total, string message) value)
        {
            lock (_lock) _reports.Add((value.processed, value.total));
        }
    }

    private static string HashOf(byte[] data) => Convert.ToHexStringLower(SHA1.HashData(data));

    /// <summary>Minimal binary resource ('LVLb'/'PLNb'/'TEXb') whose dependency table references each given hash.</summary>
    private static byte[] BuildDepBlob(string magic3, params string[] depHashes)
    {
        // Header: magic(4) + head(4) + dep-table offset(4) = 12 bytes, then the table.
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(System.Text.Encoding.ASCII.GetBytes(magic3));
        w.Write((byte)'b');
        w.WriteUInt32BE(LbpConstants.REV_LBP1_MAX);
        w.WriteUInt32BE(12);
        w.WriteUInt32BE((uint)depHashes.Length);
        foreach (string dep in depHashes)
        {
            w.Write((byte)1); // flag: has 20-byte hash
            w.Write(Convert.FromHexString(dep));
            w.WriteUInt32BE(LbpConstants.RES_TYPE_TEXTURE);
        }
        w.Flush();
        return ms.ToArray();
    }

    private static byte[] MakeIconPng()
    {
        byte[] bgra = new byte[4 * 4];
        Array.Fill(bgra, (byte)0xFF);
        return TextureDecoder.EncodeBgraToPng(bgra, 2, 2);
    }

    private sealed record BackupFixture(string Path, string RootHash, string IconHash, string SltHash, byte[] SltBytes);

    /// <summary>PS3 backup containing SLTb + root LVL + icon, where the root depends on <paramref name="missingDepHash"/> (absent).</summary>
    private static BackupFixture CreateBackup(string rootDir, string missingDepHash)
    {
        var iconBytes = MakeIconPng();
        string iconHash = HashOf(iconBytes);

        byte[] rootBytes = BuildDepBlob("LVL", missingDepHash);
        string rootHash = HashOf(rootBytes);

        var info = new SlotInfo
        {
            NpHandle = "HealthAuthor",
            Name = "Health Level",
            Description = "Health Desc",
            RootLevelHash = rootHash,
            IconHash = iconHash,
            GameVersion = 3,
            InitiallyLocked = false,
            IsSubLevel = false,
            Shareable = true
        };
        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, info);
        string sltHash = HashOf(slt);

        string backupPath = Path.Combine(rootDir, "BCES01663LEVEL00000042");
        Directory.CreateDirectory(backupPath);
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, Convert.FromHexString(sltHash),
            new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [sltHash] = slt,
                [rootHash] = rootBytes,
                [iconHash] = iconBytes
            },
            backupPath, isPs4: false);
        File.WriteAllBytes(Path.Combine(backupPath, "PARAM.SFO"),
            Ps3SaveFormatter.MakeSfo("Health Level", Path.GetFileName(backupPath), "HealthAuthor", "Health Desc", 3));

        return new BackupFixture(backupPath, rootHash, iconHash, sltHash, slt);
    }

    [Fact]
    public void Inspect_HealthyArchive_ReturnsIsHealthy()
    {
        var rootDir = Path.Combine(_tempDir, "healthy");
        Directory.CreateDirectory(rootDir);
        string iconHash = HashOf(MakeIconPng());
        byte[] rootBytes = BuildDepBlob("LVL", iconHash);
        string rootHash = HashOf(rootBytes);
        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, new SlotInfo
        {
            NpHandle = "A", Name = "Healthy", Description = "d",
            RootLevelHash = rootHash, IconHash = iconHash, GameVersion = 3
        });
        string sltHash = HashOf(slt);
        string backupPath = Path.Combine(rootDir, "BCES01663LEVEL00000001");
        Directory.CreateDirectory(backupPath);
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, Convert.FromHexString(sltHash),
            new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [sltHash] = slt, [rootHash] = rootBytes, [iconHash] = MakeIconPng()
            },
            backupPath, isPs4: false);

        var report = BackupHealthService.Inspect(backupPath);

        Assert.True(report.IsReadable);
        Assert.True(report.IsHealthy);
        Assert.Empty(report.MissingHashes);
        Assert.Equal(3, report.TotalAssets);
    }

    [Fact]
    public void Inspect_MissingDependency_DetectsExactMissingHash_AndHealthySiblingAssetsPass()
    {
        string missingHash = HashOf("missing_texture_payload"u8.ToArray());
        var fixture = CreateBackup(_tempDir, missingHash);

        var report = BackupHealthService.Inspect(fixture.Path);

        Assert.True(report.IsReadable);
        Assert.False(report.IsHealthy);
        Assert.Equal(new[] { missingHash }, report.MissingHashes);
    }

    [Fact]
    public void Inspect_CorruptOrTruncatedArchive_ReturnsUnreadableWithoutThrowing()
    {
        string backupPath = Path.Combine(_tempDir, "BCES01663LEVEL00000099");
        Directory.CreateDirectory(backupPath);
        File.WriteAllBytes(Path.Combine(backupPath, "0"), new byte[] { 1, 2, 3, 4, 5 });

        var report = BackupHealthService.Inspect(backupPath);

        Assert.False(report.IsReadable);
        Assert.False(report.IsHealthy);
        Assert.Empty(report.MissingHashes);
        Assert.False(string.IsNullOrEmpty(report.ErrorMessage));
    }

    [Fact]
    public void Inspect_MissingRootSlotList_ReturnsUnreadable()
    {
        string backupPath = Path.Combine(_tempDir, "BCES01663LEVEL00000098");
        Directory.CreateDirectory(backupPath);
        byte[] dummy = "not a sltb"u8.ToArray();
        string dummyHash = HashOf(dummy);
        // Save-key hash points at a hash that is not in the FAT.
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, Convert.FromHexString("0123456789abcdef0123456789abcdef01234567"),
            new SortedDictionary<string, byte[]>(StringComparer.Ordinal) { [dummyHash] = dummy },
            backupPath, isPs4: false);

        var report = BackupHealthService.Inspect(backupPath);

        Assert.False(report.IsReadable);
        Assert.Contains("root SLTb", report.ErrorMessage ?? "");
    }

    [Fact]
    public async Task DownloadMissingDependencies_DownloadsTransitiveDeps_WithoutCountingPreSeededAssets()
    {
        byte[] texBytes = "texture_payload"u8.ToArray();
        string texHash = HashOf(texBytes);
        byte[] planBytes = BuildDepBlob("PLN", texHash);
        string planHash = HashOf(planBytes);
        byte[] rootBytes = BuildDepBlob("LVL", planHash);
        string rootHash = HashOf(rootBytes);

        var responses = new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
        {
            [planHash] = (HttpStatusCode.OK, planBytes),
            [texHash] = (HttpStatusCode.OK, texBytes)
        };
        using var client = new HttpClient(new StubHttpMessageHandler(responses));
        var collector = new ProgressCollector();

        var result = await AssetDownloader.DownloadMissingDependenciesAsync(
            new[] { planHash },
            new[] { rootHash, HashOf(MakeIconPng()), "0000000000000000000000000000000000000000" },
            client,
            new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 1 },
            CancellationToken.None,
            collector);

        Assert.False(result.IsCancelled);
        Assert.Empty(result.MissingAssetHashes);
        Assert.Equal(new[] { planHash, texHash }.OrderBy(x => x, StringComparer.Ordinal),
            result.Resources.Keys.OrderBy(x => x, StringComparer.Ordinal));
        // Only the two newly fetched assets count toward progress, not the 3 pre-seeded ones.
        Assert.Equal(2, collector.MaxTotalObserved);
    }

    [Fact]
    public async Task DownloadMissingDependencies_Partial404_ReportsRemainingMissing()
    {
        byte[] texBytes = "texture_payload"u8.ToArray();
        string texHash = HashOf(texBytes);
        byte[] planBytes = BuildDepBlob("PLN", texHash);
        string planHash = HashOf(planBytes);

        var responses = new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
        {
            [planHash] = (HttpStatusCode.OK, planBytes),
            // texHash intentionally 404s
        };
        using var client = new HttpClient(new StubHttpMessageHandler(responses));

        var result = await AssetDownloader.DownloadMissingDependenciesAsync(
            new[] { planHash }, Array.Empty<string>(), client,
            new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 1 },
            CancellationToken.None);

        Assert.True(result.Resources.ContainsKey(planHash));
        Assert.False(result.Resources.ContainsKey(texHash));
        Assert.Equal(new[] { texHash }, result.MissingAssetHashes);
    }

    [Fact]
    public async Task DownloadMissingDependencies_PreCancelledToken_ReturnsNoResources()
    {
        string planHash = HashOf("plan"u8.ToArray());
        using var client = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>()));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await AssetDownloader.DownloadMissingDependenciesAsync(
            new[] { planHash }, Array.Empty<string>(), client,
            new ExtractionConfig { DownloadServer = "zaprit", MaxParallelDownloads = 1 },
            cts.Token);

        Assert.True(result.IsCancelled);
        Assert.Empty(result.Resources);
    }

    [Fact]
    public void RepackArchiveResources_AddsAssets_AndPreservesSfoAndCustomIcon()
    {
        string missingHash = HashOf("missing_texture_payload"u8.ToArray());
        var fixture = CreateBackup(_tempDir, missingHash);
        byte[] sfoBefore = File.ReadAllBytes(Path.Combine(fixture.Path, "PARAM.SFO"));
        byte[] customIcon = "custom-icon-sentinel"u8.ToArray();
        File.WriteAllBytes(Path.Combine(fixture.Path, "ICON0.PNG"), customIcon);
        File.WriteAllBytes(Path.Combine(fixture.Path, "PARAM.PFD"), "pfd-sentinel"u8.ToArray());

        var (_, branchId, branchRev, sltHashBytes, hashes) = Far4Archive.ReadSaveArchive(fixture.Path);
        hashes[missingHash] = "missing_texture_payload"u8.ToArray();

        SaveDataBuilder.RepackArchiveResources(fixture.Path, LbpConstants.HEAD_LBP3_BASE, branchId, branchRev, sltHashBytes, hashes);

        var (_, _, _, _, reparsed) = Far4Archive.ReadSaveArchive(fixture.Path);
        Assert.True(reparsed.ContainsKey(missingHash));
        Assert.True(BackupHealthService.Inspect(fixture.Path).IsHealthy);
        Assert.Equal(sfoBefore, File.ReadAllBytes(Path.Combine(fixture.Path, "PARAM.SFO")));
        Assert.Equal(customIcon, File.ReadAllBytes(Path.Combine(fixture.Path, "ICON0.PNG")));
        Assert.Equal("pfd-sentinel"u8.ToArray(), File.ReadAllBytes(Path.Combine(fixture.Path, "PARAM.PFD")));
    }

    [Fact]
    public void RepackArchiveResources_ReplacesPlaceholderIcon_WhenIconHashWasRepaired()
    {
        // The fixture's root LVL references a missing hash; make that hash the icon's
        // payload by using the fixture's own icon PNG so CreateIconFromBytes succeeds.
        var fixture = CreateBackup(_tempDir, HashOf(new byte[] { 1 }));
        File.WriteAllBytes(Path.Combine(fixture.Path, "ICON0.PNG"), "gray-placeholder"u8.ToArray());

        var (_, branchId, branchRev, sltHashBytes, hashes) = Far4Archive.ReadSaveArchive(fixture.Path);
        // Add a repaired texture resource that the SLTb references (the icon hash).
        byte[] iconPng = MakeIconPng();
        hashes[fixture.IconHash] = iconPng;

        // Repack as a repair of the icon hash: an existing placeholder on disk must be
        // replaced, while a repair of an unrelated hash must not touch the icon.
        SaveDataBuilder.RepackArchiveResources(fixture.Path, LbpConstants.HEAD_LBP3_BASE, branchId, branchRev, sltHashBytes, hashes,
            repairedHashes: new[] { fixture.IconHash });

        byte[] onDisk = File.ReadAllBytes(Path.Combine(fixture.Path, "ICON0.PNG"));
        Assert.NotEqual("gray-placeholder"u8.ToArray(), onDisk);
        Assert.NotEmpty(onDisk);
    }
}

// "ConfigManager" collection: serial with the suites sharing AssetDownloader's static
// rate-limit state and the global ConfigManager/AppData state this class mutates.
[Collection("ConfigManager")]
public class BackupHealthRepairViewModelTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _origBackupDir = ConfigManager.BackupDirectory;
    private readonly string _origServer = ConfigManager.DownloadServer;
    private readonly string _origLocalArchivePath = ConfigManager.LocalArchivePath;
    private readonly int _origMaxParallel = ConfigManager.MaxParallelDownloads;

    public BackupHealthRepairViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_HealthVmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        JsonFileHelper.BaseFolderOverride = _tempDir;
    }

    public void Dispose()
    {
        JsonFileHelper.BaseFolderOverride = null;
        ConfigManager.BackupDirectory = _origBackupDir;
        ConfigManager.DownloadServer = _origServer;
        ConfigManager.LocalArchivePath = _origLocalArchivePath;
        ConfigManager.MaxParallelDownloads = _origMaxParallel;
        AssetDownloader.CleanupLocalArchives();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private sealed class FakeProgressDialog : IProgressDialog
    {
        private readonly CancellationTokenSource _cts = new();
        public CancellationToken Token => _cts.Token;
        public int UpdateCount { get; private set; }
        public void Cancel() => _cts.Cancel();
        public void UpdateProgress(int current, int max, string mainMessage, string subMessage) => UpdateCount++;
        public void Dispose() { }
    }

    private sealed class DelayedStubHttpHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode status, byte[]? body)> _responses;
        private readonly TimeSpan _delay;

        public DelayedStubHttpHandler(Dictionary<string, (HttpStatusCode, byte[]?)> responses, TimeSpan delay)
        {
            _responses = responses;
            _delay = delay;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(_delay, cancellationToken);
            string hash = request.RequestUri!.ToString().Split('/')[^1];
            if (_responses.TryGetValue(hash, out var entry))
            {
                var msg = new HttpResponseMessage(entry.status);
                if (entry.body != null) msg.Content = new ByteArrayContent(entry.body);
                return msg;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode status, byte[]? body)> _responses;

        public StubHttpMessageHandler(Dictionary<string, (HttpStatusCode, byte[]?)> responses) => _responses = responses;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string hash = request.RequestUri!.ToString().Split('/')[^1];
            if (_responses.TryGetValue(hash, out var entry))
            {
                var msg = new HttpResponseMessage(entry.status);
                if (entry.body != null) msg.Content = new ByteArrayContent(entry.body);
                return Task.FromResult(msg);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StubViewService : IViewService
    {
        public HttpClient HttpClient { get; set; } = null!;
        public List<string> Alerts { get; } = new();
        public IProgressDialog? LastProgressDialog { get; private set; }

        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public LbpArchiveToolkit.Services.DatabaseService DatabaseService => throw new NotImplementedException();
        public IReadOnlyDictionary<string, string> AvailableThemes => new Dictionary<string, string>();

        public void InitiateCreatorSearch(string npHandle) { }
        public void InitiateContributionsSearch(string npHandle) { }
        public void InitiateObjectsSearch(string npHandle) { }
        public Task InitiateBatchDownloadAsync(LbpArchiveToolkit.Models.UserItem user) => Task.CompletedTask;
        public void ClearSavedLevels() { }
        public bool ShowInputDialog(string message, string title, string defaultText, out string inputText) { inputText = ""; return false; }
        public bool ShowMissingDatabaseDialog() => false;
        public void ApplyTheme(string themeName) { }
        public bool ShowSettingsDialog() => false;
        public (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties) => null;
        public void ShowToast(string message, string targetElementName) { }
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }
        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked) { }
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked) { isChecked = false; return false; }
        public void Alert(string message, string title) => Alerts.Add($"{title}: {message}");
        public void OpenBackupManager() { }
        public void OpenHeartedLevels() { }
        public void OpenHeartedCreators() { }
        public void OpenPlaylists() { }
        public void ShowAddToPlaylistDialog(LbpArchiveToolkit.Models.LevelItem level) { }
        public void OpenDownloads() { }
        public void OpenLogViewer() { }
        public void OpenAbout() { }
        public IProgressDialog ShowProgressWindow(string title)
        {
            LastProgressDialog = new FakeProgressDialog();
            return LastProgressDialog;
        }
        public string? ShowOpenFileDialog(string filter, string title) => null;
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => null;
        public string? ShowOpenFolderDialog(string title) => null;
        public string? ShowImageCropDialog(string imagePath) => null;
        public bool EditDialogSuccess { get; set; }
        public string EditDialogNewName { get; set; } = "";
        public string EditDialogNewDesc { get; set; } = "";
        public string? EditDialogNewIconPath { get; set; }
        public bool EditDialogNewLocked { get; set; }
        public bool EditDialogNewSubLevel { get; set; }
        public bool EditDialogNewShareable { get; set; } = true;
        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable) =>
            (EditDialogSuccess, EditDialogNewName, EditDialogNewDesc, EditDialogNewIconPath, EditDialogNewLocked, EditDialogNewSubLevel, EditDialogNewShareable);
        public void ShowTextureViewerDialog(string backupPath, string levelName) { }
        public void SetClipboardText(string text) { }
        public void SetClipboardImage(object image) { }
        public void OpenUrl(string url) { }
        public void OpenDirectory(string path) { }
        public object? LoadImage(string filePath) => new object();
        public (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true) => (new object(), 1, 1);
        public Task<(LbpArchiveToolkit.Models.UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) => Task.FromResult<(LbpArchiveToolkit.Models.UserItem?, object?)>((null, null));
        public byte[] CreateIconFromImage(string filePath) => Array.Empty<byte>();
        public void SaveImageToFile(object image, string filePath) { }
        public void InvokeOnUIThread(Action action) => action();
        public Task InvokeOnUIThreadAsync(Action action) { action(); return Task.CompletedTask; }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Condition was not met within the timeout.");
            await Task.Delay(25);
        }
    }

    private static string HashOf(byte[] data) => Convert.ToHexStringLower(SHA1.HashData(data));

    private static byte[] BuildDepBlob(string magic3, params string[] depHashes)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write(System.Text.Encoding.ASCII.GetBytes(magic3));
        w.Write((byte)'b');
        w.WriteUInt32BE(LbpConstants.REV_LBP1_MAX);
        w.WriteUInt32BE(12);
        w.WriteUInt32BE((uint)depHashes.Length);
        foreach (string dep in depHashes)
        {
            w.Write((byte)1);
            w.Write(Convert.FromHexString(dep));
            w.WriteUInt32BE(LbpConstants.RES_TYPE_TEXTURE);
        }
        w.Flush();
        return ms.ToArray();
    }

    private static byte[] MakeIconPng()
    {
        byte[] bgra = new byte[4 * 4];
        Array.Fill(bgra, (byte)0xFF);
        return TextureDecoder.EncodeBgraToPng(bgra, 2, 2);
    }

    /// <summary>
    /// Creates a PS3 backup whose root LVL depends on a missing PLNb, which itself depends
    /// on a missing texture. Writes a real PARAM.SFO and a custom ICON0.PNG sentinel.
    /// </summary>
    private static (string path, string planHash, string texHash) CreateRepairBackup(string root)
    {
        byte[] iconBytes = MakeIconPng();
        string iconHash = HashOf(iconBytes);

        byte[] texBytes = "texture_payload"u8.ToArray();
        string texHash = HashOf(texBytes);
        byte[] planBytes = BuildDepBlob("PLN", texHash);
        string planHash = HashOf(planBytes);
        byte[] rootBytes = BuildDepBlob("LVL", planHash);
        string rootHash = HashOf(rootBytes);

        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, new SlotInfo
        {
            NpHandle = "RepairAuthor", Name = "Repair Level", Description = "Custom Desc",
            RootLevelHash = rootHash, IconHash = iconHash, GameVersion = 3
        });
        string sltHash = HashOf(slt);

        string backupPath = Path.Combine(root, "BCES01663LEVEL00000042");
        Directory.CreateDirectory(backupPath);
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, Convert.FromHexString(sltHash),
            new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [sltHash] = slt, [rootHash] = rootBytes, [iconHash] = iconBytes
            },
            backupPath, isPs4: false);
        File.WriteAllBytes(Path.Combine(backupPath, "PARAM.SFO"),
            Ps3SaveFormatter.MakeSfo("Repair Level", Path.GetFileName(backupPath), "RepairAuthor", "Custom Desc", 3));
        File.WriteAllBytes(Path.Combine(backupPath, "ICON0.PNG"), "custom-icon-sentinel"u8.ToArray());
        return (backupPath, planHash, texHash);
    }

    private async Task<BackupManagerWindowViewModel> CreateLoadedAsync(string root, StubViewService service)
    {
        ConfigManager.BackupDirectory = root;
        ConfigManager.DownloadServer = "zaprit";
        ConfigManager.LocalArchivePath = "";
        ConfigManager.MaxParallelDownloads = 2;
        var vm = new BackupManagerWindowViewModel(service);
        await WaitUntilAsync(() => !vm.StatusText.StartsWith("Scanning", StringComparison.Ordinal));
        return vm;
    }

    [Fact]
    public async Task RepairCommand_FullRecoveryWithTransitiveDependency_PreservesSfoAndIcon()
    {
        string root = Path.Combine(_tempDir, "repair_full");
        Directory.CreateDirectory(root);
        var (backupPath, planHash, texHash) = CreateRepairBackup(root);
        byte[] sfoBefore = File.ReadAllBytes(Path.Combine(backupPath, "PARAM.SFO"));

        byte[] planBytes = BuildDepBlob("PLN", texHash);
        byte[] texBytes = "texture_payload"u8.ToArray();
        var service = new StubViewService
        {
            HttpClient = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
            {
                [planHash] = (HttpStatusCode.OK, planBytes),
                [texHash] = (HttpStatusCode.OK, texBytes)
            }))
        };
        var vm = await CreateLoadedAsync(root, service);
        var selected = Assert.Single(vm.BackupList);

        await WaitUntilAsync(() => selected.IsHealthChecked);
        Assert.Equal(2, vm.HealthSeverity);
        Assert.Contains(planHash, selected.MissingAssetHashes);
        Assert.True(vm.RepairCommand.CanExecute(null));

        await ((AsyncRelayCommand)vm.RepairCommand).ExecuteAsync(null);

        Assert.Equal(1, vm.HealthSeverity);
        Assert.True(BackupHealthService.Inspect(backupPath).IsHealthy);
        var (_, _, _, _, hashes) = Far4Archive.ReadSaveArchive(backupPath);
        Assert.True(hashes.ContainsKey(planHash));
        Assert.True(hashes.ContainsKey(texHash));
        Assert.Equal(sfoBefore, File.ReadAllBytes(Path.Combine(backupPath, "PARAM.SFO")));
        Assert.Equal("custom-icon-sentinel"u8.ToArray(), File.ReadAllBytes(Path.Combine(backupPath, "ICON0.PNG")));
        Assert.Contains(service.Alerts, a => a.Contains("Repaired all"));
        vm.Cleanup();
    }

    [Fact]
    public async Task RepairCommand_PartialRecovery_KeepsRepairAvailableForRemainingAsset()
    {
        string root = Path.Combine(_tempDir, "repair_partial");
        Directory.CreateDirectory(root);
        var (backupPath, planHash, texHash) = CreateRepairBackup(root);

        var service = new StubViewService
        {
            HttpClient = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
            {
                [planHash] = (HttpStatusCode.OK, BuildDepBlob("PLN", texHash)),
                // texHash 404s
            }))
        };
        var vm = await CreateLoadedAsync(root, service);
        var selected = Assert.Single(vm.BackupList);
        await WaitUntilAsync(() => selected.IsHealthChecked);

        await ((AsyncRelayCommand)vm.RepairCommand).ExecuteAsync(null);

        Assert.Equal(2, vm.HealthSeverity);
        Assert.True(vm.RepairCommand.CanExecute(null));
        Assert.Equal(new[] { texHash }, selected.MissingAssetHashes);
        var (_, _, _, _, hashes) = Far4Archive.ReadSaveArchive(backupPath);
        Assert.True(hashes.ContainsKey(planHash));
        Assert.False(hashes.ContainsKey(texHash));
        Assert.Contains(service.Alerts, a => a.Contains("Recovered 1 asset(s)"));
        vm.Cleanup();
    }

    [Fact]
    public async Task RepairCommand_NothingRecovered_LeavesArchiveUntouched()
    {
        string root = Path.Combine(_tempDir, "repair_none");
        Directory.CreateDirectory(root);
        var (backupPath, planHash, _) = CreateRepairBackup(root);
        byte[] chunkBefore = File.ReadAllBytes(Path.Combine(backupPath, "0"));

        var service = new StubViewService
        {
            HttpClient = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>()))
        };
        var vm = await CreateLoadedAsync(root, service);
        var selected = Assert.Single(vm.BackupList);
        await WaitUntilAsync(() => selected.IsHealthChecked);

        await ((AsyncRelayCommand)vm.RepairCommand).ExecuteAsync(null);

        Assert.Equal(2, vm.HealthSeverity);
        Assert.Contains(planHash, selected.MissingAssetHashes);
        Assert.Equal(chunkBefore, File.ReadAllBytes(Path.Combine(backupPath, "0")));
        Assert.Contains("Could not recover any missing assets", vm.StatusText);
        vm.Cleanup();
    }

    [Fact]
    public async Task SelectionChange_AppliesCachedHealthWithoutStaleOverwrite()
    {
        string root = Path.Combine(_tempDir, "selection");
        Directory.CreateDirectory(root);
        var (_, planHash, _) = CreateRepairBackup(root);

        // Second backup: healthy (root depends only on the present icon).
        byte[] iconBytes = MakeIconPng();
        string iconHash = HashOf(iconBytes);
        byte[] rootBytes = BuildDepBlob("LVL", iconHash);
        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, new SlotInfo
        {
            NpHandle = "HealthyAuthor", Name = "Healthy Level", Description = "d",
            RootLevelHash = HashOf(rootBytes), IconHash = iconHash, GameVersion = 3
        });
        string sltHash = HashOf(slt);
        string healthyPath = Path.Combine(root, "BCES01663LEVEL00000001");
        Directory.CreateDirectory(healthyPath);
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, Convert.FromHexString(sltHash),
            new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [sltHash] = slt, [HashOf(rootBytes)] = rootBytes, [iconHash] = iconBytes
            },
            healthyPath, isPs4: false);
        File.WriteAllBytes(Path.Combine(healthyPath, "PARAM.SFO"),
            Ps3SaveFormatter.MakeSfo("Healthy Level", Path.GetFileName(healthyPath), "HealthyAuthor", "d", 3));

        var service = new StubViewService { HttpClient = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>())) };
        var vm = await CreateLoadedAsync(root, service);
        Assert.Equal(2, vm.BackupList.Count);

        var missingItem = Assert.Single(vm.BackupList, b => b.LevelName == "Repair Level");
        var healthyItem = Assert.Single(vm.BackupList, b => b.LevelName == "Healthy Level");

        // Flip rapidly; the stale scan for the first selection must not win.
        vm.SelectedBackup = missingItem;
        vm.SelectedBackup = healthyItem;

        await WaitUntilAsync(() => healthyItem.IsHealthChecked);
        await Task.Delay(200);
        Assert.Equal(1, vm.HealthSeverity);
        Assert.Equal("Assets: 3/3 complete", vm.HealthStatusText);
        Assert.False(vm.RepairCommand.CanExecute(null));

        // Re-selecting the missing backup applies its cached health immediately.
        vm.SelectedBackup = missingItem;
        await WaitUntilAsync(() => missingItem.IsHealthChecked);
        Assert.Equal(2, vm.HealthSeverity);
        Assert.Contains(planHash, missingItem.MissingAssetHashes);
        vm.Cleanup();
    }

    [Fact]
    public async Task RepairCommand_DisablesOtherCommandsAndSelf_WhileInFlight()
    {
        string root = Path.Combine(_tempDir, "repair_busy");
        Directory.CreateDirectory(root);
        var (backupPath, planHash, texHash) = CreateRepairBackup(root);
        var _ = backupPath;

        // Plan succeeds (after a delay), texture 404s, so one asset stays missing
        // and RepairCommand remains usable once the run completes.
        var service = new StubViewService
        {
            HttpClient = new HttpClient(new DelayedStubHttpHandler(
                new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
                {
                    [planHash] = (HttpStatusCode.OK, BuildDepBlob("PLN", texHash))
                },
                TimeSpan.FromMilliseconds(800)))
        };
        var vm = await CreateLoadedAsync(root, service);
        var selected = Assert.Single(vm.BackupList);
        await WaitUntilAsync(() => selected.IsHealthChecked);
        Assert.Equal(2, vm.HealthSeverity);

        var items = new List<BackupItemViewModel> { selected };
        Assert.True(vm.RepairCommand.CanExecute(items));
        // Multi-row selections are not a valid repair target.
        Assert.False(vm.RepairCommand.CanExecute(new List<BackupItemViewModel> { selected, selected }));

        // ExecuteAsync runs synchronously until the first await, so _isBusy is set
        // and the command guards are observable before awaiting the task.
        Task repair = ((AsyncRelayCommand)vm.RepairCommand).ExecuteAsync(null);
        Assert.False(vm.RepairCommand.CanExecute(null));
        Assert.False(vm.EditCommand.CanExecute(items));
        Assert.False(vm.MoveCommand.CanExecute(items));
        Assert.False(vm.DeleteCommand.CanExecute(items));
        Assert.False(vm.ChangeDirCommand.CanExecute(null));

        await repair;

        // Partial recovery: still one missing asset, so RepairCommand is usable again.
        Assert.Equal(2, vm.HealthSeverity);
        Assert.Equal(new[] { texHash }, selected.MissingAssetHashes);
        Assert.True(vm.RepairCommand.CanExecute(items));
        vm.Cleanup();
    }

    [Fact]
    public async Task RepairCommand_CancelledMidDownload_LeavesChunksUntouchedAndReportsCancellation()
    {
        string root = Path.Combine(_tempDir, "repair_cancel");
        Directory.CreateDirectory(root);
        var (backupPath, planHash, texHash) = CreateRepairBackup(root);
        byte[] chunkBefore = File.ReadAllBytes(Path.Combine(backupPath, "0"));

        var service = new StubViewService
        {
            HttpClient = new HttpClient(new DelayedStubHttpHandler(
                new Dictionary<string, (HttpStatusCode, byte[]?)>(StringComparer.Ordinal)
                {
                    [planHash] = (HttpStatusCode.OK, BuildDepBlob("PLN", texHash))
                },
                TimeSpan.FromSeconds(15)))
        };
        var vm = await CreateLoadedAsync(root, service);
        var selected = Assert.Single(vm.BackupList);
        await WaitUntilAsync(() => selected.IsHealthChecked);

        Task repair = ((AsyncRelayCommand)vm.RepairCommand).ExecuteAsync(null);
        await WaitUntilAsync(() => service.LastProgressDialog != null);
        ((FakeProgressDialog)service.LastProgressDialog!).Cancel();

        await repair;

        Assert.Equal("Repair cancelled.", vm.StatusText);
        Assert.Equal(chunkBefore, File.ReadAllBytes(Path.Combine(backupPath, "0")));
        Assert.Contains(planHash, selected.MissingAssetHashes);
        vm.Cleanup();
    }

    [Fact]
    public async Task EditCommand_ResetsHealthCache_AndTriggersFreshScan()
    {
        string root = Path.Combine(_tempDir, "edit_health");
        Directory.CreateDirectory(root);
        var (backupPath, planHash, _) = CreateRepairBackup(root);
        var _ = backupPath;

        var service = new StubViewService
        {
            HttpClient = new HttpClient(new StubHttpMessageHandler(new Dictionary<string, (HttpStatusCode, byte[]?)>())),
            EditDialogSuccess = true,
            EditDialogNewName = "Renamed Level",
            EditDialogNewDesc = "Updated Desc",
            EditDialogNewLocked = false,
            EditDialogNewSubLevel = false,
            EditDialogNewShareable = true
        };
        var vm = await CreateLoadedAsync(root, service);
        var selected = Assert.Single(vm.BackupList);
        await WaitUntilAsync(() => selected.IsHealthChecked);
        Assert.Contains(planHash, selected.MissingAssetHashes);

        // Sentinel: a stale cached scan would keep AssetCount == 3 and IsHealthChecked
        // true, so only a fresh scan after the edit's cache reset can restore it.
        selected.AssetCount = -1;

        var items = new List<BackupItemViewModel> { selected };
        var editCmd = (AsyncRelayCommand)vm.EditCommand;
        Assert.True(editCmd.CanExecute(items));
        await editCmd.ExecuteAsync(items);

        Assert.Equal("Level info updated successfully!", vm.StatusText);

        // The fresh scan of the repacked archive (SLTb + root + icon) repopulates the cache.
        await WaitUntilAsync(() => selected.IsHealthChecked && selected.AssetCount == 3);
        Assert.Equal("Renamed Level", selected.LevelName);
        Assert.Equal(2, vm.HealthSeverity);
        Assert.Contains(planHash, selected.MissingAssetHashes);
        vm.Cleanup();
    }
}
