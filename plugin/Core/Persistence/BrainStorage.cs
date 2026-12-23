using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace FlyBrainTrauma;

public enum BrainState
{
    Unknown,
    Active,
    Suspended,
    Archived,
    Failed,
    Removed
}

public sealed partial class BrainLibrary
{
    internal sealed class Entry(BrainArchive archive)
    {
        internal readonly BrainArchive Archive = archive;
        internal BrainState State;
        internal int Pending;
        internal int Generation;
        internal int Revision;
        internal bool Expected;
        internal bool Prefetched;
        internal bool Archiving;
        internal bool Strict;
        internal byte[]? Memory;
        internal string? Failure;
    }

    private readonly object gate = new();
    private readonly Dictionary<BrainIdentity, Entry> entries = new();
    private readonly int[] counts = new int[Enum.GetValues<BrainState>().Length];
    private int loadingCount;

    public RegionalCounts Counts
    {
        get
        {
            lock (gate)
            {
                return new RegionalCounts(counts[(int)BrainState.Active], counts[(int)BrainState.Suspended],
                    counts[(int)BrainState.Archived], loadingCount, counts[(int)BrainState.Failed], Total);
            }
        }
    }

    public int Loading
    {
        get { lock (gate) { return loadingCount; } }
    }

    public int Total
    {
        get { lock (gate) { return entries.Count - counts[(int)BrainState.Removed] - counts[(int)BrainState.Unknown]; } }
    }

    public int Count(BrainState state)
    {
        lock (gate)
        {
            return counts[(int)state];
        }
    }

    public BrainState State(BrainIdentity id)
    {
        lock (gate)
        {
            return entries.TryGetValue(id, out var entry) ? entry.State : BrainState.Unknown;
        }
    }

    public bool Pending(BrainIdentity id)
    {
        lock (gate)
        {
            return entries.TryGetValue(id, out var entry) && entry.Pending != 0;
        }
    }

    private Entry Find(BrainIdentity id)
    {
        if (!entries.TryGetValue(id, out var entry))
        {
            entry = new Entry(new BrainArchive(root, id));
            entries.Add(id, entry);
            ++counts[(int)BrainState.Unknown];
        }

        return entry;
    }

    private void Transition(Entry entry, BrainState next)
    {
        --counts[(int)entry.State];
        entry.State = next;
        ++counts[(int)next];
    }

    private void Begin(Entry entry)
    {
        lock (gate)
        {
            if (++entry.Pending == 1)
            {
                ++loadingCount;
            }
        }
    }

    private void End(Entry entry)
    {
        lock (gate)
        {
            if (--entry.Pending == 0)
            {
                --loadingCount;
            }
        }
    }

    private void Fail(Entry entry, int generation, string error)
    {
        lock (gate)
        {
            if (entry.Generation != generation)
            {
                return;
            }

            entry.Failure = error;
            Transition(entry, BrainState.Failed);
        }
    }

    public void Prefetch(BrainIdentity id, bool expected = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Entry entry;
        int generation;
        lock (gate)
        {
            entry = Find(id);
            if (entry.State is not (BrainState.Unknown or BrainState.Archived))
            {
                return;
            }

            entry.Expected |= expected || entry.State == BrainState.Archived;
            entry.Strict = true;
            generation = entry.Generation;
            ++entry.Revision;
            Transition(entry, BrainState.Suspended);
            Begin(entry);
        }

        Enqueue(() =>
        {
            try
            {
                if (generation != Volatile.Read(ref entry.Generation))
                {
                    return;
                }

                var loaded = entry.Archive.Load(exact: true);
                if (loaded is { } checkpoint)
                {
                    BrainEnvelope.Unpack(id.Seed, checkpoint.State, out _);
                }

                lock (gate)
                {
                    if (generation != entry.Generation)
                    {
                        return;
                    }

                    if (entry.Expected && loaded == null)
                    {
                        throw new InvalidDataException("Expected saved state is missing");
                    }

                    entry.Memory = loaded?.State;
                    entry.Prefetched = true;
                }
            }
            catch (Exception error)
            {
                Fail(entry, generation, error.Message);
                notices.Enqueue($"Could not prefetch {id.Character:N} ({error.Message})");
            }
            finally
            {
                End(entry);
            }
        });
    }

    public void Archive(BrainIdentity id)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (gate)
        {
            if (entries.TryGetValue(id, out var entry))
            {
                Archive(id, entry);
            }
        }
    }

    public void SaveSuspended()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (gate)
        {
            foreach (var (id, entry) in entries)
            {
                if (entry.State == BrainState.Suspended && !entry.Prefetched)
                {
                    Archive(id, entry, release: false);
                }
            }
        }
    }

    private void Archive(BrainIdentity id, Entry entry, bool release = true)
    {
        if (entry.Archiving || entry.State != BrainState.Suspended && !(entry.State == BrainState.Failed && entry.Memory != null))
        {
            return;
        }

        entry.Archiving = release;
        int generation = entry.Generation;
        int revision = entry.Revision;
        Begin(entry);
        Enqueue(() =>
        {
            try
            {
                byte[]? memory;
                bool prefetched;
                lock (gate)
                {
                    if (entry.Generation != generation || release && entry.Revision != revision || entry.Failure != null)
                    {
                        return;
                    }

                    memory = entry.Memory;
                    prefetched = entry.Prefetched;
                }

                if (memory != null && !prefetched)
                {
                    entry.Archive.Save(memory, checkpoint: true);
                }
                else if (memory != null && (entry.Archive.Load(exact: true) is not { } verified || !memory.AsSpan().SequenceEqual(verified.State)))
                {
                    throw new InvalidDataException("The prefetched checkpoint changed");
                }

                lock (gate)
                {
                    if (entry.Generation == generation && entry.Revision == revision)
                    {
                        entry.Prefetched = !release;
                        entry.Expected = memory != null;
                        if (release)
                        {
                            entry.Memory = null;
                            Transition(entry, memory != null ? BrainState.Archived : BrainState.Unknown);
                        }
                    }
                }
            }
            catch (Exception error)
            {
                lock (gate)
                {
                    if (entry.Generation == generation && entry.Revision == revision)
                    {
                        Transition(entry, BrainState.Failed);
                    }
                }

                notices.Enqueue($"Could not archive {id.Character:N} ({error.Message}). Checkpoint retained in memory.");
            }
            finally
            {
                lock (gate)
                {
                    if (release && entry.Revision == revision)
                    {
                        entry.Archiving = false;
                    }

                    End(entry);
                }
            }
        });
    }

    public void Remove(BrainIdentity id)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        lock (gate)
        {
            var entry = Find(id);
            if (entry.State == BrainState.Removed)
            {
                return;
            }

            Interlocked.Increment(ref entry.Generation);
            ++entry.Revision;
            if (bindings.Remove(id, out var binding))
            {
                binding.Retire();
            }

            entry.Memory = null;
            Transition(entry, BrainState.Removed);
            Begin(entry);
            Enqueue(() =>
            {
                try
                {
                    entry.Archive.Remove();
                }
                catch (Exception error)
                {
                    notices.Enqueue($"Could not remove {id.Character:N} ({error.Message})");
                }
                finally
                {
                    End(entry);
                }
            });
        }
    }
}
