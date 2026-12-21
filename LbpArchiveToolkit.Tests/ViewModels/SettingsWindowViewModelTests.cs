using System.Collections.Generic;
using LbpArchiveToolkit.Configuration;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Xunit;
using LbpArchiveToolkit.Tests.TestHelpers;

namespace LbpArchiveToolkit.Tests.ViewModels;

// Reads global ConfigManager settings in its constructor, so it shares the non-parallel
// "ConfigManager" collection with other config-touching tests.
[Collection("ConfigManager")]
public class SettingsWindowViewModelTests
{
    private readonly bool _origForceLbp3;
    private readonly bool _origForceLbp3Ps4;

    public SettingsWindowViewModelTests()
    {
        _origForceLbp3 = ConfigManager.ForceLbp3Backups;
        _origForceLbp3Ps4 = ConfigManager.ForceLbp3Ps4Backups;
    }

    private static SettingsWindowViewModel CreateVm() => new(new TestViewService { AvailableThemes = new Dictionary<string, string> { ["DefaultTheme"] = "Default Theme" } });

    [Fact]
    public void ForceLbp3Backups_Toggle_ClearsForceLbp3Ps4Backups()
    {
        var vm = CreateVm();

        vm.ForceLbp3Ps4Backups = true;
        Assert.True(vm.ForceLbp3Ps4Backups);

        vm.ForceLbp3Backups = true;
        Assert.True(vm.ForceLbp3Backups);
        Assert.False(vm.ForceLbp3Ps4Backups);
    }

    [Fact]
    public void ForceLbp3Ps4Backups_Toggle_ClearsForceLbp3Backups()
    {
        var vm = CreateVm();

        vm.ForceLbp3Backups = true;
        Assert.True(vm.ForceLbp3Backups);

        vm.ForceLbp3Ps4Backups = true;
        Assert.True(vm.ForceLbp3Ps4Backups);
        Assert.False(vm.ForceLbp3Backups);
    }

    [Fact]
    public void LoadConfigToUI_BothFlagsTrueInConfig_NormalizesToPs4Only()
    {
        // Legacy config with both flags enabled: PS4 wins (matches SaveDataBuilder precedence).
        ConfigManager.ForceLbp3Backups = true;
        ConfigManager.ForceLbp3Ps4Backups = true;
        try
        {
            var vm = CreateVm();
            Assert.True(vm.ForceLbp3Ps4Backups);
            Assert.False(vm.ForceLbp3Backups);
        }
        finally
        {
            ConfigManager.ForceLbp3Backups = _origForceLbp3;
            ConfigManager.ForceLbp3Ps4Backups = _origForceLbp3Ps4;
        }
    }

}