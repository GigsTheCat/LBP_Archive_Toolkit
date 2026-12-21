using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.Services;
using LbpArchiveToolkit.ViewModels;
using Xunit;
using LbpArchiveToolkit.Tests.TestHelpers;

namespace LbpArchiveToolkit.Tests.ViewModels;

public class AdvancedSearchWindowViewModelTests
{
    private sealed class StubViewService : TestViewService
    {
        public int ConfirmCount { get; private set; }
        public string? OpenFileDialogResult { get; set; }

        public override bool Confirm(string message, string title)
        {
            ConfirmCount++;
            return false;
        }

        public override string? ShowOpenFileDialog(string filter, string title) => OpenFileDialogResult;
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    public void Apply_ClearedOrInvalidMaxClearPercentage_DefaultsTo100WithoutActiveFilters(string input)
    {
        var vm = new AdvancedSearchWindowViewModel(new AdvancedSearchCriteria(), hasCommunityLabels: false, hasExtendedSlotProperties: false, new StubViewService());

        vm.MaxClearPercentage = input;

        AdvancedSearchCriteria? captured = null;
        vm.RequestClose = (criteria, shouldSearch) => captured = criteria;
        vm.ApplyCommand.Execute(null);

        Assert.NotNull(captured);
        // Regression: int.TryParse failed silently, evaluating to 0 and enabling
        // a <= 0% clear filter instead of the non-restrictive default of 100.
        Assert.Equal(100, captured!.MaxClearPercentage);
        Assert.False(captured.HasActiveFilters);
    }

    [Fact]
    public void Apply_ValidMaxClearPercentage_IsPreserved()
    {
        var vm = new AdvancedSearchWindowViewModel(new AdvancedSearchCriteria(), hasCommunityLabels: false, hasExtendedSlotProperties: false, new StubViewService());

        vm.MaxClearPercentage = "80";

        AdvancedSearchCriteria? captured = null;
        vm.RequestClose = (criteria, shouldSearch) => captured = criteria;
        vm.ApplyCommand.Execute(null);

        Assert.NotNull(captured);
        Assert.Equal(80, captured!.MaxClearPercentage);
        Assert.True(captured.HasActiveFilters);
    }

    [Fact]
    public void LoadPreset_ExtendedSlotAndLabelFlags_ClampedWithoutRepeatedPrompts()
    {
        string presetPath = Path.Combine(Path.GetTempPath(), "LbpArchiveToolkit_PresetClamp_" + Guid.NewGuid().ToString("N") + ".lbppreset");
        try
        {
            var preset = new AdvancedSearchCriteria
            {
                RequireLocked = true,
                RequireSubLevel = true,
                RequireShareable = true,
                ExcludeLocked = true,
                ExcludeSubLevels = true,
                ExcludeShareable = true,
                LabelMatchMode = 0
            };
            var json = System.Text.Json.JsonSerializer.Serialize(preset,
                new System.Text.Json.JsonSerializerOptions { TypeInfoResolver = LbpArchiveToolkit.Configuration.ConfigManager.ConfigJsonContext.Default });
            File.WriteAllText(presetPath, json);

            var stub = new StubViewService { OpenFileDialogResult = presetPath };
            var vm = new AdvancedSearchWindowViewModel(new AdvancedSearchCriteria(), hasCommunityLabels: false, hasExtendedSlotProperties: false, stub);

            vm.LoadPresetCommand.Execute(null);

            // Every unsupported extended-slot flag is clamped off and LabelMatchMode falls
            // back to Author Only without any setter firing the "database outdated" prompt.
            Assert.False(vm.RequireLocked);
            Assert.False(vm.RequireSubLevel);
            Assert.False(vm.RequireShareable);
            Assert.False(vm.ExcludeLocked);
            Assert.False(vm.ExcludeSubLevels);
            Assert.False(vm.ExcludeShareable);
            Assert.Equal(1, vm.LabelMatchMode);
            Assert.Equal(0, stub.ConfirmCount);
        }
        finally
        {
            try { File.Delete(presetPath); } catch { }
        }
    }

    [Fact]
    public void Constructor_ExtendedSlotAndLabelFlags_ClampedWithoutRepeatedPrompts()
    {
        var criteria = new AdvancedSearchCriteria
        {
            RequireLocked = true,
            RequireSubLevel = true,
            RequireShareable = true,
            ExcludeLocked = true,
            ExcludeSubLevels = true,
            ExcludeShareable = true,
            LabelMatchMode = 0
        };

        var stub = new StubViewService();
        var vm = new AdvancedSearchWindowViewModel(criteria, hasCommunityLabels: false, hasExtendedSlotProperties: false, stub);

        Assert.False(vm.RequireLocked);
        Assert.False(vm.RequireSubLevel);
        Assert.False(vm.RequireShareable);
        Assert.False(vm.ExcludeLocked);
        Assert.False(vm.ExcludeSubLevels);
        Assert.False(vm.ExcludeShareable);
        Assert.Equal(1, vm.LabelMatchMode);
        Assert.Equal(0, stub.ConfirmCount);
    }
}