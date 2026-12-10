using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ProxyDivert.Core.Routing.Enums;
using ProxyDivert.Core.Routing.Models;

namespace ProxyDivert.Core.Outbounds;

/// <summary>
/// The live instance of every outbound, and the only thing that disposes one.
/// </summary>
/// <remarks>
/// Sharing matters: an IProxySource is a factory of tunnels rather than a connection, and some
/// implementations keep state — an SSH session, a WireGuard handshake, a wireproxy subprocess —
/// that must not be rebuilt per connection. So there is one instance per outbound id, built the
/// first time something needs it.
///
/// Ownership is the point of this class. The instance cache used to live inside the factory, and
/// three different objects could drop an entry out from under each other: the factory reconciled
/// the cache on every save, the engine invalidated an outbound it had learned something about, and
/// the VPN supervisor invalidated one whose tunnel had died. All three called the same
/// Invalidate(id), so nothing in the code said which of them was allowed to. Here there are exactly
/// two ways an instance goes away, and they read differently on purpose:
/// <see cref="ReconcileAsync"/> is the configuration changing, and <see cref="DiscardAsync"/> is
/// the supervisor of one outbound saying the instance it watches is finished.
///
/// Either way <see cref="InstanceDropped"/> is raised, which is how everything else keyed by
/// outbound — learned IPv6 capability, open UDP tunnels — stays in step. It is raised on whichever
/// thread dropped the instance, so a handler must not block.
/// </remarks>
public sealed class OutboundRegistry : IDisposable, IAsyncDisposable
{
    private readonly OutboundSourceFactory _factory;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<InstanceKey, Entry> _instances = new ConcurrentDictionary<InstanceKey, Entry>();

    // What SetIpv6Support last said per outbound, so an anti-DPI variant built afterwards starts
    // with what the others already learned instead of trying IPv6 again.
    private readonly ConcurrentDictionary<Guid, bool> _ipv6Support = new ConcurrentDictionary<Guid, bool>();

    // Read on the build path from threads that never took a lock; written whenever a configuration
    // is applied. A stale read costs one instance built from the previous path, which the signature
    // comparison then rebuilds.
    private volatile string? _wireProxyPath;

    private volatile bool _disposed;

    public OutboundRegistry(OutboundSourceFactory factory, ILoggerFactory? loggerFactory = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _loggerFactory = loggerFactory;
        _logger = loggerFactory?.CreateLogger<OutboundRegistry>() ?? (ILogger)NullLogger.Instance;
    }

    /// <summary>
    /// Where wireproxy.exe lives, for VPN outbounds. Null or empty means "look next to this
    /// executable, then on PATH" — which is what a user who dropped the binary in the tool's folder
    /// expects. One setting for the machine rather than one per outbound: it is the same binary
    /// whichever tunnel it runs.
    /// </summary>
    public string? WireProxyPath => _wireProxyPath;

    /// <summary>Raised after an instance has been disposed, with the outbound it belonged to.</summary>
    public event Action<Guid>? InstanceDropped;

    /// <summary>
    /// Tells the registry where wireproxy is, without touching anything already built.
    /// </summary>
    /// <remarks>
    /// It is here rather than only on <see cref="ReconcileAsync"/> because the VPN supervisor dials
    /// tunnels at startup, before anything has applied a configuration to the engine: the path used
    /// to reach the registry only through a reconcile, so the first tunnel of the session was built
    /// as if the setting were empty and only came right once the user pressed Start.
    ///
    /// Setting it does NOT drop the instances built from the previous path — the path is part of a
    /// VPN's signature, so a reconcile drops them, and the supervisor compares signatures for the
    /// tunnels it holds.
    /// </remarks>
    public void UseWireProxyPath(string? wireProxyPath) => _wireProxyPath = wireProxyPath;

    /// <summary>
    /// What this outbound would be built from right now, as one comparable string. Everything that
    /// has to decide "is what I am holding still the right one" asks here, so there is one answer
    /// rather than one per caller.
    /// </summary>
    public string SignatureOf(Outbound outbound) => OutboundSignature.Of(outbound, _wireProxyPath);

