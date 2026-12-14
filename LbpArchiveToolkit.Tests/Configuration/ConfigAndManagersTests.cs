using System;
using System.Collections.Generic;
using System.IO;
using LbpArchiveToolkit.Configuration;
using Xunit;

namespace LbpArchiveToolkit.Tests.Configuration;

// Mutates global ConfigManager state, so it must not run in parallel with other
// tests that read or write ConfigManager properties (e.g. LoadDbIntoRam).
[Collection("ConfigManager")]
public class ConfigAndManagersTests : IDisposable
{
    private readonly string _tempAppData;

    public ConfigAndManagersTests()
    {
        _tempAppData = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_ConfigTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempAppData);

        ConfigManager.AppDataFolderOverride = _tempAppData;
        JsonFileHelper.BaseFolderOverride = _tempAppData;
    }

    public void Dispose()
    {
        ConfigManager.AppDataFolderOverride = null;
        JsonFileHelper.BaseFolderOverride = null;
        SavedLevelsManager.SavedLevels.Clear();

        try
        {
            if (Directory.Exists(_tempAppData))
                Directory.Delete(_tempAppData, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void LoadConfig_PartialJsonPreservesNumericAndWindowDefaults()
    {
        ConfigManager.MaxParallelDownloads = 10;
        ConfigManager.WindowWidth = 1250;
        ConfigManager.WindowHeight = 720;
        ConfigManager.DownloadServer = "zaprit";
        ConfigManager.EnableAutocomplete = true;

        // Partial config missing numeric/window keys + containing an out-of-range MaxParallelDownloads
        File.WriteAllText(Path.Combine(_tempAppData, "config.json"), """
            {
              "DatabasePath": "custom.db",
              "MaxParallelDownloads": 0,
              "WindowWidth": 0
            }
            """);

        ConfigManager.LoadConfig();

        Assert.Equal("custom.db", ConfigManager.DatabasePath);
        Assert.Equal(10, ConfigManager.MaxParallelDownloads);
        Assert.Equal(1250, ConfigManager.WindowWidth);
        Assert.Equal(720, ConfigManager.WindowHeight);
        Assert.True(ConfigManager.EnableAutocomplete);
    }

    [Fact]
    public void SavedLevelsManager_AddAndRemoveIds_UpdatesPersistedList()
    {
        SavedLevelsManager.SavedLevels = new List<string>();
        SavedLevelsManager.Add("101");
        SavedLevelsManager.Add("202");
        SavedLevelsManager.Add("303");
        SavedLevelsManager.Add("202"); // duplicate ignored

        Assert.Equal(3, SavedLevelsManager.SavedLevels.Count);

        SavedLevelsManager.RemoveIds(["101", "303", "999"]);

        Assert.Single(SavedLevelsManager.SavedLevels);
        Assert.True(SavedLevelsManager.Contains("202"));
        Assert.False(SavedLevelsManager.Contains("101"));

        SavedLevelsManager.Load(new List<string>());
        Assert.Single(SavedLevelsManager.SavedLevels);
        Assert.True(SavedLevelsManager.Contains("202"));
    }
}
