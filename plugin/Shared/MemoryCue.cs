namespace FlyBrainTrauma;

internal static class MemoryCue
{
    public const uint Groups = 16;

    public static CrewTask Group(CrewTask task) => task switch
    {
        CrewTask.Retreat => CrewTask.Safety,
        CrewTask.Undress => CrewTask.DivingGear,
        CrewTask.Tidy => CrewTask.Fetch,
        CrewTask.Defend => CrewTask.Combat,
        CrewTask.Drain or CrewTask.Reload or CrewTask.Errand => CrewTask.Operate,
        CrewTask.Respond => CrewTask.Inspect,
        CrewTask.Prune => CrewTask.Fire,
        CrewTask.Pastime => CrewTask.Wait,
        _ => task
    };

    public static uint Pastime(Deed deed, string feature) => Of(CrewTask.Pastime, $"{(int)deed}{feature}");

    public static uint Of(CrewTask task, string feature)
    {
        var group = Group(task);
        uint hash = 2166136261;
        foreach (char letter in feature)
        {
            hash = unchecked((hash ^ letter) * 16777619);
        }

        if (task != group)
        {
            hash ^= unchecked((uint)task * 0x9e3779b9);
        }

        // Zero means no cue. Memory::assembly gets the group from (cue - 1) % Groups.
        return unchecked(hash * Groups + (uint)group + 1);
    }
}
