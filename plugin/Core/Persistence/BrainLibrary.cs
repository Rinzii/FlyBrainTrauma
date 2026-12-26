using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace FlyBrainTrauma;

public sealed partial class BrainLibrary(string root, Action<string> log) : IDisposable
{
    private Task tail = Task.CompletedTask;
    private readonly ConcurrentQueue<string> notices = new();
    private readonly Dictionary<BrainIdentity, Binding> bindings = new();
    private bool disposed;

    public sealed class Binding : IDisposable
    {
        private readonly BrainLibrary library;
        private readonly Entry entry;
        private readonly BrainEnvelope components = new();
        private readonly BrainBatch.Slot slot;
        private readonly string name;
        private readonly bool expected;
#if FBT_PROFILE
        private readonly bool suppressSaves = Environment.GetEnvironmentVariable("FBT_BENCH_SAVES") == "none";
        internal static long SaveMicroseconds;
        internal static long SavedBytes;
#endif
        private int saves;
        private bool disposed;
        private bool blocked;
        private bool saveAfterLoad;
        private bool exportAfterLoad;
        private sealed record Restore(BrainBatch.Snapshot Snapshot, byte[] State, Dictionary<string, byte[]> Parts, string Status);
        private Task<Restore?>? loading;
        private bool initialized;
        private ulong nextSave;
        private string status = "opening";

        internal Binding(BrainLibrary library, Entry entry, BrainBatch.Slot slot, BrainIdentity id, string name, ulong update, bool expected)
        {
            this.library = library;
            this.slot = slot;
            this.name = name;
            this.expected = expected;
            Identity = id;
            this.entry = entry;
            nextSave = update + 900 + id.Seed % 900;
            Load(automatic: true);
        }

        public BrainIdentity Identity { get; }
        public bool Loading => loading != null;
        public bool Blocked => blocked;

        public void Register(string key, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, Action> prepare)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (initialized)
            {
                throw new InvalidOperationException("Register components before updating the binding");
            }

            components.Register(key, capture, prepare);
        }

        public string Report()
        {
            MemoryReading memory = slot.Memory;
            string activity = Loading ? "load pending" : Volatile.Read(ref saves) > 0 ? "save pending" : Volatile.Read(ref status);

            return FormattableString.Invariant($"{name} {Identity.Character:N}, memory format {AbiCheck.ExpectedMemoryVersion}, seed {Identity.Seed}, step {memory.Step}, {memory.Eligible} KCs, {memory.Modified} modified edges, {memory.Pairings} paired slices, labile {memory.Labile:F3}, consolidated {memory.Stable:F3}, fatigue {memory.Fatigue:F3}, {activity}");
        }

        public void Save(bool export = false, bool automatic = false, bool checkpoint = false)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Loading)
            {
                saveAfterLoad |= !export && (!automatic || checkpoint);
                exportAfterLoad |= export;
                return;
            }

#if FBT_PROFILE
            if (automatic && suppressSaves)
            {
                return;
            }
