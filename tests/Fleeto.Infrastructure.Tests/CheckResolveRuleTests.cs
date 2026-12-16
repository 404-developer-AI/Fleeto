using Fleeto.Core.Domain;
using Fleeto.Core.Entities;

namespace Fleeto.Infrastructure.Tests;

/// <summary>
/// Successes before resolve (0.9.0): CPU, memory and disk space wait for 3 OK results in a row by default, every other type for 1, so
/// a check that runs once a day never keeps its alert open for days; the value is validated like failures before alert.
/// </summary>
public class CheckResolveRuleTests
{
    [Theory]
    [InlineData(CheckType.CpuUsage, 3)]
    [InlineData(CheckType.MemoryUsage, 3)]
    [InlineData(CheckType.DiskFree, 3)]
    [InlineData(CheckType.Script, 1)]
    [InlineData(CheckType.ServiceRunning, 1)]
    [InlineData(CheckType.Ping, 1)]
    public void Only_cpu_memory_and_disk_space_wait_for_several_ok_results_by_default(CheckType type, int expected) =>
        Assert.Equal(expected, CheckCatalog.DefaultSuccessesBeforeResolve(type));

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void Successes_before_resolve_must_be_between_1_and_100(int successes, bool valid)
    {
        var definition = new CheckDefinition
        {
            Name = "Memory", Type = CheckType.MemoryUsage, IntervalSeconds = 300, FailuresBeforeAlert = 1, SuccessesBeforeResolve = successes,
            ParametersJson = "{}", WarningThreshold = 90, CriticalThreshold = 98
        };

        var problems = CheckParameters.Validate(definition);

        Assert.Equal(valid, !problems.Contains("Successes before resolve must be between 1 and 100."));
    }

    [Fact]
    public void The_effective_definition_keeps_successes_before_resolve()
    {
        var definition = new CheckDefinition { Name = "Disk", Type = CheckType.DiskFree, SuccessesBeforeResolve = 5, FailuresBeforeAlert = 2 };
        var effective = new EffectiveCheck(definition, CheckSource.Endpoint, null, null, 300, 15, 5, 2);

        Assert.Equal(5, effective.ToEffectiveDefinition().SuccessesBeforeResolve);
    }
}
