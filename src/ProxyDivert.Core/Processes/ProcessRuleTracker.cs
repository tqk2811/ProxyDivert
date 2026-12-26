﻿using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using ProxyDivert.Core.Processes.Models;
using ProxyDivert.Core.Routing;
using ProxyDivert.Core.Routing.Models;

namespace ProxyDivert.Core.Processes;

/// <summary>
/// Decides which of the running processes the user's filters describe, and reports them so the
/// engine can put them under redirection and take them out again when they exit.
/// </summary>
/// <remarks>
/// This is one half of what used to be a single watcher; <see cref="ProcessInventory"/> is the
/// other. The split follows their lifetimes: the table of running processes is worth keeping from
/// the moment the window opens, while matching them against filters only means anything while the
/// engine runs — and starting the engine should not mean rediscovering the machine.
///
/// It also means every question this class asks is answered from memory. A rule edit used to cost
/// one WMI query per redirected process (~210ms each, on the UI thread); it now costs a dictionary
/// lookup each, because the process table already holds the command line.
///
/// Children: when a tracked process has spawned another, the child inherits its policies. That is
/// what makes launchers and multi-process browsers work, and — because the table knows the parent
/// of EVERY process, not just of those that started while the tool was watching — it now works for
/// a browser that was already open before the engine was started.
/// </remarks>
public sealed class ProcessRuleTracker : IProcessPolicySource, IDisposable
{
    // A child's parent may itself be a child, so following the chain takes more than one pass. The
    // depth is bounded by the process tree, not by this number; it only stops a cycle (which the
    // kernel cannot produce, but a pid handed out again can fake) from spinning forever.
    private const int MaxTreePasses = 16;

    private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;

    private readonly ILogger<ProcessRuleTracker> _logger;
    private readonly ProcessInventory _inventory;
    private readonly ConcurrentDictionary<uint, TrackedProcess> _tracked
        = new ConcurrentDictionary<uint, TrackedProcess>();
    private readonly object _rulesLock = new object();

    private IReadOnlyList<ProcessRule> _rules = Array.Empty<ProcessRule>();
    private bool _started;
    private bool _attachFromProcessEvents = true;

    /// <summary>A matched (or inherited) process appeared and should be redirected.</summary>
    public event Action<TrackedProcess>? ProcessAttached;

    /// <summary>A tracked process exited, or stopped matching after a rule change.</summary>
    public event Action<TrackedProcess>? ProcessDetached;

