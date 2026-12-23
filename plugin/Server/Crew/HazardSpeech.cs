using Barotrauma;
using FarseerPhysics;

namespace FlyBrainTrauma;

internal sealed partial class CrewBrain
{
    private static readonly Identifier ShockInjury = "electricshock".ToIdentifier();
    private static readonly Identifier BlastInjury = "explosiondamage".ToIdentifier();
    private float previousShock;
    private float previousBlast;
    private bool sampledInjuries;
    private bool hostileNearby;

    private void ClearHazards()
    {
        sampledInjuries = false;
        hostileNearby = false;
    }

    private void ObserveHazards()
    {
        AICharacter speaker = bot!;
        float shock = speaker.CharacterHealth.GetAfflictionStrengthByIdentifier(ShockInjury);
        float blast = speaker.CharacterHealth.GetAfflictionStrengthByIdentifier(BlastInjury);
        if (sampledInjuries)
        {
            if (danger == 1 && !speaker.IsLowInOxygen)
            {
                React(Moment.Oxygen);
            }

            if (shock > previousShock)
            {
                React(Moment.Shock);
            }

            if (blast > previousBlast)
            {
                React(Moment.Explosion);
            }

            float critical = speaker.MaxVitality * 0.2f;
            if (vitality > critical && speaker.Vitality <= critical || vitality <= 0f && speaker.Vitality > 0f)
            {
                React(Moment.NearDeath);
            }
        }

        previousShock = shock;
        previousBlast = blast;
        sampledInjuries = true;

        if (updates % SightChecksEvery != 0)
        {
            return;
        }

        foreach (var person in fly!.Scene.People)
        {
            if (person.Info?.IsMale != true || !CrewSenses.CanThreaten(speaker, person) ||
                HumanAIController.IsFriendly(speaker, person) || !CrewScene.Aware(person) ||
                ConvertUnits.ToSimUnits(person.WorldPosition - speaker.WorldPosition).LengthSquared() > 2.5f * 2.5f)
            {
                continue;
            }

            if (!hostileNearby)
            {
                React(Moment.EncounterHostile, NearAndVisible | SpeechContext.Male, person);
            }

            hostileNearby = true;
            return;
        }

        hostileNearby = false;
    }
}
