using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FlyBrainTrauma;

internal sealed class BrainEnvelope
{
    private const int MaxKeys = 16;
    private const int MaxKeyLength = 48;
    private const int MaxComponent = 256 * 1024;
    private const int MaxTotal = 1024 * 1024;
    private const int Header = 24;
    private const uint Current = 1;
    private static ReadOnlySpan<byte> Magic => "FBTE"u8;
    private sealed record Provider(Func<byte[]> Capture, Func<ReadOnlyMemory<byte>, Action> Prepare);
    private readonly Dictionary<string, Provider> providers = new(StringComparer.Ordinal);
    private Dictionary<string, byte[]> retained = new(StringComparer.Ordinal);

    public void Register(string key, Func<byte[]> capture, Func<ReadOnlyMemory<byte>, Action> prepare)
    {
        ValidateKey(key);
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(prepare);
        if (providers.Count >= MaxKeys || !providers.TryAdd(key, new Provider(capture, prepare)))
        {
            throw new InvalidOperationException($"Duplicate component or too many components ({key})");
        }
    }

    private static void ValidateKey(string key)
    {
        if (key.Length is 0 or > MaxKeyLength)
        {
            throw new InvalidDataException("Invalid brain component key length");
        }

        foreach (char c in key)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))
            {
                throw new InvalidDataException("Invalid brain component key");
            }
        }
    }

    public Dictionary<string, byte[]> Capture()
    {
        var parts = new Dictionary<string, byte[]>(retained, StringComparer.Ordinal);
        foreach (var (key, provider) in providers)
        {
            parts.Add(key, provider.Capture());
        }

        Measure(parts);
        foreach (string key in providers.Keys)
        {
            parts[key] = parts[key].AsSpan().ToArray();
        }

        return parts;
    }

    public Action Prepare(Dictionary<string, byte[]> parts)
    {
        var unknown = new Dictionary<string, byte[]>(parts, StringComparer.Ordinal);
        var apply = new List<Action>(providers.Count);
        foreach (var (key, provider) in providers)
        {
            unknown.Remove(key, out var bytes);
            apply.Add(provider.Prepare(bytes ?? Array.Empty<byte>()) ?? throw new InvalidDataException($"Missing installer for {key}"));
        }

        if (unknown.Count + providers.Count > MaxKeys)
        {
            throw new InvalidDataException("Too many brain components");
        }

        return () =>
        {
            foreach (Action install in apply)
            {
                install();
            }

            retained = unknown;
        };
    }

    private static int Measure(Dictionary<string, byte[]> parts)
    {
        if (parts.Count > MaxKeys)
        {
            throw new InvalidDataException("Too many brain components");
        }

        int size = 0;
        int total = 0;
        foreach (var (key, bytes) in parts)
        {
            ValidateKey(key);
            if (bytes.Length > MaxComponent || (total += bytes.Length) > MaxTotal)
            {
                throw new InvalidDataException("Brain component storage limit exceeded");
            }

            size += 5 + key.Length + bytes.Length;
        }

        return size;
    }

    internal static byte[] Pack(ulong seed, byte[] neural, Dictionary<string, byte[]> parts)
    {
        byte[] state = new byte[checked(Header + neural.Length + Measure(parts))];
        Magic.CopyTo(state);
        BinaryPrimitives.WriteUInt32LittleEndian(state.AsSpan(4), Current);
        BinaryPrimitives.WriteUInt64LittleEndian(state.AsSpan(8), seed);
        BinaryPrimitives.WriteInt32LittleEndian(state.AsSpan(16), neural.Length);
        BinaryPrimitives.WriteInt32LittleEndian(state.AsSpan(20), parts.Count);
        neural.CopyTo(state, Header);
        int offset = Header + neural.Length;
        foreach (var (key, bytes) in parts)
        {
            state[offset++] = (byte)key.Length;
            offset += Encoding.ASCII.GetBytes(key, state.AsSpan(offset));
            BinaryPrimitives.WriteInt32LittleEndian(state.AsSpan(offset), bytes.Length);
            offset += 4;
            bytes.CopyTo(state, offset);
            offset += bytes.Length;
        }

        return state;
    }

    internal static ReadOnlySpan<byte> Unpack(ulong seed, ReadOnlySpan<byte> state, out Dictionary<string, byte[]> parts)
    {
        if (state.Length < Header || !state.StartsWith(Magic))
        {
            throw new InvalidDataException("Invalid brain envelope");
        }

        switch (BinaryPrimitives.ReadUInt32LittleEndian(state[4..]))
        {
            case 1:
                return UnpackFirst(seed, state, out parts);
            case > Current:
                throw new NotSupportedException("A newer version of FlyBrainTrauma saved this brain");
            default:
                throw new InvalidDataException("Invalid brain envelope version");
        }
    }

    private static ReadOnlySpan<byte> UnpackFirst(ulong seed, ReadOnlySpan<byte> state, out Dictionary<string, byte[]> parts)
    {
        parts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (BinaryPrimitives.ReadUInt64LittleEndian(state[8..]) != seed)
        {
            throw new InvalidDataException("This brain envelope belongs to another brain");
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(state[16..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(state[20..]);
        if (length <= 0 || length > state.Length - Header || count is < 0 or > MaxKeys)
        {
            throw new InvalidDataException("Invalid brain envelope lengths");
        }

        ReadOnlySpan<byte> remaining = state[(Header + length)..];
        int total = 0;
        for (int i = 0; i < count; ++i)
        {
            if (remaining.IsEmpty || remaining[0] > MaxKeyLength || remaining.Length < 5 + remaining[0])
            {
                throw new InvalidDataException("Truncated brain component header");
            }

            string key = Encoding.ASCII.GetString(remaining.Slice(1, remaining[0]));
            ValidateKey(key);
            remaining = remaining[(1 + remaining[0])..];
            int size = BinaryPrimitives.ReadInt32LittleEndian(remaining);
            remaining = remaining[4..];
            if (size is < 0 or > MaxComponent || size > remaining.Length || (total += size) > MaxTotal ||
                !parts.TryAdd(key, remaining[..size].ToArray()))
            {
                throw new InvalidDataException($"Invalid brain component ({key})");
            }

            remaining = remaining[size..];
        }

        if (!remaining.IsEmpty)
        {
            throw new InvalidDataException("Unexpected bytes following brain components");
        }

        return state.Slice(Header, length);
    }
}
