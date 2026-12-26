using System;
using System.Collections.Generic;
using System.Net;
using ProxyDivert.Core.Routing;
using ProxyDivert.Core.Routing.Compiled;
using ProxyDivert.Core.Routing.Enums;
using ProxyDivert.Core.Routing.Models;
using Xunit;

namespace ProxyDivert.Core.Tests;

public class RoutingPolicyResolverTests
{
    private static readonly Guid ProxyId = Guid.NewGuid();
    private static readonly Guid PolicyId = Guid.NewGuid();
    private const uint Pid = 1234;

    private static Outbound Socks5(bool enabled = true) => new Outbound
    {
        Id = ProxyId,
        Name = "socks5",
        Kind = OutboundKind.Socks5,
        Url = "socks5://127.0.0.1:1080",
        IsEnabled = enabled,
    };

    private static Outbound HttpProxy() => new Outbound
    {
        Id = ProxyId,
        Name = "http",
        Kind = OutboundKind.HttpProxy,
        Url = "http://127.0.0.1:8080",
    };

    // A policy is a list of destinations and the one way out they share, so the outbound is named
    // here rather than on each rule.
    private static RoutingPolicy Policy(params RoutingRule[] rules) => PolicyTo(ProxyId, rules);

    private static RoutingPolicy PolicyTo(Guid outboundId, params RoutingRule[] rules)
    {
        var policy = new RoutingPolicy { Id = PolicyId, Name = "test", OutboundId = outboundId };
        policy.Rules.AddRange(rules);
        return policy;
    }

    private static RoutingRule Rule(HostMatcherType matcher, string pattern, int order = 0, bool isNot = false)
        => new RoutingRule
        {
            Id = Guid.NewGuid(),
            Matcher = matcher,
            Pattern = pattern,
            Order = order,
            IsNot = isNot,
        };

    private static RoutingPolicyResolver Resolver(RoutingPolicy policy, params Outbound[] outbounds)
        => new RoutingPolicyResolver(
            new[] { policy },
            outbounds,
            new Dictionary<uint, IReadOnlyList<Guid>> { [Pid] = new[] { policy.Id } });

    private static RouteTarget Target(string? host, string address = "93.184.216.34", int port = 443, bool isUdp = false)
        => new RouteTarget(Pid, IPAddress.Parse(address), port, host, isUdp);

    [Fact]
    public void Matching_rule_wins_over_default()
    {
        var resolver = Resolver(Policy(Rule(HostMatcherType.Wildcard, "*.google.com")), Socks5());

        RouteDecision decision = resolver.Resolve(Target("www.google.com"));

        Assert.Equal(OutboundKind.Socks5, decision.Outbound.Kind);
        Assert.NotNull(decision.MatchedRule);
    }

    // Nothing claimed the connection, so it goes out as it would have without the tool at all.
    [Fact]
    public void Nothing_matching_goes_direct()
    {
        var resolver = Resolver(Policy(Rule(HostMatcherType.Wildcard, "*.google.com")), Socks5());

        RouteDecision decision = resolver.Resolve(Target("example.com"));

        Assert.Equal(OutboundKind.Direct, decision.Outbound.Kind);
        Assert.Null(decision.MatchedRule);
    }

    // Within a policy the rules still have an order, and the first one to match is the one the
    // decision names. Both rules here match, so only the order can tell them apart.
    [Fact]
    public void Rules_are_evaluated_in_order()
    {
        var suffixFirst = Rule(HostMatcherType.DomainSuffix, "google.com", order: 0);
        var wildcardSecond = Rule(HostMatcherType.Wildcard, "*.google.com", order: 1);
        var resolver = Resolver(Policy(wildcardSecond, suffixFirst), Socks5());

        RouteDecision decision = resolver.Resolve(Target("www.google.com"));

        Assert.Equal(HostMatcherType.DomainSuffix, decision.MatchedRule!.Matcher);
    }

