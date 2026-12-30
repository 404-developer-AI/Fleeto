using Fleeto.Core.Entities;
using Fleeto.Workers.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Fleeto.Workers.Tests;

/// <summary>Guarantees that an endpoint gets its configuration again without anybody asking, and never more often than its limits say.</summary>
[Collection(WorkersCollection.Name)]
public sealed class ConfigReconcileTests
{
    private readonly WorkersFixture _fixture;

    public ConfigReconcileTests(WorkersFixture fixture) => _fixture = fixture;

    private async Task<Endpoint> EndpointAsync(long applied = 0, long signed = 0, params (SigningRequestState State, double HoursAgo)[] requests)
    {
        var client = await _fixture.Db.CreateClientAsync();
        var endpoint = await _fixture.Db.CreateEndpointAsync(await _fixture.Db.CreateSiteAsync(client.Id), EndpointTier.Managed);
        await using var db = _fixture.Db.DbFactory.CreateSystem();
        await db.Endpoints.Where(e => e.Id == endpoint.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.AppliedConfigVersion, applied)
            .SetProperty(e => e.ConfigVersion, signed));
        foreach (var (state, hoursAgo) in requests)
        {
            db.SigningRequests.Add(new SigningRequest
            {
                Id = Guid.NewGuid(), Kind = SigningRequestKind.AgentConfig, ClientId = client.Id, SubjectId = endpoint.Id, RequestedBy = "workers",
                State = state, CreatedAt = _fixture.Now.AddHours(-hoursAgo)
            });
        }

        await db.SaveChangesAsync();
        return endpoint;
    }

    [Fact]
    public async Task An_endpoint_gets_a_request_a_day_after_a_failure_and_when_its_agent_is_ahead()
    {
        const SigningRequestState done = SigningRequestState.Completed, failed = SigningRequestState.Failed;
        var never = await EndpointAsync();
        var yesterday = await EndpointAsync(3, 3, (done, 25));
        var recent = await EndpointAsync(3, 3, (done, 2));
        var waiting = await EndpointAsync(3, 3, (SigningRequestState.Pending, 30));
        var afterFailure = await EndpointAsync(3, 3, (done, 5), (failed, 1));
        var tooManyFailures = await EndpointAsync(3, 3, [.. Enumerable.Range(1, ConfigReconcileService.MaxFailuresPerDay).Select(h => (failed, (double)h))]);
        var ahead = await EndpointAsync(9, 3, (done, 1));
        var farAhead = await EndpointAsync(long.MaxValue, 3, (done, 1));

        // One that waits counts, whatever the times say: the database dates a request itself.
        var waitingBehind = await EndpointAsync(9, 3, (done, 1), (SigningRequestState.Pending, 40));

        // As the workers role, with the grants and rules of production.
        await using var source = await _fixture.WorkersRoleAsync();
        var factory = new Infrastructure.Data.FleetoDbContextFactory(Infrastructure.Data.FleetoDbContextFactory.BuildOptions(source));
        var service = new ConfigReconcileService(factory, _fixture.Heartbeat(), _fixture.Db.Time, NullLogger<ConfigReconcileService>.Instance);
        while (await service.RequestAsync(CancellationToken.None) == ConfigReconcileService.MaxPerPass)
        {
        }

        await using var db = _fixture.Db.DbFactory.CreateSystem();
        Task<int> PendingAsync(Endpoint endpoint) => db.SigningRequests.CountAsync(r => r.SubjectId == endpoint.Id && r.Kind == SigningRequestKind.AgentConfig &&
                                                                                        r.State == SigningRequestState.Pending);
        foreach (var asked in new[] { never, yesterday, waiting, waitingBehind, afterFailure, ahead })
        {
            Assert.Equal(1, await PendingAsync(asked));
        }

        foreach (var left in new[] { recent, tooManyFailures, farAhead })
        {
            Assert.Equal(0, await PendingAsync(left));
        }

        Assert.Equal(0, await service.RequestAsync(CancellationToken.None));
    }
}
