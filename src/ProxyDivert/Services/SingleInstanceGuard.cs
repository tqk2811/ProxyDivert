using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace ProxyDivert.Services;

/// <summary>
/// Keeps the application to one process per machine. The first instance owns a named mutex for
/// its whole life and listens on a named event; a later launch finds the mutex taken, sets the
/// event so the running instance brings its window up, and leaves without touching anything else.
/// Owns the mutex, the event and the registered wait; dispose it last, on the thread that called
/// <see cref="TryAcquire"/> (a mutex is released by the thread that owns it).
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private readonly string _mutexName;
    private readonly string _showEventName;
    private Mutex? _mutex;
    private bool _owned;
    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _registeredWait;
    private bool _disposed;

    /// <param name="name">Full object name, e.g. <c>Global\ProxyDivert-{guid}</c>; the show event is <c>{name}-Show</c>.</param>
    public SingleInstanceGuard(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A name is required.", nameof(name));
        _mutexName = name;
        _showEventName = name + "-Show";
    }

    /// <summary>
    /// True when this process is now the one instance. False when another holds the mutex — or
    /// when it exists but this process may not even open it (an elevated instance seen from a
    /// non-elevated launch), which means the same thing.
    /// </summary>
    public bool TryAcquire()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_owned) return true;
        try
        {
            // Opening an existing one asks for full access, so the user and Administrators get it
            // (a non-elevated launch by the same user still opens it); everyone else may wait on
            // and signal it.
            MutexSecurity security = new();
            foreach (SecurityIdentifier sid in FullControlSids())
                security.AddAccessRule(new MutexAccessRule(sid, MutexRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new MutexAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                MutexRights.Synchronize | MutexRights.Modify,
                AccessControlType.Allow));
            _mutex = MutexAcl.Create(false, _mutexName, out _, security);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        try
        {
            _owned = _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            // The previous owner died without releasing it: the wait still hands it over.
            _owned = true;
        }
        return _owned;
    }

    /// <summary>
    /// Owner only: calls <paramref name="onShow"/> on a thread-pool thread each time another
    /// launch asks for the window. The caller marshals onto its own UI thread.
    /// </summary>
    public void ListenForShow(Action onShow)
    {
        ArgumentNullException.ThrowIfNull(onShow);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_owned) throw new InvalidOperationException("Only the owning instance listens.");
        if (_showEvent is not null) throw new InvalidOperationException("Already listening.");

        EventWaitHandleSecurity security = new();
        foreach (SecurityIdentifier sid in FullControlSids())
            security.AddAccessRule(new EventWaitHandleAccessRule(sid, EventWaitHandleRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new EventWaitHandleAccessRule(
            new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify,
            AccessControlType.Allow));
        _showEvent = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, _showEventName, out _, security);
        _registeredWait = ThreadPool.RegisterWaitForSingleObject(
            _showEvent, (_, _) => onShow(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    /// <summary>
    /// Asks the running instance to show its window. False when there is no listener to reach
    /// (it has not created its event yet, or this process may not open it).
    /// </summary>
    public bool SignalExisting()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(_showEventName, out EventWaitHandle? handle)) return false;
            using (handle) return handle.Set();
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static SecurityIdentifier[] FullControlSids()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return
        [
            identity.User ?? new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        ];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _registeredWait?.Unregister(null);
        _showEvent?.Dispose();
        if (_owned)
        {
            try
            {
                _mutex!.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Not on the owning thread: closing the handle below abandons it, which the next
                // instance treats as acquired anyway.
            }
        }
        _mutex?.Dispose();
    }
}
