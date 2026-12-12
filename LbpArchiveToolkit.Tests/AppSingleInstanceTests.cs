using System;
using System.Threading;
using Xunit;

namespace LbpArchiveToolkit.Tests;

public class AppSingleInstanceTests
{
    [Fact]
    public void DuplicateMutexAcquisition_DoesNotOwnOrThrowOnRelease()
    {
        string mutexName = @"Local\LbpArchiveToolkit_TestMutex_" + Guid.NewGuid().ToString("N");

        bool firstOwns = App.TryAcquireSingleInstanceMutex(mutexName, out Mutex? firstMutex);
        Assert.True(firstOwns);
        Assert.NotNull(firstMutex);

        try
        {
            bool secondOwns = App.TryAcquireSingleInstanceMutex(mutexName, out Mutex? secondMutex);
            Assert.False(secondOwns);
            Assert.Null(secondMutex);

            // Releasing the non-owning second instance must not throw ApplicationException
            App.ReleaseSingleInstanceMutex(ref secondMutex, ref secondOwns);
            Assert.False(secondOwns);
            Assert.Null(secondMutex);
        }
        finally
        {
            App.ReleaseSingleInstanceMutex(ref firstMutex, ref firstOwns);
        }

        Assert.False(firstOwns);
        Assert.Null(firstMutex);

        // Mutex should now be available again
        bool reacquired = App.TryAcquireSingleInstanceMutex(mutexName, out Mutex? thirdMutex);
        try
        {
            Assert.True(reacquired);
            Assert.NotNull(thirdMutex);
        }
        finally
        {
            App.ReleaseSingleInstanceMutex(ref thirdMutex, ref reacquired);
        }
    }
}
