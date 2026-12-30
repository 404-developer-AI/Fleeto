using System.Security.Cryptography;
using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Security;
using EnrollRequest = Fleeto.Protocol.Agent.V1.EnrollRequest;
using EnrollSignedRequest = Fleeto.Protocol.Agent.V1.EnrollSignedRequest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Fleeto.Testing;

/// <summary>
/// A fresh PostgreSQL database for one test project, migrated and seeded with an instance, data keys, the default
/// policy and the starter monitoring template.
/// <para>
/// Connection: the <c>FLEETO_TEST_ADMIN_CONNECTION</c> environment variable (a superuser connection string,
/// set in CI), else <c>Host=localhost;Username=postgres;Password=postgres</c> for local development. The database
/// <c>fleeto_test_&lt;name&gt;</c> (plus <c>_&lt;FLEETO_TEST_DB_SUFFIX&gt;</c> when that variable is set) is dropped and
/// recreated on every run.
/// </para>
/// Use one instance per test project through an xUnit collection fixture; tests create their own clients so they
/// do not interfere with each other.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public const string DefaultAdminConnection = "Host=localhost;Port=5432;Username=postgres;Password=postgres";

    private TestDatabase(string connectionString, NpgsqlDataSource dataSource)
    {
        ConnectionString = connectionString;
        DataSource = dataSource;
        DbFactory = new FleetoDbContextFactory(FleetoDbContextFactory.BuildOptions(dataSource));
        RootKey = new RootKey(RandomNumberGenerator.GetBytes(32));
        SignerKey = new SignerKey(RandomNumberGenerator.GetBytes(32));
        SecretProtector = new EnvelopeSecretProtector(RootKey, DbFactory);
        AuditLog = new AuditLog(DbFactory, Time);
        Licenses = new LicenseService(DbFactory, Time, SecretProtector, AuditLog);
    }

    public string ConnectionString { get; }
    public NpgsqlDataSource DataSource { get; }
    public IFleetoDbContextFactory DbFactory { get; }
    public RootKey RootKey { get; }
    public SignerKey SignerKey { get; }
    public ISecretProtector SecretProtector { get; }
    public IAuditLog AuditLog { get; }
    public LicenseService Licenses { get; }
    public InMemoryNotificationBus Bus { get; } = new();

    /// <summary>Controllable clock, starting at the real current time.</summary>
    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    public Guid InstanceId { get; private set; }

    /// <summary>The patch management the migrations chose for this new instance (0.9.0), before the tests set it to Action1.</summary>
    public PatchManager MigratedPatchManager { get; private set; }

    public const string Fqdn = "rmm.test.example";

    /// <param name="name">Short project name, e.g. "gateway". Letters, digits and underscores.</param>
    public static async Task<TestDatabase> CreateAsync(string name)
    {
        var admin = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("FLEETO_TEST_ADMIN_CONNECTION") ?? DefaultAdminConnection);
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9_]{1,40}$"))
        {
            throw new ArgumentException("Use lowercase letters, digits and underscores for the test database name.", nameof(name));
        }

        // FLEETO_TEST_DB_SUFFIX keeps runs from different worktrees apart: every database is dropped and recreated
        // on start, so two runs sharing a name would kill each other's connections.
        var suffix = Environment.GetEnvironmentVariable("FLEETO_TEST_DB_SUFFIX");
        if (!string.IsNullOrEmpty(suffix) && !System.Text.RegularExpressions.Regex.IsMatch(suffix, "^[a-z0-9_]{1,16}$"))
        {
            throw new InvalidOperationException("FLEETO_TEST_DB_SUFFIX may hold up to 16 lowercase letters, digits and underscores.");
        }

        var databaseName = "fleeto_test_" + name + (string.IsNullOrEmpty(suffix) ? "" : "_" + suffix);

        await using (var connection = new NpgsqlConnection(admin.ConnectionString))
        {
            await connection.OpenAsync();
            // The database name is validated above; identifiers cannot be parameters.
#pragma warning disable CA2100
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{databaseName}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", connection);
            await create.ExecuteNonQueryAsync();
#pragma warning restore CA2100
        }

        var builder = new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = databaseName, IncludeErrorDetail = true };
        var dataSource = new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
        var database = new TestDatabase(builder.ConnectionString, dataSource);

        await using (var db = database.DbFactory.CreateSystem())
        {
            await db.Database.MigrateAsync();
        }

        var initializer = new InstanceInitializer(database.DbFactory, database.RootKey, database.Time, NullLogger<InstanceInitializer>.Instance);
        var result = await initializer.RunAsync(new InstanceInitOptions(Fqdn, "agents." + Fqdn, 443, "https://" + Fqdn, ApplyGrants: false));
        database.InstanceId = result.InstanceId;

        // A new instance patches with Fleeto (0.9.0). Every test written before the choice existed expects an instance that uses
        // Action1, as every instance had then; a test of the choice sets it itself and sets Action1 back afterwards.
        await using (var db = database.DbFactory.CreateSystem())
        {
            database.MigratedPatchManager = PatchManagement.Parse(await db.Settings.AsNoTracking()
                .Where(s => s.Key == PatchManagement.SettingKey).Select(s => s.Value).SingleOrDefaultAsync());
        }

        await database.SetPatchManagerAsync(PatchManager.Action1);
        return database;
    }

    /// <summary>Sets the patch management of the instance (0.9.0) directly, without what choosing it in Settings does.</summary>
    public async Task SetPatchManagerAsync(PatchManager manager)
    {
        await using var db = DbFactory.CreateSystem();
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == PatchManagement.SettingKey);
        if (setting is null)
        {
            setting = new Setting { Key = PatchManagement.SettingKey };
            db.Settings.Add(setting);
        }

        setting.Value = PatchManagement.ToValue(manager);
        setting.IsEncrypted = false;
        setting.UpdatedAt = Time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
    }

    public async Task<Client> CreateClientAsync(string? code = null)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var client = new Client
        {
            Id = Guid.NewGuid(),
            Code = code ?? "T" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)),
            Name = "Test client",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client;
    }

    public async Task<Site> CreateSiteAsync(Guid clientId, string name = "Monitoring")
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var site = new Site { Id = Guid.NewGuid(), ClientId = clientId, Name = name, CreatedAt = now, UpdatedAt = now };
        db.Sites.Add(site);
        await db.SaveChangesAsync();
        return site;
    }

    public async Task<Endpoint> CreateEndpointAsync(Site site, EndpointTier tier = EndpointTier.AgentOnly, string hostname = "WS-TEST",
        EndpointClass endpointClass = EndpointClass.Workstation)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var endpoint = new Endpoint
        {
            Id = Guid.NewGuid(),
            ClientId = site.ClientId,
            SiteId = site.Id,
            Hostname = hostname,
            DetectedClass = endpointClass,
            Tier = tier,
            OsPlatform = "windows",
            OsName = "Windows 11 Pro",
            OsVersion = "10.0.26200",
            Architecture = "amd64",
            AgentVersion = "0.1.0",
            EnrolledAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Endpoints.Add(endpoint);
        await db.SaveChangesAsync();
        return endpoint;
    }

    private static (string Token, Guid Id, string SecretHash, byte[]? PublicKey) FirstFormatToken()
    {
        var (token, id, hash) = OpaqueTokens.Create(OpaqueTokens.EnrollmentPrefix);
        return (token, id, hash, null);
    }

    /// <summary>The request an agent sends for a token of either format.</summary>
    public static EnrollRequest EnrollRequest(string token, EnrollSignedRequest request) =>
        token.StartsWith(OpaqueTokens.SignedEnrollmentPrefix, StringComparison.Ordinal)
            ? EnrollmentTokens.Sign(token, request)
            : new EnrollRequest
            {
                Token = token, CsrDer = request.CsrDer, Hostname = request.Hostname, Os = request.Os, AgentVersion = request.AgentVersion
            };

    /// <summary>Creates an enrollment token and returns the plaintext token with the stored row.</summary>
    public async Task<(string Token, EnrollmentToken Row)> CreateEnrollmentTokenAsync(Site site, int? maxUses = 1, TimeSpan? lifetime = null, bool firstFormat = false)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var (token, id, hash, publicKey) = firstFormat ? FirstFormatToken() : EnrollmentTokens.Create();
        var row = new EnrollmentToken
        {
            Id = id,
            ClientId = site.ClientId,
            SiteId = site.Id,
            Name = "Test token",
            TokenHash = hash,
            PublicKey = publicKey,
            ExpiresAt = now + (lifetime ?? TimeSpan.FromDays(1)),
            MaxUses = maxUses,
            CreatedAt = now
        };
        db.EnrollmentTokens.Add(row);
        await db.SaveChangesAsync();
        return (token, row);
    }

    /// <summary>A deployment token (0.9.0): no limit on uses, no expiry unless given, endpoints from it wait for approval.</summary>
    public async Task<(string Token, EnrollmentToken Row)> CreateDeploymentTokenAsync(Site site, int maxPending = 25, TimeSpan? lifetime = null, bool firstFormat = false)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var (token, id, hash, publicKey) = firstFormat ? FirstFormatToken() : EnrollmentTokens.Create();
        var row = new EnrollmentToken
        {
            Id = id,
            ClientId = site.ClientId,
            SiteId = site.Id,
            Name = "Intune",
            TokenHash = hash,
            PublicKey = publicKey,
            Kind = EnrollmentTokenKind.Deployment,
            ExpiresAt = lifetime is { } span ? now + span : null,
            MaxUses = null,
            MaxPending = maxPending,
            CreatedAt = now
        };
        db.EnrollmentTokens.Add(row);
        await db.SaveChangesAsync();
        return (token, row);
    }

    /// <summary>Loads a license signed with a fresh test key, bypassing the compiled trusted keys.</summary>
    public async Task<License> LoadTestLicenseAsync(int managedEndpointCount, DateTime? expiresAt = null)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        await db.Licenses.Where(l => l.IsActive).ExecuteUpdateAsync(s => s.SetProperty(l => l.IsActive, false));
        var license = new License
        {
            Id = Guid.NewGuid(),
            Serial = "TEST-" + Guid.NewGuid().ToString("N")[..8],
            CustomerName = "Test",
            Fqdn = Fqdn,
            ManagedEndpointCount = managedEndpointCount,
            IssuedAt = now,
            ExpiresAt = expiresAt ?? now.AddYears(1),
            KeyId = "test",
            EncryptedDocument = "test",
            IsActive = true,
            LoadedAt = now
        };
        db.Licenses.Add(license);
        await db.SaveChangesAsync();
        return license;
    }

    /// <summary>
    /// A user with one role, two-factor on unless stated otherwise. A user that is not an admin is put in the default group
    /// "All clients" (0.6.0), as the update put every existing user, unless <paramref name="allClients"/> is false: then it is
    /// in no group and sees nothing.
    /// </summary>
    public async Task<Infrastructure.Identity.ApplicationUser> CreateUserAsync(string role, bool twoFactor = true, DateTimeOffset? lockoutEnd = null,
        string? displayName = null, bool allClients = true)
    {
        var user = await CreateUserWithoutGroupAsync(role, twoFactor, lockoutEnd, displayName);
        if (allClients && role != FleetoRoles.Admin)
        {
            await using var db = DbFactory.CreateSystem();
            var groupId = await db.UserGroups.Where(g => g.IsDefault).Select(g => (Guid?)g.Id).SingleOrDefaultAsync();
            if (groupId is null)
            {
                var now = Time.GetUtcNow().UtcDateTime;
                var group = new UserGroup
                {
                    Id = Guid.NewGuid(), Name = "All clients", NormalizedName = "ALL CLIENTS", AllClients = true, IsDefault = true, CreatedAt = now, UpdatedAt = now
                };
                db.UserGroups.Add(group);
                groupId = group.Id;
            }

            db.UserGroupMembers.Add(new UserGroupMember { GroupId = groupId.Value, UserId = user.Id, AddedAt = Time.GetUtcNow().UtcDateTime });
            await db.SaveChangesAsync();
        }

        return user;
    }

    /// <summary>
    /// A PowerShell script with one version and an enabled task that runs it (0.6.0), for the client or global, linked to
    /// <paramref name="linkSite"/> when given. <paramref name="configure"/> changes the task before it is saved.
    /// </summary>
    public async Task<(AutomationTask Task, Script Script, ScriptVersion Version)> CreateTaskAsync(Site? linkSite = null,
        Action<AutomationTask>? configure = null, Guid? clientId = null, string body = "Write-Output 'inventory'")
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var script = new Script
        {
            Id = Guid.NewGuid(), ClientId = clientId, Name = "Script " + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)),
            Language = ScriptLanguage.PowerShell, CreatedAt = now, UpdatedAt = now
        };
        var version = new ScriptVersion
        {
            Id = Guid.NewGuid(), ScriptId = script.Id, ClientId = clientId, Number = 1, Body = body, Sha256 = Core.Domain.ScriptLanguages.Sha256(body),
            TimeoutSeconds = 600, AuthorUserId = Guid.NewGuid(), AuthorName = "Author", CreatedAt = now
        };
        script.CurrentVersionId = version.Id;
        db.Scripts.Add(script);
        db.ScriptVersions.Add(version);
        var task = new AutomationTask
        {
            Id = Guid.NewGuid(), ClientId = clientId, Name = "Task " + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)), ScriptId = script.Id,
            TimeZone = "UTC", StartDate = DateOnly.FromDateTime(now), UpdatedByName = "Tech", CreatedAt = now, UpdatedAt = now
        };
        configure?.Invoke(task);
        db.AutomationTasks.Add(task);
        if (linkSite is not null)
        {
            db.SiteAutomationTasks.Add(new SiteAutomationTask { SiteId = linkSite.Id, ClientId = linkSite.ClientId, AutomationTaskId = task.Id, CreatedAt = now });
        }

        await db.SaveChangesAsync();
        return (task, script, version);
    }

    /// <summary>
    /// Gives a task these steps in order (0.6.0, steps), after any it has. A script step without a script gets a new PowerShell
    /// script of the task's client with one version. Returns the steps.
    /// </summary>
    public async Task<IReadOnlyList<AutomationTaskStep>> AddTaskStepsAsync(AutomationTask task, params AutomationTaskStep[] steps)
    {
        await using var db = DbFactory.CreateSystem();
        var position = await db.AutomationTaskSteps.Where(s => s.AutomationTaskId == task.Id).CountAsync();
        var now = Time.GetUtcNow().UtcDateTime;
        foreach (var step in steps)
        {
            if (step.Kind == TaskStepKind.Script && step.ScriptId is null)
            {
                var body = "Write-Output 'step'";
                var script = new Script
                {
                    Id = Guid.NewGuid(), ClientId = task.ClientId, Name = "Step " + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)),
                    Language = ScriptLanguage.PowerShell, CreatedAt = now, UpdatedAt = now
                };
                var version = new ScriptVersion
                {
                    Id = Guid.NewGuid(), ScriptId = script.Id, ClientId = task.ClientId, Number = 1, Body = body, Sha256 = Core.Domain.ScriptLanguages.Sha256(body),
                    TimeoutSeconds = 600, AuthorUserId = Guid.NewGuid(), AuthorName = "Author", CreatedAt = now
                };
                script.CurrentVersionId = version.Id;
                db.Scripts.Add(script);
                db.ScriptVersions.Add(version);
                step.ScriptId = script.Id;
            }

            step.Id = step.Id == Guid.Empty ? Guid.NewGuid() : step.Id;
            step.AutomationTaskId = task.Id;
            step.ClientId = task.ClientId;
            step.Position = ++position;
            if (step.Kind == TaskStepKind.Restart)
            {
                step.RestartWaitMinutes ??= Core.Domain.RestartRules.DefaultWaitMinutes;
            }

            db.AutomationTaskSteps.Add(step);
        }

        await db.SaveChangesAsync();
        return steps;
    }

    /// <summary>A monitoring template for the client or global, linked to <paramref name="linkSite"/> when given.</summary>
    public async Task<MonitoringTemplate> CreateMonitoringTemplateAsync(Guid? clientId = null, Site? linkSite = null,
        CheckAppliesTo appliesTo = CheckAppliesTo.All)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var template = new MonitoringTemplate
        {
            Id = Guid.NewGuid(), ClientId = clientId, Name = "Template " + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)), AppliesTo = appliesTo,
            CreatedAt = now, UpdatedAt = now
        };
        db.MonitoringTemplates.Add(template);
        if (linkSite is not null)
        {
            db.SiteMonitoringTemplates.Add(new SiteMonitoringTemplate
            {
                SiteId = linkSite.Id, ClientId = linkSite.ClientId, MonitoringTemplateId = template.Id, CreatedAt = now
            });
        }

        await db.SaveChangesAsync();
        return template;
    }

    /// <summary>A custom role (0.6.0) with these permissions; returns its name, which <see cref="CreateUserAsync"/> takes as role.</summary>
    public async Task<string> CreateRoleAsync(params string[] permissions)
    {
        await using var db = DbFactory.CreateSystem();
        var name = "Role " + Guid.NewGuid().ToString("N")[..8];
        var role = new Infrastructure.Identity.ApplicationRole(name)
        {
            Id = Guid.NewGuid(), NormalizedName = name.ToUpperInvariant(), ConcurrencyStamp = Guid.NewGuid().ToString()
        };
        db.Roles.Add(role);
        db.RolePermissions.AddRange(permissions.Select(p => new Infrastructure.Identity.RolePermission { RoleId = role.Id, Permission = p }));
        await db.SaveChangesAsync();
        return name;
    }

    /// <summary>A new group (0.6.0) with this user as its only member, including the client, site or endpoint given.</summary>
    public async Task<Guid> CreateGroupAsync(Guid userId, bool allClients = false, Guid? clientId = null, Guid? siteId = null, Guid? endpointId = null)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var name = "Group " + Guid.NewGuid().ToString("N")[..8];
        var group = new UserGroup { Id = Guid.NewGuid(), Name = name, NormalizedName = name.ToUpperInvariant(), AllClients = allClients, CreatedAt = now, UpdatedAt = now };
        db.UserGroups.Add(group);
        db.UserGroupMembers.Add(new UserGroupMember { GroupId = group.Id, UserId = userId, AddedAt = now });
        if (clientId is not null || siteId is not null || endpointId is not null)
        {
            db.UserGroupRules.Add(new UserGroupRule
            {
                Id = Guid.NewGuid(), GroupId = group.Id, Kind = UserGroupRuleKind.Include, ClientId = clientId, SiteId = siteId, EndpointId = endpointId
            });
        }

        await db.SaveChangesAsync();
        return group.Id;
    }

    private async Task<Infrastructure.Identity.ApplicationUser> CreateUserWithoutGroupAsync(string role, bool twoFactor, DateTimeOffset? lockoutEnd,
        string? displayName)
    {
        await using var db = DbFactory.CreateSystem();
        var roleId = await db.Roles.Where(r => r.NormalizedName == role.ToUpperInvariant()).Select(r => r.Id).SingleAsync();
        // A custom role name may hold spaces (0.6.0); a user name may not.
        var name = new string(role.ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray()) + "-" + Guid.NewGuid().ToString("N")[..8];
        var user = new Infrastructure.Identity.ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = name,
            NormalizedUserName = name.ToUpperInvariant(),
            Email = name + "@test.example",
            NormalizedEmail = (name + "@test.example").ToUpperInvariant(),
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            DisplayName = displayName ?? role,
            TwoFactorEnabled = twoFactor,
            LockoutEnabled = true,
            LockoutEnd = lockoutEnd,
            CreatedAt = Time.GetUtcNow().UtcDateTime
        };
        db.Users.Add(user);
        db.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<Guid> { UserId = user.Id, RoleId = roleId });
        await db.SaveChangesAsync();
        return user;
    }

    /// <summary>A library script with one version, optionally approved by <paramref name="approverId"/>.</summary>
    public async Task<(Script Script, ScriptVersion Version)> CreateScriptAsync(Guid? clientId, Guid authorId, ScriptLanguage language = ScriptLanguage.PowerShell,
        string body = "Write-Output 'hello'", Guid? approverId = null)
    {
        await using var db = DbFactory.CreateSystem();
        var now = Time.GetUtcNow().UtcDateTime;
        var script = new Script
        {
            Id = Guid.NewGuid(), ClientId = clientId, Name = "Script " + Guid.NewGuid().ToString("N")[..8], Language = language, CreatedAt = now, UpdatedAt = now
        };
        var sha = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body)));
        var version = new ScriptVersion
        {
            Id = Guid.NewGuid(), ScriptId = script.Id, ClientId = clientId, Number = 1, Body = body, Sha256 = sha, TimeoutSeconds = 600,
            AuthorUserId = authorId, AuthorName = "Author", CreatedAt = now,
            ApprovedByUserId = approverId, ApprovedByName = approverId is null ? null : "Approver", ApprovedAt = approverId is null ? null : now,
            ApprovedSha256 = approverId is null ? null : sha
        };
        script.CurrentVersionId = version.Id;
        db.Scripts.Add(script);
        db.ScriptVersions.Add(version);
        await db.SaveChangesAsync();
        return (script, version);
    }

    public async ValueTask DisposeAsync()
    {
        await DataSource.DisposeAsync();
    }
}
