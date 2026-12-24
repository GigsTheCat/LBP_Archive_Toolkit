using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.ViewModels;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

public class ContributorsDialogViewModelTests
{
    private static List<ObjectLineageItem> SampleOrigins() => new()
    {
        new(1, "Alpha Adventure", "CreatorA", 5),
        new(2, "Beta World", "unknown", 3),
        new(3, "Gamma Gauntlet", "", 0),
    };

    private static List<string> SampleContributors() => new() { "ContributorA", "ContributorB" };

    private static List<string> SampleObjectContributors() => new() { "ObjectCreatorA" };

    private static ContributorsDialogViewModel CreateVm(
        List<string>? contributors = null,
        List<string>? objectContributors = null,
        List<ObjectLineageItem>? origins = null,
        Action<string>? onCreatorClicked = null,
        Action<long>? onLevelClicked = null)
        => new(null, contributors ?? SampleContributors(), objectContributors ?? SampleObjectContributors(),
            origins ?? SampleOrigins(), onCreatorClicked ?? (_ => { }), onLevelClicked ?? (_ => { }));

    [Fact]
    public void ObjectOriginsHeader_SumsNonZeroObjectCounts()
    {
        Assert.Equal("Uses 8 object(s) from these levels:", CreateVm().ObjectOriginsHeader);
        Assert.Equal("Uses 1,234 object(s) from these levels:",
            CreateVm(origins: new() { new(1, "A", "CreatorA", 1000), new(2, "B", "CreatorB", 234) }).ObjectOriginsHeader);
    }

    [Fact]
    public void ObjectOriginsHeader_UsesGenericWordingWhenAllCountsZero()
    {
        Assert.Equal("Uses objects from these levels:",
            CreateVm(origins: new() { new(1, "A", "CreatorA", 0), new(2, "B", "CreatorB", 0) }).ObjectOriginsHeader);
        Assert.Equal("Uses objects from these levels:", CreateVm(origins: new()).ObjectOriginsHeader);
    }

    [Fact]
    public void VisibilityFlags_ReflectPopulatedCollections()
    {
        var vm = CreateVm();
        Assert.True(vm.HasContributors);
        Assert.True(vm.HasObjectContributors);
        Assert.True(vm.HasObjectOrigins);

        var empty = CreateVm(contributors: new(), objectContributors: new(), origins: new());
        Assert.False(empty.HasContributors);
        Assert.False(empty.HasObjectContributors);
        Assert.False(empty.HasAnyContributors);
        Assert.False(empty.HasObjectOrigins);
    }

    [Fact]
    public void HasAnyContributors_TrueWhenEitherContributorListIsPopulated()
    {
        Assert.True(CreateVm(contributors: SampleContributors(), objectContributors: new()).HasAnyContributors);
        Assert.True(CreateVm(contributors: new(), objectContributors: SampleObjectContributors()).HasAnyContributors);
        Assert.False(CreateVm(contributors: new(), objectContributors: new()).HasAnyContributors);
    }

    [Fact]
    public void Commands_CloseFirstThenInvokeCallbacks()
    {
        var calls = new List<string>();
        var vm = new ContributorsDialogViewModel(null, SampleContributors(), SampleObjectContributors(), SampleOrigins(),
            creator => calls.Add("creator:" + creator),
            id => calls.Add("level:" + id));
        vm.RequestClose += () => calls.Add("close");

        vm.ContributorClickedCommand.Execute("ContributorA");
        vm.OriginLevelClickedCommand.Execute(vm.ObjectOrigins[0]);
        vm.OriginCreatorClickedCommand.Execute(vm.ObjectOrigins[1]); // unknown creator: no-op
        vm.OriginCreatorClickedCommand.Execute(vm.ObjectOrigins[0]);
        vm.CloseCommand.Execute(null);

        Assert.Equal(new[]
        {
            "close", "creator:ContributorA",
            "close", "level:1",
            "close", "creator:CreatorA",
            "close",
        }, calls);
    }

    [Fact]
    public void ContributorClickedCommand_IgnoresWhitespaceOrNonString()
    {
        var calls = new List<string>();
        var vm = new ContributorsDialogViewModel(null, SampleContributors(), SampleObjectContributors(), SampleOrigins(),
            creator => calls.Add("creator:" + creator), _ => { });
        vm.RequestClose += () => calls.Add("close");

        vm.ContributorClickedCommand.Execute("  ");
        vm.ContributorClickedCommand.Execute(null);
        vm.ContributorClickedCommand.Execute(42);

        Assert.Empty(calls);
    }
}