#endif
            if (blocked)
            {
                if (!automatic)
                {
                    throw new InvalidOperationException("Load or reset this brain before saving");
                }

                return;
            }

            var parts = components.Capture();
            var capture = slot.Snapshot(false);
            int requested = entry.Generation;
            library.Begin(entry);
            Interlocked.Increment(ref saves);
            Volatile.Write(ref status, "save pending");
            library.Enqueue(() =>
            {
                using (capture)
                {
                    try
                    {
                        if (requested != Volatile.Read(ref entry.Generation))
                        {
                            return;
                        }

                        Write(BrainEnvelope.Pack(Identity.Seed, capture.Capture(), parts), requested, export, automatic, checkpoint);
                    }
                    catch (Exception error)
                    {
                        Volatile.Write(ref status, "save failed");
                        library.notices.Enqueue($"Could not save {name} ({error.Message})");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref saves);
                        library.End(entry);
                    }
                }
            });
        }

        private void Write(byte[] state, int requested, bool export, bool automatic, bool checkpoint)
        {
            if (requested != Volatile.Read(ref entry.Generation))
            {
                return;
            }

#if FBT_PROFILE
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
            var saved = entry.Archive.Save(state, export, checkpoint);
#if FBT_PROFILE
            Interlocked.Add(ref SaveMicroseconds, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMicroseconds);
            Interlocked.Add(ref SavedBytes, saved.Bytes);
#endif
            if (requested != Volatile.Read(ref entry.Generation))
            {
                return;
            }

            string kind = saved.Basis == 0 ? "checkpoint" : "delta";
            string message = export ? $"exported to {entry.Archive.ExportPath}" : $"{kind} {saved.Sequence} saved ({saved.Bytes} bytes)";
            Volatile.Write(ref status, message);
            if (!automatic)
            {
                library.notices.Enqueue($"{name} {message}");
            }
        }

        public void Load(bool import = false, bool automatic = false)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Loading)
            {
                throw new InvalidOperationException("A load is already pending");
            }

            int requested = entry.Generation;
            bool strict = entry.Strict;
            var restore = slot.Snapshot(true);
            library.Begin(entry);
            Volatile.Write(ref status, "load pending");
            loading = library.Enqueue<Restore?>(() =>
            {
                try
                {
                    byte[]? state = null;
                    bool prefetched = false;
                    if (automatic)
                    {
                        lock (library.gate)
                        {
                            if (entry.Failure != null)
                            {
                                throw new InvalidDataException(entry.Failure);
                            }

                            state = entry.Memory;
                            prefetched = entry.Prefetched;
                        }
                    }

                    ArchiveEntry? saved = state == null && !prefetched ? entry.Archive.Load(import, exact: strict) : null;
                    state ??= saved?.State;
                    if (state is null)
                    {
                        restore.Dispose();
                        if (!automatic || expected)
                        {
                            throw new InvalidDataException(expected ? "Expected saved state is missing" : "No saved state");
                        }

                        return null;
                    }

                    restore.Decode(BrainEnvelope.Unpack(Identity.Seed, state, out var parts));
                    if (requested != Volatile.Read(ref entry.Generation))
                    {
                        restore.Dispose();
                        return null;
                    }

                    string action = import ? "import" : saved?.Recovered == true ? "recovery" : "load";
                    string message = saved == null ? "resumed from memory" : $"{action} {saved.Value.Sequence} verified";
                    return new Restore(restore, state, parts, message);
                }
                catch
                {
                    restore.Dispose();
                    throw;
                }
            });
        }

        public bool Update(ulong update)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (loading is { IsCompleted: true } task)
            {
                loading = null;
                library.End(entry);
                bool restored = false;
                try
                {
                    var restore = task.GetAwaiter().GetResult();
                    if (restore != null)
                    {
                        using var snapshot = restore.Snapshot;
                        Action apply = components.Prepare(restore.Parts);
                        slot.Install(snapshot);
                        initialized = false;
                        apply();
                        restored = true;
                        library.notices.Enqueue($"{name} {restore.Status}");
                    }

                    Volatile.Write(ref status, restore?.Status ?? "no checkpoint yet");
                    initialized = true;
                    blocked = false;
                    Ready();
                }
                catch (Exception error)
                {
                    LoadFailed(error);
                }

                bool save = saveAfterLoad;
                bool export = exportAfterLoad;
                saveAfterLoad = exportAfterLoad = false;
                if (!blocked && save)
                {
                    Save(checkpoint: true);
                }

                if (!blocked && export)
                {
                    Save(export: true);
                }

                return restored;
            }

            if (!Loading && !blocked && update >= nextSave && Volatile.Read(ref saves) == 0)
            {
                nextSave = update + 1800;
                Save(automatic: true);
            }

            return false;
        }

        private void Ready()
        {
            lock (library.gate)
            {
                entry.Memory = null;
                entry.Prefetched = false;
                entry.Failure = null;
                library.Transition(entry, BrainState.Active);
            }
        }

        private void LoadFailed(Exception error)
        {
            blocked = !initialized;
            if (blocked)
            {
                library.Fail(entry, entry.Generation, error.Message);
            }
            Volatile.Write(ref status, blocked ? "load failed, automatic saves suspended" : "load failed, retained live memory");
            string action = blocked ? "Reset or load a verified copy." : "Live memory retained.";
            library.notices.Enqueue($"Could not restore {name} ({error.Message}). {action}");
        }

        public void ResetHistory()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Interlocked.Increment(ref entry.Generation);
            CancelLoad();
            components.Prepare(new())();
            initialized = true;
            blocked = false;
            Ready();
            Volatile.Write(ref status, "durable reset pending");
            library.Begin(entry);
            library.Enqueue(() =>
            {
                try
                {
                    entry.Archive.Reset();
                    Volatile.Write(ref status, "persisted memory cleared");
                    library.notices.Enqueue($"{name} persisted memory cleared");
                }
                catch (Exception error)
                {
                    Volatile.Write(ref status, "durable reset failed");
                    library.notices.Enqueue($"Could not clear saved memory for {name} ({error.Message})");
                }
                finally
                {
                    library.End(entry);
                }
            });
            Save(automatic: true, checkpoint: true);
        }

        private void CancelLoad()
        {
            saveAfterLoad = false;
            exportAfterLoad = false;
            if (loading is { } task)
            {
                loading = null;
                library.Enqueue(() =>
                {
                    if (task.IsCompletedSuccessfully)
                    {
                        task.Result?.Snapshot.Dispose();
                    }
                    else
                    {
                        _ = task.Exception;
                    }

                    library.End(entry);
                });
            }
        }

        internal void Retire()
        {
            CancelLoad();
            library.bindings.Remove(Identity);
            disposed = true;
            slot.Dispose();
        }

        public void Suspend()
        {
            Detach();
            slot.Dispose();
        }

        private void Detach()
        {
            if (disposed)
            {
                return;
            }

            if (blocked && loading == null)
            {
                Retire();
                return;
            }

            var parts = components.Capture();
            var capture = slot.Snapshot(false);
            var task = loading;
            loading = null;
            int requested = entry.Generation;
            library.bindings.Remove(Identity);
            disposed = true;
            lock (library.gate)
            {
                ++entry.Revision;
                entry.Archiving = false;
                entry.Strict = true;
                library.Transition(entry, BrainState.Suspended);
                library.Begin(entry);
            }

            library.Enqueue(() =>
            {
                using (capture)
                {
                    try
                    {
                        Restore? restore = null;
                        if (task != null)
                        {
                            try
                            {
                                restore = task.GetAwaiter().GetResult();
                            }
                            catch (Exception error) when (initialized)
                            {
                                library.notices.Enqueue($"Could not restore {name} ({error.Message}). Live memory retained.");
                            }
                            finally
                            {
                                library.End(entry);
                            }
                        }

                        using var snapshot = restore?.Snapshot;
                        if (requested != Volatile.Read(ref entry.Generation))
                        {
                            return;
                        }

                        byte[] state = restore?.State ?? BrainEnvelope.Pack(Identity.Seed, capture.Capture(), parts);
                        lock (library.gate)
                        {
                            if (requested != entry.Generation)
                            {
                                return;
                            }

                            entry.Memory = state;
                            entry.Prefetched = false;
                            entry.Failure = null;
                        }

                        try
                        {
                            if (saveAfterLoad)
                            {
                                Write(state, requested, false, false, true);
                            }

                            if (exportAfterLoad)
                            {
                                Write(state, requested, true, false, true);
                            }
                        }
                        catch (Exception error)
                        {
                            library.notices.Enqueue($"Could not save {name} ({error.Message}). Checkpoint retained in memory.");
                        }
                    }
                    catch (Exception error)
                    {
                        library.Fail(entry, requested, error.Message);
                        string action = task != null ? "restore" : "suspend";
                        library.notices.Enqueue($"Could not {action} {name} ({error.Message})");
                    }
                    finally
                    {
                        library.End(entry);
                    }
                }
            });
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

#if FBT_PROFILE
            if (suppressSaves && !saveAfterLoad && !exportAfterLoad)
            {
                Retire();
                lock (library.gate)
                {
                    library.Transition(entry, BrainState.Unknown);
                }
                return;
            }
#endif
            try
            {
                Detach();
            }
            catch (Exception error)
            {
                library.Fail(entry, entry.Generation, error.Message);
                Retire();
                throw;
            }

            lock (library.gate)
            {
                library.Archive(Identity, entry);
            }
        }
    }

    public Binding Attach(BrainBatch.Slot slot, BrainIdentity id, string name, ulong update, bool expected = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (bindings.ContainsKey(id))
        {
            throw new InvalidOperationException("This identity is already bound");
        }

        lock (gate)
        {
            var entry = Find(id);
            if (entry.State == BrainState.Removed)
            {
                throw new InvalidOperationException("This brain has been permanently removed");
            }

            var binding = new Binding(this, entry, slot, id, name, update, expected || entry.Expected);
            ++entry.Revision;
            entry.Archiving = false;
            Transition(entry, BrainState.Active);
            bindings.Add(id, binding);
            return binding;
        }
    }

    private Task<T> Enqueue<T>(Func<T> work)
    {
        var pending = tail.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        tail = pending;

        return pending;
    }

    private void Enqueue(Action work) => tail = tail.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    public void Poll()
    {
        while (notices.TryDequeue(out string? notice))
        {
            log(notice);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        foreach (var binding in bindings.Values)
        {
            try
            {
                binding.Dispose();
            }
            catch (Exception error)
            {
                notices.Enqueue($"Could not close {binding.Identity.Character:N} ({error.Message})");
            }
        }

        lock (gate)
        {
            foreach (var (id, entry) in entries)
            {
                Archive(id, entry);
            }
        }

        Task.WaitAny(tail);
        Poll();
    }
}
