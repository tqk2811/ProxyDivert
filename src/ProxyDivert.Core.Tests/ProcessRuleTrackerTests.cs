using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using ProxyDivert.Core.Processes;
using ProxyDivert.Core.Processes.Models;
using ProxyDivert.Core.Routing.Enums;
using ProxyDivert.Core.Routing.Models;
using ProxyDivert.Core.Routing.Models.Conditions;
using Xunit;

namespace ProxyDivert.Core.Tests;

// What the tracker owes the engine: the right processes attached, a filter edit that reaches an
// already-redirected process WITHOUT detaching it, and children that follow their parent.
//
// The process table underneath is fed by a fake machine, so these say nothing about WMI — and
// nothing here goes near the operating system, which is the point of the split: every question the
// tracker asks is answered out of memory.
public class ProcessRuleTrackerTests
{
    private static readonly Guid DirectPolicy = Guid.NewGuid();
    private static readonly Guid ProxyPolicy = Guid.NewGuid();

    private sealed class Fixture : IDisposable
    {
        public FakeProcessMachine Machine { get; } = new FakeProcessMachine();
        public ProcessInventory Inventory { get; }
        public ProcessRuleTracker Tracker { get; }
        public List<TrackedProcess> Attached { get; } = new List<TrackedProcess>();
        public List<TrackedProcess> Detached { get; } = new List<TrackedProcess>();

        public Fixture()
        {
            Inventory = new ProcessInventory(NullLogger<ProcessInventory>.Instance, Machine, Machine);
            Tracker = new ProcessRuleTracker(NullLogger<ProcessRuleTracker>.Instance, Inventory);
            Tracker.ProcessAttached += p => Attached.Add(p);
            Tracker.ProcessDetached += p => Detached.Add(p);
        }

        /// <summary>Brings the table up to date and matches the filters against it.</summary>
        public void Settle()
        {
            Inventory.Refresh();
            Tracker.MatchEverything();
        }

        public void Dispose()
        {
            Tracker.Dispose();
            Inventory.Dispose();
        }
    }

    // The tracker IS the pid -> policies table the router reads, so this is exactly what routing
    // would see for that process.
    private static IReadOnlyList<Guid> Policies(Fixture fixture, uint pid)
    {
        Assert.True(fixture.Tracker.TryGetPolicyIds(pid, out IReadOnlyList<Guid> ids), $"pid {pid} is not tracked");
        return ids;
    }

    private static ProcessRule Rule(string pattern, params Guid[] policies)
        => new ProcessRule
        {
            Id = Guid.NewGuid(),
            Name = pattern,
            IncludeChildren = true,
            Condition = new ConditionGroup
            {
                Children =
                {
                    new ProcessNameCondition { Matcher = ProcessMatcherType.ExeName, Pattern = pattern },
                },
            },
            PolicyIds = policies.ToList(),
        };

    private static ProcessRule ArgumentRule(string exe, string argument, params Guid[] policies)
        => new ProcessRule
        {
            Id = Guid.NewGuid(),
            Name = exe,
            IncludeChildren = true,
            Condition = new ConditionGroup
            {
                Operator = ConditionOperator.All,
                Children =
                {
                    new ProcessNameCondition { Matcher = ProcessMatcherType.ExeName, Pattern = exe },
                    new CommandLineCondition { Matcher = ArgumentMatcherType.Contains, Pattern = argument },
                },
            },
            PolicyIds = policies.ToList(),
        };

