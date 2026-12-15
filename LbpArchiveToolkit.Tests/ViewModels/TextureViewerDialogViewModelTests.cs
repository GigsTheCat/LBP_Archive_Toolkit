using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

public class TextureViewerDialogViewModelTests : IDisposable
{
    private readonly string _tempDir;

    public TextureViewerDialogViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_TextureViewerTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    /// <summary>
    /// Stub view service whose DecodeImage throws for payloads starting with a given
    /// byte prefix, so per-item error isolation in LoadTexturesAsync can be verified.
    /// </summary>
    private sealed class TextureStubViewService : IViewService
    {
        public byte[]? ThrowOnPrefix { get; set; }
        public List<string> Alerts { get; } = new();

        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => throw new NotImplementedException();
        public HttpClient HttpClient => SharedHttpClientProvider.Instance;
        public IReadOnlyDictionary<string, string> AvailableThemes => new Dictionary<string, string>();
        public void InitiateCreatorSearch(string npHandle) { }
        public void InitiateContributionsSearch(string npHandle) { }
        public void InitiateObjectsSearch(string npHandle) { }
        public Task InitiateBatchDownloadAsync(UserItem user) => Task.CompletedTask;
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
        public void ShowAddToPlaylistDialog(LevelItem level) { }
        public void OpenDownloads() { }
        public void OpenLogViewer() { }
        public void OpenAbout() { }
        public IProgressDialog ShowProgressWindow(string title) => throw new NotImplementedException();
        public string? ShowOpenFileDialog(string filter, string title) => null;
        public string? ShowSaveFileDialog(string filter, string title, string defaultFileName) => null;
        public string? ShowOpenFolderDialog(string title) => null;
        public string? ShowImageCropDialog(string imagePath) => null;
        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable) => default;
        public void ShowTextureViewerDialog(string backupPath, string levelName) { }
        public void SetClipboardText(string text) { }
        public void SetClipboardImage(object image) { }
        public void OpenUrl(string url) { }
        public void OpenDirectory(string path) { }
        public object? LoadImage(string filePath) => null;

        public (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true)
        {
            if (ThrowOnPrefix != null && data.Length >= ThrowOnPrefix.Length)
            {
                bool match = true;
                for (int i = 0; i < ThrowOnPrefix.Length; i++)
                {
                    if (data[i] != ThrowOnPrefix[i]) { match = false; break; }
                }
                if (match) throw new InvalidDataException("Stubbed decode failure for corrupt texture.");
            }
            return (new object(), 16, 16);
        }

