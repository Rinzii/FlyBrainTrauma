using System;
using Barotrauma.Plugins;

namespace FlyBrainTrauma;

internal sealed class CrewHost : IDisposable
{
    private readonly IDebugConsole console;
    private readonly ComputeSettings settings;
    private ComputeOptions applied;
    private BindingMode binding;

    public CrewHost(IDebugConsole console, ComputeSettings settings, string graph, BrainRoster roster)
    {
        this.console = console;
        this.settings = settings;
        applied = Options;
        Crew = new FlyCrew(graph, message => console.NewMessage(message), applied, roster);
        Adopt();
        Command = new FlyBrainCommand(Crew, settings);
        Feed = new OverlayFeed(Crew);
    }

    public FlyCrew Crew { get; }
    public FlyBrainCommand Command { get; }
    public OverlayFeed Feed { get; }

    private ComputeOptions Options
        => new((uint)settings.Backend.Value, (uint)settings.Workers.Value, (uint)settings.Threads.Value, (uint)settings.Reserve.Value);

    public string? Tune()
    {
        string? message = Crew.Calibration.Tick(Crew.BrainCount);
        if (message != null)
        {
            console.NewMessage(message);
        }

        bool compute = !Crew.Calibration.Busy && Options != applied;
        if (compute || Crew.Leisure != settings.Leisure || binding != settings.Binding)
        {
            try
            {
                if (compute)
                {
                    applied = Options;
                    Crew.Configure(applied);
                }
                else
                {
                    if (binding != settings.Binding)
                    {
                        Crew.SetAutomatic(null);
                    }

                    Adopt();
                }

                settings.Save();
            }
            catch (Exception exception)
            {
                console.AddWarning($"FlyBrainTrauma could not apply or save settings: {exception.Message}");
            }
        }

        return message;
    }

    private void Adopt()
    {
        binding = settings.Binding;
        Crew.Leisure = settings.Leisure;
    }

    public void Update(float deltaTime)
    {
        try
        {
            Crew.Update(deltaTime);
        }
        catch (Exception e)
        {
            Crew.EndRound();
            Crew.SetAutomatic(BindingMode.Off);
            console.AddWarning($"FlyBrainTrauma released the crew: {e.Message}");
        }
    }

    public void Dispose()
    {
        try
        {
            Feed.Dispose();
        }
        finally
        {
            Crew.Dispose();
        }
    }
}
