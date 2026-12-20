using Fleeto.Core.Domain;
using Xunit;

namespace Fleeto.Infrastructure.Tests;

public class StatusPageRuleTests
{
    private const ServiceStatus Up = ServiceStatus.Working;
    private const ServiceStatus Slow = ServiceStatus.Degraded;
    private const ServiceStatus Down = ServiceStatus.Down;
    private const ServiceStatus Work = ServiceStatus.Maintenance;

    private static readonly TimeZoneInfo Brussels = TimeZoneInfo.FindSystemTimeZoneById("Europe/Brussels");

    private static DateTime Utc(int month, int day, int hour, int minute = 0) => new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void A_source_follows_its_alerts_and_is_never_judged_when_it_is_not_measured()
    {
        var fine = new SourceSignal(Managed: true, InMaintenance: false, Measured: true, Critical: false, Warning: false, CouldNotRun: false);
        Assert.Equal(Up, StatusPageRules.StatusOf(fine));
        Assert.Equal(Slow, StatusPageRules.StatusOf(fine with { Warning = true }));
        Assert.Equal(Down, StatusPageRules.StatusOf(fine with { Critical = true, Warning = true }));
        Assert.Equal(Work, StatusPageRules.StatusOf(fine with { Critical = true, InMaintenance = true }));
        Assert.Null(StatusPageRules.StatusOf(fine with { Critical = true, Measured = false }));
        Assert.Null(StatusPageRules.StatusOf(fine with { Critical = true, Managed = false }));
        // The warning alert of a check that could not run says nothing about the service.
        Assert.Null(StatusPageRules.StatusOf(fine with { Warning = true, CouldNotRun = true }));
    }

    public static TheoryData<ComponentDownRule, ServiceStatus?[], ServiceStatus?> Combinations => new()
    {
        { ComponentDownRule.AnySource, [], null },
        { ComponentDownRule.AnySource, [Up, Up], Up },
        { ComponentDownRule.AnySource, [Up, Down], Down },
        { ComponentDownRule.AnySource, [null, Down], Down },
        { ComponentDownRule.AnySource, [Up, Slow], Slow },
        { ComponentDownRule.AnySource, [Up, null], null },
        { ComponentDownRule.AnySource, [Up, Work], Work },
        { ComponentDownRule.AnySource, [Down, Work], Down },
        { ComponentDownRule.AllSources, [Up, Down], Slow },
        { ComponentDownRule.AllSources, [Down, Down], Down },
        { ComponentDownRule.AllSources, [Down, null], null },
        { ComponentDownRule.AllSources, [Down, Work], Down },
        { ComponentDownRule.AllSources, [Up, null], Up },
        { ComponentDownRule.AllSources, [Up, Work], Up },
        { ComponentDownRule.AllSources, [Work, Work], Work },
        { ComponentDownRule.AllSources, [Work, null], null },
    };

    [Theory]
    [MemberData(nameof(Combinations))]
    public void A_component_combines_its_sources(ComponentDownRule rule, ServiceStatus?[] sources, ServiceStatus? expected) =>
        Assert.Equal(expected, StatusPageRules.Combine(rule, sources));

    [Fact]
    public void Periods_are_divided_over_the_days_of_the_time_zone()
    {
        // 22:30 to 00:30 in Brussels, and a period that still lasts.
        var days = StatusPageRules.PerDay(
            [new(Down, Utc(12, 17, 21, 30), Utc(12, 17, 23, 30)), new(Up, Utc(12, 17, 23, 30), null)], Brussels, Utc(12, 18, 1));
        Assert.Equal([new StatusDay(new DateOnly(2026, 12, 17), 0, 0, 5400, 0), new StatusDay(new DateOnly(2026, 12, 18), 5400, 0, 1800, 0)], days);
    }

    [Theory]
    [InlineData(3, 29, 23)]
    [InlineData(10, 25, 25)]
    [InlineData(12, 1, 24)]
    public void A_day_in_which_the_clock_changes_has_its_real_length(int month, int day, int hours)
    {
        var date = new DateOnly(2026, month, day);
        var start = StatusPageRules.StartOfDay(date, Brussels);
        var end = StatusPageRules.StartOfDay(date.AddDays(1), Brussels);
        var result = Assert.Single(StatusPageRules.PerDay([new(Up, start, end)], Brussels, end));
        Assert.Equal(new StatusDay(date, hours * 3600, 0, 0, 0), result);
    }

    [Fact]
    public void A_day_without_a_midnight_still_starts_once()
    {
        // In Santiago the clock jumps from 00:00 to 01:00 on 6 September 2026.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
        var start = StatusPageRules.StartOfDay(new DateOnly(2026, 9, 5), zone);
        var end = StatusPageRules.StartOfDay(new DateOnly(2026, 9, 8), zone);
        var days = StatusPageRules.PerDay([new(Up, start, end)], zone, end);
        Assert.Equal([24 * 3600, 23 * 3600, 24 * 3600], days.Select(d => d.Working));
    }

    [Fact]
    public void Maintenance_and_unmeasured_time_count_neither_as_up_nor_as_down()
    {
        Assert.Null(StatusPageRules.UptimePercent([]));
        Assert.Null(StatusPageRules.UptimePercent([new StatusDay(new DateOnly(2026, 12, 1), 0, 0, 0, 3600)]));
        // Rounded down: one second of downtime in a long time is never 100%.
        Assert.Equal(99.99m, StatusPageRules.UptimePercent([new StatusDay(new DateOnly(2026, 12, 1), 5_000_000, 0, 1, 0)]));
        Assert.Equal(75m, StatusPageRules.UptimePercent([new StatusDay(new DateOnly(2026, 12, 1), 200, 100, 100, 5000)]));
    }

    [Theory]
    [InlineData("Bakkerij Peeters & Zn.", "bakkerij-peeters-zn-")]
    [InlineData("株式会社", "status-")]
    [InlineData("a234567890123456789012345678901234567890tail", "a234567890123456789012345678901234567890-")]
    public void The_address_of_a_client_page_ends_in_a_secret(string name, string start)
    {
        var path = StatusPageRules.NewPath(name);
        Assert.StartsWith(start, path);
        Assert.Matches(@"\A[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])?-[a-z2-7]{26}\z", path);
        Assert.NotEqual(path, StatusPageRules.NewPath(name));
    }
}