        public Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) => Task.FromResult<(UserItem?, object?)>((null, null));
        public byte[] CreateIconFromImage(string filePath) => Array.Empty<byte>();
        public void SaveImageToFile(object image, string filePath) { }
        public void InvokeOnUIThread(Action action) => action();
        public Task InvokeOnUIThreadAsync(Action action) { action(); return Task.CompletedTask; }
    }

    /// <summary>
    /// Builds a minimal valid GTF texture (4x4 A8R8G8B8, single uncompressed chunk).
    /// </summary>
    private static byte[] MakeValidGtf()
    {
        const int payload = 4 * 4 * 4;
        byte[] gtf = new byte[44 + 8 + payload];
        "GTF "u8.CopyTo(gtf);
        gtf[0x14] = 0x85; // FMT_A8R8G8B8 (swizzled)
        gtf[0x15] = 1;    // mipCount
        gtf[0x1C] = 0; gtf[0x1D] = 4;                     // width = 4
        gtf[0x1E] = 0; gtf[0x1F] = 4;                     // height = 4
        gtf[46] = 0; gtf[47] = 1;                         // numChunks = 1
        gtf[49] = (byte)payload; gtf[51] = (byte)payload; // comp == decomp, uncompressed
        return gtf;
    }

    private static byte[] MakeEncryptedTex()
    {
        // TEX layout: seek to 4, padding ushort at 4..5, numChunks at 6..7, chunk table at 8.
        byte[] tex = new byte[Math.Max(44, 8 + 4 + 16)];
        "TEX"u8.CopyTo(tex);
        tex[3] = (byte)'e'; // encrypted method byte
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(8), 16);  // comp
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(10), 32); // decomp (> comp)
        return tex;
    }

    private static byte[] MakeOversizedTex()
    {
        // A "TEX " header whose chunk table declares 1024 chunks of 65535 bytes each:
        // ~67 MB decompressed, well over the 32 MB safety limit.
        byte[] tex = new byte[8 + 1024 * 4];
        "TEX "u8.CopyTo(tex);
        BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(6), 1024); // numChunks (big-endian)
        for (int c = 0; c < 1024; c++)
        {
            int off = 8 + c * 4;
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(off, 2), 65535);     // comp
            BinaryPrimitives.WriteUInt16BigEndian(tex.AsSpan(off + 2, 2), 65535); // decomp
        }
        return tex;
    }

    private static byte[] MakeJpegPayload()
    {
        byte[] jpeg = new byte[64];
        jpeg[0] = 0xFF; jpeg[1] = 0xD8; // JPEG magic - detected as a texture candidate
        return jpeg;
    }

    private static byte[] MakePngPayload()
    {
        byte[] png = new byte[64];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(png);
        return png;
    }

    private static (SortedDictionary<string, byte[]> resources, byte[] sltHash) MakeArchiveResources(params byte[][] payloads)
    {
        byte[] slt = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 };
        byte[] sltHash = SHA1.HashData(slt);

        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Convert.ToHexStringLower(sltHash)] = slt
        };
        foreach (var payload in payloads)
        {
            string hash = Convert.ToHexStringLower(SHA1.HashData(payload));
            resources[hash] = payload; // payloads are distinct here, so hashes cannot collide
        }
        return (resources, sltHash);
    }

    [Fact]
    public async Task LoadTexturesAsync_CorruptEntriesAmongValidOnes_LoadsValidTexturesWithoutAlert()
    {
        var (resources, sltHash) = MakeArchiveResources(MakeValidGtf(), MakeEncryptedTex(), MakeOversizedTex());

        string bkpDir = Path.Combine(_tempDir, "backup");
        Directory.CreateDirectory(bkpDir);
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, sltHash, resources, bkpDir, isPs4: false);

        // Encrypted ("TEXe") and oversized TEX payloads would have thrown under the
        // old decoder; the stub throws on everything starting with "TEX".
        var viewService = new TextureStubViewService { ThrowOnPrefix = "TEX"u8.ToArray() };
        var vm = new TextureViewerDialogViewModel(viewService, bkpDir, "Test Level");

        await vm.LoadTask;

        // No error alert: per-item failures must not abort the load or surface an alert.
        Assert.Empty(viewService.Alerts);
        Assert.False(vm.IsLoading);

        // The valid GTF still loads; both corrupt TEX entries are skipped.
        // The stub always reports 16x16, so the entry is identified by the GTF hash.
        Assert.Single(vm.Textures);
        Assert.Equal(Convert.ToHexStringLower(SHA1.HashData(MakeValidGtf())), vm.Textures[0].Hash);
        Assert.Equal($"Found {vm.Textures.Count} images in archive.", vm.StatusText);
    }

    [Fact]
    public async Task LoadTexturesAsync_DecodeThrowsForOneEntry_OtherTexturesStillLoad()
    {
        var (resources, sltHash) = MakeArchiveResources(MakePngPayload(), MakeJpegPayload());

        string bkpDir = Path.Combine(_tempDir, "backup2");
        Directory.CreateDirectory(bkpDir);
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, sltHash, resources, bkpDir, isPs4: false);

        // The stub throws only for the JPEG-magic payload; the PNG still decodes.
        var viewService = new TextureStubViewService { ThrowOnPrefix = new byte[] { 0xFF, 0xD8 } };
        var vm = new TextureViewerDialogViewModel(viewService, bkpDir, "Test Level");

        await vm.LoadTask;

        Assert.Empty(viewService.Alerts);
        Assert.False(vm.IsLoading);
        Assert.Single(vm.Textures);
        Assert.Equal($"Found {vm.Textures.Count} images in archive.", vm.StatusText);
    }
}