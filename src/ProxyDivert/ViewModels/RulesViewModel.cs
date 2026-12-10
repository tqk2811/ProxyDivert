using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ProxyDivert.Core.Routing.Compiled;
using ProxyDivert.Core.Routing.Enums;
using ProxyDivert.Core.Routing.Models;
using ProxyDivert.Localization;
using ProxyDivert.Services;
using ProxyDivert.ViewModels.Models;

namespace ProxyDivert.ViewModels;

// The Rules tab: policies and their ordered rule lists.
//
// Order is an explicit number rather than list position, so moving a rule is a renumber of the two
// rows involved instead of a rebuild — and the saved file keeps the order even if something else
// reorders the list.
//
// Both lists hold row view models over the configuration's own objects. A policy and a rule are
// plain data with nothing to raise a change, and the tab used to work around that by taking a row
// out of its collection and putting it straight back.
public sealed partial class RulesViewModel : ObservableObject
{
    private readonly AppServices _services;

    public ObservableCollection<PolicyRowViewModel> Policies { get; }
        = new ObservableCollection<PolicyRowViewModel>();

    public ObservableCollection<RuleRowViewModel> Rules { get; }
        = new ObservableCollection<RuleRowViewModel>();

    public ObservableCollection<Outbound> Outbounds { get; } = new ObservableCollection<Outbound>();

    public Array Matchers { get; } = Enum.GetValues(typeof(HostMatcherType));

    public Array UdpModes { get; } = Enum.GetValues(typeof(UdpMode));

    // null first: the policy follows its outbound's split mode, shown as the empty choice.
    public IReadOnlyList<AntiDpiSplitMode?> PolicyAntiDpiSplitModes { get; } = new AntiDpiSplitMode?[]
    {
        null, AntiDpiSplitMode.TcpSegments, AntiDpiSplitMode.TlsRecords,
    };

    [ObservableProperty]
    private PolicyRowViewModel? _selectedPolicy;

    [ObservableProperty]
    private RuleRowViewModel? _selectedRule;

    /// <summary>The row being renamed right now, or null. That row draws a box instead of text.</summary>
    [ObservableProperty]
    private PolicyRowViewModel? _renamingPolicy;

    /// <summary>What is in the rename box. Only means anything while <see cref="RenamingPolicy"/> is set.</summary>
    [ObservableProperty]
    private string _policyName = string.Empty;

    /// <summary>How wide this tab's columns were left, kept between runs.</summary>
    public GridLayoutSection ColumnLayout { get; }

    public RulesViewModel(AppServices services)
    {
        _services = services;
        ColumnLayout = services.GridLayout.Section("policyRules");
        Reload();
    }

    public void Reload()
    {
        Guid? previous = SelectedPolicy?.Id;

        Policies.Clear();
        foreach (RoutingPolicy policy in _services.Config.Policies)
            Policies.Add(new PolicyRowViewModel(policy));

        Outbounds.Clear();
        foreach (Outbound outbound in _services.Config.Outbounds) Outbounds.Add(outbound);

        SelectedPolicy = Policies.FirstOrDefault(p => p.Id == previous) ?? Policies.FirstOrDefault();
        CheckPatterns();
    }

    /// <summary>
    /// The rules whose pattern cannot be parsed, one per line, or null while every pattern is
    /// usable.
    /// </summary>
    /// <remarks>
    /// Such a rule matches nothing, on every connection, for as long as it stays in the list — and
    /// with Not ticked it claims everything instead. The row says so on its own cell; this is the
    /// list of all of them, because a filter can name several policies and only one of them is on
    /// screen at a time.
    /// </remarks>
    [ObservableProperty]
    private string? _patternProblems;

    public bool HasPatternProblems => !string.IsNullOrEmpty(PatternProblems);

    partial void OnPatternProblemsChanged(string? value) => OnPropertyChanged(nameof(HasPatternProblems));

    internal void CheckPatterns()
    {
        // The same compile the engine does, so what is shown here is what the engine will use — not
        // a second opinion written to agree with it.
        IReadOnlyList<RulePatternError> errors = CompiledRuleSet.Compile(_services.Config.Policies).Errors;
        PatternProblems = errors.Count == 0 ? null : string.Join(Environment.NewLine, errors);
    }

