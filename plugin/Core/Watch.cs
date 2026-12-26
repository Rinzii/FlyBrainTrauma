using System;

namespace FlyBrainTrauma;

[Flags]
public enum Duty
{
    None = 0,
    Air = 1 << 0,
    Escape = 1 << 1,
    Shelter = 1 << 2,
    Fight = 1 << 3,
    Casualty = 1 << 4,
    Hazard = 1 << 5,
    Breach = 1 << 6,
    Order = 1 << 7,
    Guns = 1 << 8,
    Helm = 1 << 9,
    Work = 1 << 10,
    Search = 1 << 11,
    Routine = 1 << 12,
    Spare = 1 << 13,
    Relief = 1 << 14,
}

public enum Post
{
    Hand,
    Captain,
    Engineer,
    Mechanic,
    Security,
    Medic,
}

public sealed class Watch
{
    public const float SweepSeconds = 45f;
    private const Duty Alarm = Duty.Shelter | Duty.Fight | Duty.Casualty | Duty.Hazard | Duty.Breach;
    private const Duty Station = Duty.Guns | Duty.Helm | Duty.Work | Duty.Search;
    private static readonly StateTree<Watch> Plan = Draw();

    private readonly StateTree<Watch>.Run run;
    private readonly Post post;
    private Duty called;
    private float calm = SweepSeconds;

    public Watch(Post post)
    {
        this.post = post;
        run = new StateTree<Watch>.Run(Plan, this);
    }

    public Duty Open { get; private set; } = Duty.Spare;
    public string Stage => run.Path;
    public bool Sweeping => post == Post.Security && calm < SweepSeconds;

    private static StateTree<Watch> Draw()
    {
        var plan = new StateTree<Watch>("watch");
        plan.Root.Go(plan.Root);
        plan.Root.Add("breathe", static watch => watch.Has(Duty.Air), static watch => watch.Open = Duty.Air);
        plan.Root.Add("escape", static watch => watch.Has(Duty.Escape), static watch => watch.Open = Duty.Escape);

        var alarm = plan.Root.Add("alarm", static watch => watch.Has(Alarm));
        alarm.Add("battle stations", static watch => watch.Holds(Post.Security, Duty.Guns) && !watch.Has(Duty.Breach), static watch => watch.Open = Alarm | Duty.Guns);
        alarm.Add("under way", static watch => watch.Holds(Post.Captain, Duty.Helm), static watch => watch.Open = Alarm | Duty.Helm);
        alarm.Add("contain", enter: static watch => watch.Open = Alarm);

        plan.Root.Add("orders", static watch => watch.Has(Duty.Order), static watch => watch.Open = Duty.Order);

        var station = plan.Root.Add("station", static watch => watch.Has(Station), static watch => watch.Open = Station);
        station.Add("sweep", static watch => watch.Sweeping && watch.Has(Duty.Search));
        station.Add("work");

        plan.Root.Add("relief", static watch => watch.Has(Duty.Relief), static watch => watch.Open = Duty.Relief | Duty.Routine);
        plan.Root.Add("routine", static watch => watch.Has(Duty.Routine), static watch => watch.Open = Duty.Routine);
        plan.Root.Add("spare", enter: static watch => watch.Open = Duty.Spare);
        return plan;
    }

    public Duty Stand(Duty needs, float seconds)
    {
        called = needs;
        calm = Has(Duty.Fight) ? 0f : MathF.Min(SweepSeconds, calm + seconds);
        run.Tick(seconds);
        return Open;
    }

    private bool Has(Duty duty) => (called & duty) != 0;
    private bool Holds(Post keeper, Duty duty) => post == keeper && Has(duty) && !Has(Duty.Order);
}
