using Barotrauma;
using FarseerPhysics;

namespace FlyBrainTrauma;

internal sealed partial class CrewBrain
{
    private Item? lastDose;

    private void ClearMedicine() => lastDose = null;

    private void ExaminePatient(Character patient)
    {
        if (bot is not { IsMedic: true } || !patient.IsHuman)
        {
            return;
        }

        var health = patient.CharacterHealth;
        var assessment = patient switch
        {
            { IsEngineer: true } when health.GetAffliction("electricshock")?.ShouldShowIcon(patient) == true => Moment.ElectricalInjury,
            _ when health.GetAffliction("psychosis")?.ShouldShowIcon(patient) == true => Moment.Psychosis,
            _ when health.GetAfflictionStrengthByType(AfflictionPrefab.BurnType) > 0f => Moment.TreatBurn,
            _ when patient.Vitality < patient.MaxVitality * 0.5f => Moment.Prognosis,
            { Bleeding: > 0f } => Moment.Examine,
            _ => Moment.Checkup
        };

        React(assessment, NearAndVisible, patient);
    }

    private void ObserveMedicine()
    {
        if (bot is not { IsMedic: true } medic || work.Goal is not { Task: CrewTask.Rescue, Target: Character patient } ||
            patient == medic || !patient.IsHuman || patient.IsDead || patient.Removed)
        {
            ClearMedicine();
            return;
        }

        var effects = StatusEffect.DurationList;
        for (int i = effects.Count - 1; i >= 0; --i)
        {
            var effect = effects[i];
            if (effect.Duration - effect.Timer > 1.5 * Timing.Step)
            {
                break;
            }

            if (effect.User != medic || effect.Entity is not Item { UseInHealthInterface: true } dose ||
                !effect.Targets.Exists(target => target == patient || target is Limb limb && limb.character == patient))
            {
                continue;
            }

            if (dose == lastDose)
            {
                return;
            }

            lastDose = dose;
            if (ConvertUnits.ToSimUnits(patient.WorldPosition - medic.WorldPosition).LengthSquared() > 2.5f * 2.5f ||
                !CrewScene.Visible(medic, patient))
            {
                return;
            }

            var medicine = dose.Prefab.Identifier.Value switch
            {
                "antidama1" => Moment.Morphine,
                "antibiotics" => Moment.Antibiotics,
                _ => Moment.Medicine
            };

            React(medicine, NearAndVisible, patient);
            return;
        }
    }
}
