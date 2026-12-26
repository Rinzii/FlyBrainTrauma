using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace FlyBrainTrauma;

internal sealed class Audience(Character bot, AIObjectiveManager manager, Character performer) : Leisure(bot, manager)
{
    private const float Catching = 0.3f;
    private const float SoundRange = 1000f;

    public override Savor Savor => new(Vivid: 0.75f * Performance(performer).Vivid, Company: 0.5f);
    public override float Show => 0f;

    public static void Offer(AICharacter bot, FlyCrewController crew, List<CrewGoal> goals)
    {
        foreach (Character other in Character.CharacterList)
        {
            var goal = CrewGoal.Pastime(Deed.Watch, other, other);
            if (Possible(bot, crew, goal))
            {
                goals.Add(goal);
            }
        }
    }

    public static bool Possible(AICharacter bot, FlyCrewController crew, CrewGoal goal)
    {
        if (goal.Thing is not Character other || other == bot || other.TeamID != bot.TeamID || other.Removed || other.IsDead || bot.InWater ||
            !crew.Reaches(other.Submarine))
        {
            return false;
        }

        var (vivid, loudness) = Performance(other);
        return vivid >= Catching && (other.Submarine == bot.Submarine && Vector2.Distance(other.WorldPosition, bot.WorldPosition) < loudness * SoundRange ||
            CrewScene.Visible(bot, other));
    }

    private static (float Vivid, float Loudness) Performance(Character other)
    {
        var tune = other.HeldItems.FirstOrDefault(held => Prop.Of(held.Prefab).Playable &&
            other.IsKeyDown(held.IsShootable ? InputType.Shoot : InputType.Use) && (!held.RequireAimToUse || other.IsKeyDown(InputType.Aim)));
        float loudness = tune == null ? 0f : Prop.Of(tune.Prefab).Loudness;
        float vivid = other.AIController is FlyCrewController crew ? crew.Show : tune == null ? 0f : 0.4f + loudness;
        return (vivid, loudness);
    }

    protected override void Act(float deltaTime)
    {
        SteeringManager.Reset();
        character.AnimController.TargetDir = performer.WorldPosition.X >= character.WorldPosition.X ? Direction.Right : Direction.Left;
    }
}
