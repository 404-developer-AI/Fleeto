using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Audit;
using Fleeto.Infrastructure.Data;
using Fleeto.Infrastructure.Identity;
using Fleeto.Web.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Fleeto.Web.Services;

public sealed record ScriptListItem(Guid Id, string Name, string? Description, ScriptLanguage Language, Guid? ClientId, string? ClientCode,
    int? CurrentVersionNumber, bool CurrentApproved, DateTime UpdatedAt);

public sealed record ScriptVersionView(Guid Id, int Number, string Sha256, int TimeoutSeconds, Guid AuthorUserId, string AuthorName, DateTime CreatedAt,
    string? ApprovedByName, DateTime? ApprovedAt, bool IsApproved, bool IsCurrent);

public sealed record ScriptDetail(Guid Id, string Name, string? Description, ScriptLanguage Language, Guid? ClientId, string? ClientCode,
    Guid? CurrentVersionId, string Body, int TimeoutSeconds, IReadOnlyList<ScriptVersionView> Versions, ExitCodeRules ExitCodes);

/// <summary>A script a check can use: global or of the check's client.</summary>
public sealed record ScriptOption(Guid Id, string Name, ScriptLanguage Language, string? ClientCode);

/// <summary>The details of a script; <paramref name="ExitCodes"/> says what its exit codes mean (0.6.0), null to keep them.</summary>
public sealed record ScriptInput(string? Name, string? Description, ScriptLanguage Language, Guid? ClientId, string? Body, int TimeoutSeconds,
    ExitCodeRules? ExitCodes = null);

/// <summary>The search field of the script library (0.7.0): every word must appear in the name, description, language, platform or client.</summary>
public static class ScriptSearch
{
    public static IEnumerable<ScriptListItem> Filter(IEnumerable<ScriptListItem> scripts, string? search)
    {
        var words = search?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        return words.Length == 0 ? scripts : scripts.Where(s => words.All(w => Matches(s, w)));
    }

