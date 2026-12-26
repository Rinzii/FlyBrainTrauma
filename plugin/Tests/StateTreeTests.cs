using System;
using System.Collections.Generic;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class StateTreeTests
{
    private const float Step = 1f / 60f;

    private sealed class Body
    {
        public bool Armed;
        public bool Burning;
        public bool Near;
        public StateStatus Work;
        public List<string> Log { get; } = new();
    }

    private static StateTree<Body>.State Logged(StateTree<Body>.State parent, string name, Func<Body, bool>? when = null) =>
        parent.Add(name, when, body => body.Log.Add($"+{name}"), null, body => body.Log.Add($"-{name}"));

    [Fact]
    public void SelectionFallsThroughABranchWithNoOpenLeaf()
    {
        var tree = new StateTree<Body>("root");
        var fight = Logged(tree.Root, "fight");
        Logged(fight, "spray", body => body.Armed);
        Logged(tree.Root, "wait");
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);

        run.Tick(Step);

        Assert.Equal("root > wait", run.Path);
        Assert.Equal(["+wait"], body.Log);
    }

    [Fact]
    public void AnEarlierStateCannotStealControlWithoutATransition()
    {
        var tree = new StateTree<Body>("root");
        Logged(tree.Root, "spray", body => body.Armed);
        Logged(tree.Root, "fetch");
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);
        run.Tick(Step);

        body.Armed = true;
        run.Tick(Step);

        Assert.Equal("root > fetch", run.Path);
    }

    [Fact]
    public void ATransitionKeepsSharedParentsRunning()
    {
        int sprayed = 0;
        var tree = new StateTree<Body>("root");
        var armed = tree.Root.Add("armed", null, body => body.Log.Add("+armed"), (_, _) =>
        {
            ++sprayed;
            return StateStatus.Running;
        }, body => body.Log.Add("-armed"));
        var hold = Logged(armed, "hold");
        var escape = Logged(armed, "escape");
        hold.Go(escape, body => body.Burning);
        var body = new Body { Burning = true };
        var run = new StateTree<Body>.Run(tree, body);

        run.Tick(Step);
        run.Tick(Step);

        Assert.Equal("root > armed > escape", run.Path);
        Assert.Equal(["+armed", "+hold", "-hold", "+escape"], body.Log);
        Assert.Equal(2, sprayed);
        Assert.True(run.In(armed));
        Assert.False(run.In(hold));
    }

    [Fact]
    public void TheDeepestTransitionWinsAndABlockedTargetIsPassedOver()
    {
        var tree = new StateTree<Body>("root");
        var armed = Logged(tree.Root, "armed");
        var hold = Logged(armed, "hold");
        var close = Logged(armed, "close", body => body.Near);
        var away = Logged(tree.Root, "away");
        hold.Go(close);
        armed.Go(away);
        var near = new Body { Near = true };
        var far = new Body();
        var first = new StateTree<Body>.Run(tree, near);
        var second = new StateTree<Body>.Run(tree, far);

        first.Tick(Step);
        second.Tick(Step);

        Assert.Equal("root > armed > close", first.Path);
        Assert.Equal("root > away", second.Path);
        Assert.Equal(["+armed", "+hold", "-hold", "-armed", "+away"], far.Log);
    }

    [Fact]
    public void NoStateIsEnteredThroughAClosedParent()
    {
        var tree = new StateTree<Body>("root");
        var wait = Logged(tree.Root, "wait");
        var armed = Logged(tree.Root, "armed", body => body.Armed);
        var hold = Logged(armed, "hold");
        wait.Go(hold);
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);

        run.Tick(Step);
        Assert.Equal("root > wait", run.Path);

        body.Armed = true;
        run.Tick(Step);
        Assert.Equal("root > armed > hold", run.Path);
    }

    [Fact]
    public void OneUpdateMakesAtMostOneTransition()
    {
        var tree = new StateTree<Body>("root");
        var left = Logged(tree.Root, "left");
        var right = Logged(tree.Root, "right");
        left.Go(right);
        right.Go(left);
        var run = new StateTree<Body>.Run(tree, new Body());

        run.Tick(Step);
        Assert.Equal("root > right", run.Path);
        run.Tick(Step);
        Assert.Equal("root > left", run.Path);
    }

    [Fact]
    public void ReselectingAParentOnlyMovesWhenAnotherChildWins()
    {
        var tree = new StateTree<Body>("root");
        var armed = Logged(tree.Root, "armed");
        Logged(armed, "escape", body => body.Burning);
        Logged(armed, "hold");
        armed.Go(armed);
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);

        run.Tick(Step);
        run.Tick(Step);
        Assert.Equal(["+armed", "+hold"], body.Log);
        Assert.Equal(2f * Step, run.Elapsed, 5);

        body.Burning = true;
        run.Tick(Step);
        Assert.Equal(["+armed", "+hold", "-hold", "+escape"], body.Log);
        Assert.Equal(0f, run.Elapsed);
    }

    [Theory]
    [InlineData(StateStatus.Succeeded, "root > next")]
    [InlineData(StateStatus.Failed, "root > armed > retry")]
    public void ACompletedStateFollowsTheMatchingTransitionFromItselfUpward(StateStatus outcome, string expected)
    {
        var tree = new StateTree<Body>("root");
        var armed = Logged(tree.Root, "armed");
        var work = armed.Add("work", tick: (body, _) => body.Work);
        var retry = Logged(armed, "retry");
        var next = Logged(tree.Root, "next");
        work.Go(retry, on: StateTrigger.Failed);
        armed.Go(next, on: StateTrigger.Succeeded);
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);
        run.Tick(Step);

        body.Work = outcome;

        Assert.Equal(StateStatus.Running, run.Tick(Step));
        Assert.Equal(expected, run.Path);
    }

    [Theory]
    [InlineData(StateStatus.Succeeded)]
    [InlineData(StateStatus.Failed)]
    public void AnUnhandledCompletionEndsTheTreeAndLeavesEveryState(StateStatus outcome)
    {
        var tree = new StateTree<Body>("root");
        var armed = Logged(tree.Root, "armed");
        armed.Add("work", null, null, (body, _) => body.Work, body => body.Log.Add("-work"));
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);
        run.Tick(Step);
        body.Work = outcome;

        Assert.Equal(outcome, run.Tick(Step));
        Assert.Equal("idle", run.Path);
        Assert.Equal("root > armed > work", run.Ended);
        Assert.Equal(["+armed", "-work", "-armed"], body.Log);
        Assert.Equal(outcome, run.Tick(Step));
        Assert.Equal(3, body.Log.Count);
    }

    [Fact]
    public void ACompletedStateMayStartOver()
    {
        int entered = 0;
        var tree = new StateTree<Body>("root");
        var work = tree.Root.Add("work", enter: _ => ++entered, tick: (_, _) => StateStatus.Succeeded);
        work.Go(work, on: StateTrigger.Succeeded);
        var run = new StateTree<Body>.Run(tree, new Body());

        run.Tick(Step);
        run.Tick(Step);

        Assert.Equal(3, entered);
        Assert.Equal("root > work", run.Path);
    }

    [Fact]
    public void AFinishedParentStopsItsChildrenFirst()
    {
        bool worked = false;
        var tree = new StateTree<Body>("root");
        var armed = tree.Root.Add("armed", tick: (body, _) => body.Work);
        armed.Add("hold", null, null, (_, _) =>
        {
            worked = true;
            return StateStatus.Running;
        }, body => body.Log.Add("-hold"));
        var fetch = Logged(tree.Root, "fetch");
        armed.Go(fetch, on: StateTrigger.Failed);
        var body = new Body { Work = StateStatus.Failed };
        var run = new StateTree<Body>.Run(tree, body);

        run.Tick(Step);

        Assert.False(worked);
        Assert.Equal(["-hold", "+fetch"], body.Log);
        Assert.Equal("root > fetch", run.Path);
    }

    [Fact]
    public void ATreeWithNothingToEnterFails()
    {
        var tree = new StateTree<Body>("root");
        Logged(tree.Root, "spray", body => body.Armed);
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);

        Assert.Equal(StateStatus.Failed, run.Tick(Step));

        body.Armed = true;
        Assert.Equal(StateStatus.Failed, run.Tick(Step));
        run.Reset();
        Assert.Equal(StateStatus.Running, run.Tick(Step));
        Assert.Equal("root > spray", run.Path);
    }

    [Fact]
    public void ResetLeavesEveryStateFromTheLeafUp()
    {
        var tree = new StateTree<Body>("root");
        Logged(Logged(tree.Root, "armed"), "hold");
        var body = new Body();
        var run = new StateTree<Body>.Run(tree, body);
        run.Tick(Step);

        run.Reset();

        Assert.Equal(["+armed", "+hold", "-hold", "-armed"], body.Log);
        Assert.Equal("idle", run.Path);
    }

    [Fact]
    public void OneTreeServesManyBodies()
    {
        var tree = new StateTree<Body>("root");
        var hold = Logged(tree.Root, "hold");
        hold.Go(Logged(tree.Root, "escape"), body => body.Burning);
        var burning = new StateTree<Body>.Run(tree, new Body { Burning = true });
        var safe = new StateTree<Body>.Run(tree, new Body());

        burning.Tick(Step);
        safe.Tick(Step);

        Assert.Equal("root > escape", burning.Path);
        Assert.Equal("root > hold", safe.Path);
    }

    [Fact]
    public void AStateCannotLeadIntoAnotherTree()
    {
        var first = new StateTree<Body>("first");
        var second = new StateTree<Body>("second");

        Assert.Throws<ArgumentException>(() => first.Root.Go(second.Root));
    }

    [Fact]
    public void RunningAndMovingAllocateNothing()
    {
        var tree = new StateTree<Body>("root");
        var armed = tree.Root.Add("armed", tick: static (_, _) => StateStatus.Running);
        var left = armed.Add("left");
        var right = armed.Add("right");
        left.Go(right);
        right.Go(left);
        var run = new StateTree<Body>.Run(tree, new Body());
        for (int i = 0; i < 100; ++i)
        {
            run.Tick(Step);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i)
        {
            run.Tick(Step);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }
}
