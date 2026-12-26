using System;
using System.Linq;
using ProxyDivert.Core.Routing.Models;
using ProxyDivert.ViewModels;
using ProxyDivert.ViewModels.Conditions;
using Xunit;

namespace ProxyDivert.Core.Tests;

// Closing the filter window asks whether to save, and it asks only when there is something to
// lose. Both halves of that matter: a question nobody needs teaches the user to dismiss it without
// reading, and a missing question throws an edit away without a word.
public class ProcessFilterDirtyTests
{
    private static readonly RoutingPolicy Work = new RoutingPolicy { Id = Guid.NewGuid(), Name = "Work" };
    private static readonly RoutingPolicy Games = new RoutingPolicy { Id = Guid.NewGuid(), Name = "Games" };

    private static RoutingPolicy[] All => new[] { Work, Games };

    private static ProcessFilterViewModel Open()
        => new ProcessFilterViewModel(
            new ProcessRule { Id = Guid.NewGuid(), Name = "test", PolicyIds = { Work.Id } },
            All);

    // Building the list numbers the ticked rows and writes the summary line, and none of that is
    // the user editing anything.
    [Fact]
    public void Opening_a_filter_is_not_an_edit()
    {
        Assert.False(Open().IsDirty);
    }

    [Fact]
    public void Renaming_is_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.Name = "chrome";

        Assert.True(model.IsDirty);
    }

    [Fact]
    public void Following_child_processes_is_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.IncludeChildren = !model.IncludeChildren;

        Assert.True(model.IsDirty);
    }

    [Fact]
    public void Blocking_quic_is_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.BlockQuic = !model.BlockQuic;

        Assert.True(model.IsDirty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_quic_block_is_loaded_and_written_back(bool blocked)
    {
        var rule = new ProcessRule { Id = Guid.NewGuid(), Name = "test", BlockQuic = blocked };
        var model = new ProcessFilterViewModel(rule, All);
        Assert.Equal(blocked, model.BlockQuic);

        model.BlockQuic = !blocked;
        model.ApplyTo(rule);

        Assert.Equal(!blocked, rule.BlockQuic);
        Assert.Equal(!blocked, new ProcessFilterRowViewModel(rule).BlockQuic);
    }

    [Fact]
    public void Removing_ech_is_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.StripEch = !model.StripEch;

        Assert.True(model.IsDirty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Remove_ech_is_loaded_and_written_back(bool strip)
    {
        var rule = new ProcessRule { Id = Guid.NewGuid(), Name = "test", StripEch = strip };
        var model = new ProcessFilterViewModel(rule, All);
        Assert.Equal(strip, model.StripEch);

        model.StripEch = !strip;
        model.ApplyTo(rule);

        Assert.Equal(!strip, rule.StripEch);
        Assert.Equal(!strip, new ProcessFilterRowViewModel(rule).StripEch);
    }

    [Fact]
    public void Ticking_a_policy_is_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.Policies.Single(p => p.Name == "Games").IsSelected = true;

        Assert.True(model.IsDirty);
    }

    [Fact]
    public void Moving_a_policy_is_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.MovePolicyDownCommand.Execute(model.Policies[0]);

        Assert.True(model.IsDirty);
    }

    [Fact]
    public void Adding_a_condition_is_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.Root.AddConditionCommand.Execute(null);

        Assert.True(model.IsDirty);
    }

    // The flag that tells the window where to put the caret is the row's own business and not the
    // filter's: the view clears it as soon as it has moved the caret, which is not an edit either.
    [Fact]
    public void The_caret_moving_to_a_new_row_is_not_an_edit()
    {
        ProcessFilterViewModel model = Open();
        model.Root.AddConditionCommand.Execute(null);
        model.IsDirty = false;

        var added = (ConditionLeafViewModel)model.Root.Children.Last();
        added.IsNew = false;

        Assert.False(model.IsDirty);
    }
}
