using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using LbpArchiveToolkit.Models;
using LbpArchiveToolkit.ViewModels;
using Xunit;
using LbpArchiveToolkit.Tests.TestHelpers;

namespace LbpArchiveToolkit.Tests.ViewModels;

/// <summary>
/// Regression tests for the ZIP default file name in ExecuteZipAllAsync: the playlist name
/// must be sanitized so characters invalid in Windows file names (':', '/', '\\', '*', '?',
/// '"', '&lt;', '&gt;', '|') cannot break the save dialog.
/// </summary>
public class PlaylistsZipNameSanitizationTests
{
    [Theory]
    [InlineData("Best: LBP/Levels*", "Best_ LBP_Levels_")]
    [InlineData("   ", "Playlist")]
    [InlineData("..", "Playlist")]
    [InlineData(".", "Playlist")]
    [InlineData("", "Playlist")]
    [InlineData(null, "Playlist")]
    [InlineData("My Playlist", "My Playlist")]
    [InlineData("Trailing dots...", "Trailing dots")]
    [InlineData("foo . .", "foo")]
    public void SanitizeFileName_ReplacesInvalidCharsAndFallsBack(string? input, string expected)
    {
        Assert.Equal(expected, PlaylistsWindowViewModel.SanitizeFileName(input));
    }

    [Fact]
    public async Task ExecuteZipAllAsync_WithInvalidCharsInName_PassesSanitizedDefaultFileName()
    {
        var viewService = new StubViewService { SaveFileDialogResult = null };
        var level = new LevelItem
        {
            Id = 1, LevelName = "Level 1", Creator = "TestCreator", Game = "LBP1", Hash = "", Description = null, IconHash = ""
        };
        var playlist = new Playlist { Id = "p1", Name = "Best: LBP/Levels*" };
        playlist.Levels.Add(level);

        var vm = new PlaylistsWindowViewModel(viewService, (levels, vs, onSaved, customDir, track, suppress) => Task.CompletedTask);
        vm.Playlists.Add(playlist);
        vm.SelectedPlaylist = playlist;

        await ((AsyncRelayCommand)vm.ZipAllCommand).ExecuteAsync(null);

        Assert.NotNull(viewService.LastSaveFileDialogDefaultFileName);
        Assert.Equal("Best_ LBP_Levels_.zip", viewService.LastSaveFileDialogDefaultFileName);
    }

    private sealed class StubViewService : TestViewService
    {
        public string? SaveFileDialogResult { get; set; }
        public string? LastSaveFileDialogDefaultFileName { get; private set; }

        public override string? ShowSaveFileDialog(string filter, string title, string defaultFileName)
        {
            LastSaveFileDialogDefaultFileName = defaultFileName;
            return SaveFileDialogResult;
        }
    }
}