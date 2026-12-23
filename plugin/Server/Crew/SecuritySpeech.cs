using System.Collections.Generic;
using Barotrauma;
using FarseerPhysics;

namespace FlyBrainTrauma;

internal sealed partial class CrewBrain
{
    private readonly record struct SecurityContact(bool Criminal, bool Aggressive, bool Cuffed, bool Searched);

    private bool? restrained;
    private (Moment Action, ushort? Guard) securityStop;
    private Dictionary<Character, SecurityContact>? lastPatrol;
    private Dictionary<Character, SecurityContact>? patrol;
    private List<(Character Person, Item Item)>? watchedStock;
    private ulong patrolUpdate;
    private (ulong Update, ushort Suspect)? incident;

    private void ClearSecurity()
    {
        restrained = null;
        securityStop = default;
        lastPatrol?.Clear();
        patrol?.Clear();
        watchedStock?.Clear();
        incident = null;
    }

    private static bool WithinReach(Character observer, Character other) =>
        ConvertUnits.ToSimUnits(other.WorldPosition - observer.WorldPosition).LengthSquared() <= 2.5f * 2.5f;

    private void ObserveSecurity()
    {
        var self = bot!;
        var people = fly!.Scene.People;
        bool cuffed = self.IsHandcuffed;
        Character? guard = null;
        Moment action = Moment.Quiet;
        foreach (var officer in people)
        {
            if (!officer.IsSecurity || !CrewScene.Aware(officer) || !WithinReach(self, officer))
            {
                continue;
            }

            var objectives = (officer.AIController as HumanAIController)?.ObjectiveManager;
            if (objectives?.CurrentObjective is AIObjectiveCombat { Mode: AIObjectiveCombat.CombatMode.Arrest } arrest &&
                arrest.Enemy == self)
            {
                action = Moment.Arrested;
            }
            else if (officer.SelectedCharacter == self && officer.AnimController.Anim != AnimController.Animation.CPR)
            {
                action = cuffed ? Moment.Arrested : Moment.Search;
            }
            else if (objectives?.GetActiveObjective() is AIObjectiveCheckStolenItems inspection && inspection.Target == self)
            {
                action = Moment.Questioned;
            }
            else
            {
                continue;
            }

            guard = officer;
            break;
        }

        if (restrained is { } previous && cuffed != previous && (!cuffed || action != Moment.Arrested))
        {
            React(cuffed ? Moment.Restrained : Moment.Released);
        }

        if (guard != null && securityStop != (action, guard.ID))
        {
            React(action, NearAndVisible, guard);
        }

        restrained = cuffed;
        securityStop = (action, guard?.ID);

        if (self.IsSecurity)
        {
            ObservePatrol(self, people);
        }
    }

    private void ObservePatrol(Character officer, List<Character> people)
    {
        if (engine.UpdateIndex - patrolUpdate > SightChecksEvery)
        {
            lastPatrol?.Clear();
            watchedStock?.Clear();
            incident = null;
        }

        patrolUpdate = engine.UpdateIndex;
        watchedStock ??= new();
        foreach (var (person, item) in watchedStock)
        {
            if (item.Removed || !item.StolenDuringRound || !people.Contains(person) || !CrewScene.Aware(person) ||
                item.GetRootInventoryOwner() != person || !AIObjectiveCheckStolenItems.IsItemIllegitimate(person, item))
            {
                continue;
            }

            incident = (engine.UpdateIndex, person.ID);
            if (WithinReach(officer, person))
            {
                React(Moment.ArrestThief, NearAndVisible, person);
            }
            else
            {
                React(Moment.WitnessTheft, SpeechContext.Visible, person);
            }

            break;
        }

        watchedStock.Clear();
        lastPatrol ??= new();
        patrol ??= new();
        patrol.Clear();
        foreach (var person in people)
        {
            if (!person.IsHuman || person.IsDead)
            {
                continue;
            }

            bool searched = person.SelectedBy is { IsSecurity: true } guard && people.Contains(guard) &&
                guard.AnimController.Anim != AnimController.Animation.CPR;
            var now = new SecurityContact(person.IsCriminal, person.IsActingOffensively, person.IsHandcuffed, searched);
            patrol[person] = now;
            if (lastPatrol.TryGetValue(person, out var before))
            {
                if (now.Criminal && !before.Criminal)
                {
                    incident = (engine.UpdateIndex, person.ID);
                    React(Moment.WitnessCrime, SpeechContext.Visible, person);
                }
                else if (now.Aggressive && !before.Aggressive && !now.Criminal)
                {
                    React(Moment.Warning, SpeechContext.Visible, person);
                }
                else if (now.Cuffed && !before.Cuffed && WithinReach(officer, person))
                {
                    React(Moment.Restrain, NearAndVisible, person);
                }
                else if (now.Searched && !before.Searched)
                {
                    React(Moment.Investigating, SpeechContext.Visible, person);
                }
            }

            if (person.IsOnPlayerTeam && CrewScene.Aware(person))
            {
                WatchStock(officer, person);
            }
        }

        (lastPatrol, patrol) = (patrol, lastPatrol);

        if (incident is { } crime && engine.UpdateIndex - crime.Update < 60 * 60 &&
            work.Goal is { Task: CrewTask.Socialize, Target: Character peer } && peer.ID != crime.Suspect &&
            fly!.Acting && people.Contains(peer) && WithinReach(officer, peer) && CrewScene.Aware(peer))
        {
            incident = null;
            React(peer.IsCaptain || peer.IsSecurity ? Moment.Testimony : Moment.GatherTestimony, NearAndVisible, peer);
        }
    }

    private void WatchStock(Character officer, Character person)
    {
        if ((person.PickingItem ?? person.FocusedItem) is { Illegitimate: true, StolenDuringRound: false } pickup &&
            CrewScene.Visible(officer, pickup))
        {
            watchedStock!.Add((person, pickup));
        }

        if (person.SelectedItem is { OwnInventory: { } inventory } container && CrewScene.Visible(officer, container))
        {
            foreach (var item in inventory.AllItems)
            {
                if (item.Illegitimate && !item.StolenDuringRound)
                {
                    watchedStock!.Add((person, item));
                }
            }
        }
    }
}