    // Every command that edits a rule ends here, so the check happens on each of them rather than
    // only when the tab is opened again.
    private void SaveAndApply()
    {
        _services.SaveAndApply();
        CheckPatterns();
    }

    // ==== the policy's anti-DPI boxes ====
    //
    // Only usable when the policy's outbound has something to split: TLS for Direct and the plain
    // proxies, CONNECT for the proxies alone. Ticks on an outbound that cannot use them are kept,
    // greyed out, and ignored when connecting — switching back brings them back.

    public bool SelectedPolicySupportsAntiDpi => SelectedPolicyOutbound()?.SupportsAntiDpi == true;

    public bool SelectedPolicySupportsAntiDpiConnect => SelectedPolicyOutbound()?.SupportsAntiDpiConnect == true;

    // ==== the policy's secure DNS boxes ====
    //
    // A Block outbound has nothing to carry a DoH request, so both are greyed out; the built-in
    // Default policy has no domain rules, so it cannot take the system switch either. The
    // fallback only means something while one of the two is on.

    // Suggestions for the policy's own DoH server box; empty keeps the one in Settings.
    public IReadOnlyList<DohEndpointPreset> DohEndpointPresets => DohEndpointPreset.All;

    public bool SelectedPolicyAllowsSecureDnsProcess
        => SelectedPolicy is not null && SelectedPolicyOutbound()?.Kind != OutboundKind.Block;

    public bool SelectedPolicyAllowsSecureDnsSystem
        => SelectedPolicyAllowsSecureDnsProcess && SelectedPolicy is { IsBuiltIn: false };

    public bool SelectedPolicyAllowsSecureDnsFallback
        => SelectedPolicy is not null
           && ((SelectedPolicyAllowsSecureDnsProcess && SelectedPolicy.SecureDnsProcess)
               || (SelectedPolicyAllowsSecureDnsSystem && SelectedPolicy.SecureDnsSystem));

    private Outbound? SelectedPolicyOutbound()
        => SelectedPolicy is null ? null : Outbounds.FirstOrDefault(o => o.Id == SelectedPolicy.OutboundId);

    private void RaiseAntiDpiSupport()
    {
        OnPropertyChanged(nameof(SelectedPolicySupportsAntiDpi));
        OnPropertyChanged(nameof(SelectedPolicySupportsAntiDpiConnect));
        RaiseSecureDnsSupport();
    }

    private void RaiseSecureDnsSupport()
    {
        OnPropertyChanged(nameof(SelectedPolicyAllowsSecureDnsProcess));
        OnPropertyChanged(nameof(SelectedPolicyAllowsSecureDnsSystem));
        OnPropertyChanged(nameof(SelectedPolicyAllowsSecureDnsFallback));
    }

