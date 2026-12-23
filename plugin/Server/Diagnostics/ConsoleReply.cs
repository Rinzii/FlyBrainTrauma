using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace FlyBrainTrauma;

internal static class ConsoleReply
{
    private const int MaxBytes = 200;

    public static IEnumerable<string> Lines(string reply)
    {
        using var reader = new StringReader(reply);
        while (reader.ReadLine() is { } line)
        {
            int offset = 0;
            while (offset < line.Length)
            {
                int length = Prefix(line.AsSpan(offset));
                yield return line.Substring(offset, length);
                offset += length;
            }
        }
    }

    private static int Prefix(ReadOnlySpan<char> text)
    {
        int bytes = 0;
        int chars = 0;
        int boundary = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (bytes > MaxBytes)
            {
                return boundary > 0 ? boundary : chars;
            }

            chars += rune.Utf16SequenceLength;
            if (Rune.IsWhiteSpace(rune))
            {
                boundary = chars;
            }
        }

        return chars;
    }
}