    [Fact]
    public void IsNot_inverts_the_match()
    {
        var resolver = Resolver(
            Policy(Rule(HostMatcherType.DomainSuffix, "internal.local", isNot: true)),
            Socks5());

        Assert.Equal(OutboundKind.Socks5, resolver.Resolve(Target("example.com")).Outbound.Kind);
        Assert.Equal(OutboundKind.Direct, resolver.Resolve(Target("host.internal.local")).Outbound.Kind);
    }

    [Fact]
    public void Disabled_rule_is_skipped()
    {
        RoutingRule rule = Rule(HostMatcherType.Wildcard, "*");
        rule.IsEnabled = false;
        var resolver = Resolver(Policy(rule), Socks5());

        Assert.Equal(OutboundKind.Direct, resolver.Resolve(Target("example.com")).Outbound.Kind);
    }

    [Fact]
    public void A_policy_whose_outbound_is_disabled_is_skipped()
    {
        var resolver = Resolver(Policy(Rule(HostMatcherType.Wildcard, "*")), Socks5(enabled: false));

        Assert.Equal(OutboundKind.Direct, resolver.Resolve(Target("example.com")).Outbound.Kind);
    }

    // A filter can name several policies, and the order it names them in is the priority: every
    // rule of the first policy is tried before any rule of the second. Not a merge by Order across
    // policies — two policies written separately have overlapping Order numbers, and merging them
    // would route by whichever number happened to be smaller.
    [Fact]
    public void Policies_are_tried_in_the_order_the_filter_lists_them()
    {
        var first = new RoutingPolicy { Id = Guid.NewGuid(), Name = "first", OutboundId = ProxyId };
        first.Rules.Add(Rule(HostMatcherType.DomainSuffix, "example.com", order: 9));

        var second = new RoutingPolicy { Id = Guid.NewGuid(), Name = "second", OutboundId = Outbound.BlockId };
        second.Rules.Add(Rule(HostMatcherType.DomainSuffix, "example.com", order: 0));

        Assert.Equal(OutboundKind.Socks5, RouteThrough(new[] { first, second }, first.Id, second.Id));

        // The same two policies the other way round give the other answer, which is the whole point.
        Assert.Equal(OutboundKind.Block, RouteThrough(new[] { first, second }, second.Id, first.Id));
    }

    // No policy in the list claims the connection, so none of their outbounds applies to it. There
    // is no "default" left to fall to: it goes Direct.
    [Fact]
    public void Nothing_matching_any_policy_goes_direct()
    {
        var first = new RoutingPolicy { Id = Guid.NewGuid(), Name = "first", OutboundId = ProxyId };
        first.Rules.Add(Rule(HostMatcherType.DomainSuffix, "corp.local"));

        var second = new RoutingPolicy { Id = Guid.NewGuid(), Name = "second", OutboundId = Outbound.BlockId };
        second.Rules.Add(Rule(HostMatcherType.DomainSuffix, "intranet"));

        Assert.Equal(OutboundKind.Direct, RouteThrough(new[] { first, second }, first.Id, second.Id));
    }

    // A policy deleted while a filter still names it leaves the rest of the list working, rather
    // than dropping the process to the untracked default — which is Direct, i.e. a leak.
    [Fact]
    public void A_policy_that_no_longer_exists_is_skipped_not_fatal()
    {
        var live = new RoutingPolicy { Id = Guid.NewGuid(), Name = "live", OutboundId = ProxyId };
        live.Rules.Add(Rule(HostMatcherType.Wildcard, "*"));

        Assert.Equal(OutboundKind.Socks5, RouteThrough(new[] { live }, Guid.NewGuid(), live.Id));
    }

    private static OutboundKind RouteThrough(RoutingPolicy[] policies, params Guid[] chosen)
    {
        var resolver = new RoutingPolicyResolver(
            policies,
            new[] { Socks5() },
            new Dictionary<uint, IReadOnlyList<Guid>> { [Pid] = chosen });

        return resolver.Resolve(Target("www.example.com")).Outbound.Kind;
    }

