using System;

namespace FlyBrainTrauma;

public sealed class Walk
{
    public const uint MutedFlag      = 1;
    public const ulong MaxAgeUpdates = 15;

    private const float SmallestTurn = 0.05f;

    private int side;
    private ulong? lastAlarm;

    public static bool IsFresh(in Command command, ulong updateIndex)
        => command.UpdateIndex <= updateIndex && updateIndex - command.UpdateIndex <= MaxAgeUpdates && (command.Flags & MutedFlag) == 0;

    public unsafe Command StepCrew(in Command command, ulong updateIndex, out float movement)
    {
        if (command.BrainId == 0 || !IsFresh(command, updateIndex))
        {
            lastAlarm = null;
        }
        else if (command.Lc4Hz[0] > 0 || command.Lc4Hz[1] > 0 || command.Lplc2Hz[0] > 0 || command.Lplc2Hz[1] > 0)
        {
            lastAlarm = command.UpdateIndex;
        }
        movement = Step(lastAlarm is { } alarm && updateIndex - alarm <= 90 ? command : default, updateIndex);

        return command with { Thrust = MathF.Abs(movement) };
    }

    public float Step(in Command command, ulong updateIndex)
    {
        if (!IsFresh(command, updateIndex) || command.Thrust <= 0f)
        {
            side = 0;
        }
        else if (MathF.Abs(command.Turn) >= SmallestTurn)
        {
            side = MathF.Sign(command.Turn);
        }

        return side * Math.Clamp(command.Thrust, 0f, 1f);
    }
}
