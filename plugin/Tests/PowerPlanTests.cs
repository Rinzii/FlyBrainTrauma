using System;
using Xunit;

namespace FlyBrainTrauma.Tests;

public class PowerPlanTests
{
    private static (float Temperature, float Output) Run(float fission, float turbine, float fuel, float temperature, float seconds)
    {
        const float step = 1f / 60f;
        float rate = 0f;
        float output = 0f;
        for (float time = 0f; time < seconds; time += step)
        {
            rate += (Math.Min(fission, fuel) - rate) * step;
            output += (turbine - output) * step;
            float change = PowerPlan.Heat(rate, fuel) - output - temperature;
            temperature = Math.Clamp(temperature + Math.Clamp(Math.Sign(change) * 10f * step, -Math.Abs(change), Math.Abs(change)), 0f, 100f);
        }

        return (temperature, Math.Min(output, temperature * 2f));
    }

    [Theory]
    [InlineData(20f, 80f)]
    [InlineData(55f, 80f)]
    [InlineData(80f, 80f)]
    [InlineData(20f, 160f)]
    [InlineData(95f, 160f)]
    [InlineData(95f, 320f)]
    public void TargetsMeetDemandWithoutOverheating(float demand, float fuel)
    {
        float turbine = PowerPlan.Turbine(demand, fuel);
        var (temperature, output) = Run(PowerPlan.Fission(turbine, fuel), turbine, fuel, 0f, 30f);
        Assert.InRange(output, demand - 1f, demand + 1f);
        Assert.InRange(temperature, demand / 2f - 1f, PowerPlan.Hot);
        Assert.True(PowerPlan.Settled(temperature, output, demand, fuel));
    }

    [Theory]
    [InlineData(30f, 80f)]
    [InlineData(30f, 160f)]
    [InlineData(80f, 160f)]
    public void ScorchingCoreCoolsWithoutLosingPower(float demand, float fuel)
    {
        float turbine = PowerPlan.Turbine(demand, fuel);
        var (temperature, output) = Run(PowerPlan.Fission(turbine, fuel), turbine, fuel, 100f, 10f);
        Assert.InRange(temperature, 0f, PowerPlan.Hot);
        Assert.InRange(output, demand - 1f, demand + 1f);
    }

    [Theory]
    [InlineData(60f)]
    [InlineData(80f)]
    [InlineData(100f)]
    public void CeilingIsTheMostTheCoreCanHold(float fuel)
    {
        float best = 0f;
        for (float turbine = 5f; turbine <= 100f; turbine += 5f)
        {
            best = Math.Max(best, Run(100f, turbine, fuel, 50f, 30f).Output);
        }

        Assert.InRange(PowerPlan.Ceiling(fuel), best - 0.5f, best + 4f);
    }

    [Fact]
    public void OneRodIsEnoughUntilItsCeiling()
    {
        Assert.True(PowerPlan.WantsRod(10f, 0f));
        Assert.False(PowerPlan.WantsRod(60f, 80f));
        Assert.True(PowerPlan.WantsRod(90f, 80f));
        Assert.False(PowerPlan.WantsRod(150f, 160f));
    }

    [Fact]
    public void AddingAndRemovingRodsDoesNotAlternate()
    {
        for (float demand = 0f; demand <= 150f; demand += 1f)
        {
            Assert.False(PowerPlan.SparesRod(demand, 160f, 80f) && PowerPlan.WantsRod(demand, 80f));
        }

        Assert.True(PowerPlan.SparesRod(40f, 160f, 80f));
        Assert.False(PowerPlan.SparesRod(80f, 160f, 80f));
        Assert.False(PowerPlan.SparesRod(0f, 80f, 80f));
    }

    [Fact]
    public void BatteriesYieldWhenPowerIsShort()
    {
        Assert.Equal(0.1f, PowerPlan.Charge(95f, 80f, 20f, 0f));
        Assert.Equal(0.5f, PowerPlan.Charge(40f, 80f, 20f, 10f));
        Assert.Null(PowerPlan.Charge(40f, 80f, 99f, 10f));
        Assert.Null(PowerPlan.Charge(80f, 80f, 20f, 0f));
        Assert.Null(PowerPlan.Charge(60f, 80f, 20f, 30f));
    }
}