    /// <summary>
    /// Whether this outbound is one a supervisor can hold open — a way out that keeps a subprocess
    /// or a session between requests rather than dialling one per connection. Answered without
    /// building anything.
    /// </summary>
    public bool CanBeKeptConnected(Outbound outbound) => _factory.BuildsManagedSource(outbound);

    /// <summary>
    /// The live instance of an outbound, built if this is the first time anything has needed it.
    /// </summary>
    public IOutboundInstance GetOrCreate(Outbound outbound)
    {
        if (outbound is null) throw new ArgumentNullException(nameof(outbound));
        InstanceKey key = InstanceKey.Of(outbound);
        while (true)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(OutboundRegistry));

            Entry entry = _instances.GetOrAdd(key, _ => new Entry(SignatureOf(outbound), () => Build(outbound)));
            IOutboundInstance instance = entry.Instance;

            // Building can take seconds (wireproxy, a VPN dial). If a drop removed the entry in the
            // meantime, whoever dropped it disposes it too, but this caller must not hand out an
            // instance nobody owns any more: it asks again, which builds against the current table.
            if (!_disposed
                && _instances.TryGetValue(key, out Entry? current)
                && ReferenceEquals(current, entry))
            {
                return instance;
            }

            _ = entry.DisposeOnceAsync().AsTask();
        }
    }

    // How often GetReadyAsync looks again. Short enough that a connection made while the tunnel was
    // still coming up starts within a blink of it being up, long enough to cost nothing.
    private static readonly TimeSpan TunnelPollInterval = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// The outbound's instance, once it is in a state to carry a connection: for a VPN kept up by
    /// its supervisor, that is once its tunnel is running. Waits for as long as
    /// <paramref name="ct"/> allows.
    /// </summary>
    /// <param name="onWaiting">Called once, when the wait actually begins. For logging.</param>
    /// <remarks>
    /// The instance is asked for again on every pass rather than held: a tunnel that fails is
    /// thrown away by its supervisor and rebuilt, so the object this started with can be one nobody
    /// is dialling any more. Shared by the TCP router and the DoH resolvers dialling through an
    /// outbound, so both wait the same way.
    /// </remarks>
    public async Task<IOutboundInstance> GetReadyAsync(
        Outbound outbound, Action? onWaiting, CancellationToken ct)
    {
        IOutboundInstance instance = GetOrCreate(outbound);

        // Not supervised: nothing else is going to bring this up, so the source dials it itself on
        // the way through, exactly as it always has.
        if (!outbound.KeepConnected || instance.Tunnel is null) return instance;

        bool waited = false;
        while (instance.Tunnel is { IsRunning: false })
        {
            if (!waited)
            {
                waited = true;
                onWaiting?.Invoke();
            }

            await Task.Delay(TunnelPollInterval, ct).ConfigureAwait(false);
            instance = GetOrCreate(outbound);
        }

        return instance;
    }

    /// <summary>
    /// The live instance of an outbound, or null when nothing has needed it yet. Does not build
    /// one — a caller that wants it built asks <see cref="GetOrCreate"/>.
    /// </summary>
    public IOutboundInstance? Find(Guid outboundId)
    {
        foreach (var kv in _instances)
        {
            if (kv.Key.Id != outboundId) continue;
            IOutboundInstance? instance = kv.Value.InstanceIfBuilt;
            if (instance != null) return instance;
        }
        return null;
    }

    /// <summary>
    /// Brings the instances in line with an edited configuration, disposing only the ones that are
    /// now wrong, and returns the ids that were dropped.
    /// </summary>
    /// <remarks>
    /// The alternative — throwing every instance away on every save — is what made saving an
    /// unrelated setting tear down a running VPN tunnel and re-handshake it.
    /// </remarks>
    public async Task<IReadOnlyCollection<Guid>> ReconcileAsync(
        IEnumerable<Outbound> outbounds, string? wireProxyPath)
    {
        if (outbounds is null) throw new ArgumentNullException(nameof(outbounds));

        UseWireProxyPath(wireProxyPath);

        var current = new Dictionary<Guid, Outbound>();
        foreach (Outbound outbound in outbounds) current[outbound.Id] = outbound;

        var dropped = new List<Guid>();
        foreach (var kv in _instances)
        {
            if (dropped.Contains(kv.Key.Id)) continue;

            // An outbound that has disappeared from the configuration cannot be routed to any more,
            // so its instance is only holding a subprocess or a socket open. A policy's anti-DPI
            // variant is compared as the edited outbound with that variant's switches, so editing
            // the outbound's address or chunk size rebuilds it too.
            bool stale = !current.TryGetValue(kv.Key.Id, out Outbound? outbound)
                || !string.Equals(
                    kv.Value.Signature,
                    SignatureOf(kv.Key.Apply(outbound)),
                    StringComparison.Ordinal);
            if (!stale) continue;

            await DropAsync(kv.Key.Id, "the configuration changed").ConfigureAwait(false);
            dropped.Add(kv.Key.Id);
        }
        return dropped;
    }

    /// <summary>
    /// Throws away the instance of one outbound because whoever supervises it says it is finished:
    /// a VPN tunnel that has gone down for good, or one the user has switched off.
    /// </summary>
    /// <remarks>
    /// The next caller to ask for this outbound gets a freshly built instance, which is the point —
    /// a source built from a configuration that does not work stays broken however often it is
    /// started, and a configuration the user has since corrected is only picked up by building
    /// again.
    /// </remarks>
    public ValueTask DiscardAsync(Guid outboundId, string reason) => DropAsync(outboundId, reason);

    /// <summary>
    /// Turns IPv6 off (or back on) for the live instance of an outbound. Used when a connection
    /// teaches us that an Ipv6Support.Auto outbound has no IPv6 route: the instance then stops
    /// handing IPv6 addresses out on its own. A no-op for an outbound nothing has built yet, and
    /// for one whose answer cannot change after it is built.
    /// </summary>
    public void SetIpv6Support(Guid outboundId, bool supported)
    {
        _ipv6Support[outboundId] = supported;
        // Every anti-DPI variant of the outbound reaches the same network, so they share the answer.
        foreach (var kv in _instances)
            if (kv.Key.Id == outboundId) kv.Value.InstanceIfBuilt?.SetIpv6Support(supported);
    }

    private IOutboundInstance Build(Outbound outbound)
    {
        IOutboundInstance instance = _factory.Create(outbound, _loggerFactory, _wireProxyPath);
        if (_ipv6Support.TryGetValue(outbound.Id, out bool supported)) instance.SetIpv6Support(supported);
        return instance;
    }

    private async ValueTask DropAsync(Guid outboundId, string reason)
    {
        // The outbound and every anti-DPI variant a policy asked of it go together: they are one
        // outbound to everyone outside this class.
        var removed = new List<Entry>();
        foreach (InstanceKey key in _instances.Keys)
            if (key.Id == outboundId && _instances.TryRemove(key, out Entry? entry)) removed.Add(entry);
        if (removed.Count == 0) return;
        _ipv6Support.TryRemove(outboundId, out _);

        _logger.LogDebug("outbound {Outbound} was dropped: {Reason}", outboundId, reason);
        foreach (Entry entry in removed) await DisposeAsync(entry).ConfigureAwait(false);
        Raise(outboundId);
    }

    private static ValueTask DisposeAsync(Entry entry) => entry.DisposeOnceAsync();

    private void Raise(Guid outboundId)
    {
        try { InstanceDropped?.Invoke(outboundId); }
        catch { /* a broken subscriber must not stop the rest of a teardown */ }
    }

    /// <summary>Drops every instance, as the application closes.</summary>
    public async ValueTask DisposeAsync()
    {
        // Set first, so a supervisor loop still running cannot build a new instance behind the
        // teardown; GetOrCreate rechecks it after building and disposes what it built.
        _disposed = true;
        var ids = new HashSet<Guid>();
        foreach (InstanceKey key in _instances.Keys) ids.Add(key.Id);
        foreach (Guid outboundId in ids)
            await DropAsync(outboundId, "the application is closing").ConfigureAwait(false);
    }

    // What the container calls: ServiceProvider.Dispose refuses a singleton that offers DisposeAsync
    // alone, and this is registered as one. Blocking here cannot deadlock — every await underneath
    // is ConfigureAwait(false) — but it does hold the calling thread for as long as putting the
    // tunnels down takes, so the application goes through DisposeAsync instead.
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // The instance plus what it will be built from, so a later configuration can be compared
    // against it without building anything.
    //
    // Built lazily so that adding one is free. ConcurrentDictionary.GetOrAdd may run its factory on
    // several threads at once and keep only one result; when the factory is what spawns wireproxy
    // or dials a tunnel, the copies it discards are not merely wasted work — nobody holds them, so
    // nobody ever shuts them down. Making the expensive part a Lazy means only the entry the
    // dictionary actually kept is ever built.
    // An outbound's instances are kept per effective anti-DPI chunk sizes, so a policy that turns the
    // switches on for a few sites gets a source of its own while the rest share the outbound's.
    private readonly record struct InstanceKey(Guid Id, int TlsChunk, int ConnectChunk, AntiDpiSplitMode TlsSplit)
    {
        // The sizes the source is actually built with, so settings that build the same source share it.
        public static InstanceKey Of(Outbound outbound)
            => new InstanceKey(outbound.Id, outbound.EffectiveTlsChunkSize, outbound.EffectiveConnectChunkSize, outbound.EffectiveTlsSplitMode);

        // The outbound as this key builds it, for comparing against an edited configuration.
        public Outbound Apply(Outbound outbound)
            => outbound.WithAntiDpi(TlsChunk > 0, ConnectChunk > 0, Math.Max(TlsChunk, ConnectChunk) is int n && n > 0 ? n : null, TlsSplit);
    }

    private sealed class Entry
    {
        private readonly Lazy<IOutboundInstance> _instance;

        public Entry(string signature, Func<IOutboundInstance> build)
        {
            Signature = signature;
            _instance = new Lazy<IOutboundInstance>(build, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        /// <summary>
        /// What this entry will be built from. The instance carries the same stamp, but an entry
        /// nothing has needed yet has no instance to ask.
        /// </summary>
        public string Signature { get; }

        // Set before the Lazy is touched, so a drop can tell "nobody asked" (nothing to dispose)
        // from "someone is building it right now" (wait for the build, then dispose it).
        private volatile bool _requested;
        private int _disposed;

        public IOutboundInstance Instance
        {
            get
            {
                _requested = true;
                return _instance.Value;
            }
        }

        /// <summary>
        /// The instance if something has already asked for it, else null — for callers that must
        /// not cause one to be built.
        /// </summary>
        public IOutboundInstance? InstanceIfBuilt => _instance.IsValueCreated ? _instance.Value : null;

        /// <summary>
        /// Disposes the instance once, whoever asks first: the drop that removed the entry, or the
        /// caller that finished building it and found the entry gone. An instance still being built
        /// is disposed when its build ends, without making the caller wait for it.
        /// </summary>
        /// <remarks>
        /// An entry nobody had asked for is left unbuilt. If a caller asks for it after this check,
        /// that caller sees the entry is no longer in the table and disposes it itself.
        /// </remarks>
        public async ValueTask DisposeOnceAsync()
        {
            if (!_requested) return;
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            if (!_instance.IsValueCreated)
            {
                // Still being built — a VPN dial can take a minute and more. Waiting here would hold
                // a Save, or the application closing, for that long, so the dispose is attached to
                // the end of the build instead and the caller goes on.
                _ = Task.Run(async () =>
                {
                    IOutboundInstance built;
                    try { built = _instance.Value; }
                    catch { return; /* the build failed: there is nothing to release */ }
                    try { await built.DisposeAsync().ConfigureAwait(false); } catch { }
                });
                return;
            }

            try { await _instance.Value.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }
}
