using System;
using System.Collections.Generic;

namespace FlyBrainTrauma;

public readonly record struct Sighting(ulong Id, float Dx, float Dy, float RadiusM, bool Visible);

public readonly record struct Stimulus(ulong Id, float DistanceM, float ClosingMps, float SizeDeg, float ExpansionDegPerS, float BearingDeg, float Contrast);

public sealed class LoomingField
{
    private const float SmoothingS         = 0.1f;
    private const float StillMps           = 0.4f;
    private const float FastestMps         = 10f;
    private const float SightFalloffM      = 2f;
    private const float DegreesPerRadian   = 180f / MathF.PI;

    private Dictionary<ulong, Track> tracks = new();
    private Dictionary<ulong, Track> next   = new();

    private readonly record struct Track(float DistanceM, float ClosingMps);

    public Stimulus? Update(ReadOnlySpan<Sighting> sightings, float deltaTime, float movedX = 0f, float movedY = 0f)
    {
        Stimulus? attended = null;
        next.Clear();
        foreach (Sighting sighting in sightings)
        {
            if (!sighting.Visible)
            {
                continue;
            }

            // The floor keeps the angle math finite when two bodies overlap.
            float distance = MathF.Max(CcMath.Sqrt(sighting.Dx * sighting.Dx + sighting.Dy * sighting.Dy), 0.05f);
            float closing  = 0f;
            if (tracks.TryGetValue(sighting.Id, out Track track))
            {
                // Walking up to someone shouldn't make it look like they're rushing us.
                float x = sighting.Dx + movedX;
                float y = sighting.Dy + movedY;
                float fromPreviousPosition = CcMath.Sqrt(x * x + y * y);
                float raw = Math.Clamp((track.DistanceM - MathF.Max(distance, fromPreviousPosition)) / deltaTime, -FastestMps, FastestMps);
                closing   = track.ClosingMps + (raw - track.ClosingMps) * MathF.Min(deltaTime / SmoothingS, 1f);
            }

            next[sighting.Id] = new Track(distance, closing);
            Stimulus stimulus = Measure(sighting, distance, closing);
            if (attended is not { } other || IsStronger(stimulus, other))
            {
                attended = stimulus;
            }
        }

        (tracks, next) = (next, tracks);

        return attended;
    }

    private static Stimulus Measure(Sighting sighting, float distance, float closing)
    {
        float radius    = sighting.RadiusM;
        float size      = 2f * CcMath.Atan(radius / distance) * DegreesPerRadian;
        float expansion = closing < StillMps ? 0f : 2f * radius * closing / (distance * distance + radius * radius) * DegreesPerRadian;
        float contrast  = CcMath.Exp(-distance / SightFalloffM);

        // Bearing maps the sideways share of the offset onto 90 degrees each way. It is not a true angle.
        return new Stimulus(sighting.Id, distance, closing, size, expansion, sighting.Dx / distance * 90f, contrast);
    }

    private static bool IsStronger(Stimulus one, Stimulus other)
    {
        float pull      = one.ExpansionDegPerS * one.Contrast;
        float otherPull = other.ExpansionDegPerS * other.Contrast;

        return pull != otherPull ? pull > otherPull : one.DistanceM < other.DistanceM;
    }
}
