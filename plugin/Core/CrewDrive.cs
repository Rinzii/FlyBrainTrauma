using System;

namespace FlyBrainTrauma;

public static class CrewDrive
{
    private const float EngageHz = 20f;
    private const float ReleaseHz = 10f;
    private const ulong CoastUpdates = 180;
    private const ulong AcheUpdates = 30;

    public static bool OfferContact(ulong elapsed, bool acting) => elapsed % 16 < (acting ? 1ul : 3ul);

    public static bool Sustain(in Command command, ulong contact, ulong updateIndex, bool acting, ref ulong until)
    {
        if (!Available(command, contact, updateIndex))
        {
            until = 0;
            return false;
        }

        if (Act(command, contact, updateIndex, acting))
        {
            until = command.UpdateIndex + CoastUpdates;
            return true;
        }

        return acting && updateIndex < until;
    }

    public static bool Hurts(bool harmed, ulong updateIndex, ref ulong until)
    {
        if (!harmed || updateIndex < until)
        {
            return false;
        }

        until = updateIndex + AcheUpdates;
        return true;
    }

    public static bool Act(in Command command, ulong contact, ulong updateIndex, bool acting)
        => Available(command, contact, updateIndex) && command.ActHz > (acting ? ReleaseHz : EngageHz);

    internal static bool Available(in Command command, ulong since, ulong updateIndex)
        => command.BrainId != 0 && command.UpdateIndex >= since && Walk.IsFresh(command, updateIndex) && command.Thrust == 0f;
}
