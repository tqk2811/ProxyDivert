using System;
using System.Threading;
using ProxyDivert.Services;
using Xunit;

namespace ProxyDivert.Core.Tests;

// Mutex ownership is per thread (a thread re-entering its own mutex succeeds), so every instance
// here takes its turn on a thread of its own, as separate processes would. Local\ names: a test
// run may not have the right to create Global\ objects.
public class SingleInstanceGuardTests
{
    private static string UniqueName() => @"Local\ProxyDivert-Test-" + Guid.NewGuid().ToString("N");

    private static T OnThread<T>(Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        Thread thread = new(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
        });
        thread.Start();
        thread.Join();
        if (error is not null) throw new Exception("worker failed", error);
        return result;
    }

    [Fact]
    public void FirstAcquiresAndSecondDetectsIt()
    {
        string name = UniqueName();
        using SingleInstanceGuard first = new(name);
        Assert.True(first.TryAcquire());

        bool secondAcquired = OnThread(() =>
        {
            using SingleInstanceGuard second = new(name);
            return second.TryAcquire();
        });
        Assert.False(secondAcquired);
    }

    [Fact]
    public void AcquiresAgainAfterTheOwnerDisposes()
    {
        string name = UniqueName();
        OnThread(() =>
        {
            using SingleInstanceGuard first = new(name);
            return first.TryAcquire();
        });

        using SingleInstanceGuard next = new(name);
        Assert.True(next.TryAcquire());
    }

    [Fact]
    public void SignalReachesTheOwner()
    {
        string name = UniqueName();
        using SingleInstanceGuard first = new(name);
        Assert.True(first.TryAcquire());
        using ManualResetEventSlim shown = new();
        first.ListenForShow(shown.Set);

        bool signalled = OnThread(() =>
        {
            using SingleInstanceGuard second = new(name);
            return !second.TryAcquire() && second.SignalExisting();
        });

        Assert.True(signalled);
        Assert.True(shown.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void SignalWithoutListenerReportsFalse()
    {
        using SingleInstanceGuard guard = new(UniqueName());
        Assert.False(guard.SignalExisting());
    }

    [Fact]
    public void AbandonedMutexCountsAsAcquired()
    {
        string name = UniqueName();
        // The owning thread ends without disposing: the OS marks the mutex abandoned.
        SingleInstanceGuard crashed = new(name);
        Assert.True(OnThread(crashed.TryAcquire), "first");

        // Thread.Join returns when the managed thread is done; the OS thread (and so the
        // abandonment) may follow a moment later.
        bool acquired = false;
        for (int i = 0; i < 50 && !acquired; i++)
        {
            using SingleInstanceGuard next = new(name);
            acquired = next.TryAcquire();
            if (!acquired) Thread.Sleep(100);
        }
        Assert.True(acquired, "next");
        GC.KeepAlive(crashed);
    }
}
