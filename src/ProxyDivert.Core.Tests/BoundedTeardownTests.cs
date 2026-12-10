using System;
using System.Threading.Tasks;
using ProxyDivert.Services;
using Xunit;

namespace ProxyDivert.Core.Tests;

public class BoundedTeardownTests
{
    [Fact]
    public void QuickStepsAllFinish()
    {
        BoundedTeardown teardown = new(TimeSpan.FromSeconds(5), null);
        Assert.True(teardown.Run("a", () => Task.CompletedTask));
        Assert.True(teardown.Run("b", () => Task.Delay(10)));
        Assert.False(teardown.TimedOut);
        Assert.Null(teardown.PendingStep);
    }

    [Fact]
    public void HangingStepTimesOutAndLaterStepsAreSkipped()
    {
        BoundedTeardown teardown = new(TimeSpan.FromMilliseconds(200), null);
        bool laterRan = false;

        Assert.False(teardown.Run("hang", () => new TaskCompletionSource().Task));
        Assert.False(teardown.Run("later", () => { laterRan = true; return Task.CompletedTask; }));

        Assert.True(teardown.TimedOut);
        Assert.Equal("hang", teardown.PendingStep);
        Assert.False(laterRan);
    }

    [Fact]
    public void FailingStepCountsAsDone()
    {
        BoundedTeardown teardown = new(TimeSpan.FromSeconds(5), null);
        Assert.True(teardown.Run("boom", () => throw new InvalidOperationException()));
        Assert.False(teardown.TimedOut);
    }
}