    [Fact]
    public void Untracked_process_gets_the_fallback_policy()
    {
        var resolver = new RoutingPolicyResolver(
            new[] { Policy(Rule(HostMatcherType.Wildcard, "*")) },
            new[] { Socks5() },
            new Dictionary<uint, IReadOnlyList<Guid>>());

        RouteDecision decision = resolver.Resolve(new RouteTarget(999, IPAddress.Loopback, 443, "example.com"));

        Assert.Equal(OutboundKind.Direct, decision.Outbound.Kind);
    }

    // The same resolver, for a process whose filter does or does not block QUIC.
    private static RoutingPolicyResolver QuicResolver(RoutingPolicy policy, bool blockQuic, params Outbound[] outbounds)
    {
        var processes = new ProcessPolicyMap();
        processes.Set(Pid, new[] { policy.Id });
        processes.SetQuicBlocked(Pid, blockQuic);
        return new RoutingPolicyResolver(CompiledRuleSet.Compile(new[] { policy }), outbounds, processes);
    }

    // The leak this setting exists for: a policy naming a site cannot claim a datagram whose host
    // is unknown, so the QUIC used to leave direct while the site's TCP was blocked.
    [Theory]
    [InlineData(null)]
    [InlineData("example.com")]
    public void Quic_is_blocked_whatever_the_host_when_the_filter_says_so(string? host)
    {
        RoutingPolicy policy = PolicyTo(Outbound.BlockId, Rule(HostMatcherType.Wildcard, "*.google.com"));
        policy.UdpMode = UdpMode.Direct;
        var resolver = QuicResolver(policy, blockQuic: true, Socks5());

        RouteDecision decision = resolver.ResolveUdp(Target(host, port: 443, isUdp: true));

        Assert.Equal(OutboundKind.Block, decision.Outbound.Kind);
        Assert.Equal("QUIC blocked by the process filter", decision.Reason);
    }

