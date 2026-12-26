using System;
using System.Linq;
using Xunit;

namespace FlyBrainTrauma.Tests;

public sealed class MemoryCueTests
{
    [Fact]
    public void EveryTaskFitsAMemoryGroup()
        => Assert.All(Enum.GetValues<CrewTask>(), task => Assert.InRange((uint)MemoryCue.Group(task), 0u, MemoryCue.Groups - 1));

    [Fact]
    public void TheEngineReadsBackTheGroup()
        => Assert.All(Enum.GetValues<CrewTask>(), task => Assert.Equal((uint)MemoryCue.Group(task), (MemoryCue.Of(task, "junctionbox") - 1) % MemoryCue.Groups));

    [Fact]
    public void TasksInOneGroupKeepSeparateMemories()
        => Assert.Equal(Enum.GetValues<CrewTask>().Length, Enum.GetValues<CrewTask>().Select(task => MemoryCue.Of(task, "pump")).Distinct().Count());

    [Theory]
    [InlineData((int)CrewTask.Repair, "junctionbox", 437649060u)]
    [InlineData((int)CrewTask.Defend, "crawler", 3894521030u)]
    [InlineData((int)CrewTask.DivingGear, "", 298441824u)]
    public void SavedMemoriesKeepTheirNumbers(int task, string feature, uint cue) => Assert.Equal(cue, MemoryCue.Of((CrewTask)task, feature));
}
