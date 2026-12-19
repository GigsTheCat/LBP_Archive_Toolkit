using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.Utils;
using LbpArchiveToolkit.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

/// <summary>
/// Unit tests for the async Delete/Move commands of BackupManagerWindowViewModel (file I/O
/// offloaded off the UI thread, busy-guards, path-traversal protection, SavedLevels cleanup)
/// and regression tests for the shared "cancel-on-replace, dispose-in-finally" CTS lifecycle
/// used by the child window ViewModels (no ObjectDisposedException on rapid selection switches,
/// Cleanup(), or Cleanup during an in-flight import).
/// </summary>
// Mutates the global ConfigManager.BackupDirectory and the *Manager state, so this class shares
// the non-parallel "ConfigManager" collection with the other config-touching tests.
[Collection("ConfigManager")]
public class BackupManagerAndChildCtsTests : IDisposable
{
    private readonly string _origBackupDir = ConfigManager.BackupDirectory;
    private readonly List<string> _origSavedLevels = new(SavedLevelsManager.SavedLevels);
    private readonly List<LevelItem> _origHeartedLevels = new(HeartedLevelsManager.HeartedLevels);
    private readonly List<UserItem> _origHeartedCreators = new(HeartedCreatorsManager.HeartedCreators);
    private readonly List<Playlist> _origPlaylists = new(PlaylistsManager.Playlists);
    private readonly string _tempDir;
    private readonly long _origLogLength = File.Exists(AppDataDebugLogPath) ? new FileInfo(AppDataDebugLogPath).Length : 0;

