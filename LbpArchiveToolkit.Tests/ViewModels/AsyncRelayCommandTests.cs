using System;
using System.Threading;
using System.Threading.Tasks;
using LbpArchiveToolkit.ViewModels;
using Xunit;

namespace LbpArchiveToolkit.Tests.ViewModels;

public class AsyncRelayCommandTests
{
    [Fact]
    public async Task ExecuteAsync_PreventsReentrancyWhenDisabled()
    {
        var gate = new TaskCompletionSource();
        int executionCount = 0;

        var cmd = new AsyncRelayCommand(async _ =>
        {
            Interlocked.Increment(ref executionCount);
            await gate.Task;
        });

        Task first = cmd.ExecuteAsync(null);
        Assert.False(cmd.CanExecute(null));

        await cmd.ExecuteAsync(null); // should be ignored while running
        Assert.Equal(1, executionCount);

        gate.SetResult();
        await first;

        Assert.True(cmd.CanExecute(null));
    }

    [Fact]
    public async Task ExecuteAsync_InvokesOnErrorForUnhandledExceptions_AndIgnoresCancellation()
    {
        Exception? captured = null;
        var failingCmd = new AsyncRelayCommand(
            _ => Task.FromException(new InvalidOperationException("boom")),
            onError: ex => captured = ex);

        await failingCmd.ExecuteAsync(null);
        Assert.IsType<InvalidOperationException>(captured);

        Exception? cancelCaptured = null;
        var cancelCmd = new AsyncRelayCommand(
            _ => Task.FromException(new OperationCanceledException()),
            onError: ex => cancelCaptured = ex);

        await cancelCmd.ExecuteAsync(null);
        Assert.Null(cancelCaptured);
    }
}
