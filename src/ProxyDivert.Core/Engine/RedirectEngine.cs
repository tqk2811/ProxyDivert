using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ProxyDivert.Core.Configuration.Models;
using ProxyDivert.Core.Engine.Extensions;
using ProxyDivert.Core.Engine.Interfaces;
using ProxyDivert.Core.Engine.Models;
using ProxyDivert.Core.Outbounds;
using ProxyDivert.Core.Outbounds.Extensions;
using ProxyDivert.Core.Processes;
using ProxyDivert.Core.Processes.Enums;
using ProxyDivert.Core.Processes.Models;
using ProxyDivert.Core.Routing;
using ProxyDivert.Core.Routing.Compiled;
using ProxyDivert.Core.Routing.Enums;
using ProxyDivert.Core.Routing.Models;
using ProxyDivert.Core.Vpn;
using ProxyDivert.Core.Vpn.Models;
using TqkLibrary.Proxy.Interfaces;
using TqkLibrary.WinDivert.Flow.Models;
using TqkLibrary.WinDivert.Inspection.Interfaces;
using TqkLibrary.WinDivert.ProcessControl.Interfaces;
using TqkLibrary.WinDivert.Redirect;
using TqkLibrary.WinDivert.Redirect.Interfaces;
using TqkLibrary.WinDivert.Redirect.Enums;
using TqkLibrary.WinDivert.Redirect.Models;
using TqkLibrary.WinDivert.SecureDns;

namespace ProxyDivert.Core.Engine;