    [Fact]
    public void Quic_is_blocked_even_when_the_outbound_could_carry_it()
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Wildcard, "*"));
        policy.UdpMode = UdpMode.ThroughOutbound;
        var resolver = QuicResolver(policy, blockQuic: true, Socks5());

        Assert.Equal(OutboundKind.Block,
            resolver.ResolveUdp(Target("www.google.com", port: 443, isUdp: true)).Outbound.Kind);
    }

    [Fact]
    public void Udp_on_other_ports_is_not_touched_by_the_quic_block()
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Wildcard, "*"));
        policy.UdpMode = UdpMode.ThroughOutbound;
        var resolver = QuicResolver(policy, blockQuic: true, Socks5());

        Assert.False(resolver.IsQuicBlocked(Pid, 8443));
        Assert.Equal(OutboundKind.Socks5,
            resolver.ResolveUdp(Target("www.google.com", port: 8443, isUdp: true)).Outbound.Kind);
    }

    [Fact]
    public void A_process_nothing_claims_keeps_its_quic()
    {
        var resolver = QuicResolver(Policy(Rule(HostMatcherType.Wildcard, "*")), blockQuic: true, Socks5());

        Assert.False(resolver.IsQuicBlocked(999, 443));
    }

    // With the block off, QUIC follows the decision its TCP twin would get, then UdpMode.
    [Theory]
    [InlineData(UdpMode.ThroughOutbound, OutboundKind.Socks5)]
    [InlineData(UdpMode.Direct, OutboundKind.Direct)]
    public void Quic_follows_the_udp_mode_when_the_filter_does_not_block_it(UdpMode mode, OutboundKind expected)
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Wildcard, "*"));
        policy.UdpMode = mode;
        var resolver = QuicResolver(policy, blockQuic: false, Socks5());

        Assert.False(resolver.IsQuicBlocked(Pid, 443));
        Assert.Equal(expected,
            resolver.ResolveUdp(Target("www.google.com", port: 443, isUdp: true)).Outbound.Kind);
    }

    private static RoutingPolicyResolver EchResolver(bool trackedStrips, params ProcessRule[] filters)
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Wildcard, "*"));
        var processes = new ProcessPolicyMap();
        processes.Set(Pid, new[] { policy.Id });
        processes.SetEchStripped(Pid, trackedStrips);
        return new RoutingPolicyResolver(
            CompiledRuleSet.Compile(new[] { policy }), new[] { Socks5() }, processes, processRules: filters);
    }

    private static ProcessRule Filter(bool stripEch, bool enabled = true, bool withPolicy = true)
        => new ProcessRule
        {
            Id = Guid.NewGuid(),
            StripEch = stripEch,
            IsEnabled = enabled,
            PolicyIds = withPolicy ? new List<Guid> { Guid.NewGuid() } : new List<Guid>(),
        };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_tracked_process_gets_its_own_filters_ech_setting(bool strips)
    {
        // Another filter saying the opposite changes nothing for a process that is tracked.
        var resolver = EchResolver(strips, Filter(stripEch: !strips));

        Assert.Equal(strips, resolver.ShouldStripEch(Pid));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(999u)]
    public void An_unknown_or_untracked_process_loses_ech_when_any_running_filter_asks(uint? pid)
    {
        Assert.True(EchResolver(false, Filter(stripEch: false), Filter(stripEch: true)).ShouldStripEch(pid));
        Assert.False(EchResolver(false, Filter(stripEch: false)).ShouldStripEch(pid));
        Assert.False(EchResolver(false).ShouldStripEch(pid));
    }

    [Fact]
    public void A_filter_that_does_not_run_asks_for_no_ech_removal()
    {
        Assert.False(EchResolver(false, Filter(stripEch: true, enabled: false)).ShouldStripEch(null));
        Assert.False(EchResolver(false, Filter(stripEch: true, withPolicy: false)).ShouldStripEch(null));
    }

    // A rule that sends a destination to Block sends its UDP there too, whatever the UDP mode.
    [Fact]
    public void Udp_to_a_blocked_destination_is_blocked()
    {
        RoutingPolicy policy = PolicyTo(Outbound.BlockId, Rule(HostMatcherType.Wildcard, "*"));
        policy.UdpMode = UdpMode.Direct;
        var resolver = Resolver(policy, Socks5());

        RouteDecision decision = resolver.ResolveUdp(Target("example.com", port: 12345, isUdp: true));

        Assert.Equal(OutboundKind.Block, decision.Outbound.Kind);
    }

    [Fact]
    public void Udp_through_an_outbound_that_cannot_carry_it_is_blocked_not_leaked()
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Wildcard, "*"));
        policy.UdpMode = UdpMode.ThroughOutbound;
        var resolver = Resolver(policy, HttpProxy());   // HTTP proxies cannot carry UDP

        RouteDecision decision = resolver.ResolveUdp(Target("example.com", port: 12345, isUdp: true));

        Assert.Equal(OutboundKind.Block, decision.Outbound.Kind);
    }

    [Fact]
    public void Udp_through_socks5_is_allowed()
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Wildcard, "*"));
        policy.UdpMode = UdpMode.ThroughOutbound;
        var resolver = Resolver(policy, Socks5());

        RouteDecision decision = resolver.ResolveUdp(Target("example.com", port: 12345, isUdp: true));

        Assert.Equal(OutboundKind.Socks5, decision.Outbound.Kind);
    }

    // A DNS query names a server nothing has taught us a name for, so every name matcher — the
    // catch-all "*" included — declines it and it falls through to Direct. That is the answer the
    // engine turns into "leave this flow alone", so it must stay Direct and not become Block.
    [Fact]
    public void Dns_with_no_name_falls_through_to_direct()
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Wildcard, "*"));
        policy.UdpMode = UdpMode.ThroughOutbound;
        var resolver = Resolver(policy, Socks5());

        RouteDecision decision = resolver.ResolveUdp(Target(host: null, address: "8.8.8.8", port: 53, isUdp: true));

        Assert.Equal(OutboundKind.Direct, decision.Outbound.Kind);
    }

    // ...and this is how the user asks for it back: a protocol rule needs no name, so it claims
    // the DNS the name matchers could not.
    [Fact]
    public void A_protocol_rule_claims_the_dns_that_name_rules_cannot()
    {
        RoutingPolicy policy = Policy(Rule(HostMatcherType.Protocol, "udp"));
        policy.UdpMode = UdpMode.ThroughOutbound;
        var resolver = Resolver(policy, Socks5());

        RouteDecision decision = resolver.ResolveUdp(Target(host: null, address: "8.8.8.8", port: 53, isUdp: true));

        Assert.Equal(OutboundKind.Socks5, decision.Outbound.Kind);
    }

    [Fact]
    public void A_udp_protocol_rule_leaves_tcp_alone()
    {
        var resolver = Resolver(Policy(Rule(HostMatcherType.Protocol, "udp")), Socks5());

        RouteDecision decision = resolver.Resolve(Target("example.com"));

        Assert.Equal(OutboundKind.Direct, decision.Outbound.Kind);
    }

    [Fact]
    public void A_tcp_protocol_rule_claims_tcp()
    {
        var resolver = Resolver(Policy(Rule(HostMatcherType.Protocol, "tcp")), Socks5());

        RouteDecision decision = resolver.Resolve(Target(host: null));

        Assert.Equal(OutboundKind.Socks5, decision.Outbound.Kind);
    }

    // Answers a different list each time it is asked, which is what the real table does while a
    // filter edit is re-describing processes in place.
    private sealed class ShiftingPolicySource : IProcessPolicySource
    {
        private readonly Guid[] _first;
        private readonly Guid[] _rest;

        public ShiftingPolicySource(Guid first, Guid rest)
        {
            _first = new[] { first };
            _rest = new[] { rest };
        }

        public int Reads { get; private set; }

        public bool IsQuicBlocked(uint processId) => false;

        public bool IsEchStripped(uint processId) => false;

        public bool TryGetPolicyIds(uint processId, out IReadOnlyList<Guid> policyIds)
        {
            policyIds = Reads++ == 0 ? _first : _rest;
            return true;
        }
    }

    // ResolveUdp used to ask twice: GetPolicy(pid) for the UDP settings, then Resolve(target) for
    // the rules. That was harmless while the resolver held a frozen copy of the table. It is not
    // harmless now that the table is read live — the two reads can land either side of a filter
    // edit, and the datagram is then answered with one policy's UdpMode against another policy's
    // rules, which is a combination the user never configured.
    [Fact]
    public void ResolveUdp_asks_which_policies_a_process_has_exactly_once()
    {
        var other = new RoutingPolicy { Id = Guid.NewGuid(), Name = "other", OutboundId = ProxyId };
        var source = new ShiftingPolicySource(PolicyId, other.Id);
        var resolver = new RoutingPolicyResolver(
            CompiledRuleSet.Compile(new[] { Policy(Rule(HostMatcherType.Wildcard, "*")), other }),
            new[] { Socks5() },
            source);

        resolver.ResolveUdp(Target("www.google.com", port: 443, isUdp: true));

        Assert.Equal(1, source.Reads);
    }

    // The same thing said in terms of the answer rather than the count: everything about one
    // datagram comes from one reading of the table.
    [Fact]
    public void ResolveUdp_answers_from_one_reading_and_not_a_mix_of_two()
    {
        // First reading: a policy that claims everything. Second: one with no rules at all.
        // Reading twice takes the settings off the first and the rules off the second, and the
        // datagram comes back under a policy the first reading never named.
        var claiming = new RoutingPolicy
        {
            Id = PolicyId,
            Name = "claiming",
            OutboundId = ProxyId,
            UdpMode = UdpMode.Direct,
        };
        claiming.Rules.Add(Rule(HostMatcherType.Wildcard, "*"));

        var empty = new RoutingPolicy { Id = Guid.NewGuid(), Name = "empty", OutboundId = ProxyId };
        var source = new ShiftingPolicySource(claiming.Id, empty.Id);
        var resolver = new RoutingPolicyResolver(
            CompiledRuleSet.Compile(new[] { claiming, empty }), new[] { Socks5() }, source);

        RouteDecision decision = resolver.ResolveUdp(Target("www.google.com", port: 443, isUdp: true));

        Assert.Equal(claiming.Id, decision.Policy.Id);
    }
}
