using System;

namespace FlyBrainTrauma;

public static class CrewDrive
{
    private const float EngageHz = 20f;
    private const float ReleaseHz = 10f;
    private const float ChoiceFloor = 0.1f;
    private const ulong SettleUpdates = 6;
    private const ulong StallUpdates = 120;

    public static bool OfferContact(ulong elapsed, bool acting) => elapsed % 16 < (acting ? 1ul : 3ul);

    public static bool Sustain(in Command command, ulong contact, ulong updateIndex, bool acting, bool progressing, ref ulong until)
    {
        if (!Available(command, contact, updateIndex))
        {
            until = 0;
            return false;
        }

        if (Act(command, contact, updateIndex, acting) || acting && progressing)
        {
            until = command.UpdateIndex + 90;
            return true;
        }

        return acting && updateIndex < until;
    }

    public static int Choose(in Command command, ulong presented, ulong updateIndex)
    {
        if (!Available(command, presented, updateIndex) || command.UpdateIndex - presented < SettleUpdates ||
            MathF.Abs(command.Approach) < ChoiceFloor)
        {
            return 0;
        }

        return MathF.Sign(command.Approach);
    }

    public static bool Act(in Command command, ulong contact, ulong updateIndex, bool acting)
        => Available(command, contact, updateIndex) && command.ActHz > (acting ? ReleaseHz : EngageHz);

    internal static bool Stalled(in Command command, ulong since, ulong updateIndex)
        => Available(command, since, updateIndex) && command.UpdateIndex - since >= StallUpdates;

    private static bool Available(in Command command, ulong since, ulong updateIndex)
        => command.BrainId != 0 && command.UpdateIndex >= since && Walk.IsFresh(command, updateIndex) && command.Thrust == 0f;
}
