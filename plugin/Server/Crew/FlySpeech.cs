using System;

namespace FlyBrainTrauma;

internal enum Moment
{
    Quiet,
    Escape,
    MeetMedic,
    Farewell,
    RepairFinished,
    Weld,
    FriendlyDeath,
    PassGuard,
    MeetGuard,
    MeetFly,
    Visit,
    Idle,
    Inspection,
    InspectMachine,
    ElectricalWork,
    MechanicalWork,
    RepairReactor,
    ReactorFault,
    Medicine,
    Attack,
    Corpse,
    Flood,
    Failure,
    OrderCompleted,
    Reset,
    Restore,
    RepeatedReset,
    Reward,
    Praise,
    Punishment,
    RepeatedFailure,
    Competing,
    ChangedChoice,
    Fault,
    RepeatedFault,
    Wiring,
    RepairVent,
    RepairDoor,
    Shock,
    Explosion,
    Oxygen,
    NearDeath,
    EncounterHostile,
    LastAlive,
    Casualties,
    Mortality,
    PronounceDeath,
    InvestigateDeath,
    Investigation,
    Morphine,
    Antibiotics,
    TreatBurn,
    Psychosis,
    Prognosis,
    Checkup,
    Examine,
    ElectricalInjury,
    Restrained,
    Released,
    Search,
    Arrested,
    Questioned,
    Testimony,
    Investigating,
    ArrestThief,
    Warning,
    GatherTestimony,
    WitnessCrime,
    Restrain,
    WitnessTheft,
    TakeCommand,
    Disobedience,
    ApproachOutpost,
    Negotiating,
    NavigationLost,
    Evacuation,
    PowerLoss,
    Employment,
    Pay,
    Cleaning,
    Food,
    ConflictingOrders,
    Cargo
}

internal struct MovementOrders
{
    private bool? waiting;
    private ulong received;

    public bool Conflict(bool wait, bool leave, ulong update)
    {
        if (wait == leave)
        {
            return wait;
        }

        if (waiting == wait)
        {
            return false;
        }

        bool conflict = waiting.HasValue && update - received <= 10 * 60;
        waiting = wait;
        received = update;
        return conflict;
    }
}

internal struct GuardPass
{
    private float fromX;
    private float fromY;
    private float startX;
    private float startY;
    private bool approached;
    private bool passed;

    public bool Cross(float x, float y, float dx, float dy)
    {
        float distance = dx * dx + dy * dy;
        if (distance > 2.5f * 2.5f)
        {
            this = default;
            return false;
        }

        if (!approached)
        {
            if (distance >= 0.5f * 0.5f)
            {
                approached = true;
                fromX = dx;
                fromY = dy;
                startX = x;
                startY = y;
            }

            return false;
        }

        if (passed || fromX * dx + fromY * dy >= 0f)
        {
            return false;
        }

        passed = true;
        return distance <= 1.8f * 1.8f && (x - startX) * fromX + (y - startY) * fromY > 0.20f;
    }
}

internal sealed class FlySpeech(ulong seed, CrewChat crew)
{
    private const ulong SpeakerPause = 100 * 60;
    private readonly Random chance = new(unchecked((int)(seed ^ (seed >> 32))));
    private ulong? lastSpoken;
    private Moment last;
    private Moment feedback;
    private ulong observed;

    public Moment Recent(ulong update) => update - observed < 5 * 60 ? last : Moment.Quiet;

    public void ClearMoment()
    {
        last = Moment.Quiet;
        feedback = Moment.Quiet;
        observed = 0;
    }

    public Moment Feedback(in Experience input, bool learning)
    {
        var current = input switch
        {
            _ when !learning || input.Freeze != 0 => Moment.Quiet,
            { Punishment: > 0 } => Moment.Punishment,
            { Reward: > 0 } => Moment.Reward,
            { Left: > 0, Right: > 0 } when input.Left != input.Right => Moment.Competing,
            _ => Moment.Quiet
        };

        if (feedback == current)
        {
            return Moment.Quiet;
        }

        feedback = current;
        return current;
    }

    public static bool Alarm(in Command drive, Stimulus? seen, ulong update) =>
        drive.BrainId != 0 && Walk.IsFresh(drive, update) && drive.Thrust >= 0.65f &&
        seen is { Contrast: > 0f, ClosingMps: >= 1f, ExpansionDegPerS: > 0f, DistanceM: <= 4f };

    public string? React(Moment moment, ulong update, bool canSpeak, SpeechContext context = default,
        string speaker = "", string recipient = "", Moment evidence = Moment.Quiet)
    {
        last = moment;
        observed = update;
        if (!canSpeak || lastSpoken is { } spoken && update - spoken < SpeakerPause)
        {
            return null;
        }

        int odds = moment switch
        {
            Moment.FriendlyDeath or Moment.Corpse => 5,
            Moment.PassGuard => 20,
            Moment.MeetMedic or Moment.MeetGuard or Moment.MeetFly or Moment.Visit => 8,
            Moment.Idle or Moment.Inspection or Moment.InspectMachine => 12,
            Moment.Competing => 30,
            Moment.Punishment or Moment.Reward => 12,
            Moment.Farewell => 4,
            _ => 2
        };

        if (chance.Next(odds) != 0)
        {
            return null;
        }

        string? line = crew.Claim(moment, update, chance, context, speaker, recipient, evidence);
        if (line != null)
        {
            lastSpoken = update;
        }

        return line;
    }
}