    [Fact]
    public void A_process_already_running_when_the_engine_starts_is_attached()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "chrome.exe");
        fixture.Inventory.Refresh();

        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) });

        TrackedProcess tracked = Assert.Single(fixture.Attached);
        Assert.Equal(100u, tracked.ProcessId);
        Assert.Equal(new[] { DirectPolicy }, tracked.PolicyIds);
    }

    [Fact]
    public void A_process_that_starts_afterwards_is_attached_from_the_tables_event()
    {
        using var fixture = new Fixture();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) });

        fixture.Machine.Start(100, "chrome.exe");
        fixture.Inventory.Refresh();

        Assert.Equal(new uint[] { 100 }, fixture.Attached.Select(p => p.ProcessId));
    }

    [Fact]
    public void A_process_that_exits_is_detached_from_the_tables_event()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "chrome.exe").Start(4, "System");
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) });
        fixture.Settle();

        fixture.Machine.Exit(100);
        fixture.Inventory.Refresh();

        Assert.Equal(new uint[] { 100 }, fixture.Detached.Select(p => p.ProcessId));
    }

    [Fact]
    public void A_process_that_exits_takes_its_grandchildren_out_of_the_table_too()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "chrome.exe").Start(101, "crashpad.exe", parentPid: 100)
            .Start(102, "helper.exe", parentPid: 101);
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) });
        fixture.Settle();
        Assert.Equal(3, fixture.Tracker.Tracked.Count());

        fixture.Machine.Exit(100);
        fixture.Inventory.Refresh();

        Assert.Equal(new uint[] { 100, 101, 102 }, fixture.Detached.Select(p => p.ProcessId).OrderBy(id => id));
        Assert.Empty(fixture.Tracker.Tracked);
    }

    [Fact]
    public void The_tool_refuses_to_redirect_itself()
    {
        using var fixture = new Fixture();
        Assert.Null(fixture.Tracker.AttachProcessId((uint)Environment.ProcessId, DirectPolicy));
    }

    [Fact]
    public void The_vpn_helper_is_never_redirected_however_broad_the_filter_is()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "wireproxy.exe").Start(200, "chrome.exe");
        fixture.Inventory.Refresh();
        fixture.Tracker.Start(new[] { Rule("wireproxy.exe", DirectPolicy), Rule("chrome.exe", DirectPolicy) });

        Assert.Equal(new uint[] { 200 }, fixture.Attached.Select(p => p.ProcessId));
    }

    // Many windows of one emulator, same exe and arguments: a Pid filter picks one instance, and
    // that instance's children follow it while its siblings stay put.
    [Fact]
    public void A_pid_filter_claims_one_instance_and_its_children_only()
    {
        using var fixture = new Fixture();
        fixture.Machine
            .Start(200, "emu.exe", @"C:\Emu\emu.exe", "emu.exe -x")
            .Start(201, "emu.exe", @"C:\Emu\emu.exe", "emu.exe -x")
            .Start(202, "helper.exe", parentPid: 201);
        fixture.Inventory.Refresh();

        var rule = new ProcessRule
        {
            Id = Guid.NewGuid(),
            Name = "pid 201",
            IncludeChildren = true,
            Condition = new ConditionGroup
            {
                Children = { new ProcessNameCondition { Matcher = ProcessMatcherType.Pid, Pattern = "201" } },
            },
            PolicyIds = { ProxyPolicy },
        };
        fixture.Tracker.Start(new[] { rule });

        Assert.Equal(new uint[] { 201, 202 }, fixture.Attached.Select(p => p.ProcessId).OrderBy(id => id));
        Assert.Equal(new[] { ProxyPolicy }, Policies(fixture, 202));

        // One that starts later is matched from the table's event the same way.
        fixture.Machine.Start(203, "emu.exe", @"C:\Emu\emu.exe", "emu.exe -x");
        fixture.Inventory.Refresh();
        Assert.DoesNotContain(fixture.Attached, p => p.ProcessId == 203);
    }

    // The tree poller this replaces only ever saw processes that started while it was watching, so
    // a browser opened before the engine kept its tabs out of the redirect.
    [Fact]
    public void Children_that_were_already_running_are_adopted_too()
    {
        using var fixture = new Fixture();
        fixture.Machine
            .Start(100, "chrome.exe")
            .Start(101, "chrome.exe", parentPid: 100)
            .Start(102, "crashpad.exe", parentPid: 101);
        fixture.Inventory.Refresh();

        fixture.Tracker.Start(new[] { Rule("chrome.exe", ProxyPolicy) });

        // 101 matches the filter on its own; 102 is there only because its grandparent does.
        Assert.Equal(new uint[] { 100, 101, 102 }, fixture.Attached.Select(p => p.ProcessId).OrderBy(id => id));
        Assert.Equal(new[] { ProxyPolicy }, Policies(fixture, 102));
    }

    [Fact]
    public void Children_inherit_the_quic_block_and_follow_an_edit_that_flips_only_it()
    {
        using var fixture = new Fixture();
        fixture.Machine
            .Start(100, "chrome.exe")
            .Start(101, "helper.exe", parentPid: 100)
            .Start(102, "crashpad.exe", parentPid: 101);
        fixture.Inventory.Refresh();

        ProcessRule rule = Rule("chrome.exe", ProxyPolicy);
        rule.BlockQuic = false;
        fixture.Tracker.Start(new[] { rule });

        uint[] pids = { 100, 101, 102 };
        Assert.All(pids, pid => Assert.False(fixture.Tracker.IsQuicBlocked(pid)));

        foreach (bool blocked in new[] { true, false })
        {
            ProcessRule edited = Rule("chrome.exe", ProxyPolicy);
            edited.BlockQuic = blocked;
            fixture.Tracker.ApplyRules(new[] { edited });

            Assert.All(pids, pid => Assert.Equal(blocked, fixture.Tracker.IsQuicBlocked(pid)));
        }

        Assert.False(fixture.Tracker.IsQuicBlocked(999));
    }

    [Fact]
    public void A_process_named_directly_blocks_quic_unless_told_otherwise()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "a.exe").Start(200, "b.exe").Start(201, "c.exe", parentPid: 200);
        fixture.Inventory.Refresh();
        fixture.Tracker.Start(Array.Empty<ProcessRule>());

        fixture.Tracker.AttachProcessId(100, ProxyPolicy);
        fixture.Tracker.AttachProcessId(200, ProxyPolicy, blockQuic: false);

        Assert.True(fixture.Tracker.IsQuicBlocked(100));
        Assert.False(fixture.Tracker.IsQuicBlocked(200));
        Assert.False(fixture.Tracker.IsQuicBlocked(201));
    }

    [Fact]
    public void Children_inherit_remove_ech_and_follow_an_edit_that_flips_only_it()
    {
        using var fixture = new Fixture();
        fixture.Machine
            .Start(100, "chrome.exe")
            .Start(101, "helper.exe", parentPid: 100)
            .Start(102, "crashpad.exe", parentPid: 101);
        fixture.Inventory.Refresh();

        ProcessRule rule = Rule("chrome.exe", ProxyPolicy);
        rule.StripEch = true;
        fixture.Tracker.Start(new[] { rule });

        uint[] pids = { 100, 101, 102 };
        Assert.All(pids, pid => Assert.True(fixture.Tracker.IsEchStripped(pid)));

        foreach (bool strip in new[] { false, true })
        {
            ProcessRule edited = Rule("chrome.exe", ProxyPolicy);
            edited.StripEch = strip;
            fixture.Tracker.ApplyRules(new[] { edited });

            Assert.All(pids, pid => Assert.Equal(strip, fixture.Tracker.IsEchStripped(pid)));
        }

        Assert.False(fixture.Tracker.IsEchStripped(999));
    }

    [Fact]
    public void A_process_named_directly_keeps_ech_unless_told_otherwise()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "a.exe").Start(200, "b.exe").Start(201, "c.exe", parentPid: 200);
        fixture.Inventory.Refresh();
        fixture.Tracker.Start(Array.Empty<ProcessRule>());

        fixture.Tracker.AttachProcessId(100, ProxyPolicy);
        fixture.Tracker.AttachProcessId(200, ProxyPolicy, stripEch: true);

        Assert.False(fixture.Tracker.IsEchStripped(100));
        Assert.True(fixture.Tracker.IsEchStripped(200));
        Assert.True(fixture.Tracker.IsEchStripped(201));
    }

    // Windows never clears a parent id, so a long-lived process can name a pid that has since gone
    // to something unrelated — and adopting on that would redirect a stranger.
    [Fact]
    public void A_parent_that_started_after_its_supposed_child_is_not_a_parent()
    {
        var start = new DateTime(2026, 9, 7, 10, 0, 0, DateTimeKind.Utc);

        using var fixture = new Fixture();
        fixture.Machine
            .Start(100, "chrome.exe", startedUtc: start.AddMinutes(5))
            .Start(101, "stranger.exe", parentPid: 100, startedUtc: start);
        fixture.Inventory.Refresh();

        fixture.Tracker.Start(new[] { Rule("chrome.exe", ProxyPolicy) });

        Assert.Equal(new uint[] { 100 }, fixture.Attached.Select(p => p.ProcessId));
    }

    [Fact]
    public void A_filter_about_arguments_is_answered_from_the_table()
    {
        using var fixture = new Fixture();
        fixture.Machine
            .Start(100, "java.exe", commandLine: "java -jar minecraft.jar")
            .Start(200, "java.exe", commandLine: "java -jar build-tool.jar");
        fixture.Inventory.Refresh();

        int readsBefore = fixture.Machine.TotalDetailReads;
        fixture.Tracker.Start(new[] { ArgumentRule("java.exe", "minecraft", ProxyPolicy) });

        Assert.Equal(new uint[] { 100 }, fixture.Attached.Select(p => p.ProcessId));

        // Not one query: the command lines were already in the table. This is what a filter edit
        // used to cost 210ms per redirected process to answer.
        Assert.Equal(readsBefore, fixture.Machine.TotalDetailReads);
    }

    [Fact]
    public void A_changed_policy_reaches_the_process_without_detaching_it()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "chrome.exe");
        fixture.Inventory.Refresh();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) });
        fixture.Attached.Clear();

        fixture.Tracker.ApplyRules(new[] { Rule("chrome.exe", ProxyPolicy) });

        // Detaching and attaching again is what used to freeze the window on Save, and it dropped
        // every flow those processes had for an instant.
        Assert.Empty(fixture.Attached);
        Assert.Empty(fixture.Detached);
        Assert.Equal(new[] { ProxyPolicy }, Policies(fixture, 100));
    }

    [Fact]
    public void Children_follow_their_parents_new_policies()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "chrome.exe").Start(101, "crashpad.exe", parentPid: 100);
        fixture.Inventory.Refresh();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) });

        fixture.Tracker.ApplyRules(new[] { Rule("chrome.exe", ProxyPolicy) });

        Assert.Equal(new[] { ProxyPolicy }, Policies(fixture, 101));
    }

    [Fact]
    public void A_process_no_filter_describes_any_more_is_detached_and_its_children_with_it()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "chrome.exe").Start(101, "crashpad.exe", parentPid: 100);
        fixture.Inventory.Refresh();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) });

        fixture.Tracker.ApplyRules(new[] { Rule("firefox.exe", DirectPolicy) });

        Assert.Equal(new uint[] { 100, 101 }, fixture.Detached.Select(p => p.ProcessId).OrderBy(id => id));
        Assert.Empty(fixture.Tracker.Tracked);
    }

    [Fact]
    public void Saving_the_same_filters_again_changes_nothing()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "chrome.exe");
        fixture.Inventory.Refresh();

        ProcessRule[] rules = { Rule("chrome.exe", DirectPolicy) };
        fixture.Tracker.Start(rules);
        fixture.Attached.Clear();

        fixture.Tracker.ApplyRules(rules);

        Assert.Empty(fixture.Attached);
        Assert.Empty(fixture.Detached);
    }

    [Fact]
    public void A_process_named_directly_is_untouched_by_a_filter_edit()
    {
        using var fixture = new Fixture();
        fixture.Machine.Start(100, "anything.exe");
        fixture.Inventory.Refresh();
        fixture.Tracker.Start(Array.Empty<ProcessRule>());

        TrackedProcess? tracked = fixture.Tracker.AttachProcessId(100, ProxyPolicy);
        Assert.NotNull(tracked);

        fixture.Tracker.ApplyRules(new[] { Rule("something-else.exe", DirectPolicy) });

        // No filter claims it, so no filter edit can take it away.
        Assert.Empty(fixture.Detached);
        Assert.Equal(new[] { ProxyPolicy }, Policies(fixture, 100));
    }

    // ---- socket-sniffing mode: judged from a pid, not from a process event -------------------

    // The mode's whole decision. Nothing has told the tracker this process exists; the only thing
    // known about it is the pid that came off a socket event.
    [Fact]
    public void ShouldRedirect_says_yes_for_a_process_a_filter_describes()
    {
        using var fixture = new Fixture();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) }, attachFromProcessEvents: false);
        fixture.Machine.Start(100, "chrome.exe");

        Assert.True(fixture.Tracker.ShouldRedirect(100));
        // Saying yes attaches it, so the engine hears about it exactly as it would have from an event.
        Assert.Equal(new uint[] { 100 }, fixture.Attached.Select(pr => pr.ProcessId));
    }

    [Fact]
    public void ShouldRedirect_says_no_for_a_process_no_filter_describes()
    {
        using var fixture = new Fixture();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) }, attachFromProcessEvents: false);
        fixture.Machine.Start(100, "notepad.exe");

        Assert.False(fixture.Tracker.ShouldRedirect(100));
        Assert.Empty(fixture.Attached);
    }

    // A pid the machine has never had. Answering "no" would be a lie that sticks: the caller caches
    // it, and a process created a moment ago would be written off for the rest of its life.
    [Fact]
    public void ShouldRedirect_says_dont_know_for_a_process_it_cannot_read()
    {
        using var fixture = new Fixture();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) }, attachFromProcessEvents: false);

        Assert.Null(fixture.Tracker.ShouldRedirect(4242));
    }

    // The browser tab that connects before anything has looked at it: its own name matches nothing,
    // and the grandparent is what makes it ours.
    [Fact]
    public void ShouldRedirect_follows_the_parent_chain_to_a_tracked_ancestor()
    {
        using var fixture = new Fixture();
        // Started AFTER the tracker, so the opening sweep has not already claimed the tree: what
        // is being tested is the walk up from a pid, not that sweep.
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) }, attachFromProcessEvents: false);
        fixture.Machine
            .Start(100, "chrome.exe")
            .Start(200, "chrome_helper.exe", parentPid: 100)
            .Start(300, "chrome_tab.exe", parentPid: 200);
        fixture.Inventory.Refresh();
        Assert.Empty(fixture.Attached);

        // The root becomes ours the way it does in the real thing: when IT opens a socket.
        Assert.True(fixture.Tracker.ShouldRedirect(100));

        Assert.True(fixture.Tracker.ShouldRedirect(300));
        Assert.Equal(new[] { DirectPolicy }, Policies(fixture, 300));
        // Adopted down the chain, so the middle process is ours too rather than being skipped over.
        Assert.True(fixture.Tracker.TryGetPolicyIds(200, out _));
    }

    [Fact]
    public void ShouldRedirect_never_says_yes_to_this_process()
    {
        using var fixture = new Fixture();
        fixture.Tracker.Start(new[] { Rule("*", DirectPolicy) }, attachFromProcessEvents: false);

        Assert.False(fixture.Tracker.ShouldRedirect((uint)Environment.ProcessId));
    }

    // In this mode the table's start events are not what attaches anything — the socket is. A
    // process that merely starts must therefore stay untouched until it connects.
    [Fact]
    public void In_sniffing_mode_a_process_starting_attaches_nothing()
    {
        using var fixture = new Fixture();
        fixture.Tracker.Start(new[] { Rule("chrome.exe", DirectPolicy) }, attachFromProcessEvents: false);

        fixture.Machine.Start(100, "chrome.exe");
        fixture.Inventory.Refresh();

        Assert.Empty(fixture.Attached);
    }
}