    private static bool Matches(ScriptListItem script, string word) =>
        script.Name.Contains(word, StringComparison.OrdinalIgnoreCase) ||
        (script.Description?.Contains(word, StringComparison.OrdinalIgnoreCase) ?? false) ||
        ScriptLanguages.Label(script.Language).Contains(word, StringComparison.OrdinalIgnoreCase) ||
        ScriptLanguages.PlatformLabel(script.Language).Contains(word, StringComparison.OrdinalIgnoreCase) ||
        (script.ClientCode ?? "All clients").Contains(word, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Script checks (0.2.0): which script a check may use, and the configuration changes a script change causes.</summary>
public static class ScriptChecks
{
    public const string PermissionProblem =
        "A script check runs a script on endpoints, so only somebody who may view and run scripts can add, change or switch one on. Ask an admin, or choose another check type.";

    /// <summary>
    /// A script check runs its script on every endpoint it applies to, so adding, changing, enabling or copying one needs what running a
    /// script by hand needs: View scripts and Run scripts. Disabling or deleting one stays with the permission of the check.
    /// </summary>
    public static bool MayManage(Caller caller) => caller.Has(Permissions.ScriptsView) && caller.Has(Permissions.ScriptsRun);

    /// <summary>
    /// Linking a monitoring template runs its script checks on every endpoint the new link reaches, so it needs what adding such a check
    /// needs (<see cref="MayManage"/>) once the template holds an enabled script check. Removing a link stays with the permission of the
    /// link. Returns a problem (cause and next step) naming the first such template, or null.
    /// </summary>
    public static async Task<string?> LinkProblemAsync(FleetoDbContext db, Caller caller, IReadOnlyCollection<Guid> addedTemplateIds,
        CancellationToken cancellationToken)
    {
        if (addedTemplateIds.Count == 0 || MayManage(caller))
        {
            return null;
        }

        var name = await db.MonitoringTemplates.AsNoTracking()
            .Where(t => addedTemplateIds.Contains(t.Id) && t.Checks.Any(c => c.Type == CheckType.Script && c.Enabled))
            .OrderBy(t => t.Name)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(cancellationToken);
        if (name is not null)
        {
            return $"The monitoring template {name} holds a script check, which runs a script on every endpoint it applies to, so only somebody who may view and run scripts can link it. Ask an admin, or choose another monitoring template.";
        }

        // A task linked to the template runs its scripts on the same endpoints.
        var tasks = WithScript(db, db.AutomationTasks.IgnoreQueryFilters().Where(t => t.Enabled));
        name = await db.MonitoringTemplates.AsNoTracking()
            .Where(t => addedTemplateIds.Contains(t.Id) &&
                        db.MonitoringTemplateAutomationTasks.Any(l => l.MonitoringTemplateId == t.Id && tasks.Any(k => k.Id == l.AutomationTaskId)))
            .OrderBy(t => t.Name)
            .Select(t => t.Name)
            .FirstOrDefaultAsync(cancellationToken);
        return name is null
            ? null
            : $"A task that runs a script is linked to the monitoring template {name}, so only somebody who may view and run scripts can link it. Ask an admin, or choose another monitoring template.";
    }

    /// <summary>The tasks among <paramref name="tasks"/> with a script step; one without step rows is a task of one script.</summary>
    internal static IQueryable<AutomationTask> WithScript(FleetoDbContext db, IQueryable<AutomationTask> tasks) =>
        tasks.Where(t => db.AutomationTaskSteps.Any(s => s.AutomationTaskId == t.Id && s.Kind == TaskStepKind.Script) ||
                         !db.AutomationTaskSteps.Any(s => s.AutomationTaskId == t.Id));

    public const string TaskProblem =
        "The task runs a script by itself on every endpoint it is linked to, so only somebody who may view and run scripts can save, switch on or link it. Ask an admin.";

    public const string VersionProblem =
        "Checks or tasks run this script by themselves, so a new version runs on their endpoints. Only somebody who may view and run scripts can save one. Ask an admin, or make a copy of the script and change that.";

    public static string ClassProblem(string templateName) =>
        $"The monitoring template {templateName} holds a script check or has a linked task that runs a script, which would start running on more endpoints. Only somebody who may view and run scripts can do that. Ask an admin, or keep the endpoints the template is for.";

    /// <summary>The template runs a script by itself: an enabled script check, or an enabled task with a script linked to it, of any client.</summary>
    public static async Task<bool> TemplateRunsScriptAsync(FleetoDbContext db, Guid templateId, CancellationToken cancellationToken)
    {
        var tasks = WithScript(db, db.AutomationTasks.IgnoreQueryFilters().Where(t => t.Enabled));
        return await db.CheckDefinitions.IgnoreQueryFilters()
                   .AnyAsync(c => c.MonitoringTemplateId == templateId && c.Type == CheckType.Script && c.Enabled, cancellationToken) ||
               await db.MonitoringTemplateAutomationTasks.IgnoreQueryFilters()
                   .AnyAsync(l => l.MonitoringTemplateId == templateId && tasks.Any(t => t.Id == l.AutomationTaskId), cancellationToken);
    }

    /// <summary>A check or a task of any client uses the script, so its current version runs without anybody starting it.</summary>
    public static async Task<bool> RunsByItselfAsync(FleetoDbContext db, Guid scriptId, CancellationToken cancellationToken) =>
        await CountChecksAsync(db, scriptId, cancellationToken) > 0 ||
        await db.AutomationTaskSteps.IgnoreQueryFilters().AnyAsync(s => s.ScriptId == scriptId, cancellationToken) ||
        await db.AutomationTasks.IgnoreQueryFilters().AnyAsync(t => t.ScriptId == scriptId, cancellationToken);

    public static ConfigChangeEvent ChangeEvent(Guid scriptId, DateTime now) =>
        new() { Scope = ConfigChangeScope.Script, ScopeId = scriptId, CreatedAt = now };

    /// <summary>
    /// Script checks run the newest version approved by somebody who may still approve scripts with two factors
    /// (<see cref="Fleeto.Infrastructure.Services.ScriptCheckResolver"/>), so every change that can take that away from a user (its roles, the permissions of a role it
    /// has, its second factor, its Entra ID link, its account) re-signs the configurations that use the scripts it approved. Added to
    /// the caller's unit of work, so the events are written with the change itself.
    /// </summary>
    public static async Task AddApproverChangesAsync(FleetoDbContext db, IReadOnlyCollection<Guid> userIds, DateTime now,
        CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
        {
            return;
        }

        var scriptIds = await db.ScriptVersions.IgnoreQueryFilters().AsNoTracking()
            .Where(v => v.ApprovedByUserId != null && userIds.Contains(v.ApprovedByUserId.Value))
            .Select(v => v.ScriptId)
            .Distinct()
            .ToListAsync(cancellationToken);
        db.ConfigChangeEvents.AddRange(scriptIds.Select(id => ChangeEvent(id, now)));
    }

    /// <summary>Checks of every client that use the script (the database role sees them all; the count reveals nothing else).</summary>
    public static async Task<int> CountChecksAsync(FleetoDbContext db, Guid scriptId, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM "CheckDefinitions" WHERE "Type" = 'Script' AND "ParametersJson"->>'script' = {scriptId.ToString("D")}
            """).SingleAsync(cancellationToken);

    /// <summary>
    /// Checks the script of a script check against the check's owner and copies the script's language into the parameters. The script
    /// must be visible to the caller and global, or of the same client as the check; a global monitoring template only uses global
    /// scripts. Returns a problem (cause and next step), or null.
    /// </summary>
    public static async Task<string?> BindAsync(FleetoDbContext db, Guid? checkClientId, Dictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        parameters.Remove(CheckCatalog.ScriptLanguageParameter);
        if (!parameters.TryGetValue(CheckCatalog.ScriptParameter, out var text) || !Guid.TryParse(text, out var scriptId))
        {
            return "Choose a script from the list.";
        }

        var script = await db.Scripts.AsNoTracking().Where(s => s.Id == scriptId).Select(s => new { s.ClientId, s.Language })
            .SingleOrDefaultAsync(cancellationToken);
        if (script is null)
        {
            return "The script does not exist or you have no access to it. Choose another script.";
        }

        if (script.ClientId is { } scriptClient && scriptClient != checkClientId)
        {
            return checkClientId is null
                ? "A global monitoring template can only use global scripts. Choose a global script, or copy the template for the client."
                : "The script belongs to another client. Choose a global script or one of this client.";
        }

        parameters[CheckCatalog.ScriptParameter] = scriptId.ToString("D");
        parameters[CheckCatalog.ScriptLanguageParameter] = script.Language.ToString();
        return null;
    }
}

/// <summary>
/// The script library (0.2.0): scripts, global or per client, with immutable versions. Saving a changed body creates a new
/// version, which needs a new approval where a policy requires approval. Approval is by an admin who did not write the version,
/// with a fresh two-factor code, and is bound to the body hash (ARCHITECTURE.md §4, Script approval).
/// </summary>
public sealed class ScriptService
{
    internal const string ApprovalTokenProvider = "Fleeto";

    private readonly IFleetoDbContextFactory _dbFactory;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _time;

    public ScriptService(IFleetoDbContextFactory dbFactory, IServiceScopeFactory scopeFactory, TimeProvider time)
    {
        _dbFactory = dbFactory;
        _scopeFactory = scopeFactory;
        _time = time;
    }

    public async Task<IReadOnlyList<ScriptListItem>> ListAsync(Caller caller, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ScriptsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var rows = await db.Scripts.AsNoTracking()
            .OrderBy(s => s.ClientId != null).ThenBy(s => s.Name)
            .Select(s => new
            {
                s.Id, s.Name, s.Description, s.Language, s.ClientId, s.UpdatedAt,
                ClientCode = db.Clients.Where(c => c.Id == s.ClientId).Select(c => c.Code).FirstOrDefault(),
                Current = db.ScriptVersions.Where(v => v.Id == s.CurrentVersionId)
                    .Select(v => new { v.Number, v.ApprovedAt, v.ApprovedByUserId, v.AuthorUserId, v.ApprovedSha256, v.Sha256 })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);
        return rows.Select(r => new ScriptListItem(r.Id, r.Name, r.Description, r.Language, r.ClientId, r.ClientCode, r.Current?.Number,
            r.Current is { ApprovedAt: not null, ApprovedByUserId: { } approver } current && approver != current.AuthorUserId && current.ApprovedSha256 == current.Sha256,
            r.UpdatedAt)).ToList();
    }

    /// <summary>
    /// The scripts a script check may use: global ones, and those of <paramref name="clientId"/> when the check belongs to a client.
    /// With <paramref name="osPlatform"/> only scripts whose language runs there.
    /// </summary>
    public async Task<IReadOnlyList<ScriptOption>> ListForChecksAsync(Caller caller, Guid? clientId, string? osPlatform = null,
        CancellationToken cancellationToken = default)
    {
        caller.EnsureAny(Permissions.ScriptsView, Permissions.MonitoringTemplatesView, Permissions.ChecksView);
        await using var db = _dbFactory.Create(caller.Scope);
        var rows = await db.Scripts.AsNoTracking()
            .Where(s => s.ClientId == null || s.ClientId == clientId)
            .OrderBy(s => s.ClientId != null).ThenBy(s => s.Name)
            .Select(s => new { s.Id, s.Name, s.Language, ClientCode = db.Clients.Where(c => c.Id == s.ClientId).Select(c => c.Code).FirstOrDefault() })
            .ToListAsync(cancellationToken);
        return rows.Where(r => osPlatform is null || ScriptLanguages.RunsOn(r.Language, osPlatform))
            .Select(r => new ScriptOption(r.Id, r.Name, r.Language, r.ClientCode)).ToList();
    }

    public async Task<ScriptDetail?> GetAsync(Caller caller, Guid scriptId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ScriptsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var script = await db.Scripts.AsNoTracking().Include(s => s.Versions).SingleOrDefaultAsync(s => s.Id == scriptId, cancellationToken);
        if (script is null)
        {
            return null;
        }

        var clientCode = script.ClientId is { } clientId
            ? await db.Clients.Where(c => c.Id == clientId).Select(c => c.Code).FirstOrDefaultAsync(cancellationToken)
            : null;
        var current = script.Versions.SingleOrDefault(v => v.Id == script.CurrentVersionId);
        return new ScriptDetail(script.Id, script.Name, script.Description, script.Language, script.ClientId, clientCode, script.CurrentVersionId,
            current?.Body ?? string.Empty, current?.TimeoutSeconds ?? ScriptRules.DefaultTimeoutSeconds,
            script.Versions.OrderByDescending(v => v.Number).Select(v => View(v, script.CurrentVersionId)).ToList(), script.ExitCodes);
    }

    /// <summary>The body of one version, for review before approval and for history.</summary>
    public async Task<(ScriptVersionView Version, string Body)?> GetVersionAsync(Caller caller, Guid versionId, CancellationToken cancellationToken = default)
    {
        caller.Ensure(Permissions.ScriptsView);
        await using var db = _dbFactory.Create(caller.Scope);
        var version = await db.ScriptVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == versionId, cancellationToken);
        if (version is null)
        {
            return null;
        }

        var currentId = await db.Scripts.Where(s => s.Id == version.ScriptId).Select(s => s.CurrentVersionId).SingleOrDefaultAsync(cancellationToken);
        return (View(version, currentId), version.Body);
    }

    public Task<ServiceResult<Guid>> CreateAsync(Caller caller, ScriptInput input, CancellationToken cancellationToken = default) =>
        CreateCoreAsync(caller, input, null, cancellationToken);

    /// <summary>
    /// Copies a script as a new script (0.9.0, decided 2026-12-04) for every client or for one client: its name, description, language,
    /// exit codes and current version, which becomes version 1 of the copy, by the caller and not approved. Who a script is available for
    /// never changes (a database trigger), so this is the way to give a script of one client to every client or to another client. The
    /// original stays as it is, with its tasks and checks; the copy is independent from then on. Needs what creating a script needs,
    /// for the client of the copy.
    /// </summary>
    public async Task<ServiceResult<Guid>> CopyAsync(Caller caller, Guid scriptId, Guid? clientId, string? name, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ScriptsEdit) || !caller.Has(Permissions.ScriptsView))
        {
            return ServiceResult<Guid>.Forbidden();
        }

        ScriptInput input;
        await using (var db = _dbFactory.Create(caller.Scope))
        {
            var source = await db.Scripts.AsNoTracking().SingleOrDefaultAsync(s => s.Id == scriptId, cancellationToken);
            var current = source?.CurrentVersionId is { } versionId
                ? await db.ScriptVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == versionId, cancellationToken)
                : null;
            if (source is null || current is null)
            {
                return ServiceResult<Guid>.NotFound("script");
            }

            input = new ScriptInput(name, source.Description, source.Language, clientId, current.Body, current.TimeoutSeconds, source.ExitCodes);
        }

        return await CreateCoreAsync(caller, input, scriptId, cancellationToken);
    }

    private async Task<ServiceResult<Guid>> CreateCoreAsync(Caller caller, ScriptInput input, Guid? copiedFrom, CancellationToken cancellationToken)
    {
        if (!caller.Has(Permissions.ScriptsEdit))
        {
            return ServiceResult<Guid>.Forbidden();
        }

        if ((ValidateDetails(input.Name, input.Description) ?? ValidateVersion(input.Body, input.TimeoutSeconds) ??
             ValidateExitCodes(input.ExitCodes)) is { } problem)
        {
            return ServiceResult<Guid>.Fail(problem);
        }

        if (!Enum.IsDefined(input.Language))
        {
            return ServiceResult<Guid>.Fail("Choose the language of the script.");
        }

        if (TemplateAccess.ScriptProblem(caller, input.ClientId) is { } accessProblem)
        {
            return ServiceResult<Guid>.Fail(accessProblem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        if (input.ClientId is { } clientId && !await db.Clients.AnyAsync(c => c.Id == clientId, cancellationToken))
        {
            return ServiceResult<Guid>.NotFound("client");
        }

        var name = input.Name!.Trim();
        if (await NameTakenAsync(db, input.ClientId, name, null, cancellationToken))
        {
            return ServiceResult<Guid>.Fail($"A script named {name} already exists here. Choose another name.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var script = new Script
        {
            Id = Guid.NewGuid(), ClientId = input.ClientId, Name = name, Description = ServiceSupport.Clean(input.Description), Language = input.Language,
            CreatedAt = now, UpdatedAt = now
        };
        SetExitCodes(script, input.ExitCodes ?? ExitCodeRules.None);
        var version = NewVersion(caller, script, 1, input.Body!, input.TimeoutSeconds, now);
        script.CurrentVersionId = version.Id;
        db.Scripts.Add(script);
        db.ScriptVersions.Add(version);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ScriptCreated, "Script", script.Id.ToString(), script.ClientId,
            new
            {
                script.Name, Language = script.Language.ToString(), Version = 1, version.Sha256, version.TimeoutSeconds, ExitCodes = AuditExitCodes(script),
                CopiedFrom = copiedFrom
            }), now));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(script.Id);
    }

    /// <summary>
    /// Changes the name and description, and with <paramref name="exitCodes"/> what the exit codes mean (0.6.0). Neither makes a new
    /// version or needs approval: they change how a result is read, never what runs.
    /// </summary>
    public async Task<ServiceResult> UpdateDetailsAsync(Caller caller, Guid scriptId, string? name, string? description, ExitCodeRules? exitCodes = null,
        CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ScriptsEdit))
        {
            return ServiceResult.Forbidden();
        }

        if ((ValidateDetails(name, description) ?? ValidateExitCodes(exitCodes)) is { } problem)
        {
            return ServiceResult.Fail(problem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var script = await db.Scripts.SingleOrDefaultAsync(s => s.Id == scriptId, cancellationToken);
        if (script is null)
        {
            return ServiceResult.NotFound("script");
        }

        if (TemplateAccess.ScriptProblem(caller, script.ClientId) is { } accessProblem)
        {
            return ServiceResult.Fail(accessProblem);
        }

        var cleanName = name!.Trim();
        if (await NameTakenAsync(db, script.ClientId, cleanName, script.Id, cancellationToken))
        {
            return ServiceResult.Fail($"A script named {cleanName} already exists here. Choose another name.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (script.Name != cleanName)
        {
            // The name travels in the signed configuration of script checks.
            db.ConfigChangeEvents.Add(ScriptChecks.ChangeEvent(script.Id, now));
        }

        script.Name = cleanName;
        script.Description = ServiceSupport.Clean(description);
        if (exitCodes is not null)
        {
            SetExitCodes(script, exitCodes);
        }

        script.UpdatedAt = now;
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ScriptChanged, "Script", script.Id.ToString(), script.ClientId,
            new { script.Name, ExitCodes = AuditExitCodes(script) }), now));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>Saves a new version when the body or timeout changed. Returns the current version number.</summary>
    public async Task<ServiceResult<int>> SaveVersionAsync(Caller caller, Guid scriptId, string? body, int timeoutSeconds, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ScriptsEdit))
        {
            return ServiceResult<int>.Forbidden();
        }

        if (ValidateVersion(body, timeoutSeconds) is { } problem)
        {
            return ServiceResult<int>.Fail(problem);
        }

        await using var db = _dbFactory.Create(caller.Scope);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var scripts = await db.Scripts.FromSql($"""SELECT * FROM "Scripts" WHERE "Id" = {scriptId} FOR UPDATE""").ToListAsync(cancellationToken);
        if (scripts.Count == 0)
        {
            return ServiceResult<int>.NotFound("script");
        }

        var script = scripts[0];
        if (TemplateAccess.ScriptProblem(caller, script.ClientId) is { } accessProblem)
        {
            return ServiceResult<int>.Fail(accessProblem);
        }

        // Script checks and tasks run the current version by themselves, so saving one runs it (0.9.1).
        if (!ScriptChecks.MayManage(caller) && await ScriptChecks.RunsByItselfAsync(db, script.Id, cancellationToken))
        {
            return ServiceResult<int>.Fail(ScriptChecks.VersionProblem);
        }

        var current = await db.ScriptVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == script.CurrentVersionId, cancellationToken);
        var normalized = ScriptLanguages.Normalize(script.Language, body!);
        if (current is not null && current.Sha256 == ScriptLanguages.Sha256(normalized) && current.TimeoutSeconds == timeoutSeconds)
        {
            return ServiceResult<int>.Ok(current.Number);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var number = (await db.ScriptVersions.Where(v => v.ScriptId == script.Id).MaxAsync(v => (int?)v.Number, cancellationToken) ?? 0) + 1;
        var version = NewVersion(caller, script, number, body!, timeoutSeconds, now);
        db.ScriptVersions.Add(version);
        script.CurrentVersionId = version.Id;
        script.UpdatedAt = now;
        db.ConfigChangeEvents.Add(ScriptChecks.ChangeEvent(script.Id, now));
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ScriptVersionSaved, "Script", script.Id.ToString(), script.ClientId,
            new { script.Name, Version = number, version.Sha256, PreviousSha256 = current?.Sha256, version.TimeoutSeconds }), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ServiceResult<int>.Ok(number);
    }

    /// <summary>
    /// Approves a version: the caller is an admin, did not write the version, and proves presence with a fresh two-factor code
    /// that was not used for an approval in the last minutes. Wrong codes count towards lockout.
    /// </summary>
    public async Task<ServiceResult> ApproveAsync(Caller caller, Guid versionId, string? code, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ScriptsApprove))
        {
            return ServiceResult.Fail("Your roles do not allow approving scripts. Ask somebody who may approve scripts and did not write this version.");
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var version = await db.ScriptVersions.SingleOrDefaultAsync(v => v.Id == versionId, cancellationToken);
        if (version is null)
        {
            return ServiceResult.NotFound("script version");
        }

        if (version.AuthorUserId == caller.UserId)
        {
            return ServiceResult.Fail("You wrote this version. Somebody else who may approve scripts has to approve it.");
        }

        if (version.IsApproved)
        {
            return ServiceResult.Ok();
        }

        // Also of an approver that signs in with Microsoft: the code is the proof that this person, now, approves this version.
        var codeProblem = await FreshTotp.VerifyAsync(_scopeFactory, caller, code, "Approving a script", _time.GetUtcNow(), async () =>
        {
            db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ScriptVersionApproved, "ScriptVersion", version.Id.ToString(), version.ClientId,
                new { Outcome = "refused: wrong two-factor code", version.Number }), _time.GetUtcNow().UtcDateTime));
            await db.SaveChangesAsync(cancellationToken);
        });
        if (codeProblem is not null)
        {
            return ServiceResult.Fail(codeProblem);
        }

        var approvedAt = _time.GetUtcNow().UtcDateTime;
        version.ApprovedByUserId = caller.UserId;
        version.ApprovedByName = SafeText.Cut(caller.Name, 200);
        version.ApprovedAt = approvedAt;
        version.ApprovedSha256 = version.Sha256;
        db.ConfigChangeEvents.Add(ScriptChecks.ChangeEvent(version.ScriptId, approvedAt));
        var scriptName = await db.Scripts.Where(s => s.Id == version.ScriptId).Select(s => s.Name).SingleAsync(cancellationToken);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ScriptVersionApproved, "ScriptVersion", version.Id.ToString(), version.ClientId,
            new { Outcome = "approved", Script = scriptName, version.ScriptId, version.Number, version.Sha256, Author = version.AuthorName }), approvedAt));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    /// <summary>
    /// Deletes a script and its versions. Jobs keep their history; queued jobs still run what was signed. A script that checks use
    /// cannot be deleted, so a check never silently stops running.
    /// </summary>
    public async Task<ServiceResult> DeleteAsync(Caller caller, Guid scriptId, CancellationToken cancellationToken = default)
    {
        if (!caller.Has(Permissions.ScriptsEdit))
        {
            return ServiceResult.Forbidden();
        }

        await using var db = _dbFactory.Create(caller.Scope);
        var script = await db.Scripts.SingleOrDefaultAsync(s => s.Id == scriptId, cancellationToken);
        if (script is null)
        {
            return ServiceResult.NotFound("script");
        }

        if (TemplateAccess.ScriptProblem(caller, script.ClientId) is { } accessProblem)
        {
            return ServiceResult.Fail(accessProblem);
        }

        var checks = await ScriptChecks.CountChecksAsync(db, script.Id, cancellationToken);
        if (checks > 0)
        {
            return ServiceResult.Fail(checks == 1
                ? "One check uses this script. Remove the check or choose another script for it, then delete the script."
                : $"{checks} checks use this script. Remove them or choose another script for them, then delete the script.");
        }

        // A task needs the scripts of its steps (0.6.0), also a task of a client the caller does not see.
        var usedId = script.Id;
        var tasks = await db.AutomationTasks.IgnoreQueryFilters()
            .CountAsync(t => t.ScriptId == usedId || db.AutomationTaskSteps.IgnoreQueryFilters().Any(s => s.AutomationTaskId == t.Id && s.ScriptId == usedId),
                cancellationToken);
        if (tasks > 0)
        {
            return ServiceResult.Fail(tasks == 1
                ? "A task runs this script. Choose another script for the task or delete it, then delete the script."
                : $"{tasks} tasks run this script. Choose another script for them or delete them, then delete the script.");
        }

        var now = _time.GetUtcNow().UtcDateTime;
        db.Scripts.Remove(script);
        db.AuditEntries.Add(AuditLog.ToEntry(caller.Audit(AuditActions.ScriptDeleted, "Script", script.Id.ToString(), script.ClientId, new { script.Name }), now));
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult.Ok();
    }

    private static ScriptVersion NewVersion(Caller caller, Script script, int number, string body, int timeoutSeconds, DateTime now)
    {
        var normalized = ScriptLanguages.Normalize(script.Language, body);
        return new ScriptVersion
        {
            Id = Guid.NewGuid(), ScriptId = script.Id, ClientId = script.ClientId, Number = number, Body = normalized, Sha256 = ScriptLanguages.Sha256(normalized),
            TimeoutSeconds = timeoutSeconds, AuthorUserId = caller.UserId, AuthorName = SafeText.Cut(caller.Name, 200), CreatedAt = now
        };
    }

    private static ScriptVersionView View(ScriptVersion v, Guid? currentId) =>
        new(v.Id, v.Number, v.Sha256, v.TimeoutSeconds, v.AuthorUserId, v.AuthorName, v.CreatedAt, v.ApprovedByName, v.ApprovedAt, v.IsApproved, v.Id == currentId);

    private static Task<bool> NameTakenAsync(FleetoDbContext db, Guid? clientId, string name, Guid? exceptId, CancellationToken cancellationToken) =>
        db.Scripts.IgnoreQueryFilters().AnyAsync(s => s.ClientId == clientId && s.Name.ToLower() == name.ToLower() && s.Id != exceptId, cancellationToken);

    internal static string? ValidateDetails(string? name, string? description)
    {
        var clean = ServiceSupport.Clean(name);
        if (clean is null || clean.Length > 100)
        {
            return "Enter a script name of at most 100 characters.";
        }

        return description is { Length: > 1000 } ? "The description can be at most 1000 characters." : null;
    }

    internal static string? ValidateExitCodes(ExitCodeRules? rules) =>
        rules is null ? null : ScriptExitCodes.Validate(rules).FirstOrDefault();

    private static void SetExitCodes(Script script, ExitCodeRules rules)
    {
        script.SuccessExitCodes = rules.Success.Distinct().Order().ToList();
        script.InfoExitCodes = rules.Info.Distinct().Order().ToList();
        script.WarningExitCodes = rules.Warning.Distinct().Order().ToList();
        script.ErrorExitCodes = rules.Error.Distinct().Order().ToList();
    }

    private static object AuditExitCodes(Script script) => new
    {
        Success = ScriptExitCodes.Format(script.SuccessExitCodes),
        Info = ScriptExitCodes.Format(script.InfoExitCodes),
        Warning = ScriptExitCodes.Format(script.WarningExitCodes),
        Error = ScriptExitCodes.Format(script.ErrorExitCodes)
    };

    internal static string? ValidateVersion(string? body, int timeoutSeconds)
    {
        if (ScriptLanguages.Validate(body) is { } problem)
        {
            return problem;
        }

        return timeoutSeconds is < ScriptRules.MinTimeoutSeconds or > ScriptRules.MaxTimeoutSeconds
            ? "The timeout must be between 30 seconds and 24 hours."
            : null;
    }
}
