using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Workers.StatusPages;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Workers.Tests;

/// <summary>
/// The status of the components of a status page (0.9.0): it follows the alerts, downtime starts when an endpoint was last seen, and time that
/// nobody measured is neither up nor down: a central outage, a site without a line, or workers that did not run.
/// </summary>
[Collection(WorkersCollection.Name)]
public sealed class StatusPageServiceTests : IAsyncLifetime
{
    private readonly WorkersFixture _fixture;

    public StatusPageServiceTests(WorkersFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await ClearAsync();
        // Without a license no endpoint counts as managed, and nothing is measured.
        await _fixture.Db.LoadTestLicenseAsync(1000);
    }

    public Task DisposeAsync() => ClearAsync();

    private async Task ClearAsync()
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.StatusPages.ExecuteDeleteAsync();
        await db.GatewayOutages.ExecuteDeleteAsync();
        await db.WorkerWatermarks.Where(w => w.Name == StatusPageService.WatermarkName).ExecuteDeleteAsync();
    }

    private sealed record Setup(Site Site, Endpoint Endpoint, StatusPage Page, StatusComponent Component);

    /// <summary>A component on one online managed endpoint, added an hour ago.</summary>
    private async Task<Setup> ComponentAsync(CheckDefinition? check = null, Site? site = null)
    {
        site ??= (await _fixture.CreateClientAndSiteAsync()).Site;
        var endpoint = await _fixture.Db.CreateEndpointAsync(site, EndpointTier.Managed, "SRV-STATUS", EndpointClass.Server);
        var page = new StatusPage
        {
            Id = Guid.NewGuid(), ClientId = site.ClientId, Title = "Diensten", Language = StatusPageLanguage.Dutch,
            Path = StatusPageRules.NewPath("test"), CreatedAt = _fixture.Now
        };
        var component = new StatusComponent
        {
            Id = Guid.NewGuid(), StatusPageId = page.Id, ClientId = site.ClientId, Name = "Mailserver", AddedAt = _fixture.Now.AddHours(-1)
        };
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.StatusPages.Add(page);
        await db.SaveChangesAsync();
        db.StatusComponents.Add(component);
        await db.SaveChangesAsync();
        db.StatusComponentEndpoints.Add(new StatusComponentEndpoint
        {
            Id = Guid.NewGuid(), StatusComponentId = component.Id, ClientId = site.ClientId, EndpointId = endpoint.Id, CheckDefinitionId = check?.Id
        });
        await db.SaveChangesAsync();
        await OnlineAsync(endpoint.Id, true);
        return new Setup(site, endpoint, page, component);
    }

    private async Task OnlineAsync(Guid endpointId, bool online, DateTime? lastSeen = null)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpointId).ExecuteUpdateAsync(s => s.SetProperty(e => e.IsOnline, online)
            .SetProperty(e => e.WatchdogOnline, false).SetProperty(e => e.LastSeenAt, lastSeen ?? _fixture.Now));
    }

    private async Task AlertAsync(Setup setup, AlertKind kind, AlertSeverity severity = AlertSeverity.Critical, Guid? check = null)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.Alerts.Add(new Alert
        {
            Id = Guid.NewGuid(), ClientId = setup.Endpoint.ClientId, EndpointId = setup.Endpoint.Id, Kind = kind, Severity = severity,
            CheckDefinitionId = check, Title = "SRV-STATUS secret detail", OpenedAt = _fixture.Now, UpdatedAt = _fixture.Now
        });
        await db.SaveChangesAsync();
    }

    private async Task ResolveAsync(Setup setup)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Alerts.Where(a => a.EndpointId == setup.Endpoint.Id).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.State, AlertState.Resolved).SetProperty(a => a.ResolvedAt, _fixture.Now));
    }

    private async Task StateAsync(Setup setup, Guid check, CheckStatus status)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        db.CheckStates.Add(new CheckState
        {
            EndpointId = setup.Endpoint.Id, ClientId = setup.Endpoint.ClientId, CheckDefinitionId = check, Status = status,
            LastResultAt = _fixture.Now, UpdatedAt = _fixture.Now
        });
        await db.SaveChangesAsync();
    }

    private Task RunAsync() => _fixture.StatusPages().UpdateAsync(CancellationToken.None);

    private void Pass(TimeSpan time) => _fixture.Db.Time.Advance(time);

    private async Task<List<StatusPeriod>> PeriodsAsync(Setup setup)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.StatusPeriods.AsNoTracking().Where(p => p.StatusComponentId == setup.Component.Id).OrderBy(p => p.StartedAt).ToListAsync();
    }

    private async Task<List<StatusEvent>> EventsAsync(Setup setup)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return await db.StatusEvents.AsNoTracking().Where(e => e.StatusPageId == setup.Page.Id).OrderBy(e => e.StartsAt).ToListAsync();
    }

    private static void Same(DateTime expected, DateTime? actual) => Assert.Equal(expected, actual!.Value, TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task Downtime_starts_when_the_endpoint_was_last_seen_and_opens_and_closes_one_generic_incident()
    {
        var setup = await ComponentAsync();
        await RunAsync();
        Assert.Equal(ServiceStatus.Working, Assert.Single(await PeriodsAsync(setup)).Status);

        Pass(TimeSpan.FromMinutes(1));
        var lastSeen = _fixture.Now;
        await OnlineAsync(setup.Endpoint.Id, false, lastSeen);
        await RunAsync();
        // Offline, but the alert has not opened: not working any more, and not down yet.
        Same(lastSeen, Assert.Single(await PeriodsAsync(setup)).EndedAt);

        Pass(TimeSpan.FromMinutes(2));
        await AlertAsync(setup, AlertKind.Offline);
        await RunAsync();
        await RunAsync();
        var down = (await PeriodsAsync(setup))[1];
        Assert.Equal(ServiceStatus.Down, down.Status);
        Same(lastSeen, down.StartedAt);
        var incident = Assert.Single(await EventsAsync(setup));
        Assert.Equal("Mailserver is niet bereikbaar", incident.Title);
        Same(lastSeen, incident.StartsAt);
        Assert.Null(incident.EndsAt);

        Pass(TimeSpan.FromMinutes(2));
        await OnlineAsync(setup.Endpoint.Id, true);
        await ResolveAsync(setup);
        await RunAsync();
        Same(_fixture.Now, Assert.Single(await EventsAsync(setup)).EndsAt);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(240, await db.StatusComponentDays.Where(d => d.StatusComponentId == setup.Component.Id).SumAsync(d => d.Down));
    }

    [Fact]
    public async Task A_check_decides_by_its_alerts_and_says_nothing_when_it_could_not_run()
    {
        var (_, site) = await _fixture.CreateClientAndSiteAsync();
        var check = await _fixture.CreateCheckAsync(site, CheckType.Http, null, null);
        var degraded = await ComponentAsync(check, site);
        var broken = await ComponentAsync(check);
        await RunAsync();
        Assert.Empty(await PeriodsAsync(degraded));

        await StateAsync(degraded, check.Id, CheckStatus.Warning);
        await AlertAsync(degraded, AlertKind.Check, AlertSeverity.Warning, check.Id);
        await StateAsync(broken, check.Id, CheckStatus.Unknown);
        await AlertAsync(broken, AlertKind.Check, AlertSeverity.Warning, check.Id);
        await RunAsync();
        Assert.Equal(ServiceStatus.Degraded, Assert.Single(await PeriodsAsync(degraded)).Status);
        Assert.Empty(await PeriodsAsync(broken));
        Assert.Empty(await EventsAsync(degraded));
    }

    [Fact]
    public async Task A_central_outage_and_a_site_without_a_line_are_not_downtime()
    {
        var outage = await ComponentAsync();
        var line = await ComponentAsync();
        var neighbour = await _fixture.Db.CreateEndpointAsync(line.Site, EndpointTier.Managed, "SRV-NEXT", EndpointClass.Server);
        await OnlineAsync(neighbour.Id, true);
        await RunAsync();

        Pass(TimeSpan.FromMinutes(1));
        await OnlineAsync(line.Endpoint.Id, false);
        await OnlineAsync(neighbour.Id, false, _fixture.Now.AddSeconds(-20));
        await AlertAsync(line, AlertKind.Offline);
        await RunAsync();
        Assert.NotNull(Assert.Single(await PeriodsAsync(line)).EndedAt);

        Pass(TimeSpan.FromMinutes(30));
        await OnlineAsync(outage.Endpoint.Id, false);
        await AlertAsync(outage, AlertKind.Offline);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.GatewayOutages.Add(new GatewayOutage { Cause = GatewayOutageCause.GatewayStopped, StartedAt = _fixture.Now });
            await db.SaveChangesAsync();
        }

        await RunAsync();
        Assert.DoesNotContain(await PeriodsAsync(outage), p => p.Status == ServiceStatus.Down);
        Assert.DoesNotContain(await PeriodsAsync(line), p => p.Status == ServiceStatus.Down);
        Assert.Empty(await EventsAsync(outage));
    }

    [Fact]
    public async Task An_endpoint_that_was_off_for_long_does_not_hide_that_a_server_is_down()
    {
        var setup = await ComponentAsync();
        var old = await _fixture.Db.CreateEndpointAsync(setup.Site, EndpointTier.Managed, "WS-OLD");
        await OnlineAsync(old.Id, false, _fixture.Now.AddDays(-20));
        await OnlineAsync(setup.Endpoint.Id, false);
        await AlertAsync(setup, AlertKind.Offline);
        await RunAsync();
        Assert.Equal(ServiceStatus.Down, Assert.Single(await PeriodsAsync(setup)).Status);
    }

    [Fact]
    public async Task Results_that_arrive_later_prove_that_an_endpoint_ran_while_it_was_offline()
    {
        var setup = await ComponentAsync();
        await RunAsync();
        Pass(TimeSpan.FromMinutes(1));
        var gone = _fixture.Now;
        await OnlineAsync(setup.Endpoint.Id, false);
        await AlertAsync(setup, AlertKind.Offline);
        for (var i = 0; i < 20; i++)
        {
            await RunAsync();
            Pass(TimeSpan.FromMinutes(1));
        }

        await OnlineAsync(setup.Endpoint.Id, true);
        await ResolveAsync(setup);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            for (var i = 0; i <= 14; i++)
            {
                db.CheckResults.Add(new CheckResult
                {
                    Time = _fixture.Now, ClientId = setup.Endpoint.ClientId, EndpointId = setup.Endpoint.Id, CheckDefinitionId = Guid.NewGuid(),
                    AgentTime = gone.AddMinutes(i)
                });
            }

            await db.SaveChangesAsync();
        }

        for (var i = 0; i < 6; i++)
        {
            await RunAsync();
            Pass(TimeSpan.FromMinutes(1));
        }

        Assert.DoesNotContain(await PeriodsAsync(setup), p => p.Status == ServiceStatus.Down);
        var incident = Assert.Single(await EventsAsync(setup));
        Assert.Equal(StatusSettlement.RanComment, incident.CorrectionComment);
        await using var read = _fixture.Db.DbFactory.CreateSystem();
        Assert.Equal(0, await read.StatusComponentDays.Where(d => d.StatusComponentId == setup.Component.Id).SumAsync(d => d.Down));
    }

    [Fact]
    public async Task Time_in_which_the_workers_did_not_run_is_not_measured()
    {
        var setup = await ComponentAsync();
        await RunAsync();
        var last = _fixture.Now;
        Pass(TimeSpan.FromHours(1));
        await RunAsync();
        var periods = await PeriodsAsync(setup);
        Assert.Equal(2, periods.Count);
        Same(last, periods[0].EndedAt);
        Same(_fixture.Now, periods[1].StartedAt);
    }

    [Fact]
    public async Task Planned_maintenance_is_not_downtime_and_what_is_still_down_after_it_opens_an_incident()
    {
        var setup = await ComponentAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            db.StatusEvents.Add(new StatusEvent
            {
                Id = Guid.NewGuid(), StatusPageId = setup.Page.Id, ClientId = setup.Page.ClientId, Kind = StatusEventKind.Maintenance, Title = "Onderhoud",
                StartsAt = _fixture.Now, EndsAt = _fixture.Now.AddMinutes(2), CreatedByUserId = Guid.NewGuid(), CreatedAt = _fixture.Now
            });
            await db.SaveChangesAsync();
        }

        await OnlineAsync(setup.Endpoint.Id, false);
        await AlertAsync(setup, AlertKind.Offline);
        await RunAsync();
        Assert.Equal(ServiceStatus.Maintenance, Assert.Single(await PeriodsAsync(setup)).Status);

        Pass(TimeSpan.FromMinutes(2));
        await RunAsync();
        Same(_fixture.Now, (await PeriodsAsync(setup)).Single(p => p.Status == ServiceStatus.Down).StartedAt);
        Same(_fixture.Now, (await EventsAsync(setup)).Single(e => e.Kind == StatusEventKind.Incident).StartsAt);
    }

    [Fact]
    public async Task A_component_that_lost_its_last_source_ends_its_incident_and_takes_it_off_the_page()
    {
        var setup = await ComponentAsync();
        var other = await ComponentAsync();
        foreach (var down in new[] { setup, other })
        {
            await OnlineAsync(down.Endpoint.Id, false);
            await AlertAsync(down, AlertKind.Offline);
        }

        await RunAsync();
        Assert.Null(Assert.Single(await EventsAsync(setup)).EndsAt);
        Assert.Single((await ContentAsync(setup)).Events);

        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.StatusComponentEndpoints.Where(s => s.StatusComponentId == setup.Component.Id).ExecuteDeleteAsync();
            db.StatusEvents.Add(new StatusEvent
            {
                Id = Guid.NewGuid(), StatusPageId = setup.Page.Id, ClientId = setup.Page.ClientId, Kind = StatusEventKind.Incident, Title = "Written by a user",
                StartsAt = _fixture.Now, CreatedAt = _fixture.Now, CreatedByUserId = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }

        // At once, also before the workers looked: the name of the component is not on the page any more.
        Assert.Equal("Written by a user", Assert.Single((await ContentAsync(setup)).Events).Title);

        Pass(TimeSpan.FromMinutes(1));
        await RunAsync();
        await RunAsync();
        var events = await EventsAsync(setup);
        Same(_fixture.Now, events.Single(e => e.StatusComponentId is not null).EndsAt);
        Assert.Null(events.Single(e => e.StatusComponentId is null).EndsAt);
        // One that still has a source goes on.
        Assert.Null(Assert.Single(await EventsAsync(other)).EndsAt);
    }

    private async Task<Fleeto.StatusPages.PageContent> ContentAsync(Setup setup)
    {
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        return (await Fleeto.Infrastructure.StatusPages.StatusPageContents.BuildAsync(db, [setup.Page], new Fleeto.Infrastructure.Settings.StatusPageLook(),
            _fixture.Now, CancellationToken.None))[setup.Page.Id];
    }

    [Fact]
    public async Task An_agent_only_endpoint_is_never_measured_and_a_removed_component_stops()
    {
        var agentOnly = await ComponentAsync();
        var removed = await ComponentAsync();
        await RunAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            await db.Endpoints.Where(e => e.Id == agentOnly.Endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Tier, EndpointTier.AgentOnly));
            await db.StatusComponents.Where(c => c.Id == removed.Component.Id).ExecuteUpdateAsync(s => s.SetProperty(c => c.RemovedAt, _fixture.Now));
        }

        Pass(TimeSpan.FromMinutes(1));
        await RunAsync();
        Assert.NotNull(Assert.Single(await PeriodsAsync(agentOnly)).EndedAt);
        Assert.NotNull(Assert.Single(await PeriodsAsync(removed)).EndedAt);
    }

    [Fact]
    public async Task The_status_is_stored_also_when_settling_the_history_fails()
    {
        var setup = await ComponentAsync();
        await RunAsync();
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // Settling ends with removing periods past their retention.
            await db.StatusPeriods.Where(p => p.StatusComponentId == setup.Component.Id).ExecuteUpdateAsync(s => s
                .SetProperty(p => p.StartedAt, _fixture.Now.AddDays(-20)).SetProperty(p => p.EndedAt, _fixture.Now.AddDays(-19)));
            await db.Database.ExecuteSqlRawAsync("""
                CREATE FUNCTION test_refuse_settle() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
                CREATE TRIGGER test_refuse_settle BEFORE DELETE ON "StatusPeriods" FOR EACH ROW EXECUTE FUNCTION test_refuse_settle();
                """);
        }

        try
        {
            Pass(TimeSpan.FromMinutes(1));
            var at = _fixture.Now;
            await RunAsync();
            for (var i = 0; i < 6; i++)
            {
                Pass(TimeSpan.FromMinutes(1));
                await RunAsync();
            }

            var periods = await PeriodsAsync(setup);
            Assert.Equal(2, periods.Count);
            Same(at, periods[1].StartedAt);
            Assert.Null(periods[1].EndedAt);
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            Assert.True(await db.StatusComponentDays.Where(d => d.StatusComponentId == setup.Component.Id).SumAsync(d => d.Working) >= 240);
        }
        finally
        {
            await using var db = _fixture.Db.DbFactory.CreateSystem();
            await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER test_refuse_settle ON "StatusPeriods"; DROP FUNCTION test_refuse_settle();""");
        }

        Pass(TimeSpan.FromMinutes(5));
        await RunAsync();
        // Now the settling runs again: the old period is removed.
        Assert.DoesNotContain(await PeriodsAsync(setup), p => p.EndedAt < _fixture.Now.AddDays(-10));
    }

    [Fact]
    public async Task Late_results_are_read_as_the_first_and_last_of_every_minute_per_endpoint()
    {
        var setup = await ComponentAsync();
        var start = new DateTime(_fixture.Now.AddHours(-2).Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, DateTimeKind.Utc);
        await using (var db = _fixture.Db.DbFactory.CreateSystem())
        {
            // Two stretches with a gap of more than ten minutes between them, many results a minute.
            foreach (var second in Enumerable.Range(0, 300).Concat(Enumerable.Range(1200, 100)))
            {
                db.CheckResults.Add(new CheckResult
                {
                    Time = _fixture.Now, ClientId = setup.Endpoint.ClientId, EndpointId = setup.Endpoint.Id, CheckDefinitionId = Guid.NewGuid(),
                    AgentTime = start.AddSeconds(second)
                });
            }

            await db.SaveChangesAsync();
        }

        var late = await StatusSettlement.LateAsync(_fixture.Db.DbFactory, [setup.Endpoint.Id, Guid.NewGuid()], _fixture.Now,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        var stretches = Assert.Single(late).Value;
        Assert.Equal([(start, start.AddSeconds(299)), (start.AddSeconds(1200), start.AddSeconds(1299))], stretches);
    }
}
