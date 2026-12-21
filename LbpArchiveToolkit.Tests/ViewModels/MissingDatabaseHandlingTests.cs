using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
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
/// Regression test for the missing-database (dry.db) handling in SurpriseMeAsync: it must
/// share SearchAsync's behavior — invoke the missing-database dialog and report
/// "Search failed. Database missing." instead of falling into the generic
/// catch (Exception) and alerting "Database Error: Could not find 'dry.db'".
/// </summary>
// The tests mutate the global ConfigManager.DatabasePath, so join the non-parallel
// "ConfigManager" collection to avoid racing with other config-touching tests.
[Collection("ConfigManager")]
public class MissingDatabaseHandlingTests : IDisposable
{
    private readonly string _originalDatabasePath = ConfigManager.DatabasePath;
    private readonly List<UserItem> _originalHeartedCreators;
    private string _missingDbPath;

    public MissingDatabaseHandlingTests()
    {
        _originalHeartedCreators = new List<UserItem>(HeartedCreatorsManager.HeartedCreators);
        HeartedCreatorsManager.HeartedCreators.Clear();

        // A path guaranteed not to exist: no dry.db is ever created at this location.
        _missingDbPath = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_MissingDb_" + Guid.NewGuid().ToString("N") + ".db");
        ConfigManager.DatabasePath = _missingDbPath;
    }

    public void Dispose()
    {
        ConfigManager.DatabasePath = _originalDatabasePath;
        HeartedCreatorsManager.HeartedCreators.Clear();
        HeartedCreatorsManager.HeartedCreators.AddRange(_originalHeartedCreators);
        SqliteConnection.ClearAllPools();
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "Condition was not met within the timeout.");
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task SurpriseMe_WithMissingDatabase_ShowsDialogAndStatusInsteadOfErrorAlert()
    {
        var viewService = new StubViewService();
        using var vm = new MainWindowViewModel(viewService, _missingDbPath);

        vm.SearchText = "";
        vm.SearchTypeIndex = 0;

        await ((AsyncRelayCommand)vm.SurpriseMeCommand).ExecuteAsync(null);
        await WaitUntilAsync(() => !vm.IsSearching);

        Assert.Equal(1, viewService.MissingDatabaseDialogCalls);
        Assert.Equal("Search failed. Database missing.", vm.StatusText);
        Assert.DoesNotContain(viewService.Alerts, a => a.StartsWith("Error: Database Error"));
    }

    [Fact]
    public async Task Search_WithMissingDatabase_ShowsDialogAndStatusInsteadOfErrorAlert()
    {
        // Mirrors the SurpriseMe behavior so both entry points stay consistent.
        var viewService = new StubViewService();
        using var vm = new MainWindowViewModel(viewService, _missingDbPath);

        vm.SearchText = "Test";
        vm.SearchTypeIndex = 0;
        vm.LimitIndex = 0;

        await ((AsyncRelayCommand)vm.SearchCommand).ExecuteAsync(null);
        await WaitUntilAsync(() => !vm.IsSearching);

        Assert.Equal(1, viewService.MissingDatabaseDialogCalls);
        Assert.Equal("Search failed. Database missing.", vm.StatusText);
        Assert.DoesNotContain(viewService.Alerts, a => a.StartsWith("Error: Database Error"));
    }

    private sealed class StubViewService : TestViewService
    {
        public int MissingDatabaseDialogCalls { get; private set; }
        public int SettingsDialogCalls { get; private set; }

        public bool MissingDatabaseDialogResult { get; set; }
        public bool SettingsDialogResult { get; set; }

        public override bool ShowMissingDatabaseDialog()
        {
            MissingDatabaseDialogCalls++;
            return MissingDatabaseDialogResult;
        }

        public override bool ShowSettingsDialog()
        {
            SettingsDialogCalls++;
            return SettingsDialogResult;
        }
    }
}