    private void OnSelectedPolicyPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PolicyRowViewModel.OutboundId)) RaiseAntiDpiSupport();
        else if (e.PropertyName is nameof(PolicyRowViewModel.SecureDnsProcess) or nameof(PolicyRowViewModel.SecureDnsSystem))
            RaiseSecureDnsSupport();
    }

    partial void OnSelectedPolicyChanging(PolicyRowViewModel? value)
    {
        if (SelectedPolicy != null) SelectedPolicy.PropertyChanged -= OnSelectedPolicyPropertyChanged;
    }

    /// <summary>
    /// False for the built-in Default policy: its name and rules are fixed, only the
    /// outbound/UDP/QUIC/anti-DPI settings under the grid stay editable.
    /// </summary>
    public bool CanEditSelectedPolicy => SelectedPolicy?.Model.IsBuiltIn == false;

    partial void OnSelectedPolicyChanged(PolicyRowViewModel? value)
    {
        OnPropertyChanged(nameof(CanEditSelectedPolicy));
        RemovePolicyCommand.NotifyCanExecuteChanged();
        AddRuleCommand.NotifyCanExecuteChanged();
        RemoveRuleCommand.NotifyCanExecuteChanged();
        MoveUpCommand.NotifyCanExecuteChanged();
        MoveDownCommand.NotifyCanExecuteChanged();
        if (value != null) value.PropertyChanged += OnSelectedPolicyPropertyChanged;
        RaiseAntiDpiSupport();

        Rules.Clear();
        SelectedRule = null;
        if (value is null) return;

        foreach (RoutingRule rule in value.Model.Rules.OrderBy(r => r.Order))
            Rules.Add(new RuleRowViewModel(rule));
    }

    // ==== renaming a policy, in place in the list ====
    //
    // The name is the only thing about a policy said in words, and it is what every process filter
    // shows to say where its traffic goes, so "Policy 2" forever makes the filter list unreadable.
    // Double-clicking the row turns it into a box; the edit lands when the box loses focus or on
    // Enter, and Escape drops it.

    /// <summary>Starts renaming one row. The list draws a box in place of that row's text.</summary>
    [RelayCommand]
    public void BeginRename(PolicyRowViewModel? policy)
    {
        if (policy is null || policy.Model.IsBuiltIn) return;

        PolicyName = policy.Name;
        RenamingPolicy = policy;
    }

    /// <summary>
    /// Takes what was typed. A blank name is dropped rather than stored — a row with no text is a
    /// row nobody can point at, and every filter that names this policy would show a gap.
    /// </summary>
    [RelayCommand]
    public void CommitRename()
    {
        PolicyRowViewModel? policy = RenamingPolicy;
        if (policy is null) return;

        RenamingPolicy = null;
        if (policy.Model.IsBuiltIn) return;

        string name = (PolicyName ?? string.Empty).Trim();
        if (name.Length == 0 || name == policy.Name) return;

        // The row raises the change itself, so the list redraws where it stands. It used to be
        // taken out of the collection and put back — the only way to make WPF read a plain model
        // again — and that unselected the policy, which emptied the rule grid underneath.
        policy.Name = name;

        SaveAndApply();
    }

    [RelayCommand]
    public void CancelRename() => RenamingPolicy = null;

    [RelayCommand]
    private void AddPolicy()
    {
        var policy = new RoutingPolicy
        {
            Id = Guid.NewGuid(),
            Name = LocalizationManager.Format("Str.Rules.NewPolicy", Policies.Count + 1),
        };
        _services.Config.Policies.Add(policy);

        var row = new PolicyRowViewModel(policy);
        Policies.Add(row);
        SelectedPolicy = row;
        SaveAndApply();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedPolicy))]
    private void RemovePolicy()
    {
        PolicyRowViewModel? policy = SelectedPolicy;
        if (policy is null || policy.Model.IsBuiltIn) return;

        // The configuration takes the policy out of every filter that named it, and refuses when
        // this is the last one — a filter must always have somewhere to point, because catching
        // processes and then having no rules at all sends them out direct rather than stopping.
        // None of that is the grid's business; the grid only follows what happened.
        if (!_services.Config.RemovePolicy(policy.Id)) return;

        Policies.Remove(policy);
        SelectedPolicy = Policies.FirstOrDefault();
        SaveAndApply();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedPolicy))]
    private void AddRule()
    {
        PolicyRowViewModel? policy = SelectedPolicy;
        if (policy is null || policy.Model.IsBuiltIn) return;

        var rule = new RoutingRule
        {
            Id = Guid.NewGuid(),
            Matcher = HostMatcherType.Wildcard,
            Pattern = "*.example.com",
            Order = policy.Model.Rules.Count == 0 ? 0 : policy.Model.Rules.Max(r => r.Order) + 1,
        };
        policy.Model.Rules.Add(rule);

        var row = new RuleRowViewModel(rule);
        Rules.Add(row);
        SelectedRule = row;
        SaveAndApply();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedPolicy))]
    private void RemoveRule()
    {
        PolicyRowViewModel? policy = SelectedPolicy;
        RuleRowViewModel? rule = SelectedRule;
        if (policy is null || rule is null || policy.Model.IsBuiltIn) return;

        policy.Model.Rules.Remove(rule.Model);
        Rules.Remove(rule);
        SelectedRule = null;
        SaveAndApply();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedPolicy))]
    private void MoveUp() => Move(-1);

    [RelayCommand(CanExecute = nameof(CanEditSelectedPolicy))]
    private void MoveDown() => Move(+1);

    private void Move(int delta)
    {
        RuleRowViewModel? rule = SelectedRule;
        if (rule is null || SelectedPolicy?.Model.IsBuiltIn != false) return;

        int index = Rules.IndexOf(rule);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= Rules.Count) return;

        Rules.Move(index, target);
        // Renumber the whole list: gaps and duplicates from earlier edits disappear here.
        for (int i = 0; i < Rules.Count; i++) Rules[i].Model.Order = i;
        SelectedRule = rule;
        SaveAndApply();
    }
}
