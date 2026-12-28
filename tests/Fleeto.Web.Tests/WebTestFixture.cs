global using Xunit;
using System.Collections.Concurrent;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Identity;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Services;
using Fleeto.Infrastructure.Settings;
using Fleeto.Testing;
using Fleeto.Web;
using Fleeto.Web.Security;
using Fleeto.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Fleeto.Web.Tests;

/// <summary>
/// A migrated test database plus the web services wired as in Program, with the shared infrastructure taken from
/// <see cref="TestDatabase"/> (fake clock, in-memory notification bus) and a logger that records every message.
/// </summary>
public class WebFixtureBase : IAsyncLifetime
{
    private readonly string _databaseName;

    protected WebFixtureBase(string databaseName)
    {
        _databaseName = databaseName;
    }

    public TestDatabase Database { get; private set; } = null!;
    public IServiceProvider Services { get; private set; } = null!;
    public CapturingLoggerProvider Logs { get; } = new();

    public async Task InitializeAsync()
    {
        Database = await TestDatabase.CreateAsync(_databaseName);
        Services = await BuildServicesAsync();
    }

    /// <summary>
    /// A code of the authenticator of the user, as if a new one came: the clock of the test stands still, so the memory of used codes is
    /// emptied. Makes the authenticator when there is none.
    /// </summary>
    public async Task<string> NewCodeAsync(Guid userId)
    {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = (await users.FindByIdAsync(userId.ToString()))!;
        if (await users.GetAuthenticatorKeyAsync(user) is null)
        {
            await users.ResetAuthenticatorKeyAsync(user);
        }

        await ForgetUsedCodesAsync(userId);
        return PendingAuthenticatorKeyTests.Totp((await users.GetAuthenticatorKeyAsync(user))!);
    }

    /// <summary>An admin that exists, with a fresh code of its authenticator, for a change that asks for one.</summary>
    public async Task<(Caller Admin, string Code)> AdminWithCodeAsync()
    {
        _adminId ??= (await Database.CreateUserAsync(FleetoRoles.Admin)).Id;
        return (new Caller(_adminId.Value, "Test admin", "admin@example.com", [FleetoRoles.Admin], Infrastructure.Data.SystemClientScope.Instance, "127.0.0.1"),
            await NewCodeAsync(_adminId.Value));
    }

    private Guid? _adminId;

    /// <summary>What time does in real life: the codes the user used no longer count.</summary>
    public async Task ForgetUsedCodesAsync(Guid userId)
    {
        await using var db = Database.DbFactory.CreateSystem();
        await db.UserTokens.Where(t => t.UserId == userId && t.Name == UsedTotpCodes.TokenName).ExecuteDeleteAsync();
    }

    public virtual async Task DisposeAsync()
    {
        if (Services is IAsyncDisposable disposable)
        {
            await disposable.DisposeAsync();
        }

        await Database.DisposeAsync();
    }

    protected virtual Task<IServiceProvider> BuildServicesAsync()
    {
        var services = new ServiceCollection();
        AddServices(services);
        return Task.FromResult<IServiceProvider>(services.BuildServiceProvider());
    }

    /// <summary>The web services as Program registers them, on the test database's shared infrastructure.</summary>
    protected void AddServices(IServiceCollection services)
    {
        services.AddLogging(logging => logging.AddProvider(Logs).SetMinimumLevel(LogLevel.Trace));
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton<TimeProvider>(Database.Time);
        services.AddSingleton(Database.DbFactory);
        services.AddSingleton(Database.SecretProtector);
        services.AddSingleton(Database.AuditLog);
        services.AddSingleton<INotificationBus>(Database.Bus);
        services.AddSingleton<LicenseService>(Database.Licenses);
        services.AddSingleton<EndpointTierService>();
        services.AddSingleton<EndpointRevocationService>();
        services.AddSingleton<EndpointApprovalService>();
        services.AddSingleton<SettingsStore>();
        services.AddSingleton<Infrastructure.Performance.PerfSettingsCache>();
        services.AddSingleton(Database.DataSource);
        // The host registers its configuration; the tests use an empty one (no relay address of a development setup).
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        // The security monitor (0.7.0): signals are counted in memory and never flushed in tests.
        services.AddSingleton(new Infrastructure.Security.SecuritySignalRecorder("web", Database.Time));
        services.AddSingleton(new Infrastructure.Security.WebKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        services.AddIdentityCore<ApplicationUser>(WebServiceRegistration.ConfigureIdentity)
            .AddRoles<ApplicationRole>()
            .AddFleetoIdentityStores();
        services.AddFleetoWebServices();
    }

    /// <summary>A caller with the given roles and scope, as CurrentUser would build it.</summary>
    public static Caller CallerWith(IClientScope scope, params string[] roles) =>
        new(Guid.NewGuid(), "Test user", "test@example.com", roles, scope, "127.0.0.1");

    public static Caller Technician() => CallerWith(Infrastructure.Data.SystemClientScope.Instance, FleetoRoles.Technician);

    public static Caller Admin() => CallerWith(Infrastructure.Data.SystemClientScope.Instance, FleetoRoles.Admin);
}

public sealed class WebFixture : WebFixtureBase
{
    public WebFixture() : base("web")
    {
    }
}

/// <summary>A separate database for first-admin setup, which depends on no admin existing yet.</summary>
public sealed class SetupFixture : WebFixtureBase
{
    public SetupFixture() : base("web_setup")
    {
    }
}

[CollectionDefinition(Name)]
public sealed class WebCollection : ICollectionFixture<WebFixture>
{
    public const string Name = "web-database";
}

[CollectionDefinition(Name)]
public sealed class SetupCollection : ICollectionFixture<SetupFixture>
{
    public const string Name = "web-setup-database";
}

/// <summary>Records every log message, so tests can prove secrets never reach a log.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(CapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            provider.Messages.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : " " + exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                foreach (var (_, value) in values)
                {
                    provider.Messages.Enqueue(value?.ToString() ?? string.Empty);
                }
            }
        }
    }
}
