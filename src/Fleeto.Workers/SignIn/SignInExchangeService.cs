using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Settings;
using Fleeto.Workers.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Fleeto.Workers.SignIn;

/// <summary>
/// Finishes the sign-ins with Microsoft Entra ID that web started (0.5.0). Only the workers are on the egress network, so
/// the authorization code is exchanged here: web writes the code and the PKCE verifier encrypted in a
/// <see cref="SignInExchange"/> row, and this loop trades them for an id_token, validates it and writes back the claims
/// Fleeto keeps — never a token, and never the client secret, which it reads from the settings itself.
/// <para>
/// Rows that nobody finished (a browser closed halfway) are deleted once they are older than
/// <see cref="EntraSignIn.ExchangeLifetime"/>, so a code never lingers.
/// </para>
/// </summary>
public sealed class SignInExchangeService : WorkerLoop
{
    /// <summary>At most this many exchanges per pass; a sign-in that has to wait is picked up by the next pass at once.</summary>
    internal const int BatchSize = 20;

    /// <summary>At most this many token requests at the same time, so one slow answer does not hold up the other sign-ins.</summary>
    private const int MaxParallel = 4;

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly INotificationBus _bus;
    private readonly SettingsStore _settings;
    private readonly ISecretProtector _protector;
    private readonly EntraSignInClientFactory _clients;
    private readonly ILogger<SignInExchangeService> _logger;
    private IDisposable? _subscription;

    public SignInExchangeService(IFleetoDbContextFactory dbFactory, INotificationBus bus, SettingsStore settings, ISecretProtector protector,
        EntraSignInClientFactory clients, WorkerHeartbeat heartbeat, TimeProvider time, ILogger<SignInExchangeService> logger)
        : base("sign-ins", heartbeat, time, logger)
    {
        _dbFactory = dbFactory;
        _bus = bus;
        _settings = settings;
        _protector = protector;
        _clients = clients;
        _logger = logger;
    }

    // A sign-in is finished on the notification; the interval only cleans up what was abandoned.
    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override void OnStarting() =>
        _subscription = _bus.Subscribe(NotificationChannels.SignIns, (_, _) =>
        {
            Wake();
            return Task.CompletedTask;
        });

    protected override void OnStopping() => _subscription?.Dispose();

    protected override Task<bool> RunOnceAsync(CancellationToken cancellationToken) => ExchangeWaitingAsync(cancellationToken);

    /// <summary>
    /// Runs the work of one pass: the sign-ins that wait, and a clean-up of the ones nobody finished. Returns whether more may wait.
    /// </summary>
    public async Task<bool> ExchangeWaitingAsync(CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var cutoff = now - EntraSignIn.ExchangeLifetime;

        var abandoned = await db.SignInExchanges.Where(e => e.CreatedAt < cutoff).ToListAsync(cancellationToken);
        if (abandoned.Count > 0)
        {
            db.SignInExchanges.RemoveRange(abandoned);
            await db.SaveChangesAsync(cancellationToken);
        }

        // Web gives up after this long, so an older one would only keep the sign-ins that still wait from their turn.
        var givenUp = now - EntraSignIn.ExchangeWait;
        var waiting = await db.SignInExchanges.AsNoTracking()
            .Where(e => e.State == SignInExchangeState.Requested && e.CreatedAt >= givenUp)
            .OrderBy(e => e.CreatedAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
        if (waiting.Count == 0)
        {
            return false;
        }

        var settings = await _settings.GetAsync<EntraSignInSettings>(SettingKeys.EntraSignIn, cancellationToken);
        if (settings is null || !settings.IsUsable)
        {
            foreach (var exchange in waiting)
            {
                Fail(exchange, "Signing in with Microsoft Entra ID is switched off for this instance. Sign in with a local account.", now);
                await StoreAsync(exchange, cancellationToken);
            }

            return waiting.Count == BatchSize;
        }

        using var client = _clients.Create(settings);
        await Parallel.ForEachAsync(waiting, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = cancellationToken },
            async (exchange, token) =>
            {
                // One sign-in that goes wrong, whatever its token holds, never costs the others their turn.
                try
                {
                    await CompleteAsync(client, exchange, now, token);
                    await StoreAsync(exchange, token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    _logger.LogError(ex, "The sign-in of exchange {Exchange} could not be finished", exchange.Id);
                    await StoreFailureAsync(exchange, now, token);
                }
            });
        return waiting.Count == BatchSize;
    }

    /// <summary>
    /// Writes one result at once and on its own. Web deletes its row when it stops waiting; then there is nothing left to write, and that
    /// never costs another sign-in its result.
    /// </summary>
    private async Task StoreAsync(SignInExchange exchange, CancellationToken cancellationToken)
    {
        await using var db = _dbFactory.CreateSystem();
        await db.SignInExchanges.Where(e => e.Id == exchange.Id && e.State == SignInExchangeState.Requested)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.State, exchange.State)
                .SetProperty(e => e.EncryptedClaims, exchange.EncryptedClaims)
                .SetProperty(e => e.FailureReason, exchange.FailureReason)
                .SetProperty(e => e.CompletedAt, exchange.CompletedAt), cancellationToken);
    }

    /// <summary>Tells web that this sign-in ended, so the person does not wait for nothing.</summary>
    private async Task StoreFailureAsync(SignInExchange exchange, DateTime now, CancellationToken cancellationToken)
    {
        exchange.EncryptedClaims = null;
        Fail(exchange, "The sign-in could not be finished. Try again; a local account still works.", now);
        try
        {
            await StoreAsync(exchange, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Web stops waiting by itself, and the row is deleted once it is old.
            _logger.LogError(ex, "The end of the sign-in of exchange {Exchange} could not be written", exchange.Id);
        }
    }

    private async Task CompleteAsync(EntraSignInClient client, SignInExchange exchange, DateTime now, CancellationToken cancellationToken)
    {
        SignInExchangeRequest request;
        try
        {
            request = SignInExchangeContents.UnprotectRequest(_protector, exchange.Id, exchange.EncryptedRequest);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "The sign-in request of exchange {Exchange} could not be read", exchange.Id);
            Fail(exchange, "The sign-in could not be read. Start it again.", now);
            return;
        }

        SignInTokenOutcome outcome;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // No longer than web waits for the answer.
        limit.CancelAfter(EntraSignIn.ExchangeWait);
        try
        {
            outcome = await client.ExchangeAsync(request.Code, request.CodeVerifier, exchange.RedirectUri, limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Microsoft did not answer the token request of exchange {Exchange} in time", exchange.Id);
            Fail(exchange, "Microsoft did not answer in time to finish the sign-in. Try again; a local account still works.", now);
            return;
        }

        if (outcome.Claims is null)
        {
            Fail(exchange, outcome.Refusal ?? "The sign-in could not be finished. Try again.", now);
            return;
        }

        exchange.EncryptedClaims = SignInExchangeContents.ProtectClaims(_protector, exchange.Id, outcome.Claims);
        exchange.State = SignInExchangeState.Completed;
        exchange.CompletedAt = now;
    }

    private static void Fail(SignInExchange exchange, string reason, DateTime now)
    {
        exchange.State = SignInExchangeState.Failed;
        exchange.FailureReason = SafeText.Cut(reason, 500);
        exchange.CompletedAt = now;
    }
}
