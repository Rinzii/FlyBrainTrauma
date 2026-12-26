using System;
using System.Collections.Generic;

namespace FlyBrainTrauma;

public readonly record struct Option(ulong Key, float Strength, bool OnLeft, bool Pressing = false, uint Cue = 0);

public sealed class Deliberation
{
    public const int Span = 6;
    private const int Shortlist = 3;
    private const ulong SettleUpdates = 6;
    private const ulong LookUpdates = 6;
    private const ulong PatienceUpdates = 60;
    private const ulong RestUpdates = 90;
    private const float Bound = 0.6f;
    private const float BoundFloor = 0.2f;
    private const float HoldBound = 2f;
    private const float Commitment = 0.1f;
    private const float Improvement = 0.08f;

    private readonly List<Option> field = new();
    private readonly HashSet<ulong> judged = new();
    private readonly HashSet<ulong> rejected = new();
    private ulong picked;
    private ulong champion;
    private ulong rival;
    private bool championLeft;
    private bool held;
    private bool swapped;
    private bool proven;
    private bool absorbed;
    private ulong presented;
    private ulong began;
    private ulong ready;
    private ulong? counted;
    private float evidence;

    public IReadOnlyList<Option> Field => field;
    public ulong Left => championLeft ? champion : rival;
    public ulong Right => championLeft ? rival : champion;
    public bool Comparing => champion != 0 && rival != 0;
    public bool Holding => held;
    public float Evidence => evidence;
    public int Judged => judged.Count;
    public float LeftStrength => Strength(Left);
    public float RightStrength => Strength(Right);

    public Experience Recall
    {
        get
        {
            if (held && rival == 0)
            {
                return default;
            }

            uint left = Find(Left)?.Cue ?? 0;
            uint right = Find(Right)?.Cue ?? 0;
            return new Experience(left == 0 ? right : left, right == 0 ? left : right);
        }
    }

    public void Clear()
    {
        field.Clear();
        judged.Clear();
        champion = 0;
        rival = 0;
        held = false;
        swapped = false;
        proven = false;
        absorbed = false;
        counted = null;
        evidence = 0f;
        ready = 0;
    }

    public void Refresh(IReadOnlyList<Option> options, ulong holding, bool working, ulong update)
    {
        absorbed = working;
        field.Clear();
        for (int i = 0; i < options.Count; ++i)
        {
            Option option = options[i];
            int at = field.Count;
            while (at > 0 && field[at - 1].Strength < option.Strength)
            {
                --at;
            }

            field.Insert(at, option);
        }

        if (holding != (held ? champion : 0))
        {
            judged.Clear();
            champion = holding;
            held = holding != 0;
            proven = false;
            if (held && holding == picked)
            {
                judged.UnionWith(rejected);
                ready = update + RestUpdates;
            }

            Next(update);
            Present(update);
        }

        if (champion != 0 && Find(champion) is null)
        {
            judged.Clear();
            champion = 0;
            rival = 0;
            held = false;
        }

        if (champion == 0)
        {
            if (field.Count == 0)
            {
                return;
            }

            champion = field[0].Key;
            proven = false;
            Next(update);
            Present(update);
        }
        else if (Find(rival) is not { } shown || held && absorbed && !shown.Pressing)
        {
            ulong before = rival;
            Next(update);
            if (rival != before)
            {
                Present(update);
            }
        }

        if (rival == 0 && Find(champion) is { } alone && alone.OnLeft != championLeft)
        {
            Present(update);
        }
    }

    public ulong Observe(in Command command, ulong update)
    {
        if (champion == 0 || !CrewDrive.Available(command, presented, update) ||
            command.UpdateIndex - presented < SettleUpdates || command.UpdateIndex <= counted)
        {
            return 0;
        }

        counted = command.UpdateIndex;
        evidence += championLeft ? -command.Approach : command.Approach;
        ulong age = command.UpdateIndex - began;
        float limit = Limit(command.UpdateIndex);
        if (rival == 0)
        {
            return !held && evidence >= limit ? Pick(champion) : 0;
        }

        if (command.UpdateIndex - presented - SettleUpdates + 1 < LookUpdates)
        {
            return 0;
        }

        // We swap sides to see if the brain follows the job or just favors one side.
        if (!swapped)
        {
            championLeft = !championLeft;
            swapped = true;
            presented = update;
            return 0;
        }

        bool clear = MathF.Abs(evidence) >= limit;
        if (!clear && age < PatienceUpdates)
        {
            return 0;
        }

        if (clear)
        {
            proven = true;
            if (evidence < 0f)
            {
                if (held)
                {
                    return Pick(rival);
                }

                (champion, rival) = (rival, champion);
                championLeft = !championLeft;
            }
        }

        judged.Add(rival);
        ready = update + RestUpdates;
        Next(update);
        if (rival == 0 && !held && proven)
        {
            return Pick(champion);
        }

        Present(update);
        return 0;
    }

    public float Limit(ulong update) =>
        MathF.Max(BoundFloor, Bound * (1f - (float)(update - began) / PatienceUpdates)) * (held ? HoldBound : 1f);

    private ulong Pick(ulong key)
    {
        picked = key;
        rejected.Clear();
        if (held)
        {
            rejected.UnionWith(judged);
            rejected.Add(champion);
            rejected.Remove(key);
        }

        return key;
    }

    private void Present(ulong update)
    {
        if (rival == 0 && Find(champion) is { } alone)
        {
            championLeft = alone.OnLeft;
        }

        presented = update;
        began = update;
        swapped = false;
        evidence = 0f;
    }

    private void Next(ulong update)
    {
        rival = 0;
        float incumbent = Find(champion)?.Strength ?? 0f;
        for (int i = 0; i < field.Count; ++i)
        {
            Option option = field[i];
            if (option.Key == champion)
            {
                continue;
            }

            bool unseen = i < Span && !judged.Contains(option.Key);
            bool worthwhile = !held ? unseen && judged.Count < Shortlist - 1 :
                absorbed ? option.Pressing && (unseen || update >= ready) :
                unseen || update >= ready && (option.Pressing || option.Strength > incumbent + Improvement);

            if (worthwhile)
            {
                rival = option.Key;
                return;
            }
        }
    }

    private float Strength(ulong key)
    {
        if (key == 0 || Find(key) is not { } option)
        {
            return 0f;
        }

        return held && rival != 0 && key == champion && Find(rival) is { Pressing: false }
            ? MathF.Min(1f, option.Strength + Commitment)
            : option.Strength;
    }

    private Option? Find(ulong key)
    {
        foreach (Option option in field)
        {
            if (option.Key == key)
            {
                return option;
            }
        }

        return null;
    }
}
