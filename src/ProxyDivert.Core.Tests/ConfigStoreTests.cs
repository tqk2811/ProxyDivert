using System;
using System.IO;
using ProxyDivert.Core.Configuration;
using ProxyDivert.Core.Configuration.Models;
using ProxyDivert.Core.Routing.Enums;
using ProxyDivert.Core.Processes;
using ProxyDivert.Core.Routing.Models;
using ProxyDivert.Core.Routing.Models.Conditions;
using System.Linq;
using System.Threading.Tasks;
using TqkLibrary.WinDivert.Redirect.Enums;
using Xunit;

namespace ProxyDivert.Core.Tests;

public class ConfigStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ProxyDivertTests", Guid.NewGuid().ToString("N"));

    private string ConfigPath => Path.Combine(_directory, "config.json");

    public ConfigStoreTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void Missing_file_yields_a_usable_default()
    {
        AppConfig config = new ConfigStore(ConfigPath).Load();

        Assert.NotEmpty(config.Policies);
        Assert.Contains(config.Outbounds, o => o.Kind == OutboundKind.Direct);
    }

    // The engine runs on a snapshot. A rule added to the window's list after the snapshot was
    // taken must not appear in it, and the secret an outbound needs to dial must survive the copy.
    [Fact]
    public void Clone_shares_nothing_with_the_original_and_keeps_secrets_readable()
    {
        AppConfig config = AppConfig.CreateDefault();
        config.Outbounds.Add(new Outbound
        {
            Id = Guid.NewGuid(),
            Name = "work",
            Kind = OutboundKind.Socks5,
            Url = "socks5://127.0.0.1:1080",
            Password = "hunter2",
        });
        config.ProcessRules.Add(new ProcessRule { Id = Guid.NewGuid(), Name = "chrome", PolicyIds = { config.Policies[0].Id } });

        AppConfig snapshot = ConfigStore.Clone(config);
        config.ProcessRules.Add(new ProcessRule { Id = Guid.NewGuid(), Name = "added later" });
        config.Policies[0].Name = "renamed later";

        Assert.Single(snapshot.ProcessRules);
        Assert.NotSame(config.ProcessRules[0], snapshot.ProcessRules[0]);
        Assert.Equal("Default", snapshot.Policies[0].Name);
        Assert.Equal("hunter2", snapshot.Outbounds.Single(o => o.Name == "work").Password);
    }

    [Fact]
    public void Round_trips_rules_and_policies()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        Guid policyId = Guid.NewGuid();
        config.Policies.Add(new RoutingPolicy { Id = policyId, Name = "mine" });
        config.Policies[1].Rules.Add(new RoutingRule
        {
            Id = Guid.NewGuid(),
            Matcher = HostMatcherType.Wildcard,
            Pattern = "*.google.com",
            Order = 5,
        });
        config.ProcessRules.Add(new ProcessRule
        {
            Id = Guid.NewGuid(),
            Name = "Chrome",
            PolicyIds = { policyId },
            Condition = new ConditionGroup
            {
                Operator = ConditionOperator.All,
                Children =
                {
                    new ProcessNameCondition { Matcher = ProcessMatcherType.ExeName, Pattern = "chrome.exe" },
                    new CommandLineCondition
                    {
                        Matcher = ArgumentMatcherType.Contains,
                        Pattern = "--profile-directory",
                        Negate = true,
                    },
                },
            },
        });

        store.Save(config);
        AppConfig loaded = new ConfigStore(ConfigPath).Load();

        RoutingRule rule = Assert.Single(loaded.Policies[1].Rules);
        Assert.Equal(HostMatcherType.Wildcard, rule.Matcher);
        Assert.Equal("*.google.com", rule.Pattern);
        Assert.Equal(5, rule.Order);

        // The condition tree is written through a type discriminator, so this is also the check
        // that a group comes back as a group and a leaf as the right kind of leaf.
        ProcessRule filter = Assert.Single(loaded.ProcessRules);
        Assert.Equal("Chrome", filter.Name);
        var group = Assert.IsType<ConditionGroup>(filter.Condition);
        Assert.Equal(ConditionOperator.All, group.Operator);

        var name = Assert.IsType<ProcessNameCondition>(group.Children[0]);
        Assert.Equal("chrome.exe", name.Pattern);

        var arguments = Assert.IsType<CommandLineCondition>(group.Children[1]);
        Assert.Equal("--profile-directory", arguments.Pattern);
        Assert.True(arguments.Negate);
    }

    // The setting moved from the policy to the filter: it is written on the filter, and a file that
    // still carries it on a policy loads with the filter's default.
    [Fact]
    public void Block_quic_round_trips_on_the_filter_and_an_old_policy_property_is_ignored()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        config.ProcessRules.Add(new ProcessRule { Id = Guid.NewGuid(), Name = "off", BlockQuic = false });
        store.Save(config);

        Assert.False(new ConfigStore(ConfigPath).Load().ProcessRules.Single().BlockQuic);

        string json = File.ReadAllText(ConfigPath);
        json = json.Replace("\"BlockQuic\": false,", string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("BlockQuic", json, StringComparison.Ordinal);
        json = json.Replace("\"UdpMode\":", "\"BlockQuic\": false, \"UdpMode\":", StringComparison.Ordinal);
        Assert.Contains("BlockQuic", json, StringComparison.Ordinal);
        File.WriteAllText(ConfigPath, json);

        AppConfig loaded = new ConfigStore(ConfigPath).Load();
        Assert.True(loaded.ProcessRules.Single().BlockQuic);
        Assert.NotEmpty(loaded.Policies);
    }

    [Fact]
    public void Remove_ech_is_off_by_default_and_round_trips_on_the_filter()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        config.ProcessRules.Add(new ProcessRule { Id = Guid.NewGuid(), Name = "plain" });
        config.ProcessRules.Add(new ProcessRule { Id = Guid.NewGuid(), Name = "stripped", StripEch = true });
        store.Save(config);

        Assert.Equal(new[] { false, true }, new ConfigStore(ConfigPath).Load().ProcessRules.Select(r => r.StripEch));

        // A file written before the setting existed.
        string json = File.ReadAllText(ConfigPath)
            .Replace("\"StripEch\": false,", string.Empty, StringComparison.Ordinal)
            .Replace("\"StripEch\": true,", string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("StripEch", json, StringComparison.Ordinal);
        File.WriteAllText(ConfigPath, json);

        Assert.All(new ConfigStore(ConfigPath).Load().ProcessRules, r => Assert.False(r.StripEch));
    }

    [Fact]
    public void Password_is_stored_in_clear_text_and_comes_back_as_written()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        config.Outbounds.Add(new Outbound
        {
            Id = Guid.NewGuid(),
            Name = "proxy",
            Kind = OutboundKind.Socks5,
            Url = "socks5://127.0.0.1:1080",
            Username = "user",
            Password = "s3cret-passw0rd",
        });

        store.Save(config);

        // Readable and editable by hand on purpose: the file is the only place a password lives,
        // and a user moving their setup to another machine must be able to take it with them.
        string json = File.ReadAllText(ConfigPath);
        Assert.Contains("s3cret-passw0rd", json, StringComparison.Ordinal);

        AppConfig loaded = new ConfigStore(ConfigPath).Load();
        Outbound outbound = loaded.Outbounds.Find(o => o.Name == "proxy")!;
        Assert.Equal("s3cret-passw0rd", outbound.Password);
    }

    [Fact]
    public void Saving_does_not_touch_the_live_objects()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        var outbound = new Outbound
        {
            Id = Guid.NewGuid(),
            Name = "proxy",
            Kind = OutboundKind.Socks5,
            Url = "socks5://127.0.0.1:1080",
            Username = "user",
            Password = "plain",
        };
        config.Outbounds.Add(outbound);

        store.Save(config);

        // The engine keeps using these objects to build proxy sources, so Save must serialise them
        // rather than rewrite them: anything altered in place would break authentication until the
        // next restart.
        Assert.Equal("plain", outbound.Password);
    }

    [Fact]
    public void Corrupted_file_is_set_aside_and_a_default_is_returned()
    {
        File.WriteAllText(ConfigPath, "{ this is not json");

        AppConfig config = new ConfigStore(ConfigPath).Load();

        Assert.NotEmpty(config.Policies);
        Assert.True(File.Exists(ConfigPath + ".bak"));
    }

    // For a while the outbound grid let a click land on the type picker of a row that was never
    // meant to take one — the grid was read-only, which stops text cells but not combo columns —
    // so Direct could be saved as an HTTP proxy with no URL. Everything routed to Direct then goes
    // to a proxy that is not there. The interface no longer allows it; a file already written that
    // way has to come back usable.
    [Fact]
    public void A_built_in_outbound_that_was_edited_into_something_else_comes_back_as_itself()
    {
        File.WriteAllText(ConfigPath, $$"""
            {
              "Outbounds": [
                {
                  "Id": "{{Outbound.DirectId}}", "Name": "Direct", "Kind": "HttpProxy",
                  "Url": "http://127.0.0.1:8080", "Username": "u", "Password": "p",
                  "IsEnabled": false
                },
                { "Id": "{{Outbound.BlockId}}", "Name": "Block", "Kind": "Socks5" }
              ],
              "Policies": [], "ProcessRules": []
            }
            """);

        AppConfig config = new ConfigStore(ConfigPath).Load();

        Outbound direct = config.Outbounds.Single(o => o.Id == Outbound.DirectId);
        Assert.Equal(OutboundKind.Direct, direct.Kind);
        Assert.Null(direct.Url);
        Assert.Null(direct.Username);
        Assert.Null(direct.Password);
        Assert.True(direct.IsEnabled);

        Assert.Equal(OutboundKind.Block, config.Outbounds.Single(o => o.Id == Outbound.BlockId).Kind);

        // The name is the one thing that is the user's to change: rules point at these by id.
        Assert.Equal("Direct", direct.Name);
    }

    [Fact]
    public void The_ipv6_mode_survives_a_save_and_load()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        config.Ipv6 = Ipv6Mode.Block;
        config.Outbounds.Add(new Outbound
        {
            Id = Guid.NewGuid(),
            Name = "vpn-ish",
            Kind = OutboundKind.Socks5,
            Url = "socks5://127.0.0.1:1080",
            Ipv6Support = Ipv6Support.Disabled,
        });

        store.Save(config);
        AppConfig loaded = store.Load();

        Assert.Equal(Ipv6Mode.Block, loaded.Ipv6);
        Assert.Equal(Ipv6Support.Disabled, loaded.Outbounds.Single(o => o.Name == "vpn-ish").Ipv6Support);
        // A brand-new outbound has no answer for this yet, and must not pretend it does.
        Assert.Equal(Ipv6Support.Auto, loaded.Outbounds.Single(o => o.Kind == OutboundKind.Direct).Ipv6Support);
    }

    // The window saves on the UI thread and the engine's worker queue saves after applying a
    // configuration. Both used to write the same fixed ".tmp" beside the config, so one could
    // truncate what the other had just written and then swap the stump in as the real file — the
    // user's whole setup gone, with no backup of a file that loaded fine.
    [Fact]
    public void Saving_from_two_threads_at_once_leaves_one_readable_config_and_no_litter()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        config.ProcessRules.Add(new ProcessRule
        {
            Id = Guid.NewGuid(),
            Name = "chrome",
            Condition = ConditionGroup.CreateDefault("chrome.exe"),
            PolicyIds = { config.Policies[0].Id },
        });

        Parallel.For(0, 40, _ => new ConfigStore(ConfigPath).Save(config));

        AppConfig loaded = store.Load();
        Assert.Equal("chrome", loaded.ProcessRules.Single().Name);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    // The DNS section used to carry "Mode", and for a while "Redirect". There is no migration: a
    // file still holding either must load, with the endpoint it named kept.
    [Fact]
    public void A_config_with_the_old_dns_keys_loads()
    {
        File.WriteAllText(ConfigPath,
            "{ \"Dns\": { \"Mode\": \"DnsOverHttps\", \"Redirect\": \"WholeMachine\", "
            + "\"DohEndpoint\": \"https://9.9.9.9/dns-query\" } }");

        AppConfig loaded = new ConfigStore(ConfigPath).Load();

        Assert.Equal("https://9.9.9.9/dns-query", loaded.Dns.DohEndpoint);
    }

    [Fact]
    public void Policy_secure_dns_flags_round_trip()
    {
        var store = new ConfigStore(ConfigPath);
        AppConfig config = AppConfig.CreateDefault();
        Guid policyId = Guid.NewGuid();
        config.Policies.Add(new RoutingPolicy
        {
            Id = policyId,
            Name = "dns",
            SecureDnsProcess = true,
            SecureDnsSystem = true,
            SecureDnsFallbackToPlain = true,
            DohEndpoint = "https://dns.quad9.net/dns-query",
        });
        store.Save(config);

        RoutingPolicy loaded = store.Load().Policies.Single(p => p.Id == policyId);
        Assert.True(loaded.SecureDnsProcess);
        Assert.True(loaded.SecureDnsSystem);
        Assert.True(loaded.SecureDnsFallbackToPlain);
        Assert.Equal("https://dns.quad9.net/dns-query", loaded.DohEndpoint);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { }
    }
}