    /// <param name="inventory">
    /// The process table to read. NOT owned: it outlives every engine run, so it is never disposed
    /// here.
    /// </param>
    public ProcessRuleTracker(ILogger<ProcessRuleTracker> logger, ProcessInventory inventory)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
    }

    public IReadOnlyCollection<TrackedProcess> Tracked => _tracked.Values.ToList();

    public bool IsTracked(uint processId) => _tracked.ContainsKey(processId);

    public bool TryGetTracked(uint processId, out TrackedProcess? process)
        => _tracked.TryGetValue(processId, out process);

    /// <summary>
    /// The policies applied to one process, in priority order. This is what the router asks, once
    /// per connection.
    /// </summary>
    /// <remarks>
    /// Answered straight out of the table of tracked processes rather than copied into a second
    /// dictionary beside it. There is no copy to go stale and nothing to keep in step at the six
    /// places this table changes — two of which (a filter edit re-describing a process in place, a
    /// child moved onto its parent's new policies) raise no event, so under the old shape they
    /// reached routing only because the caller rebuilt the whole table straight afterwards.
    ///
    /// A TrackedProcess is immutable and replaced whole, so the list handed out here is never the
    /// one being edited.
    /// </remarks>
    public bool TryGetPolicyIds(uint processId, out IReadOnlyList<Guid> policyIds)
    {
        if (_tracked.TryGetValue(processId, out TrackedProcess? tracked))
        {
            policyIds = tracked.PolicyIds;
            return true;
        }

        policyIds = Array.Empty<Guid>();
        return false;
    }

    /// <summary>Whether the process's UDP/443 is refused, read from the live entry.</summary>
    public bool IsQuicBlocked(uint processId)
        => _tracked.TryGetValue(processId, out TrackedProcess? tracked) && tracked.BlockQuic;

    /// <summary>Whether the process's DNS answers lose their ECH key, read from the live entry.</summary>
    public bool IsEchStripped(uint processId)
        => _tracked.TryGetValue(processId, out TrackedProcess? tracked) && tracked.StripEch;

    /// <summary>
    /// Starts matching. Every process already in the table is considered first, and only then are
    /// the table's events subscribed to.
    /// </summary>
    /// <remarks>
    /// That order is the safe one: a process that starts in between raises an event which finds it
    /// already attached, and attaching twice does nothing. The other order would let a process slip
    /// through the gap.
    /// </remarks>
    /// <param name="attachFromProcessEvents">
    /// Attach a process the moment the table reports it. False for the socket-sniffing mode, where
    /// a process is judged from its own first connection instead — see <see cref="ShouldRedirect"/>.
    /// Processes ENDING are always listened for either way: a tracked process that exits has to be
    /// detached whichever way it was attached.
    /// </param>
    public void Start(IReadOnlyList<ProcessRule> rules, bool attachFromProcessEvents = true)
    {
        if (_started) throw new InvalidOperationException("Already started");
        _started = true;
        _attachFromProcessEvents = attachFromProcessEvents;

        SetRules(rules);
        // Always, whichever mode: the processes already running are in the table with everything
        // needed to judge them, and waiting for one to open a NEW socket would leave a program
        // that connected before the engine started running unredirected for as long as it keeps
        // using the connections it already has.
        MatchEverything();

        if (attachFromProcessEvents) _inventory.ProcessStarted += OnProcessStarted;
        _inventory.ProcessStopped += OnProcessStopped;
    }

    /// <summary>
    /// Applies a new set of filters: newly matching processes are attached, processes no rule
    /// describes any more are detached, and processes that still match are re-described in place.
    /// Safe to call while running — this is what the window does after a filter is edited.
    /// </summary>
    public void ApplyRules(IReadOnlyList<ProcessRule> rules)
    {
        SetRules(rules);
        MatchEverything();
        ReconcileTrackedWithRules();
    }

    private void SetRules(IReadOnlyList<ProcessRule> rules)
    {
        lock (_rulesLock) _rules = rules ?? Array.Empty<ProcessRule>();
    }

    /// <summary>
    /// Decides, for one process, whether its traffic belongs to us — reading the machine for it if
    /// the table has never heard of it. True attaches it (raising <see cref="ProcessAttached"/>),
    /// false leaves it alone, and null means the process could not be read at all, so the caller
    /// should ask again rather than write it off.
    /// </summary>
    /// <remarks>
    /// This is the socket-sniffing mode's whole decision: a pid arrives on a socket event, and the
    /// answer is the same one a process event would have produced — the filters first, then the
    /// tracked parents, so "and its children" still works for a browser tab that opens a connection
    /// before anything has noticed the tab exists.
    ///
    /// Called on the redirector's pump thread, once per process rather than per connection.
    /// </remarks>
    public bool? ShouldRedirect(uint processId)
    {
        if (processId == 0 || processId == CurrentProcessId) return false;
        if (_tracked.ContainsKey(processId)) return true;

        ProcessSnapshot? process = _inventory.EnsureKnown(processId);
        if (process is null) return null;

        if (TryAttach(process)) return true;

        // Not matched by a filter of its own: it may still be the child of something that was.
        // The parent chain is walked here rather than trusted one level deep, because the process
        // that opened the socket can be a grandchild nobody has looked at yet.
        if (AttachToTrackedAncestor(process)) return true;

        return false;
    }

    // Walks up from a process to the nearest tracked ancestor and adopts down from it, so a
    // grandchild inherits even when its own parent was never examined. Bounded by the same pass
    // limit as the tree walk: a pid handed out again can fake a cycle.
    private bool AttachToTrackedAncestor(ProcessSnapshot process)
    {
        var chain = new List<ProcessSnapshot>();
        ProcessSnapshot current = process;

        for (int step = 0; step < MaxTreePasses; step++)
        {
            if (current.ParentProcessId == 0) return false;
            if (!IsPlausibleParent(current)) return false;

            chain.Add(current);
            if (_tracked.ContainsKey(current.ParentProcessId)) break;

            ProcessSnapshot? parent = _inventory.Get(current.ParentProcessId);
            if (parent is null) return false;
            current = parent;
        }

        if (chain.Count == 0 || !_tracked.ContainsKey(chain[chain.Count - 1].ParentProcessId))
            return false;

        // From the tracked ancestor downwards, so each step's parent is already tracked by the
        // time AttachChild asks about it.
        for (int i = chain.Count - 1; i >= 0; i--)
            AttachChild(chain[i].ProcessId, chain[i].ParentProcessId);

        return _tracked.ContainsKey(process.ProcessId);
    }

    /// <summary>
    /// Runs every process in the table past the filters. Nothing is read from the operating system:
    /// the table already holds the name, the path and the command line.
    /// </summary>
    public void MatchEverything()
    {
        foreach (ProcessSnapshot process in _inventory.All) TryAttach(process);
        AdoptChildren();
    }

    // Puts one specific process under redirection without a filter describing it. This is what the
    // command line's --pid and --launch use, and it is the only safe way to redirect "this Chrome"
    // rather than every chrome.exe on the machine, the user's own browser included.
    public TrackedProcess? AttachProcessId(
        uint processId, Guid policyId, bool includeChildren = true, bool blockQuic = true, bool stripEch = false)
    {
        if (processId == 0) return null;
        if (_tracked.TryGetValue(processId, out TrackedProcess? existing)) return existing;

        ProcessSnapshot? info = _inventory.Get(processId);

        // Even when asked for by hand: redirecting this process or the VPN helper loops the traffic
        // back into the relay, and nothing works again until the tool is killed.
        if (IsSelfOrHelper(processId, info?.Name ?? string.Empty))
        {
            _logger.LogWarning(
                "refusing to attach pid={Pid} ({Name}) — it carries the redirected traffic itself, so redirecting it would loop",
                processId, info?.Name);
            return null;
        }

        var tracked = new TrackedProcess(
            processId,
            info?.Name ?? $"pid {processId}",
            info?.ExecutablePath,
            matchedRule: null,
            policyIds: new[] { policyId },
            parentProcessId: 0,
            isExplicit: true,
            includeChildren: includeChildren,
            commandLine: info?.CommandLine,
            blockQuic: blockQuic,
            stripEch: stripEch);

        if (!_tracked.TryAdd(processId, tracked))
        {
            // Already there; or it was detached again between the two calls, in which case there is nothing to return.
            _tracked.TryGetValue(processId, out TrackedProcess? alreadyThere);
            return alreadyThere;
        }
        _logger.LogInformation("attached pid={Pid} name={Name} explicitly, policy={Policy}", processId, tracked.Name, policyId);
        ProcessAttached?.Invoke(tracked);

        // Something it started before it was named may already be running.
        AdoptChildren();
        return tracked;
    }

    /// <summary>Adopts a child of a tracked process, giving it the parent's policies.</summary>
    public void AttachChild(uint childPid, uint parentPid)
    {
        if (_tracked.ContainsKey(childPid)) return;
        if (!_tracked.TryGetValue(parentPid, out TrackedProcess? parent)) return;
        if (!parent.IncludeChildren) return;
        if (IsSelfOrHelper(childPid, _inventory.Get(childPid)?.Name ?? string.Empty)) return;

        ProcessSnapshot? info = _inventory.Get(childPid);
        var child = new TrackedProcess(
            childPid,
            info?.Name ?? $"pid {childPid}",
            info?.ExecutablePath,
            matchedRule: null,               // inherited, not matched
            policyIds: parent.PolicyIds,
            parentProcessId: parentPid,
            // The filter said "and its children", and a grandchild is one. Without passing this on
            // an adopted process claimed no children of its own, so a tree stopped one level down:
            // a launcher's browser was redirected and the browser's tabs were not.
            includeChildren: parent.IncludeChildren,
            commandLine: info?.CommandLine,
            blockQuic: parent.BlockQuic,
            stripEch: parent.StripEch);

        if (!_tracked.TryAdd(childPid, child)) return;
        _logger.LogInformation(
            "attached child pid={Pid} of parent={ParentPid}, policies={Policies}",
            childPid, parentPid, string.Join(", ", parent.PolicyIds));
        ProcessAttached?.Invoke(child);
    }

    // Walks the table looking for descendants of anything already tracked, and keeps walking until
    // a pass changes nothing: a grandchild can only be recognised once its parent has been.
    //
    // This is what the separate tree poller used to do, one background thread per redirected root,
    // and it did it only for processes that started while the tool watched. The table knows the
    // parent of every process, so a browser that was already open when the engine started now has
    // its tabs adopted too.
    private void AdoptChildren()
    {
        for (int pass = 0; pass < MaxTreePasses; pass++)
        {
            bool adopted = false;

            foreach (ProcessSnapshot process in _inventory.All)
            {
                if (process.ParentProcessId == 0) continue;
                if (_tracked.ContainsKey(process.ProcessId)) continue;
                if (!_tracked.TryGetValue(process.ParentProcessId, out TrackedProcess? parent)) continue;
                if (!parent.IncludeChildren) continue;
                if (!IsPlausibleParent(process)) continue;

                AttachChild(process.ProcessId, process.ParentProcessId);
                adopted |= _tracked.ContainsKey(process.ProcessId);
            }

            if (!adopted) return;
        }
    }

    // Windows never clears a parent id, so a long-lived process can name a pid that has since been
    // handed to something unrelated — and that something is often younger than the "child". A
    // parent that started AFTER its supposed child is not a parent at all.
    private bool IsPlausibleParent(ProcessSnapshot child)
    {
        ProcessSnapshot? parent = _inventory.Get(child.ParentProcessId);
        if (parent is null) return false;
        if (parent.StartedUtc == DateTime.MinValue || child.StartedUtc == DateTime.MinValue) return true;
        return parent.StartedUtc <= child.StartedUtc;
    }

    private bool TryAttach(ProcessSnapshot process)
    {
        if (process.ProcessId == 0 || _tracked.ContainsKey(process.ProcessId)) return false;
        if (IsSelfOrHelper(process.ProcessId, process.Name)) return false;

        ProcessRule? rule = FindMatchingRule(process);
        if (rule == null) return false;

        var tracked = new TrackedProcess(
            process.ProcessId, process.Name, process.ExecutablePath,
            rule, rule.PolicyIds, process.ParentProcessId,
            commandLine: process.CommandLine);

        if (!_tracked.TryAdd(process.ProcessId, tracked)) return false;

        _logger.LogInformation(
            "attached pid={Pid} name={Name} by filter {Rule}, policies={Policies}",
            process.ProcessId, process.Name, rule, string.Join(", ", rule.PolicyIds));
        ProcessAttached?.Invoke(tracked);
        return true;
    }

    // Two processes must never be redirected, however broad a filter is ("*.exe", Contains "e"):
    //
    //   * this one — its traffic IS the redirected traffic once it leaves the proxy, so capturing
    //     it again would loop every connection back into the relay forever;
    //   * wireproxy — it carries the VPN outbound. Redirecting the tunnel through the tunnel is the
    //     same loop, one process further out. A wireproxy the user started for something else is
    //     excluded too; that is the safe way round, and no filter can ever need it.
    private static bool IsSelfOrHelper(uint pid, string name)
    {
        if (pid == CurrentProcessId) return true;
        return name.Equals("wireproxy.exe", StringComparison.OrdinalIgnoreCase)
            || name.Equals("wireproxy", StringComparison.OrdinalIgnoreCase);
    }

    private ProcessRule? FindMatchingRule(ProcessSnapshot process)
    {
        IReadOnlyList<ProcessRule> rules;
        lock (_rulesLock) rules = _rules;

        foreach (ProcessRule rule in rules)
        {
            if (ProcessRuleMatcher.IsMatch(rule, process.Name, process.ExecutablePath, process.CommandLine, process.ProcessId))
                return rule;
        }
        return null;
    }

    private void Detach(uint pid, string reason)
    {
        if (!_tracked.TryRemove(pid, out TrackedProcess? tracked)) return;
        _logger.LogInformation("detached pid={Pid} name={Name} ({Reason})", pid, tracked.Name, reason);
        ProcessDetached?.Invoke(tracked);
    }

    private void OnProcessStarted(ProcessSnapshot process)
    {
        if (TryAttach(process)) return;

        // Not a match itself, but it may be the child of something already tracked.
        AttachChild(process.ProcessId, process.ParentProcessId);
    }

    private void OnProcessStopped(ProcessSnapshot process)
    {
        Detach(process.ProcessId, "exited");

        // Its children were tracked only because of it, and theirs only because of them: go down the
        // tree until a pass finds nobody left whose parent has just been detached.
        bool detached;
        do
        {
            detached = false;
            foreach (var kv in _tracked)
            {
                if (kv.Value.IsChild && !_tracked.ContainsKey(kv.Value.ParentProcessId))
                {
                    Detach(kv.Key, "parent no longer tracked");
                    detached = true;
                }
            }
        } while (detached);
    }

    // After a filter change, every tracked process is read against the new filters. One no filter
    // describes any more is detached. One a filter still describes is re-described IN PLACE — the
    // entry under its pid swapped for one carrying the new filter and policies — rather than
    // detached and attached again: the redirector only ever cared about the pid, so there is nothing
    // at that level to redo. Redoing it anyway is what used to freeze the window on Save (sixty
    // browser processes, each closing and reopening a driver handle and reading the kernel tables)
    // and, worse, it forgot every flow those processes had for an instant, so each running
    // connection slipped out of capture and went direct.
    //
    // Children keep following their parent: no filter ever matched them, so they take whatever the
    // parent now has, and they go when it goes.
    private void ReconcileTrackedWithRules()
    {
        foreach (var kv in _tracked)
        {
            TrackedProcess tracked = kv.Value;

            // A process the caller named directly is not described by any filter, so a filter edit
            // has nothing to say about it. Children are dealt with after their parents, below.
            if (tracked.IsExplicit || tracked.IsChild) continue;

            ProcessSnapshot? process = _inventory.Get(tracked.ProcessId);
            if (process is null)
            {
                Detach(kv.Key, "exited");
                continue;
            }

            ProcessRule? rule = FindMatchingRule(process);
            if (rule == null)
            {
                Detach(kv.Key, "no longer matches any filter");
                continue;
            }
            if (ReferenceEquals(rule, tracked.MatchedRule)) continue;

            // The rule object is new after every save (the engine runs on a snapshot), so this swap
            // happens for every process on every save. It is an allocation, nothing more.
            if (_tracked.TryUpdate(kv.Key, tracked.WithRule(rule), tracked)
                && !rule.PolicyIds.SequenceEqual(tracked.PolicyIds))
            {
                _logger.LogInformation(
                    "pid={Pid} name={Name} now routed by policies={Policies}",
                    tracked.ProcessId, tracked.Name, string.Join(", ", rule.PolicyIds));
            }
        }

        FollowParents();
    }

    // Children after parents, and repeated until nothing moves: a grandchild read before its parent
    // was brought up to date would otherwise keep the old list for one more save.
    private void FollowParents()
    {
        for (int pass = 0; pass < MaxTreePasses; pass++)
        {
            bool moved = false;
            foreach (var kv in _tracked)
            {
                TrackedProcess child = kv.Value;
                if (!child.IsChild) continue;

                if (!_tracked.TryGetValue(child.ParentProcessId, out TrackedProcess? parent))
                {
                    Detach(kv.Key, "parent no longer tracked");
                    continue;
                }
                if (child.HasInheritedSettingsOf(parent)) continue;

                moved |= _tracked.TryUpdate(kv.Key, child.WithInheritedFrom(parent), child);
            }
            if (!moved) return;
        }
    }

    public void Dispose()
    {
        if (_attachFromProcessEvents) _inventory.ProcessStarted -= OnProcessStarted;
        _inventory.ProcessStopped -= OnProcessStopped;
        _tracked.Clear();
    }
}
