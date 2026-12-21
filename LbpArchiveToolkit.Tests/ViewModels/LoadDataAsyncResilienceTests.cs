using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;
using LbpArchiveToolkit.Tests.TestHelpers;

namespace LbpArchiveToolkit.Tests.ViewModels;

/// <summary>
/// Regression tests for LoadDataAsync resilience: a missing/unreadable backup directory or a
/// genre-load failure must not abort startup loading, and post-shutdown invocations must exit
/// cleanly without throwing or starting new load work.
/// </summary>
// Mutates the global ConfigManager.BackupDirectory/LastSearch and the *Manager state, so this
// class shares the non-parallel "ConfigManager" collection with the other config-touching tests.
[Collection("ConfigManager")]
public class LoadDataAsyncResilienceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _origBackupDir = ConfigManager.BackupDirectory;
    private readonly SearchState? _origLastSearch = ConfigManager.LastSearch;
    private readonly List<string> _origSavedLevels = new(SavedLevelsManager.SavedLevels);

    public LoadDataAsyncResilienceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_LoadDataTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        // Keep config.json / savedlevels.json writes inside the temp dir instead of real AppData.
        ConfigManager.AppDataFolderOverride = _tempDir;
        JsonFileHelper.BaseFolderOverride = _tempDir;
    }

    public void Dispose()
    {
        ConfigManager.AppDataFolderOverride = null;
        JsonFileHelper.BaseFolderOverride = null;
        ConfigManager.BackupDirectory = _origBackupDir;
        ConfigManager.LastSearch = _origLastSearch;

        SavedLevelsManager.SavedLevels.Clear();
        SavedLevelsManager.SavedLevels.AddRange(_origSavedLevels);

        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task LoadDataAsync_MissingBackupDirectory_DoesNotThrowAndStillRestoresGenres()
    {
        // Point the backup scan at a path that doesn't exist (the scan would previously abort on
        // DirectoryNotFoundException/UnauthorizedAccessException/IOException from Task.Run).
        ConfigManager.BackupDirectory = Path.Combine(_tempDir, "does_not_exist");

        using var vm = new MainWindowViewModel(new TestViewService { ConfirmResult = false }, Path.Combine(_tempDir, "unused.db"));

        await vm.LoadDataAsync(isStartup: false); // must complete without throwing

        // Genre population still happened even though the backup scan found nothing.
        Assert.True(vm.Genres.Count > 1, "Genres should have been restored from the database service.");
        Assert.Contains("All Genres", vm.Genres);
    }

    [Fact]
    public async Task LoadDataAsync_UnreadableBackupDirectory_DoesNotThrowAndStillRestoresGenres()
    {
        // A dangling NTFS junction: Directory.Exists returns true, but enumerating it throws
        // (IOException/DirectoryNotFoundException), so this exercises the ScanBackups catch block.
        var junction = Path.Combine(_tempDir, "dangling_junction");
        var missingTarget = Path.Combine(_tempDir, "no_such_target");
        int mklink = RunCmd($"mklink /J \"{junction}\" \"{missingTarget}\"");
        Assert.Equal(0, mklink); // mklink exit code; skips cleanly where junction creation is disallowed
        try
        {
            Assert.True(Directory.Exists(junction), "The junction should read as an existing directory.");
            ConfigManager.BackupDirectory = junction;

            using var vm = new MainWindowViewModel(new TestViewService { ConfirmResult = false }, Path.Combine(_tempDir, "unused.db"));

            var exception = await Record.ExceptionAsync(() => vm.LoadDataAsync(isStartup: false));

            Assert.Null(exception);
            Assert.True(vm.Genres.Count > 1, "Genres should still be restored despite the unreadable backup directory.");
        }
        finally
        {
            // rmdir removes the junction itself without touching the (non-existent) target.
            if (Directory.Exists(junction))
                RunCmd($"rmdir \"{junction}\"");
        }
    }

    [Theory]
    // AdvancedCriteria explicitly null in JSON (old config files / hand-edited configs)...
    [InlineData("""{"SearchText":"","LimitIndex":4,"AdvancedCriteria":null}""")]
    // ...and an AdvancedCriteria whose nested lists were null in JSON.
    [InlineData("""{"SearchText":"","LimitIndex":4,"AdvancedCriteria":{"RequiredLabels":null,"RequiredTags":null,"ExcludedLabels":null,"ExcludedTags":null}}""")]
    public async Task ApplySearchStateAsync_DeserializedWithNullMembers_CompletesWithoutThrowing(string json)
    {
        ConfigManager.BackupDirectory = Path.Combine(_tempDir, "does_not_exist");

        var options = new System.Text.Json.JsonSerializerOptions
        {
            TypeInfoResolver = ConfigManager.ConfigJsonContext.Default
        };
        var state = System.Text.Json.JsonSerializer.Deserialize<SearchState>(json, options);
        Assert.NotNull(state);

        using var vm = new MainWindowViewModel(new TestViewService { ConfirmResult = false }, Path.Combine(_tempDir, "unused.db"));

        // Previously state.AdvancedCriteria.HasActiveFilters (and the nested .Count reads)
        // threw NullReferenceException for these payloads.
        var exception = await Record.ExceptionAsync(() => vm.ApplySearchStateAsync(state!));

        Assert.Null(exception);
    }

    private static int RunCmd(string arguments)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c " + arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        proc!.WaitForExit();
        return proc.ExitCode;
    }

    [Fact]
    public async Task LoadDataAsync_AfterShutdown_ExitsCleanlyWithoutThrowing()
    {
        // A discoverable backup entry that would normally be merged into saved levels.
        var backupRoot = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(Path.Combine(backupRoot, "000000000000002A"));
        ConfigManager.BackupDirectory = backupRoot;
        ConfigManager.LastSearch = new SearchState { SearchText = "should not run", SearchTypeIndex = 4 };
        SavedLevelsManager.SavedLevels.Clear();

        using var vm = new MainWindowViewModel(new TestViewService { ConfirmResult = false }, Path.Combine(_tempDir, "unused.db"));

        // Teardown: mirrors MainWindow.OnClosing. Sets _isShuttingDown and cancels in-flight work.
        vm.SaveState(isShuttingDown: true);

        var exception = await Record.ExceptionAsync(() => vm.LoadDataAsync(isStartup: true));

        Assert.Null(exception);
        // Post-shutdown loads must not start new work: genres were not merged and the backup
        // entry was not added to the saved-levels list.
        Assert.Equal(new[] { "All Genres" }, vm.Genres);
        Assert.Empty(SavedLevelsManager.SavedLevels);
    }

}