// The whole tool, minus the window.
//
// Shape (see docs/Plan-vi.md §3.1): ONE ProcessRedirector tracks every matched pid; the routing
// decision is made per CONNECTION, not per packet, because the domain name only becomes known
// after the TCP handshake (SNI). "Direct" therefore also goes through the relay — that costs one
// extra copy and buys byte counters, logging, and rule changes that apply without re-attaching.
//
// Threading: Start/Stop/ApplyConfig are expected from the UI thread; connection handlers run on
// relay threads. The resolver is swapped atomically (a whole new instance per config change), so a
// connection being routed never sees a half-applied edit.
public sealed class RedirectEngine : IDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<RedirectEngine> _logger;
    private readonly IProcessRedirectorFactory _redirectorFactory;
    private readonly ProcessInventory _inventory;
    private readonly IHostNameInspector _hostNameInspector;
    private readonly OutboundRegistry _outbounds;
    private readonly object _stateLock = new object();
    // Start, Stop and ApplyConfig are mutually exclusive, and each of them now awaits work that
    // must not happen under _stateLock — closing a UDP tunnel, putting a VPN tunnel down, unloading
    // the driver. A monitor cannot be held across an await, so the lock guards only the moment the
    // run's parts are published or taken away, and this keeps the operations themselves from
    // overlapping.
    private readonly SemaphoreSlim _lifecycle = new SemaphoreSlim(1, 1);
    // What we have learned about which outbounds can actually reach IPv6. Lives across Start/Stop
    // because it describes the proxies, not the run.
    private readonly OutboundIpv6Capability _ipv6Capability = new OutboundIpv6Capability();

    // Answers the redirector for every DNS query on the machine. Reads the run, like the other
    // handlers, so a query arriving after Stop is passed.
    private readonly SecureDnsQueryDecider _secureDns;

    // What the engine is running, or null while it is stopped. Volatile because it is published and
    // taken away under _stateLock but read without it, from the relay threads: a handler takes the
    // whole run once, at the top, and never works with half of one. See EngineRun.
    private volatile EngineRun? _run;

    public ConnectionTracker Connections { get; } = new ConnectionTracker();

    // The TCP connections being tunnelled right now, so a configuration change reaches them too.
    private readonly LiveTcpConnectionRegistry _liveConnections = new LiveTcpConnectionRegistry();

    // There is nothing else "running" means: the run exists, or it does not.
    public bool IsRunning => _run is not null;

    /// <summary>Processes currently under redirection.</summary>
    public IReadOnlyCollection<TrackedProcess> TrackedProcesses
        => _run?.Tracker.Tracked ?? Array.Empty<TrackedProcess>();

    public event Action<TrackedProcess>? ProcessAttached;
    public event Action<TrackedProcess>? ProcessDetached;

    /// <summary>
    /// Raised once after <see cref="ApplyConfig"/> has taken effect on a running engine. A rule edit
    /// that only changes how an already-redirected process is routed raises neither of the two
    /// events above — nothing was attached or detached — so a view showing that routing listens
    /// here. Raised on the caller's thread, outside the engine's lock.
    /// </summary>
    public event Action? ConfigurationApplied;

    /// <param name="inventory">
    /// The machine-wide process table. It is started by the host and outlives every engine run, so
    /// it is NOT owned here and never disposed by Stop.
    /// </param>
    /// <param name="outbounds">
    /// The live instance of every outbound. Like the process table it belongs to the application:
    /// a VPN outbound's instance IS its tunnel, and a tunnel must not be torn down because the user
    /// switched redirection off. Stop therefore leaves it alone, and Start only reconciles it with
    /// the configuration it was handed.
    /// </param>
    public RedirectEngine(
        IProcessRedirectorFactory redirectorFactory,
        ProcessInventory inventory,
        IHostNameInspector hostNameInspector,
        OutboundRegistry outbounds,
        ILoggerFactory loggerFactory)
    {
        _redirectorFactory = redirectorFactory ?? throw new ArgumentNullException(nameof(redirectorFactory));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _hostNameInspector = hostNameInspector ?? throw new ArgumentNullException(nameof(hostNameInspector));
        _outbounds = outbounds ?? throw new ArgumentNullException(nameof(outbounds));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _logger = loggerFactory.CreateLogger<RedirectEngine>();
        _secureDns = new SecureDnsQueryDecider(
            routeWithReason: (uint? pid, string name, bool isIpv6, out DnsPassReason reason) =>
            {
                EngineRun? run = _run;
                if (run is null)
                {
                    reason = DnsPassReason.EngineStopped;
                    return null;
                }
                return run.Resolver.ResolveDns(pid, name, isIpv6, out reason);
            },
            // Re-reads _run on every call: the decider asks again when the pool it got was retired
            // in between. A null run is a stopped engine, and the query passes.
            resolverFor: (DnsRouteDecision decision) => _run?.DnsResolvers.Get(decision.Outbound, decision.FallbackToPlainDns, decision.Policy.DohEndpoint),
            loggerFactory.CreateLogger<SecureDnsQueryDecider>());
        // Every instance this engine routes through is dropped by its owner, and this is how the
        // things keyed by outbound hear about it. Subscribed for the life of the engine rather than
        // of a run: a VPN tunnel can die while redirection is switched off, and the UDP tunnels
        // built on it are just as dead either way.
        _outbounds.InstanceDropped += OnOutboundInstanceDropped;
    }

    public async Task StartAsync(AppConfig config)
    {
        if (config is null) throw new ArgumentNullException(nameof(config));

        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsRunning) throw new InvalidOperationException("Engine already running");

            // Before the lock. The instances outlive the run, so this picks up whatever was edited
            // while the engine was off rather than starting from an empty cache — and leaves a VPN
            // tunnel that is already up exactly where it is. Rebuilding a stale one can mean
            // putting a tunnel down, which is not work to do inside the monitor the packet path
            // reads through.
            await ReconcileOutboundsAsync(config).ConfigureAwait(false);

            // Read once: the redirector's options and the tracker's start below must describe the
            // same mode, and a run is built for one configuration.
            IProcessDetectionStrategy detection = config.ProcessDetection.Strategy();
            EngineRun run = BuildRun(config, detection);
            try
            {
                lock (_stateLock)
                {
                    // Published BEFORE the driver handles open. The handlers the options name all
                    // go through _run, so a connection accepted by the relay the instant it starts
                    // finds a run that is already whole — where the old code assigned the host-name
                    // resolver and the UDP forwarder AFTER Start and left a window in which a
                    // connection would have been routed with neither.
                    _run = run;
                }

                run.Redirector.Start();

                // Only now: attaching a pid calls into the redirector, which refuses before Start.
                detection.StartTracker(run.Tracker, config.ProcessRules);

                // The processes already running went onto the queue rather than into the driver.
                // Waiting for them here is what keeps "redirection is on" true the moment Start
                // returns: a browser that was open before the switch was flipped would otherwise
                // keep sending traffic past us for as long as sixty driver handles take to open.
                await run.Pids.DrainAsync().ConfigureAwait(false);
            }
            catch
            {
                // Most often the driver refusing because the process is not elevated. Without this
                // the half-started run stayed in the field: its handles stayed open, its subprocess
                // kept running, and the next press of Start built a second one beside it.
                lock (_stateLock) { _run = null; }
                run.Cancel();
                run.Tracker.ProcessAttached -= OnProcessAttached;
                run.Tracker.ProcessDetached -= OnProcessDetached;
                await run.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            var secureDnsPolicies = config.Policies.Where(x => x.SecureDnsProcess || x.SecureDnsSystem).ToList();
            if (secureDnsPolicies.Count > 0)
            {
                _logger.LogInformation(
                    "secure DNS ready, default endpoint {Endpoint}; {Count} policies use it: {Policies}",
                    run.DnsResolvers.Endpoint, secureDnsPolicies.Count,
                    string.Join("; ", secureDnsPolicies.Select(x =>
                        $"{x.Name} (process={x.SecureDnsProcess}, system={x.SecureDnsSystem}, fallback={x.SecureDnsFallbackToPlain}, endpoint={run.DnsResolvers.EffectiveEndpoint(x.DohEndpoint)})")));
            }
            _logger.LogInformation(
                "engine started; relay tcp={Tcp} udp={Udp} tcpV6={TcpV6} udpV6={UdpV6}, ipv6={Ipv6Mode}",
                run.Redirector.TcpRelayPort, run.Redirector.UdpRelayPort,
                run.Redirector.TcpRelayPortV6, run.Redirector.UdpRelayPortV6, config.Ipv6);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // Builds the run's parts in the one order they can be built in: the redirector needs the
    // options, which name the handlers; everything else needs the redirector. Nothing here starts
    // pumping, so a failure leaves only ordinary objects to drop.
    private EngineRun BuildRun(AppConfig config, IProcessDetectionStrategy detection)
    {
        var cts = new CancellationTokenSource();

        // Before the routing table, because the table reads which policies a pid has from it. The
        // process table is already running and already knows every process on the machine, so
        // starting is a matter of reading it rather than of discovering anything.
        var tracker = new ProcessRuleTracker(_loggerFactory.CreateLogger<ProcessRuleTracker>(), _inventory);
        tracker.ProcessAttached += OnProcessAttached;
        tracker.ProcessDetached += OnProcessDetached;

        var resolvers = new ResolverSlot(BuildResolver(config, tracker));
        var dnsResolvers = BuildDnsResolverPool(config);

        var options = new RedirectOptions
        {
            // Start with an empty scope: pids arrive from the process watcher.
            ProcessId = 0,
            Protocols = RedirectProtocol.All,

            Ipv6Mode = config.Ipv6,
            EnableDnsSniff = true,
            TcpConnectionHandler = HandleTcpAsync,
            UdpDatagramHandler = HandleUdpDatagram,
            ShouldRedirectUdp = ShouldRedirectUdpFlow,
            ShouldRejectUdp = ShouldRejectUdpDatagram,
            // QUIC. Always held, like the options around it: a save that ticks the QUIC block has
            // to take effect without a restart, and one datagram let out is enough to undo it.
            // It also keeps the first datagram of a proxied process from showing the real address.
            HoldUntrackedUdpPorts = new ushort[] { 443 },
            // Always set for the same reason as the decider below: a save that ticks the box on a
            // filter has to take effect without a restart.
            StripEch = ShouldStripEch,
            // Always set, whether or not a policy asks for secure DNS today: the options are fixed
            // for the life of the redirector, and a save that ticks the box on a policy has to take
            // effect without a restart. With nothing ticked every query is answered "pass" in a
            // couple of dictionary reads.
            SecureDnsDecider = _secureDns.Decide,
        };
        // Whether the redirector watches the whole machine and asks about each pid it meets, or is
        // handed the pids by the tracker. The judge is the engine's rather than the tracker's own
        // method so that a pid asked about after Stop is answered "cannot tell" rather than by a
        // tracker whose run is gone.
        detection.ConfigureRedirect(options, ShouldRedirectProcess);

        IProcessRedirector redirector = _redirectorFactory.Create(options);
        var pids = new TrackedPidQueue(redirector, _loggerFactory.CreateLogger<TrackedPidQueue>());
        var hostNames = new ConnectionHostNameResolver(_hostNameInspector, redirector.ReverseDns);
        var udpForwarder = new UdpProxyForwarder(
            redirector, ShouldStripEch, _loggerFactory.CreateLogger<UdpProxyForwarder>(), cts.Token);

        var tcp = new TcpConnectionRouter(
            resolvers, hostNames, Connections, _liveConnections, _outbounds, _ipv6Capability,
            processName: pid => tracker.TryGetTracked(pid, out TrackedProcess? tracked) ? tracked!.Name : null,
            _loggerFactory);
        var udp = new UdpFlowRouter(
            resolvers, redirector.ReverseDns, udpForwarder, _outbounds, _ipv6Capability,
            _loggerFactory.CreateLogger<UdpFlowRouter>());

        return new EngineRun(redirector, tracker, hostNames, udpForwarder, tcp, udp, resolvers, pids, dnsResolvers, cts);
    }

    // Applies an edited configuration without dropping the redirector: rules, outbounds and DNS
    // preferences take effect on the NEXT connection. Options that live in the WinDivert handles
    // (the IPv6 mode) need a restart — the UI says so rather than silently ignoring them.
    public async Task ApplyConfigAsync(AppConfig config)
    {
        if (config is null) throw new ArgumentNullException(nameof(config));

        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            EngineRun? run = _run;
            if (run is null) return;

            // Outside the state lock, and this is the point of the whole exercise: only the
            // outbounds that actually changed are rebuilt, but rebuilding one can mean putting a
            // VPN tunnel down and closing its UDP tunnels. Doing that inside the monitor the packet
            // path and the next Save both queue behind is what the user felt as the window
            // freezing on Save.
            //
            // Throwing them all away on every save is what used to kill a running VPN tunnel — and
            // make the next request re-handshake it — because the user ticked a checkbox on another
            // tab.
            await ReconcileOutboundsAsync(config).ConfigureAwait(false);

            // Published BEFORE the filters are applied, and the order is the whole of it: applying
            // filters re-describes processes one at a time, handing each the policy ids of the
            // configuration being saved. A connection arriving in the middle has to meet a routing
            // table that knows those ids — the other way round it would be routed by a policy that
            // was not in the table yet, which resolves to nothing and goes direct.
            //
            // No lock: this is the only writer of the routing table now that attaching a process no
            // longer rebuilds it, and two saves cannot overlap (_lifecycle).
            run.UseResolver(BuildResolver(config, run.Tracker));

            // A new DoH server means new resolvers; the old ones finish the queries they hold.
            // A policy's own server counts too: the pool caches the resolvers (and the warn-once
            // note about an unusable value) per endpoint, so editing only that has to replace it.
            foreach (RoutingPolicy policy in config.Policies)
                if (!string.IsNullOrWhiteSpace(policy.DohEndpoint) && !DohEndpointParser.TryParse(policy.DohEndpoint, out _))
                    _logger.LogWarning("policy {Policy}: DoH endpoint is not an http(s) URL; using the default one", policy.Name);
            Uri endpoint = ParseDohEndpoint(config.Dns.DohEndpoint);
            string signature = DohEndpointParser.Signature(endpoint, config.Policies);
            if (signature != run.DnsResolvers.EndpointSignature)
            {
                Uri previous = run.DnsResolvers.Endpoint;
                run.UseDnsResolvers(BuildDnsResolverPool(endpoint, signature));
                _logger.LogInformation(
                    "secure DNS endpoints changed (default {Previous} -> {Endpoint}); resolver pool swapped, the old one retires after its queries finish",
                    previous, endpoint);
            }
            run.Tracker.ApplyRules(config.ProcessRules);

            // What the filter edit attached and detached has to be in the driver before the two
            // steps below: the escaped-flow reset reads the driver's own flow table, and a process
            // this save has only just claimed has no flows in it until its handle is open.
            await run.Pids.DrainAsync().ConfigureAwait(false);

            // The connections already running are read against the new rules as well. One the new
            // configuration would route somewhere else is closed — the application reconnects, and
            // the reconnect is captured and routed afresh. One still routed the same way is left
            // alone: a download in progress does not restart over an unrelated edit.
            //
            // Also outside the lock: closing one cancels its token, and a cancellation callback
            // runs on the thread that cancels.
            int closed = _liveConnections.CloseWhereRouteChanged(run.Resolver, (live, now) =>
                _logger.LogInformation(
                    "tcp pid={Pid} {Target} is being closed: the configuration now routes it via {New} instead of {Old}",
                    live.Target.ProcessId, live.Target, now.Outbound.Name, live.OutboundName));

            // Connections that were open before their process was attached have been passing
            // through untouched, with the real address on them. Saving is the moment the user
            // asks for the configuration to hold for everything, so they are reset now; the
            // reconnects are captured from their SYN like any new connection.
            int reset = run.Redirector.ResetEscapedFlows();

            _logger.LogInformation(
                "configuration applied: {Closed} connection(s) closed for a changed route, {Reset} pre-existing flow(s) reset",
                closed, reset);
        }
        finally
        {
            _lifecycle.Release();
        }

        try { ConfigurationApplied?.Invoke(); }
        catch (Exception ex) { _logger.LogWarning(ex, "a ConfigurationApplied subscriber threw"); }
    }

    /// <summary>
    /// Redirects one specific process (and, by default, whatever it spawns) without a rule
    /// describing it. This is how you redirect "this browser I just launched" instead of every
    /// process that happens to share its file name — the user's own copy included.
    /// </summary>
    /// <remarks>
    /// Awaited to the point where the driver knows the pid, not merely to where the tracker does.
    /// Every caller of this resumes a suspended process the moment it returns, and a process that
    /// is running before its handle is open sends its first SYN past us.
    /// </remarks>
    public async Task<TrackedProcess?> AttachProcessIdAsync(
        uint processId, Guid policyId, bool includeChildren = true)
    {
        EngineRun run = _run ?? throw new InvalidOperationException("Engine is not running");

        TrackedProcess? tracked = run.Tracker.AttachProcessId(processId, policyId, includeChildren);
        await run.Pids.DrainAsync().ConfigureAwait(false);
        return tracked;
    }

    /// <summary>
    /// Runs one process-discovery pass immediately instead of waiting for the next event or poll.
    /// The "launch suspended" flow needs this: the process must be adopted while it is still
    /// frozen, otherwise its first connection is out before the redirect attaches.
    /// </summary>
    public async Task ForceProcessScanAsync()
    {
        // The table first, then the filters against it: a process frozen a moment ago is not in the
        // table yet, and matching a table that does not contain it would attach nothing.
        _inventory.Refresh();

        EngineRun? run = _run;
        if (run is null) return;

        run.Tracker.MatchEverything();
        // And then all the way into the driver, for the same reason as above: the caller's next
        // line is Resume().
        await run.Pids.DrainAsync().ConfigureAwait(false);
    }

    /// <remarks>
    /// The state lock is held only long enough to take the run's parts away from the packet path.
    /// Closing them is awaited outside it, because a UDP tunnel takes up to two seconds to close
    /// and the redirector unloads a driver — none of which the next Start should be queued behind
    /// inside a monitor. <see cref="_lifecycle"/> is what keeps Start and Stop from overlapping now
    /// that the lock no longer spans the whole of either.
    /// </remarks>
    public async Task StopAsync()
    {
        EngineRun? run;

        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                run = _run;
                if (run is null) return;
                _run = null;

                run.Cancel();

                // Unsubscribed here rather than with the disposal below: an event arriving after
                // the run has been taken away would find one that no longer exists. The process
                // table the tracker read stays running — it belongs to the application, not here.
                run.Tracker.ProcessAttached -= OnProcessAttached;
                run.Tracker.ProcessDetached -= OnProcessDetached;
            }

            // Outside the lock: this waits on UDP tunnels and unloads a driver. EngineRun owns the
            // order the parts go down in.
            await run.DisposeAsync().ConfigureAwait(false);

            // The outbound instances are deliberately left alone. A VPN outbound's instance IS the
            // tunnel: the user's session with their provider, which they switched on themselves and
            // which nothing here has been asked to end. Switching redirection off drops no tunnel,
            // and the proxies are only settings until a connection asks for one.

            _logger.LogInformation("engine stopped");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    // Asked by the redirector's socket pump, once per process. The tracker does the deciding; this
    // only exists because the options are built before the tracker is.
    private bool? ShouldRedirectProcess(uint processId) => _run?.Tracker.ShouldRedirect(processId);

    // Rebuilds only the outbound instances the configuration has actually changed. Shared by Start
    // and ApplyConfig: an edit made while the engine was off has to reach the registry exactly as
    // one made while it runs. What follows from a drop is not handled here — see
    // OnOutboundInstanceDropped, which covers the drops nobody asked this engine for as well.
    private Task ReconcileOutboundsAsync(AppConfig config)
        => _outbounds.ReconcileAsync(config.Outbounds, config.WireProxyPath);

    // An outbound's instance has been thrown away, by an edit or by the VPN supervisor giving up on
    // a tunnel. Everything else keyed by that outbound is now pointing at something that no longer
    // exists.
    //
    // Raised on whichever thread dropped it, which is the supervision thread as often as the UI's.
    // Both of these are safe there: the capability table is concurrent, and the forwarder hands the
    // slow part of closing a tunnel to the thread pool. The forwarder field itself may be read as
    // null by a drop that lands while the engine is stopped, which is right — there are no tunnels.
    private void OnOutboundInstanceDropped(Guid outboundId)
    {
        // The edit may be exactly the fix for what we learned (a proxy that now has an IPv6 route),
        // so an outbound that will be rebuilt gets a clean slate.
        _ipv6Capability.Reset(outboundId);
        // Its UDP tunnels are pointed at an instance that no longer exists. Missing this is how a
        // VPN that dropped and came back carried TCP again while its UDP stayed dead: the
        // supervisor threw the instance away, and nothing told the forwarder.
        _run?.UdpForwarder.InvalidateOutbound(outboundId);
        // And its DoH resolvers dial through that instance; the next query builds fresh ones.
        _run?.DnsResolvers.Invalidate(outboundId);
    }

    // ---- process scope ----------------------------------------------------------------------

    // Both of these run on whichever thread noticed the process, which is the ETW session's own
    // callback thread. Neither does any work there any more:
    //
    //   * the routing table is not rebuilt — it reads which policies a pid has from the tracker,
    //     which has already recorded it by the time this runs;
    //   * the driver is not touched — the pid goes on a queue with one consumer of its own, because
    //     attaching one opens a WinDivert handle and starts a pump. See TrackedPidQueue.
    //
    // Together that is what a browser start used to cost on a thread that is asked to return
    // quickly: sixty processes in a few seconds, each re-parsing every pattern of every policy and
    // opening a driver handle, under the engine's lock.
    private void OnProcessAttached(TrackedProcess process)
    {
        _run?.Pids.Attach(process.ProcessId);
        ProcessAttached?.Invoke(process);
    }

    private void OnProcessDetached(TrackedProcess process)
    {
        _run?.Pids.Detach(process.ProcessId);
        ProcessDetached?.Invoke(process);
    }

    // The configuration half of routing, compiled once here and then read by every connection until
    // the next save. The process half is not in it — the resolver asks the tracker for that.
    private RoutingPolicyResolver BuildResolver(AppConfig config, IProcessPolicySource processes)
    {
        // Reads the VPN profile files: here, on Start and Save, never on the packet path.
        IReadOnlyCollection<string> vpnServerHosts = VpnServerHostReader.Read(config.Outbounds, _logger);
        var resolver = new RoutingPolicyResolver(
            CompiledRuleSet.Compile(config.Policies), config.Outbounds, processes,
            processRules: config.ProcessRules,
            dohEndpoint: config.Dns.DohEndpoint,
            extraDnsPassThroughHosts: vpnServerHosts);
        if (_logger.IsEnabled(LogLevel.Debug))
            _logger.LogDebug("routing table built; {Count} VPN server name(s) are kept out of secure DNS: {Hosts}",
                vpnServerHosts.Count, string.Join(", ", vpnServerHosts));

        // A pattern nobody can parse matches nothing, on every connection, for as long as it stays
        // in the list — and inverted it claims everything instead. Compiling is the one moment
        // anything can say so, so it is said here rather than nowhere.
        foreach (RulePatternError error in resolver.RuleErrors)
            _logger.LogWarning("this rule can never match as written: {Error}", error);

        return resolver;
    }

    private OutboundDnsResolverPool BuildDnsResolverPool(AppConfig config)
    {
        Uri endpoint = ParseDohEndpoint(config.Dns.DohEndpoint);
        return BuildDnsResolverPool(endpoint, DohEndpointParser.Signature(endpoint, config.Policies));
    }

    private OutboundDnsResolverPool BuildDnsResolverPool(Uri endpoint, string signature)
        => new OutboundDnsResolverPool(endpoint, _outbounds, _loggerFactory) { EndpointSignature = signature };

    // Settings validates the box, but a hand-edited file can say anything; a resolver with no
    // endpoint would fail every query it takes over.
    private Uri ParseDohEndpoint(string? raw)
    {
        if (DohEndpointParser.TryParse(raw, out Uri uri)) return uri;
        _logger.LogWarning("DoH endpoint {Endpoint} is not an http(s) URL; using {Default}", raw, DohResolver.DefaultEndpoint);
        return DohResolver.DefaultEndpoint;
    }

    // ---- the handlers the redirect options name -----------------------------------------------

    // Each one is a hand-off: take the run once, give the work to the router that belongs to it.
    // A null run means Stop has already been through, and the answers below are the ones that
    // leak nothing.

    private Task HandleTcpAsync(RedirectedTcpConnection connection, CancellationToken ct)
    {
        EngineRun? run = _run;
        return run is null ? Task.CompletedTask : run.Tcp.HandleAsync(connection, ct);
    }

    // Nothing left to redirect it to. Leaving the flow alone is also the safe answer: the datagram
    // goes out of the process's own socket, exactly as it would with the engine switched off.
    private bool ShouldRedirectUdpFlow(uint processId, IPAddress destination, ushort destinationPort, bool isIpv6)
        => _run?.Udp.ShouldRedirect(processId, destination, destinationPort, isIpv6) ?? false;

    private bool ShouldRejectUdpDatagram(uint processId, IPAddress destination, ushort destinationPort, bool isIpv6)
        => _run?.Udp.ShouldReject(processId, destination, destinationPort, isIpv6) ?? false;

    // With the run gone there is no filter asking, and the answer goes on as it came.
    private bool ShouldStripEch(uint? processId) => _run?.Resolver.ShouldStripEch(processId) ?? false;

    // Dropped rather than passed on: the run that would have tunnelled it is gone, and sending it
    // out from here would carry the machine's real address.
    private byte[]? HandleUdpDatagram(RedirectedUdpDatagram datagram, CancellationToken ct)
        => _run?.Udp.HandleDatagram(datagram, ct);

    public async ValueTask DisposeAsync()
    {
        _outbounds.InstanceDropped -= OnOutboundInstanceDropped;
        await StopAsync().ConfigureAwait(false);
    }

    // What the container calls: ServiceProvider.Dispose refuses a singleton that offers
    // DisposeAsync alone. The application itself goes through DisposeAsync.
    public void Dispose()
    {
        // The registry outlives this engine, so leaving the subscription behind would keep a
        // disposed engine reachable and being told about drops it can do nothing with.
        _outbounds.InstanceDropped -= OnOutboundInstanceDropped;
        StopAsync().GetAwaiter().GetResult();
    }
}