    private static string AppDataDebugLogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "LbpArchiveToolkit", "debug_log.txt");

    public BackupManagerAndChildCtsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_BackupMgrTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        // Keep savedlevels.json / playlists.json writes inside the temp dir instead of real AppData.
        JsonFileHelper.BaseFolderOverride = _tempDir;
    }

    public void Dispose()
    {
        JsonFileHelper.BaseFolderOverride = null;
        ConfigManager.BackupDirectory = _origBackupDir;

        SavedLevelsManager.SavedLevels.Clear();
        SavedLevelsManager.SavedLevels.AddRange(_origSavedLevels);
        HeartedLevelsManager.HeartedLevels.Clear();
        HeartedLevelsManager.HeartedLevels.AddRange(_origHeartedLevels);
        HeartedCreatorsManager.HeartedCreators.Clear();
        HeartedCreatorsManager.HeartedCreators.AddRange(_origHeartedCreators);
        PlaylistsManager.Playlists.Clear();
        PlaylistsManager.Playlists.AddRange(_origPlaylists);

        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    // --------------------------------------------------------------- helpers

    private static IEnumerable<string> BackupFolderNames(string dir) =>
        Directory.EnumerateDirectories(dir).Select(d => Path.GetFileName(d)!);

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Condition was not met within the timeout.");
            await Task.Delay(25);
        }
    }

    private async Task<BackupManagerWindowViewModel> CreateLoadedBackupManagerAsync(string backupRoot, IViewService? viewService = null)
    {
        ConfigManager.BackupDirectory = backupRoot;
        var vm = new BackupManagerWindowViewModel(viewService ?? new StubViewService());
        await WaitUntilAsync(() => !vm.StatusText.StartsWith("Scanning", StringComparison.Ordinal));
        return vm;
    }

    /// <summary>Creates a backup folder whose name ends with an 8-hex-digit level id.</summary>
    private static string CreateBackupFolder(string root, int index, long levelId)
    {
        string folderName = $"ADVLBP-00000{index}_{levelId:X8}";
        string path = Path.Combine(root, folderName);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "payload.txt"), "payload-" + index);
        Directory.CreateDirectory(Path.Combine(path, "nested", "deep"));
        File.WriteAllText(Path.Combine(path, "nested", "deep", "inner.txt"), "inner");
        return path;
    }

    // --------------------------------------------------------- DeleteCommand

    [Fact]
    public async Task DeleteCommand_DeletesFoldersAsync_OffUiThread_UpdatesListAndSavedLevels()
    {
        string root = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(root);

        string path1 = CreateBackupFolder(root, 1, 0x00AA);
        CreateBackupFolder(root, 2, 0x00BB);

        // A folder outside the configured backup root: the path-traversal guard must refuse it.
        string pathOutside = Path.Combine(_tempDir, "outside", "ADVLBP-000003_000CCC");

        SavedLevelsManager.SavedLevels.Clear();
        SavedLevelsManager.Add("170"); // 0x00AA
        SavedLevelsManager.Add("187"); // 0x00BB (stays: still present in the list)

        var viewService = new StubViewService();
        var vm = await CreateLoadedBackupManagerAsync(root, viewService);

        var backup1 = Assert.Single(vm.BackupList, b => string.Equals(b.FullPath, path1, StringComparison.OrdinalIgnoreCase));
        var outsideItem = new BackupItemViewModel
        {
            FolderName = Path.GetFileName(pathOutside),
            FullPath = pathOutside
        };
        var items = new List<BackupItemViewModel> { backup1, outsideItem };

        var deleteCmd = (AsyncRelayCommand)vm.DeleteCommand;
        Assert.True(deleteCmd.CanExecute(items));

        // ExecuteAsync runs synchronously until the first await inside (the offloaded Task.Run),
        // so the busy guards are observable deterministically right after this call.
        Task delete = deleteCmd.ExecuteAsync(items);
        Assert.False(deleteCmd.CanExecute(items));
        Assert.False(vm.MoveCommand.CanExecute(items));
        Assert.False(vm.EditCommand.CanExecute(items));
        Assert.False(vm.ChangeDirCommand.CanExecute(null));

        await delete;

        // The in-root backup was deleted off the UI thread; the traversal trap was refused.
        Assert.False(Directory.Exists(path1));
        Assert.DoesNotContain(backup1, vm.BackupList);
        Assert.DoesNotContain(vm.BackupList, item => item.FullPath == outsideItem.FullPath);
        Assert.Contains(viewService.Alerts, a => a.Contains("Path traversal"));
        Assert.Equal("Deleted 1 backup(s).", vm.StatusText);
        Assert.True(deleteCmd.CanExecute(items));

        // Orphaned saved id was pruned while the unrelated one remains.
        Assert.DoesNotContain("170", SavedLevelsManager.SavedLevels);
        Assert.Contains("187", SavedLevelsManager.SavedLevels);

        vm.Cleanup();
    }

    [Fact]
    public async Task DeleteCommand_DeclinedConfirmation_LeavesEverythingIntact()
    {
        string root = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(root);
        CreateBackupFolder(root, 1, 0x00AA);

        var viewService = new StubViewService { ConfirmResult = false };
        var vm = await CreateLoadedBackupManagerAsync(root, viewService);

        var items = vm.BackupList.ToList();
        await ((AsyncRelayCommand)vm.DeleteCommand).ExecuteAsync(items);

        Assert.Single(vm.BackupList);
        Assert.Single(Directory.EnumerateDirectories(root));
        Assert.Empty(viewService.Alerts);

        vm.Cleanup();
    }

    // ---------------------------------------------------------- MoveCommand

    [Fact]
    public async Task MoveCommand_MovesFoldersAsync_UpdatesListAndSavedLevelsAndSkipsExisting()
    {
        string root = Path.Combine(_tempDir, "backups");
        string dest = Path.Combine(_tempDir, "preexisting");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(dest);

        string path1 = CreateBackupFolder(root, 1, 0x00AA);
        string path2 = CreateBackupFolder(root, 2, 0x00BB);
        // Destination already contains a folder with backup 2's name -> must be skipped.
        string clashDir = Path.Combine(dest, Path.GetFileName(path2));
        Directory.CreateDirectory(clashDir);
        File.WriteAllText(Path.Combine(clashDir, "keep-me.txt"), "do not touch");

        SavedLevelsManager.SavedLevels.Clear();
        SavedLevelsManager.Add("170"); // 0x00AA (moved -> orphaned)
        SavedLevelsManager.Add("187"); // 0x00BB (skipped -> still present)

        var viewService = new StubViewService { OpenFolderDialogResult = dest };
        var vm = await CreateLoadedBackupManagerAsync(root, viewService);

        var backup1 = Assert.Single(vm.BackupList, b => string.Equals(b.FullPath, path1, StringComparison.OrdinalIgnoreCase));
        var backup2 = Assert.Single(vm.BackupList, b => string.Equals(b.FullPath, path2, StringComparison.OrdinalIgnoreCase));
        var items = new List<BackupItemViewModel> { backup1, backup2 };

        var moveCmd = (AsyncRelayCommand)vm.MoveCommand;
        Assert.True(moveCmd.CanExecute(items));

        // Busy guards are observable deterministically after the synchronous run-up to the offloaded Task.Run.
        Task move = moveCmd.ExecuteAsync(items);
        Assert.False(moveCmd.CanExecute(items));
        Assert.False(vm.DeleteCommand.CanExecute(items));
        Assert.False(vm.EditCommand.CanExecute(items));
        Assert.False(vm.ChangeDirCommand.CanExecute(null));

        await move;

        // The first backup moved with its full subtree; the clashing one stayed untouched at the source.
        Assert.False(Directory.Exists(path1));
        string movedFolder = Path.Combine(dest, Path.GetFileName(path1));
        Assert.True(File.Exists(Path.Combine(movedFolder, "payload.txt")));
        Assert.True(File.Exists(Path.Combine(movedFolder, "nested", "deep", "inner.txt")));
        Assert.True(Directory.Exists(path2));
        Assert.True(File.Exists(Path.Combine(clashDir, "keep-me.txt")));

        Assert.DoesNotContain(backup1, vm.BackupList);
        Assert.Contains(backup2, vm.BackupList);
        Assert.Contains(viewService.Alerts, a => a.Contains("already contains"));
        Assert.Contains(viewService.Alerts, a => a.Contains("Move Successful"));
        Assert.Equal("Moved 1 backup(s).", vm.StatusText);
        Assert.True(moveCmd.CanExecute(items));

        // Orphaned saved id of the moved backup is pruned; the skipped one remains.
        Assert.DoesNotContain("170", SavedLevelsManager.SavedLevels);
        Assert.Contains("187", SavedLevelsManager.SavedLevels);

        vm.Cleanup();
    }

    [Fact]
    public async Task MoveCommand_SecondInvocationWhileBusy_IsIgnored()
    {
        string root = Path.Combine(_tempDir, "backups");
        string dest = Path.Combine(_tempDir, "moved");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(dest);
        CreateBackupFolder(root, 1, 0x00AA);

        var viewService = new StubViewService { OpenFolderDialogResult = dest };
        var vm = await CreateLoadedBackupManagerAsync(root, viewService);
        var items = vm.BackupList.ToList();

        var moveCmd = (AsyncRelayCommand)vm.MoveCommand;
        Task first = moveCmd.ExecuteAsync(items);

        // A second invocation while the first is in flight must be a no-op (CanExecute=false).
        await moveCmd.ExecuteAsync(items);
        Assert.Equal(1, viewService.OpenFolderDialogCount); // the no-op never reopened the dialog

        await first;
        Assert.Single(BackupFolderNames(dest));
        Assert.True(moveCmd.CanExecute(items));
        Assert.Empty(vm.BackupList);

        vm.Cleanup();
    }

    [Fact]
    public async Task MoveCommand_IntoSubfolderOfSource_IsRejectedWithoutCorrupting()
    {
        string root = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(root);
        string path1 = CreateBackupFolder(root, 1, 0x00AA);

        // Destination is the source itself: destPath would land inside the folder being moved.
        var viewService = new StubViewService { OpenFolderDialogResult = path1 };
        var vm = await CreateLoadedBackupManagerAsync(root, viewService);
        var items = vm.BackupList.ToList();

        await ((AsyncRelayCommand)vm.MoveCommand).ExecuteAsync(items);

        // The self/subdirectory guard rejects the move with an error alert instead of
        // recursing or deleting the source; the backup stays intact and listed.
        Assert.Contains(viewService.Alerts, a => a.Contains("into itself or one of its subdirectories"));
        Assert.DoesNotContain(viewService.Alerts, a => a.Contains("Move Successful"));
        Assert.True(Directory.Exists(path1));
        Assert.True(File.Exists(Path.Combine(path1, "payload.txt")));
        Assert.True(File.Exists(Path.Combine(path1, "nested", "deep", "inner.txt")));
        Assert.Single(vm.BackupList, b => string.Equals(b.FullPath, path1, StringComparison.OrdinalIgnoreCase));

        vm.Cleanup();
    }

    [Fact]
    public async Task ChangeDirCommand_WhileBusy_IsIgnoredAndReEnabledAfterScan()
    {
        string root = Path.Combine(_tempDir, "backups");
        string dest = Path.Combine(_tempDir, "moved");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(dest);
        CreateBackupFolder(root, 1, 0x00AA);

        var viewService = new StubViewService { OpenFolderDialogResult = dest };
        var vm = await CreateLoadedBackupManagerAsync(root, viewService);

        // After the initial load completes the command is usable again.
        Assert.True(vm.ChangeDirCommand.CanExecute(null));

        var items = vm.BackupList.ToList();
        Task move = ((AsyncRelayCommand)vm.MoveCommand).ExecuteAsync(items);

        // During the move (backup list scan/rebuild window) ChangeDir is disabled and its
        // execution is a no-op — the folder dialog never opens.
        Assert.False(vm.ChangeDirCommand.CanExecute(null));
        vm.ChangeDirCommand.Execute(null);
        Assert.Equal(1, viewService.OpenFolderDialogCount); // only the move's own dialog
        Assert.Equal(ConfigManager.BackupDirectory, root);  // directory was not swapped mid-scan

        await move;

        Assert.True(vm.ChangeDirCommand.CanExecute(null));
        vm.Cleanup();
    }

    // --------------------------------------- MoveDirectoryRobust cross-volume transaction

    [Fact]
    public void MoveDirectoryRobust_CrossVolumeCopyFailure_LeavesSourceIntactAndNoPartialDest()
    {
        string root = Path.Combine(_tempDir, "backups");
        string destRoot = Path.Combine(_tempDir, "dest");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(destRoot);
        string source = CreateBackupFolder(root, 1, 0x00DD);
        string dest = Path.Combine(destRoot, "ADVLBP-000009_000DDD");

        // Copy fails partway through (simulated disk-full/locked-file style failure after some
        // files were already copied into the staging folder).
        var vm = new BackupManagerWindowViewModel(new StubViewService());
        vm.copyDirectory = (src, dst) =>
        {
            Directory.CreateDirectory(dst);
            File.Copy(Path.Combine(src, "payload.txt"), Path.Combine(dst, "payload.txt"));
            throw new IOException("simulated copy failure");
        };

        Assert.Throws<IOException>(() => vm.CopyMoveAcrossVolumes(source, dest));

        // No half-copied folder at the destination and no staging leftovers on the drive.
        Assert.False(Directory.Exists(dest));
        Assert.Empty(Directory.GetDirectories(destRoot));
        Assert.Empty(Directory.GetFiles(destRoot));
        // The source is untouched and the move is reported as an error (re-thrown).
        Assert.True(File.Exists(Path.Combine(source, "payload.txt")));
        Assert.True(File.Exists(Path.Combine(source, "nested", "deep", "inner.txt")));

        vm.Cleanup();
    }

    [Fact]
    public void MoveDirectoryRobust_CrossVolumeSuccess_CopiesThenDeletesSource()
    {
        string root = Path.Combine(_tempDir, "backups");
        string destRoot = Path.Combine(_tempDir, "dest2");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(destRoot);
        string source = CreateBackupFolder(root, 1, 0x00EE);
        string dest = Path.Combine(destRoot, "ADVLBP-000009_000EEE");

        var vm = new BackupManagerWindowViewModel(new StubViewService());
        vm.CopyMoveAcrossVolumes(source, dest);

        Assert.False(Directory.Exists(source));
        Assert.True(File.Exists(Path.Combine(dest, "payload.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "nested", "deep", "inner.txt")));
        Assert.Empty(Directory.GetDirectories(destRoot, ".tmp_move_*"));

        vm.Cleanup();
    }

    // ------------------------------------------------- CTS lifecycle tests

    private static LevelItem CreateLevel(long id, string iconHash) => new()
    {
        Id = id,
        LevelName = $"Level {id}",
        Creator = "TestCreator",
        Game = "LBP1",
        Hash = $"0123456789abcdef0123456789abcdef012345{id % 10}",
        Description = "Cached description",
        IconHash = iconHash
    };

    [Fact]
    public async Task HeartedLevelsViewModel_RapidSelectionSwitchesAndCleanup_DoNotThrowObjectDisposed()
    {
        const string iconHash = "0123456789abcdef0123456789abcdef01234567";

        HeartedLevelsManager.HeartedLevels.Clear();
        HeartedLevelsManager.HeartedLevels.Add(CreateLevel(1, iconHash));

        using var handler = new DelayedStubHandler(iconHash, TimeSpan.FromMilliseconds(60));
        var viewService = new StubViewService { HttpClientOverride = new HttpClient(handler) };
        var vm = new HeartedLevelsWindowViewModel(viewService);

        // Supersede the constructor's icon fetch, then churn selections and clean up mid-flight.
        for (int i = 0; i < 5; i++)
        {
            vm.SelectedLevel = null;
            vm.SelectedLevel = vm.HeartedList[0];
        }
        vm.Cleanup(); // cancel-only; the in-flight icon operation owns its CTS dispose
        await Task.Delay(150); // let the superseded icon operations fully unwind

        handler.AwaitInFlightRequests();
        vm.Cleanup(); // repeat cleanup after unwinding must not throw

        Assert.DoesNotContain(viewService.Alerts, a => a.Contains("ObjectDisposedException"));
        AssertNoNewObjectDisposedLogs();
    }

    [Fact]
    public async Task HeartedCreatorsViewModel_RapidSelectionSwitchesAndCleanup_DoNotThrowObjectDisposed()
    {
        const string iconHash = "abcdef0123456789abcdef0123456789abcdef01";

        HeartedCreatorsManager.HeartedCreators.Clear();
        HeartedCreatorsManager.HeartedCreators.Add(new UserItem
        {
            NpHandle = "TestCreator",
            IconHash = iconHash,
        });

        using var handler = new DelayedStubHandler(iconHash, TimeSpan.FromMilliseconds(60));
        var viewService = new StubViewService { HttpClientOverride = new HttpClient(handler) };
        var vm = new HeartedCreatorsWindowViewModel(viewService);

        for (int i = 0; i < 5; i++)
        {
            vm.SelectedUser = null;
            vm.SelectedUser = vm.HeartedList[0];
        }
        vm.Cleanup();
        await Task.Delay(150);

        handler.AwaitInFlightRequests();
        vm.Cleanup();

        Assert.DoesNotContain(viewService.Alerts, a => a.Contains("ObjectDisposedException"));
        AssertNoNewObjectDisposedLogs();
    }

    [Fact]
    public async Task PlaylistsViewModel_RapidIconSwitchesAndCleanup_DoNotThrowObjectDisposed()
    {
        const string iconHash = "0123456789abcdef0123456789abcdef01234599";

        var playlist = new Playlist { Id = "p1", Name = "Cts Test" };
        playlist.Levels.Add(CreateLevel(9, iconHash));
        PlaylistsManager.Playlists.Clear();
        PlaylistsManager.Playlists.Add(playlist);

        using var handler = new DelayedStubHandler(iconHash, TimeSpan.FromMilliseconds(60));
        var viewService = new StubViewService { HttpClientOverride = new HttpClient(handler) };
        // The constructor loads the playlist, selects it and its only level, starting an icon fetch.
        var vm = new PlaylistsWindowViewModel(viewService);

        for (int i = 0; i < 5; i++)
        {
            vm.SelectedLevel = null;
            vm.SelectedLevel = playlist.Levels[0];
        }
        vm.Cleanup();
        await Task.Delay(150);

        handler.AwaitInFlightRequests();
        vm.Cleanup();

        Assert.DoesNotContain(viewService.Alerts, a => a.Contains("ObjectDisposedException"));
        AssertNoNewObjectDisposedLogs();
    }

    private static string BuildShareCode(string name, long[] ids)
    {
        using var ms = new MemoryStream();
        using (var brotli = new BrotliStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var writer = new BinaryWriter(brotli, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((byte)1); // version
            writer.Write(name);
            writer.Write(ids.Length);
            foreach (long id in ids) writer.Write7BitEncodedInt64(id);
        }
        return Convert.ToBase64String(ms.ToArray());
    }

    [Fact]
    public async Task PlaylistsViewModel_CleanupDuringInFlightImport_DoesNotThrowObjectDisposed()
    {
        string dbDir = Path.Combine(_tempDir, "import_db");
        Directory.CreateDirectory(dbDir);
        string dbPath = Path.Combine(dbDir, "import.db");
        CreateImportDatabase(dbPath);

        string shareCode = BuildShareCode("Imported", new[] { 42L, 43L });

        using var db = new DatabaseService(dbPath);
        var viewService = new StubViewService
        {
            DatabaseServiceOverride = db,
            ImportCode = shareCode
        };
        var vm = new PlaylistsWindowViewModel(viewService);

        var importCmd = (AsyncRelayCommand)vm.ImportCommand;
        // ExecuteAsync suspends inside the DB fetch; cleanup lands while the import CTS is live
        // and its token is still registered with the in-flight database work.
        Task import = importCmd.ExecuteAsync(null);
        vm.Cleanup();
        await import;

        // A subsequent import after cleanup takes the cancelled/no-op path without throwing.
        await importCmd.ExecuteAsync(null);

        Assert.DoesNotContain(viewService.Alerts, a => a.Contains("ObjectDisposedException"));
        AssertNoNewObjectDisposedLogs();
    }

    [Fact]
    public async Task PlaylistsViewModel_ImportWithSurroundingWhitespace_Succeeds()
    {
        string dbDir = Path.Combine(_tempDir, "import_ws_db");
        Directory.CreateDirectory(dbDir);
        string dbPath = Path.Combine(dbDir, "import.db");
        CreateImportDatabase(dbPath);

        // Mimic ExecuteExport: url-safe base64 with padding trimmed, "LBP-" prefix.
        string payload = BuildShareCode("Imported", new[] { 42L })
            .Replace("+", "-").Replace("/", "_").TrimEnd('=');
        // Copied codes often pick up leading/trailing spaces and newlines from the clipboard source.
        string shareCode = "  LBP-" + payload + " \r\n";

        using var db = new DatabaseService(dbPath);
        var viewService = new StubViewService
        {
            DatabaseServiceOverride = db,
            ImportCode = shareCode
        };
        var vm = new PlaylistsWindowViewModel(viewService);

        await ((AsyncRelayCommand)vm.ImportCommand).ExecuteAsync(null);

        Assert.Contains(viewService.Alerts, a => a.Contains("Success"));
        Assert.DoesNotContain(viewService.Alerts, a => a.Contains("Error"));
        Assert.Equal("Imported", vm.SelectedPlaylist?.Name);
        Assert.Equal(42L, Assert.Single(vm.SelectedPlaylist!.Levels).Id);

        vm.Cleanup();
    }

    private static void CreateImportDatabase(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE slot (
                id INTEGER PRIMARY KEY, npHandle TEXT, name TEXT, gameVersion INTEGER, timestamp INTEGER,
                description TEXT, playCount INTEGER, completionCount INTEGER, heartCount INTEGER, yayCount INTEGER,
                genre INTEGER, rootLevel TEXT, icon TEXT, mmpick INTEGER, initiallyLocked INTEGER,
                isSubLevel INTEGER, shareable INTEGER, authorLabels BLOB, labels BLOB, tags BLOB
            );
            INSERT INTO slot (id, npHandle, name, gameVersion, timestamp, description, icon, mmpick, initiallyLocked, isSubLevel, shareable)
            VALUES (42, 'ImportCreator', 'Imported Level 42', 1, 1700000000, 'Imported level', '', 0, 0, 0, 1);
            """;
        cmd.ExecuteNonQuery();
    }

    private void AssertNoNewObjectDisposedLogs()
    {
        if (!File.Exists(AppDataDebugLogPath)) return;

        using var fs = new FileStream(AppDataDebugLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length <= _origLogLength) return;
        fs.Seek(_origLogLength, SeekOrigin.Begin);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        string newContent = reader.ReadToEnd();
        Assert.DoesNotContain("ObjectDisposedException", newContent);
    }

    // ------------------------------------------------------- Edit icon path

    /// <summary>Creates a small valid PNG on disk and returns its path.</summary>
    private string CreateTempPngFile(string name)
    {
        byte[] bgra = new byte[16 * 4];
        Array.Fill(bgra, (byte)0xFF);
        string pngPath = Path.Combine(_tempDir, name);
        File.WriteAllBytes(pngPath, TextureDecoder.EncodeBgraToPng(bgra, 2, 2));
        return pngPath;
    }

    private static byte[] BuildSlotList(string npHandle, string name, string desc)
    {
        var info = new SlotInfo
        {
            NpHandle = npHandle,
            Name = name,
            Description = desc,
            RootLevelHash = Convert.ToHexStringLower(SHA1.HashData("root"u8)),
            GameVersion = 3,
            InitiallyLocked = false,
            IsSubLevel = false,
            Shareable = true
        };
        return SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, info);
    }

    [Fact]
    public async Task EditCommand_Ps3BackupWithoutIcon_ParsesRootIconPathAndRefreshesAfterEdit()
    {
        string root = Path.Combine(_tempDir, "icon_backups");
        string backupPath = Path.Combine(root, "BCES01663LEVEL00000042");
        Directory.CreateDirectory(backupPath);

        byte[] slt = BuildSlotList("IconAuthor", "Before Edit", "Old Desc");
        byte[] sltHash = SHA1.HashData(slt);
        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Convert.ToHexStringLower(sltHash)] = slt
        };
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, sltHash, resources, backupPath, isPs4: false);
        byte[] sfo = Ps3SaveFormatter.MakeSfo("Before Edit", Path.GetFileName(backupPath), "IconAuthor", "Old Desc", 3);
        File.WriteAllBytes(Path.Combine(backupPath, "PARAM.SFO"), sfo);
        // No ICON0.PNG and no sce_sys\icon0.png: this is the regression scenario.

        string newIconPath = CreateTempPngFile("new_icon.png");
        var viewService = new StubViewService
        {
            EditDialogSuccess = true,
            EditDialogNewName = "Before Edit",
            EditDialogNewDesc = "Old Desc",
            EditDialogNewIconPath = newIconPath,
            EditDialogNewLocked = false,
            EditDialogNewSubLevel = false,
            EditDialogNewShareable = true,
            CreateIconFromImageResult = File.ReadAllBytes(newIconPath),
            LoadImageMarker = new object()
        };

        var vm = await CreateLoadedBackupManagerAsync(root, viewService);
        var selected = Assert.Single(vm.BackupList);
        Assert.Equal(Path.Combine(backupPath, "ICON0.PNG"), selected.IconPath);

        var items = new List<BackupItemViewModel> { selected };
        var editCmd = (AsyncRelayCommand)vm.EditCommand;
        Assert.True(editCmd.CanExecute(items));
        await editCmd.ExecuteAsync(items);
        await WaitUntilAsync(() => vm.StatusText == "Level info updated successfully!");

        Assert.True(File.Exists(Path.Combine(backupPath, "ICON0.PNG")));
        Assert.False(File.Exists(Path.Combine(backupPath, "sce_sys", "icon0.png")));
        Assert.Equal(Path.Combine(backupPath, "ICON0.PNG"), selected.IconPath);
        Assert.Contains(Path.Combine(backupPath, "ICON0.PNG"), viewService.LoadImagePaths);
        Assert.NotNull(vm.IconSource);
        Assert.Equal("", vm.IconStatusText);

        // A second edit must pass the refreshed root icon path into the dialog. Use a fresh
        // temp PNG on disk so the assertion doesn't depend on the stub not reading the file.
        // (The first edit's cleanup deletes newIconPath from temp.)
        string secondIconPath = CreateTempPngFile("second_icon.png");
        viewService.EditDialogNewIconPath = secondIconPath;
        viewService.CreateIconFromImageResult = File.ReadAllBytes(secondIconPath);

        await editCmd.ExecuteAsync(items);
        await WaitUntilAsync(() => viewService.ShowEditInfoDialogCurrentIconPaths.Count >= 2);
        Assert.Equal(Path.Combine(backupPath, "ICON0.PNG"), viewService.ShowEditInfoDialogCurrentIconPaths[^1]);

        vm.Cleanup();
    }

    [Fact]
    public async Task SelectLockedSubLevelBackup_PopulatesSlotFlagsFromSaveArchive()
    {
        string root = Path.Combine(_tempDir, "slot_flag_backups");
        string backupPath = Path.Combine(root, "CUSA00063LEVEL00000042");
        string sceSysDir = Path.Combine(backupPath, "sce_sys");
        Directory.CreateDirectory(sceSysDir);

        var info = new SlotInfo
        {
            NpHandle = "SlotFlagAuthor",
            Name = "Flags Level",
            Description = "Flags Desc",
            RootLevelHash = Convert.ToHexStringLower(SHA1.HashData("root"u8)),
            GameVersion = 3,
            InitiallyLocked = true,
            IsSubLevel = true,
            Shareable = false
        };
        byte[] slt = SltbProcessor.MakeSlotList(LbpConstants.HEAD_LBP3_BASE, 0, 0, info);
        byte[] sltHash = SHA1.HashData(slt);
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_BASE, 0, 0, sltHash,
            new SortedDictionary<string, byte[]>(StringComparer.Ordinal) { [Convert.ToHexStringLower(sltHash)] = slt },
            backupPath, isPs4: true);
        File.WriteAllBytes(Path.Combine(sceSysDir, "param.sfo"),
            Ps4SaveFormatter.MakeSfo("Flags Level", Path.GetFileName(backupPath), "SlotFlagAuthor", "Flags Desc", "CUSA00063", 512));

        var vm = await CreateLoadedBackupManagerAsync(root);
        var selected = Assert.Single(vm.BackupList);

        // LoadBackupsAsync auto-selects the first backup, whose selection triggers the
        // ReadSltbOnly-based populate of the slot flags.
        await WaitUntilAsync(() => selected.IsLocked.HasValue);

        Assert.True(selected.IsLocked);
        Assert.True(selected.IsSubLevel);
        Assert.False(selected.IsShareable);
        Assert.True(vm.IsIconLockVisible);
        Assert.Equal(0.85, vm.IconScale);

        vm.Cleanup();
    }

    [Fact]
    public async Task ParseBackupFolder_Ps4Backup_ResolvesSceSysIconPath()
    {
        string root = Path.Combine(_tempDir, "icon_backups_ps4");
        string backupPath = Path.Combine(root, "CUSA00063LEVEL00000001");
        string sceSysDir = Path.Combine(backupPath, "sce_sys");
        Directory.CreateDirectory(sceSysDir);

        byte[] slt = BuildSlotList("IconAuthor", "Ps4 Level", "Desc");
        byte[] sltHash = SHA1.HashData(slt);
        var resources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Convert.ToHexStringLower(sltHash)] = slt
        };
        Far4Archive.MakeSaveArchive(LbpConstants.HEAD_LBP3_PS4_BASE, 0, 0, sltHash, resources, backupPath, isPs4: true);
        File.WriteAllBytes(Path.Combine(sceSysDir, "param.sfo"),
            Ps4SaveFormatter.MakeSfo("Ps4 Level", Path.GetFileName(backupPath), "IconAuthor", "Desc", "CUSA00063", 512));
        // No sce_sys\icon0.png: the resolved path must still point there for a PS4 backup.

        var vm = await CreateLoadedBackupManagerAsync(root);
        var selected = Assert.Single(vm.BackupList);
        Assert.Equal(Path.Combine(backupPath, "sce_sys", "icon0.png"), selected.IconPath);

        vm.Cleanup();
    }

    // ---------------------------------------------------------- test doubles

    /// <summary>
    /// HttpMessageHandler that stays in-flight on SendAsync for a fixed delay, honoring
    /// cancellation like a real network request, and tracks in-flight requests so tests can wait
    /// for superseded operations to fully unwind.
    /// </summary>
    private sealed class DelayedStubHandler : HttpMessageHandler
    {
        private readonly string _suffix;
        private readonly TimeSpan _delay;
        private int _inFlight;

        public DelayedStubHandler(string responseUrlSuffix, TimeSpan delay)
        {
            _suffix = responseUrlSuffix.ToLowerInvariant();
            _delay = delay;
        }

        public int InFlightCount => Volatile.Read(ref _inFlight);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.AbsolutePath.ToLowerInvariant() ?? "";
            if (url.Contains(_suffix))
            {
                Interlocked.Increment(ref _inFlight);
                try
                {
                    await Task.Delay(_delay, cancellationToken);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(Enumerable.Repeat((byte)7, 64).ToArray())
                    };
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new ByteArrayContent(Array.Empty<byte>())
            };
        }

        public void AwaitInFlightRequests()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref _inFlight) > 0)
            {
                Assert.True(sw.ElapsedMilliseconds < 5000, "In-flight HTTP requests did not unwind in time.");
                Thread.Sleep(10);
            }
        }
    }

    private sealed class StubViewService : IViewService
    {
        public bool ConfirmResult { get; set; } = true;
        public string? OpenFolderDialogResult { get; set; }
        public int OpenFolderDialogCount { get; private set; }
        public string ImportCode { get; set; } = "";
        public HttpClient? HttpClientOverride { get; set; }
        public DatabaseService? DatabaseServiceOverride { get; set; }
        public List<string> Alerts { get; } = new();
        private readonly object _alertLock = new();

        public bool HasContributorsTable => false;
        public bool HasObjectContributorsTable => false;
        public DatabaseService DatabaseService => DatabaseServiceOverride ?? throw new NotImplementedException();
        public HttpClient HttpClient => HttpClientOverride ?? SharedHttpClientProvider.Instance;
        public IReadOnlyDictionary<string, string> AvailableThemes => new Dictionary<string, string>();

        public void InitiateCreatorSearch(string npHandle) { }
        public void InitiateContributionsSearch(string npHandle) { }
        public void InitiateObjectsSearch(string npHandle) { }
        public Task InitiateBatchDownloadAsync(UserItem user) => Task.CompletedTask;
        public void ClearSavedLevels() { }

        public bool ShowInputDialog(string message, string title, string defaultText, out string inputText)
        {
            if (string.IsNullOrEmpty(ImportCode)) { inputText = ""; return false; }
            inputText = ImportCode;
            return true;
        }

        public bool ShowMissingDatabaseDialog() => false;
        public void ApplyTheme(string themeName) { }
        public bool ShowSettingsDialog() => false;
        public (AdvancedSearchCriteria Criteria, bool ShouldSearch)? ShowAdvancedSearchDialog(AdvancedSearchCriteria current, bool hasCommunityLabels, bool hasExtendedSlotProperties) => null;
        public void ShowToast(string message, string targetElementName) { }
        public void ShowContributorsDialog(List<string> contributors, List<string> objectContributors, List<(long id, string name)> objectOrigins, string levelCreator, Action<string> onCreatorClicked, Action<long> onLevelClicked) { }
        public void ShowObjectUsagesDialog(List<(long id, string name)> levels, string originLevelName, Action<long> onLevelClicked) { }
        public bool Confirm(string message, string title) => ConfirmResult;
        public bool ConfirmWithCheckbox(string message, string title, string checkboxText, out bool isChecked) { isChecked = false; return false; }

        public void Alert(string message, string title)
        {
            lock (_alertLock) { Alerts.Add($"{title}: {message}"); }
        }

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
        public string? ShowOpenFolderDialog(string title)
        {
            OpenFolderDialogCount++;
            return OpenFolderDialogResult;
        }
        public string? ShowImageCropDialog(string imagePath) => null;

        // ShowEditInfoDialog / LoadImage / CreateIconFromImage recording + configuration for edit-icon tests.
        public bool EditDialogSuccess { get; set; }
        public string EditDialogNewName { get; set; } = "";
        public string EditDialogNewDesc { get; set; } = "";
        public string? EditDialogNewIconPath { get; set; }
        public bool EditDialogNewLocked { get; set; }
        public bool EditDialogNewSubLevel { get; set; }
        public bool EditDialogNewShareable { get; set; } = true;
        public byte[] CreateIconFromImageResult { get; set; } = Array.Empty<byte>();
        public object? LoadImageMarker { get; set; }
        public List<string?> ShowEditInfoDialogCurrentIconPaths { get; } = new();
        public List<string?> LoadImagePaths { get; } = new();

        public (bool success, string newName, string newDesc, string? newIconPath, bool newLocked, bool newSubLevel, bool newShareable) ShowEditInfoDialog(string currentName, string currentDesc, string? currentIconPath, bool isLocked, bool isSubLevel, bool isShareable)
        {
            lock (_alertLock) { ShowEditInfoDialogCurrentIconPaths.Add(currentIconPath); }
            return (EditDialogSuccess, EditDialogNewName, EditDialogNewDesc, EditDialogNewIconPath, EditDialogNewLocked, EditDialogNewSubLevel, EditDialogNewShareable);
        }
        public void ShowTextureViewerDialog(string backupPath, string levelName) { }
        public void SetClipboardText(string text) { }
        public void SetClipboardImage(object image) { }
        public void OpenUrl(string url) { }
        public void OpenDirectory(string path) { }
        public object? LoadImage(string filePath)
        {
            lock (_alertLock) { LoadImagePaths.Add(filePath); }
            return LoadImageMarker;
        }
        public (object? Image, int Width, int Height) DecodeImage(byte[] data, int length = -1, bool scaleAndCenter = true)
        {
            // Minimal "valid" result so IconLoaderService treats the fetched bytes as a decoded image.
            return (new object(), 1, 1);
        }
        public Task<(UserItem? user, object? icon)> LoadCreatorPreviewAsync(string creatorName) => Task.FromResult<(UserItem?, object?)>((null, null));
        public byte[] CreateIconFromImage(string filePath) => CreateIconFromImageResult;
        public void SaveImageToFile(object image, string filePath) { }
        public void InvokeOnUIThread(Action action) => action();
        public Task InvokeOnUIThreadAsync(Action action) { action(); return Task.CompletedTask; }
    }
}