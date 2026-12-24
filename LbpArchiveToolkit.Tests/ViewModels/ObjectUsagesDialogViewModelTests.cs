using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

public class ObjectUsagesDialogViewModelTests
{
    private static List<ObjectLineageItem> SampleLevels() => new()
    {
        new(1, "Alpha Adventure", "CreatorA", 5),
        new(2, "Beta World", "unknown", 3),
        new(3, "Gamma Gauntlet", "", 0),
    };

    private static ObjectUsagesDialogViewModel CreateVm(List<ObjectLineageItem>? levels = null, bool hasMoreThanLimit = false, string origin = "Origin Level")
        => new(null, levels ?? SampleLevels(), hasMoreThanLimit, origin, _ => { }, _ => { });

    [Fact]
    public void SummaryText_UsesSingularAndPluralCountWording()
    {
        Assert.Equal("Found 1 level using objects from this level (sorted by object count):",
            CreateVm(new() { new(1, "Only", "CreatorA", 1) }).SummaryText);
        Assert.Equal("Found 2 levels using objects from this level (sorted by object count):",
            CreateVm(new() { new(1, "A", "CreatorA", 1), new(2, "B", "CreatorB", 1) }).SummaryText);
    }

    [Fact]
    public void SummaryText_UsesLimitWordingAndEmptyMessage()
    {
        Assert.Equal("Showing the top 500 levels using objects from this level (sorted by object count):",
            CreateVm(SampleLevels(), hasMoreThanLimit: true).SummaryText);
        Assert.Equal("No levels were found using objects from this level.",
            CreateVm(new()).SummaryText);
    }

    [Theory]
    [InlineData("Origin Level")]
    [InlineData("")]
    [InlineData("   ")]
    public void Title_IsAlwaysObjectUsages_IgnoringOriginLevelName(string origin)
    {
        Assert.Equal("OBJECT USAGES", CreateVm(origin: origin).Title);
    }

    [Fact]
    public void KnownCreator_TreatsUnknownAndBlankAsUnknown()
    {
        Assert.True(new ObjectLineageItem(1, "A", "CreatorA", 1).HasKnownCreator);
        Assert.Equal("CreatorA", new ObjectLineageItem(1, "A", "CreatorA", 1).KnownCreator);
        Assert.False(new ObjectLineageItem(1, "A", "Unknown", 1).HasKnownCreator);
        Assert.Null(new ObjectLineageItem(1, "A", "unknown", 1).KnownCreator);
        Assert.False(new ObjectLineageItem(1, "A", " ", 1).HasKnownCreator);
        Assert.Null(new ObjectLineageItem(1, "A", "", 1).KnownCreator);
    }

    [Fact]
    public void Commands_CloseFirstThenInvokeCallbacks()
    {
        var calls = new List<string>();
        var vm = new ObjectUsagesDialogViewModel(null, SampleLevels(), false, "Origin",
            creator => calls.Add("creator:" + creator),
            id => calls.Add("level:" + id));
        vm.RequestClose += () => calls.Add("close");

        vm.LevelClickedCommand.Execute(vm.Levels[0]);
        vm.CreatorClickedCommand.Execute(vm.Levels[1]); // unknown creator: no-op
        vm.CreatorClickedCommand.Execute(vm.Levels[0]);

        Assert.Equal(new[] { "close", "level:1", "close", "creator:CreatorA" }, calls);
    }
}
