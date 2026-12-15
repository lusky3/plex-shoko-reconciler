using Shoko.Plugin.PlexReconciler.Domain;
using Shoko.Plugin.PlexReconciler.Runtime;

namespace Shoko.Plugin.PlexReconciler.Tests;

public sealed class RunScopeTests
{
    private static ReconcileAction Action(ActionKind kind, Rule rule, int? fileId, params int[] eids) => new(
        kind, rule, "rk", fileId, 9000, eids, null, "test");

    private static RunScope Eids(params int[] eids) => new(Eids: eids.ToHashSet());

    [Theory]
    [InlineData(Rule.R1, ActionKind.MarkPlexPlayed)]
    [InlineData(Rule.R2, ActionKind.SetFileWatched)]
    [InlineData(Rule.R3, ActionKind.SetFileWatched)]
    public void AnActionIsListedAndExecutedOnlyWhenItsEpisodesIntersectTheScope(Rule rule, ActionKind kind)
    {
        var action = Action(kind, rule, 1, 5, 6);

        Assert.True(Eids(6).Lists(action));
        Assert.True(Eids(6).Executes(action));
        Assert.True(Eids(6, 7).Lists(action));
        Assert.False(Eids(7).Lists(action));
        Assert.False(Eids(7).Executes(action));
    }

    [Fact]
    public void AReportOnlyRowWithoutEpisodesIsNotListedUnderAnEidsScope()
    {
        var report = Action(ActionKind.Report, Rule.R4, null);

        Assert.False(Eids(5).Lists(report));
        Assert.False(Eids(5).Executes(report));
        Assert.True(RunScope.Full.Lists(report));
        Assert.True(Eids(5).Lists(Action(ActionKind.Report, Rule.R4, null, 5)));
    }

    [Fact]
    public void AnEmptyEidsScopeMatchesNothing()
    {
        Assert.False(Eids().Lists(Action(ActionKind.SetFileWatched, Rule.R2, 1, 5)));
    }

    [Fact]
    public void EidsCombineWithTheFileRuleAndRatingKeyConditions()
    {
        var action = Action(ActionKind.SetFileWatched, Rule.R2, 1, 5, 6);
        var eids = new HashSet<int> { 6 };

        Assert.True(new RunScope(FileId: 1, Eids: eids).Executes(action));
        Assert.False(new RunScope(FileId: 2, Eids: eids).Executes(action));
        Assert.False(new RunScope(FileId: 1, Eids: new HashSet<int> { 7 }).Executes(action));
        Assert.False(new RunScope(Rules: new HashSet<Rule> { Rule.R1 }, Eids: eids).Executes(action));
        Assert.True(new RunScope(Rules: new HashSet<Rule> { Rule.R2 }, Eids: eids).Executes(action));
        Assert.True(new RunScope(RatingKeys: new HashSet<string> { "rk" }, Eids: eids).Lists(action));
        Assert.False(new RunScope(RatingKeys: new HashSet<string> { "other" }, Eids: eids).Lists(action));
    }

    [Fact]
    public void AScopeWithoutEidsBehavesAsBefore()
    {
        Assert.True(RunScope.Full.Lists(Action(ActionKind.SetFileWatched, Rule.R2, 1, 5)));
        Assert.Null(RunScope.Full.Eids);
    }
}
