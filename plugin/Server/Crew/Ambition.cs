using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace FlyBrainTrauma;

internal static class Ambition
{
    private const float Daydream = 0.8f;

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        if (FlyWallets.Aim(bot) != null || bot.Info?.Job is not { } job)
        {
            return;
        }

        foreach (Skill skill in job.GetSkills())
        {
            if (Aspiration.Master(skill.Identifier.Value, skill.Level) is { } mastery)
            {
                goals.Add(CrewGoal.Pastime(Deed.Aspire, bot, mastery, Daydream));
            }
        }

        foreach (Character peer in crew.Scene.People)
        {
            if (peer != bot && peer.TeamID == bot.TeamID && peer is { IsHuman: true, IsDead: false, Info: { } info } && CrewScene.Visible(bot, peer))
            {
                goals.Add(CrewGoal.Pastime(Deed.Aspire, bot, Aspiration.Befriend(info.OriginalName), Daydream));
            }
        }
    }

    public static bool Possible(AICharacter bot, CrewGoal goal) => goal.Thing is Aspiration && FlyWallets.Aim(bot) == null;

    public static uint Cue(Aspiration aim) => aim.Kind == Aspiration.Friend ? MemoryCue.Of(CrewTask.Socialize, aim.About) :
        Work(aim.About) is { } work ? MemoryCue.Of(work, aim.About) : MemoryCue.Pastime(Deed.Aspire, aim.About);

    public static float Pull(Character bot, CrewGoal goal, float alarm) => FlyWallets.Aim(bot) is { } aim && Serves(aim, goal) ? Aspiration.Pull(alarm) : 1f;

    public static Aspiration? Progress(AICharacter bot, Character? visited = null)
    {
        if (FlyWallets.Aim(bot) is not { } aim)
        {
            return null;
        }

        if (aim.Kind == Aspiration.Friend && !GameSession.GetSessionCrewCharacters(CharacterType.Both).Any(peer => !peer.IsDead && peer.Info?.OriginalName == aim.About))
        {
            FlyWallets.Aspire(bot, null);
            return null;
        }

        int reached = aim.Kind == Aspiration.Friend ? aim.Reached + (visited?.Info?.OriginalName == aim.About ? 1 : 0) :
            (int)(bot.Info?.Job?.GetSkillLevel(aim.About.ToIdentifier()) ?? 0f);
        if (reached != aim.Reached)
        {
            aim = aim with { Reached = reached };
            FlyWallets.Aspire(bot, aim.Met ? null : aim);
        }

        return aim.Met ? aim : null;
    }

    public static string Describe(Aspiration aim) => aim.Kind == Aspiration.Friend ? $"get to know {aim.About}" : $"get my {Title(aim.About)} to {aim.Goal}";

    private static bool Serves(Aspiration aim, CrewGoal goal) => aim.Kind == Aspiration.Friend
        ? goal.Task is CrewTask.Socialize or CrewTask.Pastime && goal.Target is Character peer && peer.Info?.OriginalName == aim.About
        : Work(aim.About) is { } work && (goal.Cue - 1) % MemoryCue.Groups == (uint)MemoryCue.Group(work);

    private static CrewTask? Work(string skill) => skill switch
    {
        "mechanical" or "electrical" => CrewTask.Repair,
        "weapons" => CrewTask.Combat,
        "medical" => CrewTask.Rescue,
        "helm" => CrewTask.Operate,
        _ => null
    };

    private static string Title(string skill) => TextManager.Get($"skillname.{skill}").Fallback(skill).Value.ToLowerInvariant();
}

internal sealed class Resolve(Character bot, AIObjectiveManager manager, Aspiration aim) : Leisure(bot, manager)
{
    public override Savor Savor => done ? new Savor(Vivid: 0.5f) : default;

    protected override void Act(float deltaTime)
    {
        SteeringManager.Reset();
        FlyWallets.Aspire(character, aim);
        Pastimes.Say(character, $"One day I'll {Ambition.Describe(aim)}.", "flybrainaspiration");
        done = true;
    }
}
