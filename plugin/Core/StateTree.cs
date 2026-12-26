using System;
using System.Collections.Generic;

namespace FlyBrainTrauma;

public enum StateStatus
{
    Running,
    Succeeded,
    Failed,
}

public enum StateTrigger
{
    Tick,
    Succeeded,
    Failed,
}

public sealed class StateTree<T>
{
    private readonly record struct Transition(StateTrigger Trigger, State Target, Func<T, bool>? When);

    public sealed class State
    {
        private readonly StateTree<T> tree;
        private readonly List<State> children = new();
        private readonly List<Transition> transitions = new();
        private readonly Func<T, bool>? when;
        private readonly Action<T>? enter;
        private readonly Func<T, float, StateStatus>? tick;
        private readonly Action<T>? exit;

        internal State(StateTree<T> tree, State? parent, string name, Func<T, bool>? when, Action<T>? enter,
            Func<T, float, StateStatus>? tick, Action<T>? exit)
        {
            this.tree = tree;
            Parent = parent;
            Name = name;
            this.when = when;
            this.enter = enter;
            this.tick = tick;
            this.exit = exit;
        }

        public string Name { get; }
        internal State? Parent { get; }

        public State Add(string name, Func<T, bool>? when = null, Action<T>? enter = null, Func<T, float, StateStatus>? tick = null, Action<T>? exit = null)
        {
            var child = new State(tree, this, name, when, enter, tick, exit);
            children.Add(child);
            return child;
        }

        public State Go(State target, Func<T, bool>? when = null, StateTrigger on = StateTrigger.Tick)
        {
            if (target.tree != tree)
            {
                throw new ArgumentException($"{target.Name} belongs to another tree", nameof(target));
            }

            transitions.Add(new Transition(on, target, when));
            return this;
        }

        internal bool Admits(T context) => when?.Invoke(context) != false;
        internal void Enter(T context) => enter?.Invoke(context);
        internal StateStatus Tick(T context, float deltaTime) => tick?.Invoke(context, deltaTime) ?? StateStatus.Running;
        internal void Exit(T context) => exit?.Invoke(context);

        internal bool Descend(T context, List<State> path)
        {
            if (children.Count == 0)
            {
                return true;
            }

            for (int i = 0; i < children.Count; ++i)
            {
                State child = children[i];
                if (!child.Admits(context))
                {
                    continue;
                }

                path.Add(child);
                if (child.Descend(context, path))
                {
                    return true;
                }

                path.RemoveAt(path.Count - 1);
            }

            return false;
        }

        internal bool Follow(Run run, StateTrigger trigger, int kept)
        {
            for (int i = 0; i < transitions.Count; ++i)
            {
                Transition transition = transitions[i];
                if (transition.Trigger == trigger && transition.When?.Invoke(run.Context) != false && run.Move(transition.Target, kept))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public StateTree(string name)
    {
        Root = new State(this, null, name, null, null, null, null);
    }

    public State Root { get; }

    public sealed class Run
    {
        private readonly StateTree<T> tree;
        private readonly List<State> active = new();
        private readonly List<State> path = new();

        public Run(StateTree<T> tree, T context)
        {
            this.tree = tree;
            Context = context;
        }

        internal T Context { get; }
        public StateStatus Status { get; private set; }
        public float Elapsed { get; private set; }
        public string Ended { get; private set; } = "";
        public string Path => active.Count == 0 ? "idle" : string.Join(" > ", active.ConvertAll(static state => state.Name));

        public bool In(State state) => active.Contains(state);

        public StateStatus Tick(float deltaTime)
        {
            if (Status != StateStatus.Running)
            {
                return Status;
            }

            if (active.Count == 0 && !Move(tree.Root, 0))
            {
                return Status = StateStatus.Failed;
            }

            Elapsed += deltaTime;
            for (int i = 0; i < active.Count; ++i)
            {
                StateStatus outcome = active[i].Tick(Context, deltaTime);
                if (outcome != StateStatus.Running)
                {
                    return Complete(i, outcome);
                }
            }

            for (int i = active.Count - 1; i >= 0; --i)
            {
                if (active[i].Follow(this, StateTrigger.Tick, active.Count))
                {
                    break;
                }
            }

            return Status;
        }

        public void Reset()
        {
            Leave(0);
            Status = StateStatus.Running;
            Ended = "";
        }

        private StateStatus Complete(int completed, StateStatus outcome)
        {
            var trigger = outcome == StateStatus.Succeeded ? StateTrigger.Succeeded : StateTrigger.Failed;
            for (int i = completed; i >= 0; --i)
            {
                if (active[i].Follow(this, trigger, completed))
                {
                    return Status;
                }
            }

            Ended = Path;
            Leave(0);
            return Status = outcome;
        }

        internal bool Move(State target, int kept)
        {
            path.Clear();
            for (State? state = target; state != null; state = state.Parent)
            {
                path.Add(state);
            }

            path.Reverse();
            int shared = 0;
            while (shared < kept && shared < active.Count && shared < path.Count && active[shared] == path[shared])
            {
                ++shared;
            }

            for (int i = shared; i < path.Count; ++i)
            {
                if (!path[i].Admits(Context))
                {
                    return false;
                }
            }

            if (!target.Descend(Context, path))
            {
                return false;
            }

            while (shared < kept && shared < active.Count && shared < path.Count && active[shared] == path[shared])
            {
                ++shared;
            }

            if (shared == path.Count && shared == active.Count)
            {
                return false;
            }

            Leave(shared);
            Elapsed = 0f;
            for (int i = shared; i < path.Count; ++i)
            {
                active.Add(path[i]);
                path[i].Enter(Context);
            }

            return true;
        }

        private void Leave(int kept)
        {
            while (active.Count > kept)
            {
                State state = active[^1];
                active.RemoveAt(active.Count - 1);
                state.Exit(Context);
            }
        }
    }
}
