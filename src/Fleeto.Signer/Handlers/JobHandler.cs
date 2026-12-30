using Fleeto.Core.Domain;
using Fleeto.Core.Entities;
using Fleeto.Core.Interfaces;
using Fleeto.Infrastructure.Licensing;
using Fleeto.Infrastructure.Security;
using Fleeto.Infrastructure.Services;
using Fleeto.Protocol.Agent.V1;
using Fleeto.Signer.Keys;
using Fleeto.Signer.Processing;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using JobInterruption = Fleeto.Core.Entities.JobInterruption;
using JobType = Fleeto.Core.Entities.JobType;
using ScriptLanguage = Fleeto.Core.Entities.ScriptLanguage;

namespace Fleeto.Signer.Handlers;

/// <summary>
/// Signs one job (0.2.0, ARCHITECTURE.md §4, Job and §5, The signer). Everything is decided from the database, independently of
/// web: the initiator still exists, is not locked out and is an admin or technician; the endpoint is managed (license included)
/// and runs the script's platform; the script version belongs to the job's client or is global and its body still has the hash
/// the job names; when the site's policy requires approval the version is the script's current one and was approved by another
/// admin for exactly this body; the validity window is within 7 days. The signed payload carries the body the signer read.
/// </summary>
public sealed class JobHandler : ISigningRequestHandler
{
    public const string MissingJobReason = "The job no longer exists.";
    public const string InitiatorReason =
        "The user who started the job no longer exists, is locked out or no longer has the permission for this job. Ask an admin to start it again.";
    public const string NotManagedReason = "The endpoint is not managed. Switch it to managed before running scripts.";
    public const string PlatformReason = "The script's language does not run on this endpoint's operating system.";
    public const string ScriptChangedReason = "The script version no longer matches the job. Start the job again.";
    public const string ScriptClientReason = "The script belongs to another client.";
    public const string ApprovalReason =
        "The site's policy requires approval of scripts, and this version of the script is not the current version approved by somebody other than its author. Ask somebody who may approve scripts to approve it.";
    public const string ChosenUserReason = "The chosen user is invalid: a user can only be chosen for a script that runs as the signed-in user.";
    public const string ChosenUserAgentReason =
        "The agent of this endpoint is too old to run a script as a chosen user. Wait until it runs Fleeto 0.2.2 or later, or run it as the signed-in user.";
    public const string ValidityReason = "The job's validity window is invalid or has passed. Start the job again with a validity of at most 7 days.";
    public const string AgentPlatformReason = "The Action1 agent can only be installed on a Windows endpoint from Fleeto. Install it on a Linux endpoint from the Action1 console.";
    public const string AgentInstallerReason =
        "There is no Action1 agent installer link for this client. Fleeto reads it from Action1 every hour; the credentials in Settings, Integrations need the permission manage_endpoints.";
    public const string AgentInstallerChangedReason =
        "The Action1 agent installer link of this client changed after the job was started. Start the installation again.";
    public const string AgentRemovalPlatformReason = "Fleeto removes the Action1 agent from Windows endpoints only. Remove it on a Linux endpoint from the Action1 console.";
    public const string AgentRemovalChangedReason = "The job does not match the removal Fleeto composes. Start the removal again.";
    public const string AutomaticTypeReason =
        "Fleeto starts only the installation of the Action1 agent, the rounds of patch policies and the runs of tasks by itself. This job has no initiator.";
    public const string RoundPolicyReason =
        "The patch policy of this round no longer exists, is switched off or no longer patches by Fleeto, so Fleeto did not start the installation.";
    public const string RoundTargetReason =
        "The patch policy of this round no longer applies to this endpoint, so Fleeto did not start the installation.";
    public const string RoundScheduleReason =
        "The schedule of the patch policy changed after this round started, or its retry window has passed. The next round installs the updates.";
    public const string RoundAttemptReason =
        "A second attempt only follows an installation of a round that a shutdown of the endpoint interrupted, after a new scan.";
    public const string RoundNothingReason =
        "Nothing to install: no missing update of this endpoint matches the patch policy or has waited long enough after its release.";
    public const string RoundFeatureUpdateReason =
        "Nothing to install: this endpoint is no longer offered a new version of Windows that its patch policy allows.";
    public const string TaskGoneReason = "The task of this job no longer exists or is switched off, so Fleeto did not start it.";
    public const string TaskChangedReason = "The task changed after this run started: its script, account or run no longer match. The next run uses the task as it is now.";
    public const string TaskTriggerReason = "The task no longer starts for what started this run, so Fleeto did not start it.";
    public const string TaskTargetReason = "The task no longer applies to this endpoint, so Fleeto did not start it.";
    public const string TaskIntervalReason = "This task already ran on this endpoint less than 15 minutes ago, so Fleeto did not start it again.";
    public const string TaskOrderReason =
        "This step already started in this run, or the step before it has not ended or ended in a way that stops the run, so Fleeto did not start it.";
    public const string TaskVersionReason = "The script of this step got a new version after the job was made. Run the step again to use it.";
    public const string RoundSignedReason = "This round already started on this endpoint, so Fleeto did not start it again.";
    public const string RestartValidityReason = "A restart started by hand is valid for at most 10 minutes. Start it again.";
    public const string PlannedRestartReason = "The planned restart of this job was cancelled, is not due or is too late, so Fleeto did not start it.";
    public const string RecoverValidityReason = "A recovery of the agent is valid for at most 10 minutes. Start it again.";
    public const string RecoverRateReason =
        "This endpoint was recovered 3 times in the last minute, the most Fleeto allows. Wait a minute and try again.";
    public const string PatchDeploymentReason =
        "The deployment of this installation is gone, carried out by Action1, or names another endpoint. Start the deployment again.";
    public const string PatchEngineReason =
        "Fleeto does not patch this endpoint now: Action1 does, or it is not an operating system Fleeto patches. Nothing was installed.";
    public const string PatchNothingLeftReason =
        "None of the chosen updates is missing on this endpoint any more. Scan it again to see what is missing now.";
    public const string AccessReason = "The user who started the job no longer has access to this endpoint. Ask an admin to add it to a group that has.";
    public const string AutomaticPolicyReason =
        "The patch policy of this endpoint no longer installs the Action1 agent automatically, so Fleeto did not start the installation.";
    public const string AutomaticRemovedReason =
        "The Action1 agent was removed from this endpoint through Fleeto, so Fleeto does not install it again by itself. Install it by hand on the Patches tab.";

    private readonly SignerKeyRing _keyRing;
    private readonly LicenseService _licenses;
    private readonly ILogger<JobHandler> _logger;

    public JobHandler(SignerKeyRing keyRing, LicenseService licenses, ILogger<JobHandler> logger)
    {
        _keyRing = keyRing;
        _licenses = licenses;
        _logger = logger;
    }

    public SigningRequestKind Kind => SigningRequestKind.Job;

    public async Task<SigningOutcome> HandleAsync(SigningContext context, CancellationToken cancellationToken)
    {
        var db = context.Db;
        var now = context.Now;
        if (context.Request.SubjectId is not { } jobId)
        {
            return SigningOutcome.Refused(MissingJobReason);
        }

        var jobs = await db.Jobs.FromSql($"""SELECT * FROM "Jobs" WHERE "Id" = {jobId} FOR UPDATE""").IgnoreQueryFilters().ToListAsync(cancellationToken);
        if (jobs.Count == 0 || jobs[0].ClientId != context.Request.ClientId)
        {
            return SigningOutcome.Refused(MissingJobReason);
        }

        var job = jobs[0];
        if (job.State != JobState.PendingSignature)
        {
            // Cancelled or already handled: nothing to sign and nothing wrong.
            return SigningOutcome.Completed(null);
        }

        if (job.Type is not (JobType.Script or JobType.Action1Agent or JobType.Action1AgentRemoval or JobType.Restart or JobType.PatchInstall
                or JobType.RecoverAgent or JobType.RecoverWatchdog) ||
            job.ValidUntil <= now ||
            job.ValidUntil > job.CreatedAt + ScriptRules.MaxValidity + TimeSpan.FromMinutes(5) ||
            job.ValidUntil > now + ScriptRules.MaxValidity + TimeSpan.FromMinutes(5))
        {
            return SigningOutcome.Refused(ValidityReason);
        }

        // An installation of the Action1 agent that Fleeto starts by itself (0.6.0) has no user behind it: instead of the
        // initiator's role, the patch policy of the endpoint has to ask for it, checked further down. No other job runs
        // without a user.
        var automatic = job.InitiatedByUserId == Action1AgentInstall.AutomaticInitiator;
        // A run of a task Fleeto started (0.6.0) has no user either: the task itself has to ask for it, checked further down. Its
        // steps (0.6.0) are scripts and restarts. A restart without a task is one a user planned (0.9.0), checked further down as that user.
        if (automatic && !(job.Type is JobType.Action1Agent or JobType.Restart || (job.Type == JobType.Script && job.TaskId is not null) ||
                           (job.Type == JobType.PatchInstall && job.PatchDeploymentId is not null)))
        {
            return SigningOutcome.Refused(AutomaticTypeReason);
        }

        // Restart now (0.9.0) is short-lived, like a recovery, and never part of a task.
        if (!automatic && job.Type == JobType.Restart &&
            (job.TaskId is not null || job.ValidUntil > job.CreatedAt + RestartRules.NowValidity + TimeSpan.FromMinutes(1) ||
             job.ValidUntil > now + RestartRules.NowValidity + TimeSpan.FromMinutes(1)))
        {
            return SigningOutcome.Refused(RestartValidityReason);
        }

        // A recovery (0.9.0) is always a user's, and short-lived: a restart nobody waits for any more is not delivered.
        if (AgentRecoveryRules.IsRecovery(job.Type) &&
            (automatic || job.ValidUntil > job.CreatedAt + AgentRecoveryRules.Validity + TimeSpan.FromMinutes(1) ||
             job.ValidUntil > now + AgentRecoveryRules.Validity + TimeSpan.FromMinutes(1)))
        {
            return SigningOutcome.Refused(automatic ? AutomaticTypeReason : RecoverValidityReason);
        }

        if (!automatic && !await ScriptCheckResolver.UserHasPermissionAsync(db, job.InitiatedByUserId, PermissionFor(job.Type), cancellationToken))
        {
            return SigningOutcome.Refused(InitiatorReason);
        }

        var endpoint = await db.Endpoints.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.Id == job.EndpointId && e.ClientId == job.ClientId)
            .Select(e => new { e.Id, e.SiteId, e.Tier, e.ApprovalState, e.OsPlatform, e.Hostname, e.AgentVersion })
            .SingleOrDefaultAsync(cancellationToken);
        if (endpoint is null)
        {
            return SigningOutcome.Refused(MissingJobReason);
        }

        // The groups of the initiator must still give it the endpoint (0.6.0): web filters on them, the signer checks again.
        if (!automatic && !await UserAccessResolver.MayReachAsync(db, job.InitiatedByUserId, job.ClientId, endpoint.SiteId, endpoint.Id, cancellationToken))
        {
            return SigningOutcome.Refused(AccessReason);
        }

        // Tier enforcement, layer 2 (the signer): the stored tier and the license must both allow managed behaviour.
        var license = await _licenses.GetStatusAsync(db, cancellationToken);
        if (TierRules.EffectiveTier(endpoint.Tier, license) != EndpointTier.Managed)
        {
            return SigningOutcome.Refused(NotManagedReason);
        }

        // An endpoint that waits for approval (0.9.0) is agent-only by a check constraint; refused here as well, whatever its row says.
        if (endpoint.ApprovalState != EndpointApprovalState.Approved)
        {
            return SigningOutcome.Refused(EndpointApprovalRules.PendingTierReason);
        }

        // The job that installs the Action1 agent carries no script: the signer writes the body itself from the installer
        // link of the client's organization, so nothing a user can edit decides what runs (0.4.0 step 3).
        if (job.Type == JobType.Action1Agent)
        {
            // An instance that patches with Fleeto (0.9.0) installs no Action1 agent, whoever asks: read here, never taken from web.
            if (await PatchManagers.GetAsync(db, cancellationToken) == PatchManager.Fleeto)
            {
                return SigningOutcome.Refused(PatchManagement.InstallRefusal);
            }

            if (automatic && await AutomaticRefusalAsync(db, job, cancellationToken) is { } refusal)
            {
                return SigningOutcome.Refused(refusal);
            }

            return await SignAgentInstallAsync(db, job, endpoint.Id, endpoint.Hostname, endpoint.OsPlatform, now, cancellationToken);
        }

        // An installation by Fleeto (0.9.0 step 3) has no script: the signer composes it from the deployment it is bound to, and for a
        // round (step 4) from its patch policy.
        if (job.Type == JobType.PatchInstall)
        {
            return await SignPatchInstallAsync(db, job, license, automatic, now, cancellationToken);
        }

        // A recovery of the agent or the watchdog (0.9.0) carries nothing: the service that runs it has its steps fixed.
        if (AgentRecoveryRules.IsRecovery(job.Type))
        {
            return await SignRecoveryAsync(db, job, endpoint.Id, endpoint.Hostname, now, cancellationToken);
        }

        // The job that removes the Action1 agent (0.6.0) has a fixed body the signer writes; nothing about it comes from web.
        if (job.Type == JobType.Action1AgentRemoval)
        {
            return await SignAgentRemovalAsync(db, job, endpoint.Id, endpoint.Hostname, endpoint.OsPlatform, now, cancellationToken);
        }

        // A restart by a user (0.9.0): now, or at the time it was planned for.
        if (job.Type == JobType.Restart && job.TaskId is null)
        {
            if (automatic && await PlannedRestartRefusalAsync(db, job, endpoint.SiteId, now, cancellationToken) is { } restartRefusal)
            {
                return SigningOutcome.Refused(restartRefusal);
            }

            return await SignRestartAsync(db, job, endpoint.Id, endpoint.Hostname, endpoint.OsPlatform, endpoint.AgentVersion, null, !automatic, now,
                cancellationToken);
        }

        AutomationTaskStep? step = null;
        if (automatic)
        {
            var (taskRefusal, taskStep) = await AutomaticTaskRefusalAsync(db, job, endpoint.SiteId, now, cancellationToken);
            if (taskRefusal is not null)
            {
                return SigningOutcome.Refused(taskRefusal);
            }

            step = taskStep;
        }

        if (job.Type == JobType.Restart)
        {
            return await SignRestartAsync(db, job, endpoint.Id, endpoint.Hostname, endpoint.OsPlatform, endpoint.AgentVersion, step!, false, now,
                cancellationToken);
        }

        var version = job.ScriptVersionId is { } versionId
            ? await db.ScriptVersions.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(v => v.Id == versionId, cancellationToken)
            : null;
        var script = version is null
            ? null
            : await db.Scripts.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.Id == version.ScriptId, cancellationToken);
        if (version is null || script is null || script.Id != job.ScriptId || version.ClientId != script.ClientId ||
            ScriptLanguages.Sha256(version.Body) != version.Sha256 || !SecureCompare.HexEquals(version.Sha256, job.ScriptSha256) ||
            script.Language != job.Language)
        {
            return SigningOutcome.Refused(ScriptChangedReason);
        }

        if (script.ClientId is { } scriptClient && scriptClient != job.ClientId)
        {
            return SigningOutcome.Refused(ScriptClientReason);
        }

        if (!ScriptLanguages.RunsOn(script.Language, endpoint.OsPlatform))
        {
            return SigningOutcome.Refused(PlatformReason);
        }

        // A task runs the current version of its scripts, also where no approval is needed: which version it is, is not the word of the workers.
        if (job.TaskId is not null && script.CurrentVersionId != version.Id)
        {
            return SigningOutcome.Refused(TaskVersionReason);
        }

        var policy = await EffectivePolicies.LoadAsync(db, endpoint.Id, cancellationToken);
        if (policy?.ScriptApprovalRequired == true &&
            (script.CurrentVersionId != version.Id || !version.IsApproved ||
             !await ScriptCheckResolver.UserHasPermissionAsync(db, version.ApprovedByUserId!.Value, Permissions.ScriptsApprove, cancellationToken)))
        {
            return SigningOutcome.Refused(ApprovalReason);
        }

        // A chosen user (0.2.2) only with run as the signed-in user, as a SID or uid, and only for an agent that honours it: an older agent
        // would ignore the choice and run the script as whichever user is signed in.
        if (job.RunAsUserId is not null)
        {
            if (job.RunAs != Core.Entities.JobRunAs.LoggedOnUser || !SignedInUserRules.IsValidUserId(job.RunAsUserId))
            {
                return SigningOutcome.Refused(ChosenUserReason);
            }

            if (!SignedInUserRules.AgentSupportsChosenUser(endpoint.AgentVersion))
            {
                return SigningOutcome.Refused(ChosenUserAgentReason);
            }
        }

        var timeout = Math.Clamp(version.TimeoutSeconds, ScriptRules.MinTimeoutSeconds, ScriptRules.MaxTimeoutSeconds);
        // The output cap comes from the effective policy, not from the job row web wrote: the signer is the authority.
        var maxOutput = ScriptRules.OutputCap(policy?.MaxOutputBytes ?? ScriptRules.DefaultMaxOutputBytes);
        var payload = new JobPayload
        {
            JobId = job.Id.ToString("D"),
            InstanceId = _keyRing.InstanceId.ToString("D"),
            EndpointId = endpoint.Id.ToString("D"),
            Type = Protocol.Agent.V1.JobType.Script,
            ValidUntil = Timestamp.FromDateTime(DateTime.SpecifyKind(job.ValidUntil, DateTimeKind.Utc)),
            IssuedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(now, DateTimeKind.Utc)),
            InitiatedBy = job.InitiatedByName,
            TimeoutSeconds = (uint)timeout,
            MaxOutputBytes = (ulong)maxOutput,
            RunAs = job.RunAs == Core.Entities.JobRunAs.LoggedOnUser ? Protocol.Agent.V1.JobRunAs.LoggedOnUser : Protocol.Agent.V1.JobRunAs.Service,
            RunAsUserId = job.RunAsUserId ?? string.Empty,
            Script = new ScriptJob
            {
                Language = AgentConfigBuilder.ToProto(script.Language),
                Name = script.Name,
                Version = (uint)version.Number,
                Body = version.Body,
                Sha256 = version.Sha256
            }
        }.ToByteArray();

        job.Payload = payload;
        job.Signature = _keyRing.Sign(SignatureContexts.Job, payload);
        job.SigningKeyId = _keyRing.SigningKeyId;
        job.SignedAt = now;
        job.TimeoutSeconds = timeout;
        job.MaxOutputBytes = maxOutput;
        job.State = JobState.Queued;
        await RecordTaskStepAsync(db, job, now, cancellationToken);

        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.JobSigned, "Job", job.Id.ToString(), job.ClientId, AuditActorType.System,
            "fleeto-signer", "fleeto-signer",
            new
            {
                endpoint.Hostname,
                EndpointId = endpoint.Id,
                job.ScriptName,
                job.ScriptVersionNumber,
                job.ScriptSha256,
                job.ValidUntil,
                InitiatedBy = job.InitiatedByName,
                ApprovalRequired = policy?.ScriptApprovalRequired == true,
                RunAs = job.RunAs.ToString(),
                job.TaskId,
                Step = step?.Position
            }), now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Signed job {JobId} ({Script} v{Version}) for endpoint {EndpointId}", job.Id, job.ScriptName, job.ScriptVersionNumber, endpoint.Id);
        return SigningOutcome.Completed(null, new PendingNotification(NotificationChannels.Jobs, endpoint.Id.ToString()));
    }

    /// <summary>
    /// Signs the job that installs the Action1 agent (0.4.0 step 3). Everything it runs comes from the signer: the body
    /// from <see cref="Action1AgentInstall"/> and the download link from the integration mapping of the job's client, so
    /// web can pick the endpoint but never what happens on it. Windows only, because Fleeto does not put the Action1 agent
    /// on a Linux endpoint yet, and script approval does not apply: there is no script to approve.
    /// </summary>
    private async Task<SigningOutcome> SignAgentInstallAsync(Infrastructure.Data.FleetoDbContext db, Job job, Guid endpointId,
        string hostname, string osPlatform, DateTime now, CancellationToken cancellationToken)
    {
        if (!ScriptLanguages.RunsOn(ScriptLanguage.PowerShell, osPlatform))
        {
            return SigningOutcome.Refused(AgentPlatformReason);
        }

        var mapping = await db.IntegrationMappings.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.ClientId == job.ClientId)
            .FirstOrDefaultAsync(cancellationToken);
        var installerUrl = mapping?.AgentInstallerUrl;
        if (mapping is null || !Action1AgentInstall.IsValidInstallerUrl(installerUrl))
        {
            return SigningOutcome.Refused(AgentInstallerReason);
        }

        var body = Action1AgentInstall.Body(installerUrl!);
        var sha256 = ScriptLanguages.Sha256(body);
        // The technician asked to install from the link as it was then. An admin who changes it in between changes what
        // would run, so the job is refused instead of signed over something nobody chose.
        if (!SecureCompare.HexEquals(sha256, job.ScriptSha256))
        {
            return SigningOutcome.Refused(AgentInstallerChangedReason);
        }

        // The link comes from the answer of Action1, which does not name the organization it belongs to. Only the link an admin confirmed for
        // this client and organization is signed (0.9.1), for a job of a user and for one the workers wrote.
        if (!Action1AgentInstall.IsConfirmed(mapping))
        {
            return SigningOutcome.Refused(Action1AgentInstall.NotConfirmedReason);
        }

        // The link itself is not a secret, but it names the customer's organization, so only its host is recorded.
        return await SignComposedAsync(db, job, endpointId, hostname, Action1AgentInstall.JobName, body, sha256, Action1AgentInstall.TimeoutSeconds,
            Action1AgentInstall.MaxOutputBytes, new Uri(installerUrl!).Host, now, cancellationToken);
    }

    /// <summary>
    /// Why an installation Fleeto started by itself may not be signed (0.6.0), or null: the patch policy that applies to the
    /// endpoint now must still ask for it, and the agent must not have been removed through Fleeto since. The workers
    /// decided the same when they wrote the job; this is the signer deciding again, independently of them.
    /// </summary>
    private static async Task<string?> AutomaticRefusalAsync(Infrastructure.Data.FleetoDbContext db, Job job,
        CancellationToken cancellationToken)
    {
        var policyId = await EffectivePolicies.Query(db).IgnoreQueryFilters()
            .Where(p => p.EndpointId == job.EndpointId)
            .Select(p => p.PatchPolicyId)
            .FirstOrDefaultAsync(cancellationToken);
        var asks = policyId is { } id && await db.PatchPolicies.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(p => p.Id == id && p.AutoInstallAgent, cancellationToken);
        if (!asks)
        {
            return AutomaticPolicyReason;
        }

        var removed = await db.Action1AgentInstallStates.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(a => a.EndpointId == job.EndpointId && a.Status == Action1AgentStatus.Removed, cancellationToken);
        return removed ? AutomaticRemovedReason : null;
    }

    /// <summary>
    /// Why the job of a step of a task run may not be signed (0.6.0), or null with the step. The workers wrote it; the signer decides
    /// again from the database:
    /// <list type="bullet">
    /// <item>the task exists and is enabled, and the step is one of its steps that matches the job (its script and account, or a
    /// restart);</item>
    /// <item>the run and its endpoint belong to the job;</item>
    /// <item>a run Fleeto started still starts on what started it (an occurrence of its schedule, an alert of one of its checks on
    /// this endpoint, the moment the endpoint became managed), checked for the first step; a run started by hand still has a user
    /// with the permissions and the access to start it, checked for every step;</item>
    /// <item>the task still applies to the endpoint;</item>
    /// <item>the first step is the first job of the run on the endpoint, and no job of the task was signed there for another run in
    /// the last 15 minutes (not for a run by hand); a later step follows a job of the step before it that ended and passed, or may
    /// fail. That is read from the jobs the gateway completed and from what the signer signed, never from what the workers wrote about the run.</item>
    /// </list>
    /// Script approval follows after this, as for every job. Full control of the workers can so start the linked tasks at other
    /// moments, never another script, and each step at most once per run, in order; a step runs again in a run only for a retry a user
    /// asked for (0.9.0), checked as that user (<see cref="RetryRefusalAsync"/>).
    /// </summary>
    private static async Task<(string? Refusal, AutomationTaskStep? Step)> AutomaticTaskRefusalAsync(Infrastructure.Data.FleetoDbContext db, Job job,
        Guid siteId, DateTime now, CancellationToken cancellationToken)
    {
        var task = await db.AutomationTasks.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(t => t.Id == job.TaskId, cancellationToken);
        if (task is null || !task.Enabled)
        {
            return (TaskGoneReason, null);
        }

        var plan = await TaskPlan.LoadAsync(db, task, cancellationToken);
        var step = plan.Find(job.TaskStepId);
        var matches = step is not null && job.RunAsUserId is null && (task.ClientId is not { } taskClient || taskClient == job.ClientId) &&
                      (step.Kind == TaskStepKind.Script
                          ? job.Type == JobType.Script && step.ScriptId == job.ScriptId && step.RunAs == job.RunAs
                          : job.Type == JobType.Restart && job.ScriptId is null);
        if (!matches)
        {
            return (TaskChangedReason, null);
        }

        var run = await db.AutomationTaskRuns.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(r => r.Id == job.TaskRunId, cancellationToken);
        var target = run is null
            ? null
            : await db.AutomationTaskRunTargets.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(t => t.RunId == run.Id && t.EndpointId == job.EndpointId, cancellationToken);
        if (run is null || run.AutomationTaskId != task.Id || run.ClientId != job.ClientId || target?.JobId != job.Id)
        {
            return (TaskChangedReason, null);
        }

        if (job.TaskRetryId is { } retryId)
        {
            return (await RetryRefusalAsync(db, job, task, run, retryId, siteId, now, cancellationToken), step);
        }

        var first = step!.Position == plan.First.Position;
        if (run.Trigger == TaskTrigger.Manual)
        {
            // The user who pressed Run now must still be allowed to, for every step.
            if (run.InitiatedByUserId is not { } userId || run.CreatedAt < now - AutomationTasks.EventValidity)
            {
                return (TaskTriggerReason, null);
            }

            foreach (var permission in RunNowPermissions(job.Type))
            {
                if (!await ScriptCheckResolver.UserHasPermissionAsync(db, userId, permission, cancellationToken))
                {
                    return (InitiatorReason, null);
                }
            }

            if (!await UserAccessResolver.MayReachAsync(db, userId, job.ClientId, siteId, job.EndpointId, cancellationToken))
            {
                return (AccessReason, null);
            }
        }
        else if (first)
        {
            var checkIds = task.TriggerCheckIds;
            var occurrence = run.OccurrenceAt;
            // Only what started it just now: not a moment still to come, nor one of which no job can be valid any more.
            if (!AutomationTasks.IsRecent(task, occurrence, now))
            {
                return (TaskTriggerReason, null);
            }

            var started = run.Trigger switch
            {
                TaskTrigger.Schedule => AutomationTasks.IsOccurrence(task, occurrence),
                TaskTrigger.CheckAlert => checkIds.Count > 0 && await db.Alerts.IgnoreQueryFilters().AnyAsync(a =>
                    a.EndpointId == job.EndpointId && a.Kind == AlertKind.Check && a.CheckDefinitionId != null &&
                    checkIds.Contains(a.CheckDefinitionId.Value) && a.OpenedAt == occurrence, cancellationToken),
                TaskTrigger.Managed => task.OnManaged && await db.Endpoints.IgnoreQueryFilters().AnyAsync(e =>
                    e.Id == job.EndpointId && e.ManagedSince == occurrence, cancellationToken),
                _ => false
            };
            if (!started)
            {
                return (TaskTriggerReason, null);
            }
        }

        if (!await AutomationTaskTargets.Linked(db, task).IgnoreQueryFilters().AnyAsync(e => e.Id == job.EndpointId, cancellationToken))
        {
            return (TaskTargetReason, null);
        }

        // Read from what this signer signed, which nobody else can delete: a step is signed once per run.
        var stepId = job.TaskStepId;
        if (await db.SignedTaskSteps.IgnoreQueryFilters().AnyAsync(s => s.RunId == run.Id && s.EndpointId == job.EndpointId &&
                                                                       (first || (s.RetryId == null && s.StepId == stepId)), cancellationToken))
        {
            return (TaskOrderReason, null);
        }

        // A run older than the record is over.
        if (run.Trigger != TaskTrigger.Manual && run.OccurrenceAt < now - SignedTaskStep.Kept + TimeSpan.FromDays(10))
        {
            return (TaskTriggerReason, null);
        }

        var others = await db.Jobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.TaskRunId == run.Id && j.EndpointId == job.EndpointId && j.Id != job.Id)
            .Select(j => new { j.TaskStepId, j.State, j.Result, j.ExitCode, j.ExitStatus })
            .ToListAsync(cancellationToken);
        if (first)
        {
            if (others.Count > 0)
            {
                return (TaskOrderReason, null);
            }

            var since = now - AutomationTasks.AutomaticSigningInterval;
            if (run.Trigger != TaskTrigger.Manual && await db.SignedTaskSteps.IgnoreQueryFilters().AnyAsync(s =>
                    s.TaskId == task.Id && s.EndpointId == job.EndpointId && s.RunId != run.Id && s.SignedAt > since, cancellationToken))
            {
                return (TaskIntervalReason, null);
            }

            return (null, step);
        }

        var previous = plan.Steps.Last(s => s.Position < step.Position);
        var before = others.Where(j => plan.Find(j.TaskStepId)?.Id == previous.Id).ToList();
        var ended = before.Count == 1 && before[0].State is not (JobState.PendingSignature or JobState.Queued or JobState.Running);
        if (!ended || !AutomationTasks.MayContinue(previous, before[0].State, before[0].Result, before[0].ExitCode, before[0].ExitStatus) ||
            others.Any(j => plan.Find(j.TaskStepId) is not { } other || other.Position >= step.Position))
        {
            return (TaskOrderReason, null);
        }

        return (null, step);
    }

    /// <summary>
    /// A step a user asked to run again (0.9.0): the retry names this job, this run, endpoint and step and is still open and recent; the
    /// user who asked still holds the permissions of Run now for this kind of step and still reaches the endpoint; the task still applies
    /// to it; and no other job of the run is busy there. What started the run, the order of the steps and the 15 minutes do not count:
    /// the user decided to run this step.
    /// </summary>
    private static async Task<string?> RetryRefusalAsync(Infrastructure.Data.FleetoDbContext db, Job job, AutomationTask task, AutomationTaskRun run,
        Guid retryId, Guid siteId, DateTime now, CancellationToken cancellationToken)
    {
        var retry = await db.AutomationTaskStepRetries.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(r => r.Id == retryId, cancellationToken);
        if (retry is null || retry.JobId != job.Id || retry.RunId != run.Id || retry.EndpointId != job.EndpointId || retry.ClientId != job.ClientId ||
            retry.AutomationTaskId != task.Id || retry.TaskStepId != job.TaskStepId || retry.FinishedAt is not null)
        {
            return TaskChangedReason;
        }

        if (await db.SignedTaskSteps.IgnoreQueryFilters().AnyAsync(s => s.RetryId == retryId, cancellationToken))
        {
            return TaskOrderReason;
        }

        if (retry.RequestedAt < now - AutomationTasks.EventValidity)
        {
            return TaskTriggerReason;
        }

        foreach (var permission in RunNowPermissions(job.Type))
        {
            if (!await ScriptCheckResolver.UserHasPermissionAsync(db, retry.RequestedByUserId, permission, cancellationToken))
            {
                return InitiatorReason;
            }
        }

        if (!await UserAccessResolver.MayReachAsync(db, retry.RequestedByUserId, job.ClientId, siteId, job.EndpointId, cancellationToken))
        {
            return AccessReason;
        }

        if (!await AutomationTaskTargets.Linked(db, task).IgnoreQueryFilters().AnyAsync(e => e.Id == job.EndpointId, cancellationToken))
        {
            return TaskTargetReason;
        }

        var busy = await db.Jobs.IgnoreQueryFilters().AnyAsync(j => j.TaskId == task.Id && j.EndpointId == job.EndpointId && j.Id != job.Id &&
                                                                   (j.State == JobState.PendingSignature || j.State == JobState.Queued ||
                                                                    j.State == JobState.Running), cancellationToken);
        return busy ? TaskOrderReason : null;
    }

    /// <summary>Remembers that a step of a task was signed (<see cref="SignedTaskStep"/>), and forgets what no rule looks back to.</summary>
    private static async Task RecordTaskStepAsync(Infrastructure.Data.FleetoDbContext db, Job job, DateTime now, CancellationToken cancellationToken)
    {
        if (job.TaskId is not { } taskId || job.TaskRunId is not { } runId)
        {
            return;
        }

        var before = now - SignedTaskStep.Kept;
        await db.SignedTaskSteps.IgnoreQueryFilters().Where(s => s.EndpointId == job.EndpointId && s.SignedAt < before).ExecuteDeleteAsync(cancellationToken);
        db.SignedTaskSteps.Add(new SignedTaskStep
        {
            JobId = job.Id, ClientId = job.ClientId, EndpointId = job.EndpointId, TaskId = taskId, RunId = runId, StepId = job.TaskStepId,
            RetryId = job.TaskRetryId, SignedAt = now
        });
    }

    /// <summary>What the user of a run started by hand must still hold for a job of this type.</summary>
    private static IEnumerable<string> RunNowPermissions(JobType type) => type == JobType.Restart
        ? [Permissions.TasksRun, Permissions.EndpointsRestart]
        : [Permissions.TasksRun, Permissions.ScriptsRun];

    /// <summary>
    /// A restart a user planned (0.9.0, Restart later): the plan names this job and is open, its time came and is not too long ago, and the
    /// user who planned it may still restart endpoints and still reaches this one. Full control of the workers can so start a planned
    /// restart once, at its time, and never another.
    /// </summary>
    private static async Task<string?> PlannedRestartRefusalAsync(Infrastructure.Data.FleetoDbContext db, Job job, Guid siteId, DateTime now,
        CancellationToken cancellationToken)
    {
        var planned = await db.EndpointRestarts.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(r => r.JobId == job.Id, cancellationToken);
        if (planned is null || planned.State != EndpointRestartState.Started || planned.EndpointId != job.EndpointId || planned.ClientId != job.ClientId ||
            planned.DueAt > now || now > planned.DueAt + RestartRules.PlannedWindow || job.ValidUntil > planned.DueAt + RestartRules.PlannedWindow)
        {
            return PlannedRestartReason;
        }

        if (!await ScriptCheckResolver.UserHasPermissionAsync(db, planned.RequestedByUserId, Permissions.EndpointsRestart, cancellationToken))
        {
            return InitiatorReason;
        }

        return await UserAccessResolver.MayReachAsync(db, planned.RequestedByUserId, job.ClientId, siteId, job.EndpointId, cancellationToken)
            ? null
            : AccessReason;
    }

    /// <summary>
    /// Signs a restart: of a step of a task (0.6.0), or by a user (0.9.0, no step), at once when the user chose Restart now. Nothing in it
    /// comes from web or the workers: the agent runs a fixed command, and the wait is the step's, held inside its bounds. Windows and Linux
    /// only, and an agent that knows the job type.
    /// </summary>
    private async Task<SigningOutcome> SignRestartAsync(Infrastructure.Data.FleetoDbContext db, Job job, Guid endpointId, string hostname,
        string osPlatform, string? agentVersion, AutomationTaskStep? step, bool immediate, DateTime now, CancellationToken cancellationToken)
    {
        if (RestartRules.Problem(osPlatform, agentVersion) is { } problem)
        {
            return SigningOutcome.Refused(problem);
        }

        var timeout = RestartRules.TimeoutSeconds(step?.RestartWaitMinutes);
        var payload = new JobPayload
        {
            JobId = job.Id.ToString("D"),
            InstanceId = _keyRing.InstanceId.ToString("D"),
            EndpointId = endpointId.ToString("D"),
            Type = Protocol.Agent.V1.JobType.Restart,
            ValidUntil = Timestamp.FromDateTime(DateTime.SpecifyKind(job.ValidUntil, DateTimeKind.Utc)),
            IssuedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(now, DateTimeKind.Utc)),
            InitiatedBy = job.InitiatedByName,
            TimeoutSeconds = (uint)timeout,
            MaxOutputBytes = (ulong)RestartRules.MaxOutputBytes,
            RunAs = Protocol.Agent.V1.JobRunAs.Service,
            Restart = new RestartJob { Immediate = immediate }
        }.ToByteArray();

        job.Payload = payload;
        job.Signature = _keyRing.Sign(SignatureContexts.Job, payload);
        job.SigningKeyId = _keyRing.SigningKeyId;
        job.SignedAt = now;
        job.ScriptName = RestartRules.JobName;
        job.TimeoutSeconds = timeout;
        job.MaxOutputBytes = RestartRules.MaxOutputBytes;
        job.State = JobState.Queued;
        await RecordTaskStepAsync(db, job, now, cancellationToken);

        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.JobSigned, "Job", job.Id.ToString(), job.ClientId, AuditActorType.System,
            "fleeto-signer", "fleeto-signer",
            new
            {
                Hostname = hostname,
                EndpointId = endpointId,
                Type = JobType.Restart.ToString(),
                WaitSeconds = timeout,
                job.ValidUntil,
                InitiatedBy = job.InitiatedByName,
                job.TaskId,
                Step = step?.Position,
                Immediate = immediate
            }), now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Signed the restart {JobId} for endpoint {EndpointId}", job.Id, endpointId);
        return SigningOutcome.Completed(null, new PendingNotification(NotificationChannels.Jobs, endpointId.ToString()));
    }

    /// <summary>
    /// Signs a recovery (0.9.0, Recover agent): the watchdog restarts the agent, or the agent the watchdog. The payload carries no input.
    /// The service that runs it must be new enough (read again here, never from web), and an endpoint is recovered at most
    /// <see cref="AgentRecoveryRules.MaxPerWindow"/> times a minute, counted over what this signer signed.
    /// </summary>
    private async Task<SigningOutcome> SignRecoveryAsync(Infrastructure.Data.FleetoDbContext db, Job job, Guid endpointId, string hostname,
        DateTime now, CancellationToken cancellationToken)
    {
        var versions = await db.Endpoints.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.Id == endpointId)
            .Select(e => new { e.AgentVersion, e.WatchdogVersion })
            .SingleAsync(cancellationToken);
        var runner = job.Type == JobType.RecoverAgent ? versions.WatchdogVersion : versions.AgentVersion;
        if (!AgentRecoveryRules.Supports(runner))
        {
            return SigningOutcome.Refused(job.Type == JobType.RecoverAgent
                ? "The Fleeto watchdog of this endpoint is too old to restart the agent. It can once it runs Fleeto 0.9.0."
                : "The Fleeto agent of this endpoint is too old to restart the watchdog. It can once it runs Fleeto 0.9.0.");
        }

        var since = now - AgentRecoveryRules.RateWindow;
        var recent = await db.Jobs.IgnoreQueryFilters().AsNoTracking()
            .CountAsync(j => j.EndpointId == endpointId && j.Id != job.Id && (j.Type == JobType.RecoverAgent || j.Type == JobType.RecoverWatchdog) &&
                             j.SignedAt != null && j.SignedAt > since, cancellationToken);
        if (recent >= AgentRecoveryRules.MaxPerWindow)
        {
            return SigningOutcome.Refused(RecoverRateReason);
        }

        var payload = new JobPayload
        {
            JobId = job.Id.ToString("D"),
            InstanceId = _keyRing.InstanceId.ToString("D"),
            EndpointId = endpointId.ToString("D"),
            Type = job.Type == JobType.RecoverAgent ? Protocol.Agent.V1.JobType.RecoverAgent : Protocol.Agent.V1.JobType.RecoverWatchdog,
            ValidUntil = Timestamp.FromDateTime(DateTime.SpecifyKind(job.ValidUntil, DateTimeKind.Utc)),
            IssuedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(now, DateTimeKind.Utc)),
            InitiatedBy = job.InitiatedByName,
            TimeoutSeconds = AgentRecoveryRules.TimeoutSeconds,
            MaxOutputBytes = (ulong)AgentRecoveryRules.MaxOutputBytes,
            RunAs = Protocol.Agent.V1.JobRunAs.Service,
            Recover = new RecoverJob()
        }.ToByteArray();

        job.Payload = payload;
        job.Signature = _keyRing.Sign(SignatureContexts.Job, payload);
        job.SigningKeyId = _keyRing.SigningKeyId;
        job.SignedAt = now;
        job.ScriptName = AgentRecoveryRules.JobName(job.Type);
        job.TimeoutSeconds = AgentRecoveryRules.TimeoutSeconds;
        job.MaxOutputBytes = AgentRecoveryRules.MaxOutputBytes;
        job.State = JobState.Queued;

        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.JobSigned, "Job", job.Id.ToString(), job.ClientId, AuditActorType.System,
            "fleeto-signer", "fleeto-signer",
            new { Hostname = hostname, EndpointId = endpointId, Type = job.Type.ToString(), job.ValidUntil, InitiatedBy = job.InitiatedByName }),
            now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Signed the recovery {JobId} ({Type}) for endpoint {EndpointId}", job.Id, job.Type, endpointId);
        return SigningOutcome.Completed(null, new PendingNotification(NotificationChannels.Jobs, endpointId.ToString()));
    }

    /// <summary>
    /// Signs an installation of updates by Fleeto (0.9.0 step 3). Everything is read again from the database, never from what web wrote on
    /// the job alone: the deployment and its endpoint the job is bound to (frozen by TR_Jobs_PatchBinding), the engine of the endpoint
    /// (<see cref="PatchEngineRules"/>, so an endpoint that got an Action1 agent since is never patched twice), the platform and agent
    /// version, and for chosen updates which of them are still missing. The body holds identifiers, filters and switches, never a command.
    /// </summary>
    /// <remarks>
    /// A round of a patch policy (0.9.0 step 4) has no user: the workers wrote it, and the signer decides again that the policy of the
    /// round exists, is enabled, patches by Fleeto and is still the endpoint's patch policy, that the round is an occurrence of its schedule
    /// in the endpoint's time zone and within its retry window, and composes the filter, the updates a deferral or filter allows, the
    /// restart (never on a Proxmox VE host) and the timeout from the policy. Full control of the workers so starts the rounds of linked
    /// Fleeto policies at their own moments. The missing updates the signer judges by are written by the workers too, so the job carries the
    /// limits of the policy (<see cref="SetLimits"/>, <see cref="PatchInstallJob.FeatureUpdateLimits"/>) and the agent judges its own search by
    /// them: the workers never bring in an update those limits leave out. What the agent cannot check stays their word: on Linux the update
    /// type, the severity and since when a version waits; on Windows the wait of an update without a release date and of a feature update.
    /// </remarks>
    private async Task<SigningOutcome> SignPatchInstallAsync(Infrastructure.Data.FleetoDbContext db, Job job, LicenseStatus license, bool automatic,
        DateTime now, CancellationToken cancellationToken)
    {
        var deployment = job.PatchDeploymentId is { } deploymentId
            ? await db.PatchDeployments.IgnoreQueryFilters().AsNoTracking().Include(d => d.Updates)
                .SingleOrDefaultAsync(d => d.Id == deploymentId && d.ClientId == job.ClientId, cancellationToken)
            : null;
        var target = job.PatchDeploymentTargetId is { } targetId
            ? await db.PatchDeploymentTargets.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == targetId && t.ClientId == job.ClientId, cancellationToken)
            : null;
        if (deployment is null || deployment.Engine != PatchEngine.Fleeto || target is null || target.DeploymentId != deployment.Id ||
            target.EndpointId != job.EndpointId || deployment.RequestedByUserId != job.InitiatedByUserId ||
            (automatic
                ? deployment is not { Scope: PatchDeploymentScope.PatchPolicy, RoundAt: not null, PatchPolicyId: not null }
                : deployment.Scope is not (PatchDeploymentScope.AllMissing or PatchDeploymentScope.Specified)))
        {
            return SigningOutcome.Refused(PatchDeploymentReason);
        }

        var endpoint = await db.Endpoints.IgnoreQueryFilters().AsNoTracking().SingleAsync(e => e.Id == job.EndpointId, cancellationToken);
        var inventory = await db.InventorySnapshots.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(i => i.EndpointId == endpoint.Id, cancellationToken);
        var state = await db.EndpointPatchStates.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(s => s.EndpointId == endpoint.Id, cancellationToken);
        if (PatchEngineRules.EngineFor(endpoint, license, inventory, state).Engine != EndpointPatchEngine.Fleeto)
        {
            return SigningOutcome.Refused(PatchEngineReason);
        }

        if (PatchRules.InstallProblem(endpoint.OsPlatform, endpoint.AgentVersion) is { } problem)
        {
            return SigningOutcome.Refused(problem);
        }

        if (!automatic && job.PatchAttempt != 1)
        {
            return SigningOutcome.Refused(RoundAttemptReason);
        }

        if (automatic)
        {
            return await SignRoundAsync(db, job, deployment, endpoint, inventory, now, cancellationToken);
        }

        // The restart notice follows the endpoint's own patch policy when it patches by Fleeto (PATCHING.md section 17), read here, never
        // from what web wrote.
        var effectivePolicyId = await EffectivePolicies.Query(db).IgnoreQueryFilters()
            .Where(p => p.EndpointId == endpoint.Id)
            .Select(p => p.PatchPolicyId)
            .FirstOrDefaultAsync(cancellationToken);
        var effectivePolicy = effectivePolicyId is { } policyId
            ? await db.PatchPolicies.IgnoreQueryFilters().AsNoTracking()
                .SingleOrDefaultAsync(p => p.Id == policyId && (p.ClientId == null || p.ClientId == job.ClientId), cancellationToken)
            : null;
        var install = new PatchInstallJob
        {
            Scope = deployment.Scope == PatchDeploymentScope.Specified ? PatchInstallScope.Specified : PatchInstallScope.AllMissing,
            Filter = new PatchInstallFilter
            {
                SecurityOnly = deployment.SecurityOnly && endpoint.OsPlatform == "linux",
                // Every missing update is what the Patches tab lists: with drivers when the endpoint's Fleeto patch policy scans them,
                // the same condition as patch_include_drivers in AgentConfigBuilder.
                IncludeDrivers = string.Equals(endpoint.OsPlatform, "windows", StringComparison.OrdinalIgnoreCase) &&
                    effectivePolicy is { Enabled: true, Engine: PatchEngine.Fleeto, IncludeDrivers: true }
            },
            Restart = deployment.AutoReboot ? PatchRestart.IfRequired : PatchRestart.Never
        };
        SetRestartNotice(install, PatchRounds.DeploymentNotice(effectivePolicy, deployment.AllowRestartPostpone, endpoint.EffectiveClass,
            deployment.WarnServerUsers), endpoint.EffectiveClass);
        if (deployment.Scope == PatchDeploymentScope.Specified)
        {
            // A chosen update that is no longer missing is left out, not refused (PATCHING.md section 8).
            var chosen = deployment.Updates.Select(u => u.ExternalUpdateId).ToList();
            var missing = await db.EndpointMissingUpdates.IgnoreQueryFilters().AsNoTracking()
                .Where(u => u.EndpointId == endpoint.Id && chosen.Contains(u.ExternalUpdateId))
                .Select(u => new { u.ExternalUpdateId, u.IsFeatureUpdate })
                .ToListAsync(cancellationToken);
            // A new version of Windows: never on a server, on a workstation only alone (PATCHING.md section 18.4).
            var featureUpdates = missing.Count(u => u.IsFeatureUpdate);
            if (PatchRules.FeatureUpdateProblem(endpoint.EffectiveClass, endpoint.OsName, chosen.Count, featureUpdates) is { } featureProblem)
            {
                return SigningOutcome.Refused(featureProblem);
            }

            install.FeatureUpdate = featureUpdates == 1;
            foreach (var update in deployment.Updates.Where(u => missing.Any(m => m.ExternalUpdateId == u.ExternalUpdateId)).Take(PatchRules.MaxUpdatesPerDeployment))
            {
                install.Updates.Add(new PatchInstallUpdate { Id = update.ExternalUpdateId, Title = update.Name, Version = update.Version });
            }

            if (install.Updates.Count == 0)
            {
                return SigningOutcome.Refused(PatchNothingLeftReason);
            }
        }

        else if (endpoint.OsPlatform == "windows")
        {
            install.MaxPasses = PatchRules.MaxPasses;
        }

        return await SignInstallAsync(db, job, deployment, endpoint.Id, endpoint.Hostname, install, PatchRules.InstallTimeoutSeconds, now, cancellationToken);
    }

    /// <summary>
    /// Composes and signs the installation of a round (0.9.0 step 4) from its patch policy; see <see cref="SignPatchInstallAsync"/>.
    /// </summary>
    private async Task<SigningOutcome> SignRoundAsync(Infrastructure.Data.FleetoDbContext db, Job job, PatchDeployment deployment, Endpoint endpoint,
        InventorySnapshot? inventory, DateTime now, CancellationToken cancellationToken)
    {
        var policy = await db.PatchPolicies.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == deployment.PatchPolicyId && (p.ClientId == null || p.ClientId == job.ClientId), cancellationToken);
        if (policy is not { Enabled: true, Engine: PatchEngine.Fleeto })
        {
            return SigningOutcome.Refused(RoundPolicyReason);
        }

        // The effective patch policy of the endpoint, for its class (EffectivePolicyRules), must still be the policy of the round.
        var effective = await EffectivePolicies.Query(db).IgnoreQueryFilters()
            .Where(p => p.EndpointId == endpoint.Id)
            .Select(p => p.PatchPolicyId)
            .FirstOrDefaultAsync(cancellationToken);
        if (effective != policy.Id)
        {
            return SigningOutcome.Refused(RoundTargetReason);
        }

        var roundAt = DateTime.SpecifyKind(deployment.RoundAt!.Value, DateTimeKind.Utc);
        if (now > PatchRounds.ValidUntil(policy, roundAt) || job.ValidUntil > PatchRounds.ValidUntil(policy, roundAt) + TimeSpan.FromMinutes(5) ||
            !PatchRounds.IsOccurrence(policy, PatchRounds.ZoneOf(policy, inventory?.TimeZone), roundAt))
        {
            return SigningOutcome.Refused(RoundScheduleReason);
        }

        if (job.PatchAttempt > 1 && (deployment.FeatureUpdate || !await SecondAttemptAllowedAsync(db, job, cancellationToken)))
        {
            return SigningOutcome.Refused(RoundAttemptReason);
        }

        // Read from what this signer signed, which nobody else can delete: each part of a round once per attempt.
        if (await db.SignedPatchRounds.IgnoreQueryFilters().AnyAsync(s => s.EndpointId == endpoint.Id && s.PatchPolicyId == policy.Id &&
                s.RoundAt == roundAt && s.FeatureUpdate == deployment.FeatureUpdate && s.Attempt == job.PatchAttempt, cancellationToken))
        {
            return SigningOutcome.Refused(RoundSignedReason);
        }

        if (deployment.FeatureUpdate)
        {
            if (await FeatureUpdateAttemptsAsync(db, endpoint.Id, now, cancellationToken) >= FeatureUpdateRules.MaxAttempts)
            {
                return SigningOutcome.Refused(FeatureUpdateRules.AttemptsNote);
            }

            return await SignFeatureUpdateAsync(db, job, deployment, endpoint, policy, now, cancellationToken);
        }

        var linux = endpoint.OsPlatform == "linux";
        var install = new PatchInstallJob
        {
            Scope = PatchInstallScope.AllMissing,
            Round = true,
            Filter = new PatchInstallFilter
            {
                SecurityOnly = linux && policy.LinuxSecurityOnly,
                IncludeDrivers = !linux && policy.IncludeDrivers
            },
            Restart = PatchRounds.Restarts(policy, endpoint.OsPlatform, endpoint.OsName) ? PatchRestart.IfRequired : PatchRestart.Never
        };
        SetRestartNotice(install, PatchRounds.RoundNotice(policy, endpoint.EffectiveClass), endpoint.EffectiveClass);
        if (PatchRounds.Restricts(policy))
        {
            // The filters, names with wildcards, severities and the wait after release are judged here from the last scan; the agent installs
            // nothing that is not listed (PATCHING.md section 6), and nothing its own search describes otherwise.
            var missing = await db.EndpointMissingUpdates.IgnoreQueryFilters().AsNoTracking()
                .Where(u => u.EndpointId == endpoint.Id)
                .ToListAsync(cancellationToken);
            install.Filter.RestrictToIds = true;
            // With a wait after release on Linux the version belongs to the judgement: the agent installs that version and no other.
            var versions = linux && policy.InstallDelayDays > 0;
            var allowed = missing.Where(u => PatchRounds.Allows(policy, u, endpoint.OsPlatform, now) && (!versions || u.Version.Length > 0))
                .DistinctBy(u => u.ExternalUpdateId, StringComparer.Ordinal).Take(PatchScanRules.MaxUpdates).ToList();
            install.Filter.AllowedIds.AddRange(allowed.Select(u => u.ExternalUpdateId));
            if (versions)
            {
                install.Filter.AllowedVersions.AddRange(allowed.Select(u => u.Version));
            }

            if (install.Filter.AllowedIds.Count == 0)
            {
                return SigningOutcome.Refused(RoundNothingReason);
            }

            SetLimits(install, policy, linux, now);
        }

        if (!linux)
        {
            SetRepeat(install, policy, now);
        }

        return await SignInstallAsync(db, job, deployment, endpoint.Id, endpoint.Hostname, install, PatchRounds.TimeoutSeconds(policy), now, cancellationToken);
    }

    /// <summary>
    /// How often a round tried a new version of Windows on the endpoint. An installation that never started there does not count, as long
    /// as its job still says so: only the gateway writes that a job started.
    /// </summary>
    private static async Task<int> FeatureUpdateAttemptsAsync(Infrastructure.Data.FleetoDbContext db, Guid endpointId, DateTime now,
        CancellationToken cancellationToken)
    {
        var since = now - FeatureUpdateRules.AttemptWindow;
        return await db.SignedPatchRounds.IgnoreQueryFilters().CountAsync(s => s.EndpointId == endpointId && s.FeatureUpdate && s.SignedAt > since &&
            !db.Jobs.IgnoreQueryFilters().Any(j => j.Id == s.JobId && j.StartedAt == null &&
                (j.State == JobState.Refused || j.State == JobState.Cancelled || j.State == JobState.Expired)), cancellationToken);
    }

    /// <summary>Remembers that a round was signed (<see cref="SignedPatchRound"/>), and forgets what no rule looks back to.</summary>
    private static async Task RecordRoundAsync(Infrastructure.Data.FleetoDbContext db, Job job, PatchDeployment deployment, DateTime now,
        CancellationToken cancellationToken)
    {
        if (deployment.RoundAt is not { } roundAt || deployment.PatchPolicyId is not { } policyId)
        {
            return;
        }

        var before = now - SignedTaskStep.Kept;
        await db.SignedPatchRounds.IgnoreQueryFilters().Where(s => s.EndpointId == job.EndpointId && s.SignedAt < before).ExecuteDeleteAsync(cancellationToken);
        db.SignedPatchRounds.Add(new SignedPatchRound
        {
            JobId = job.Id, ClientId = job.ClientId, EndpointId = job.EndpointId, PatchPolicyId = policyId, RoundAt = roundAt,
            FeatureUpdate = deployment.FeatureUpdate, Attempt = job.PatchAttempt, SignedAt = now
        });
    }

    /// <summary>
    /// A second attempt of a round (<c>PATCHING.md</c> §20) only follows a first one that a shutdown of the endpoint interrupted, after a scan
    /// that read the missing updates since. Read from the first job and the patch state, never from the new job.
    /// </summary>
    private static async Task<bool> SecondAttemptAllowedAsync(Infrastructure.Data.FleetoDbContext db, Job job, CancellationToken cancellationToken)
    {
        var interruptedAt = await db.Jobs.IgnoreQueryFilters().AsNoTracking()
            .Where(j => j.PatchDeploymentTargetId == job.PatchDeploymentTargetId && j.PatchAttempt == 1 && j.EndpointId == job.EndpointId &&
                        j.State == JobState.Lost && j.Interruption == JobInterruption.EndpointRestarted)
            .Select(j => j.CompletedAt)
            .SingleOrDefaultAsync(cancellationToken);
        return job.PatchAttempt == PatchRounds.MaxAttempts && interruptedAt is not null &&
               await db.EndpointPatchStates.IgnoreQueryFilters()
                   .AnyAsync(s => s.EndpointId == job.EndpointId && s.Engine == PatchEngine.Fleeto && s.ProductLastSeenAt > interruptedAt, cancellationToken);
    }

    /// <summary>
    /// The second part of a round (<c>PATCHING.md</c> §18.6): one new version of Windows, judged again from the policy and the last scan, and
    /// never for a server. The workers write that scan and the release dates, so the job names the Windows of the endpoint and the highest version of the
    /// policy, and the agent installs the update only when its own title agrees. The wait after the release stays the word of the workers.
    /// </summary>
    private async Task<SigningOutcome> SignFeatureUpdateAsync(Infrastructure.Data.FleetoDbContext db, Job job, PatchDeployment deployment,
        Endpoint endpoint, PatchPolicy policy, DateTime now, CancellationToken cancellationToken)
    {
        var offered = await db.EndpointMissingUpdates.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.EndpointId == endpoint.Id && u.IsFeatureUpdate)
            .ToListAsync(cancellationToken);
        var releases = await FeatureUpdateQueries.ReleaseDatesAsync(db, cancellationToken);
        if (FeatureUpdateRules.Choose(policy, endpoint.EffectiveClass, endpoint.OsPlatform, endpoint.OsName, offered, releases, now) is not { } update)
        {
            return SigningOutcome.Refused(RoundFeatureUpdateReason);
        }

        var install = new PatchInstallJob
        {
            Scope = PatchInstallScope.Specified,
            Filter = new PatchInstallFilter(),
            FeatureUpdate = true,
            Round = true,
            Restart = PatchRounds.Restarts(policy, endpoint.OsPlatform, endpoint.OsName) ? PatchRestart.IfRequired : PatchRestart.Never
        };
        install.Updates.Add(new PatchInstallUpdate { Id = update.ExternalUpdateId, Title = update.Name, Version = update.Version });
        install.FeatureUpdateLimits = new FeatureUpdateLimits
        {
            // Of the operating system the gateway keeps, which the workers cannot change; Choose allows no update without it.
            Product = (uint)FeatureUpdateRules.ProductOf(endpoint.OsName)!.Value,
            MaxVersion = policy.FeatureUpdateMaxVersion
        };
        if (policy.Scope == PatchUpdateScope.Filtered)
        {
            install.FeatureUpdateLimits.ExcludedPatterns.AddRange(ExcludedPatterns(policy));
        }

        SetRestartNotice(install, PatchRounds.RoundNotice(policy, endpoint.EffectiveClass), endpoint.EffectiveClass);
        return await SignInstallAsync(db, job, deployment, endpoint.Id, endpoint.Hostname, install, FeatureUpdateRules.TimeoutSeconds(policy), now,
            cancellationToken);
    }

    /// <summary>
    /// The limits of a policy for the first search of a round (PATCHING.md section 8), as far as the agent can judge them; never narrower than
    /// <see cref="PatchRounds.Allows"/> on the same facts, so a true list loses nothing.
    /// </summary>
    internal static void SetLimits(PatchInstallJob install, PatchPolicy policy, bool linux, DateTime now)
    {
        var limits = new PatchInstallLimits();
        if (policy.Scope == PatchUpdateScope.Filtered)
        {
            limits.ExcludedPatterns.AddRange(ExcludedPatterns(policy));
            if (!linux)
            {
                limits.Classifications.AddRange(PatchRounds.LimitClassifications(policy));
                limits.Severities.AddRange(policy.Severities);
            }
        }

        if (!linux && PatchRounds.RepeatReleasedBefore(policy, now) is { } before)
        {
            limits.ReleasedBefore = Timestamp.FromDateTime(before);
        }

        install.Limits = limits;
    }

    private static IEnumerable<string> ExcludedPatterns(PatchPolicy policy) => policy.ExcludedNames.Where(n => !string.IsNullOrWhiteSpace(n));

    /// <summary>
    /// Lets a round on Windows search again after it installed something (PATCHING.md section 18.1). The list of allowed updates only knows
    /// what the last scan before the round found, so the later searches get the filters of the policy themselves, never wider than
    /// <see cref="PatchRounds.Allows"/>; a policy whose types cannot be written as a filter searches once.
    /// </summary>
    internal static void SetRepeat(PatchInstallJob install, PatchPolicy policy, DateTime now)
    {
        if (!PatchRounds.Restricts(policy))
        {
            install.MaxPasses = PatchRules.MaxPasses;
            return;
        }

        var classifications = PatchRounds.RepeatClassifications(policy);
        if (classifications is { Count: 0 })
        {
            return;
        }

        var filter = new PatchInstallFilter { IncludeDrivers = policy.IncludeDrivers };
        filter.Classifications.AddRange(classifications ?? []);
        if (policy.Scope == PatchUpdateScope.Filtered)
        {
            filter.Severities.AddRange(policy.Severities);
            filter.ExcludedPatterns.AddRange(ExcludedPatterns(policy));
        }

        if (PatchRounds.RepeatReleasedBefore(policy, now) is { } before)
        {
            filter.ReleasedBefore = Timestamp.FromDateTime(before);
        }

        install.MaxPasses = PatchRules.MaxPasses;
        install.RepeatFilter = filter;
    }

    /// <summary>
    /// Puts the restart notice in the job (PATCHING.md section 17), bounded again so that the answer time and the postpone limit together
    /// never pass a day, whatever the database holds.
    /// </summary>
    internal static void SetRestartNotice(PatchInstallJob install, PatchRounds.RestartNotice notice, EndpointClass endpointClass)
    {
        const int day = PatchPolicyRules.MaxRebootTimeoutMinutes * 60;
        var seconds = Math.Clamp(notice.NoticeSeconds, 60, day);
        install.RestartNoticeSeconds = (uint)seconds;
        install.RestartPostponeLimitSeconds = (uint)Math.Clamp(notice.PostponeSeconds, 0, day - seconds);
        install.RestartMessage = notice.Message;
        install.RestartTitle = Cut(notice.Title, PatchPolicyRules.MaxRebootTitleLength);
        install.RestartPostponeLabel = Cut(notice.PostponeLabel, PatchPolicyRules.MaxRebootLabelLength);
        install.RestartNowLabel = Cut(notice.NowLabel, PatchPolicyRules.MaxRebootLabelLength);
        install.RestartServer = endpointClass == EndpointClass.Server;
        // The warning of a server (PATCHING.md section 17.8): only for a server, and never with postponing.
        install.RestartWarning = notice.Warning && install.RestartServer;
        if (install.RestartWarning)
        {
            install.RestartPostponeLimitSeconds = 0;
        }
    }

    private static string Cut(string value, int max) => SafeText.Cut(value, max);

    private async Task<SigningOutcome> SignInstallAsync(Infrastructure.Data.FleetoDbContext db, Job job, PatchDeployment deployment, Guid endpointId,
        string hostname, PatchInstallJob install, int timeoutSeconds, DateTime now, CancellationToken cancellationToken)
    {
        var endpoint = new { Id = endpointId, Hostname = hostname };
        var payload = new JobPayload
        {
            JobId = job.Id.ToString("D"),
            InstanceId = _keyRing.InstanceId.ToString("D"),
            EndpointId = endpoint.Id.ToString("D"),
            Type = Protocol.Agent.V1.JobType.PatchInstall,
            ValidUntil = Timestamp.FromDateTime(DateTime.SpecifyKind(job.ValidUntil, DateTimeKind.Utc)),
            IssuedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(now, DateTimeKind.Utc)),
            InitiatedBy = job.InitiatedByName,
            TimeoutSeconds = (uint)timeoutSeconds,
            MaxOutputBytes = (ulong)PatchRules.InstallMaxOutputBytes,
            RunAs = Protocol.Agent.V1.JobRunAs.Service,
            PatchInstall = install
        }.ToByteArray();

        job.Payload = payload;
        job.Signature = _keyRing.Sign(SignatureContexts.Job, payload);
        job.SigningKeyId = _keyRing.SigningKeyId;
        job.SignedAt = now;
        job.ScriptName = PatchRules.InstallJobName;
        job.TimeoutSeconds = timeoutSeconds;
        job.MaxOutputBytes = PatchRules.InstallMaxOutputBytes;
        job.State = JobState.Queued;
        await RecordRoundAsync(db, job, deployment, now, cancellationToken);

        // Never a package list in the audit log: the scope, the number of updates and the restart.
        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.JobSigned, "Job", job.Id.ToString(), job.ClientId, AuditActorType.System,
            "fleeto-signer", "fleeto-signer",
            new
            {
                endpoint.Hostname,
                EndpointId = endpoint.Id,
                Type = JobType.PatchInstall.ToString(),
                DeploymentId = deployment.Id,
                Scope = deployment.Scope.ToString(),
                Updates = install.Updates.Count,
                Allowed = install.Filter?.RestrictToIds == true ? install.Filter.AllowedIds.Count : (int?)null,
                install.FeatureUpdate,
                deployment.PatchPolicyId,
                Restart = install.Restart.ToString(),
                job.ValidUntil,
                InitiatedBy = job.InitiatedByName
            }), now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Signed the installation {JobId} of deployment {DeploymentId} for endpoint {EndpointId}", job.Id, deployment.Id, endpoint.Id);
        return SigningOutcome.Completed(null, new PendingNotification(NotificationChannels.Jobs, endpoint.Id.ToString()));
    }

    /// <summary>
    /// Signs the job that uninstalls the Action1 agent (0.6.0). The body is <see cref="Action1AgentRemoval"/> and has no
    /// input at all, so web can pick the endpoint but never what runs. Windows only, like the install; script approval
    /// does not apply, as there is no script to approve.
    /// </summary>
    private async Task<SigningOutcome> SignAgentRemovalAsync(Infrastructure.Data.FleetoDbContext db, Job job, Guid endpointId,
        string hostname, string osPlatform, DateTime now, CancellationToken cancellationToken)
    {
        if (!ScriptLanguages.RunsOn(ScriptLanguage.PowerShell, osPlatform))
        {
            return SigningOutcome.Refused(AgentRemovalPlatformReason);
        }

        var body = Action1AgentRemoval.Body();
        var sha256 = ScriptLanguages.Sha256(body);
        if (!SecureCompare.HexEquals(sha256, job.ScriptSha256))
        {
            return SigningOutcome.Refused(AgentRemovalChangedReason);
        }

        return await SignComposedAsync(db, job, endpointId, hostname, Action1AgentRemoval.JobName, body, sha256, Action1AgentRemoval.TimeoutSeconds,
            Action1AgentRemoval.MaxOutputBytes, null, now, cancellationToken);
    }

    /// <summary>Signs a job whose PowerShell body the signer composed itself, runs it as the service, and audits it.</summary>
    private async Task<SigningOutcome> SignComposedAsync(Infrastructure.Data.FleetoDbContext db, Job job, Guid endpointId, string hostname,
        string name, string body, string sha256, int timeoutSeconds, long maxOutputBytes, string? installerHost, DateTime now,
        CancellationToken cancellationToken)
    {
        var payload = new JobPayload
        {
            JobId = job.Id.ToString("D"),
            InstanceId = _keyRing.InstanceId.ToString("D"),
            EndpointId = endpointId.ToString("D"),
            Type = Protocol.Agent.V1.JobType.Script,
            ValidUntil = Timestamp.FromDateTime(DateTime.SpecifyKind(job.ValidUntil, DateTimeKind.Utc)),
            IssuedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(now, DateTimeKind.Utc)),
            InitiatedBy = job.InitiatedByName,
            TimeoutSeconds = (uint)timeoutSeconds,
            MaxOutputBytes = (ulong)maxOutputBytes,
            RunAs = Protocol.Agent.V1.JobRunAs.Service,
            RunAsUserId = string.Empty,
            Script = new ScriptJob
            {
                Language = AgentConfigBuilder.ToProto(ScriptLanguage.PowerShell),
                Name = name,
                Version = 1,
                Body = body,
                Sha256 = sha256
            }
        }.ToByteArray();

        job.Payload = payload;
        job.Signature = _keyRing.Sign(SignatureContexts.Job, payload);
        job.SigningKeyId = _keyRing.SigningKeyId;
        job.SignedAt = now;
        // Language and the body hash are part of what was requested and cannot change any more (TR_Jobs_Binding).
        job.ScriptName = name;
        job.TimeoutSeconds = timeoutSeconds;
        job.MaxOutputBytes = maxOutputBytes;
        job.State = JobState.Queued;

        await SignerAudit.WriteAsync(db, new AuditRecord(AuditActions.JobSigned, "Job", job.Id.ToString(), job.ClientId, AuditActorType.System,
            "fleeto-signer", "fleeto-signer",
            new
            {
                Hostname = hostname,
                EndpointId = endpointId,
                job.ScriptName,
                job.ScriptSha256,
                job.ValidUntil,
                InitiatedBy = job.InitiatedByName,
                InstallerHost = installerHost
            }), now, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Signed the job {Name} {JobId} for endpoint {EndpointId}", name, job.Id, endpointId);
        return SigningOutcome.Completed(null, new PendingNotification(NotificationChannels.Jobs, endpointId.ToString()));
    }

    /// <summary>Marks the job refused with the signer's reason, after the handler's own writes were rolled back.</summary>
    public async Task<IReadOnlyList<PendingNotification>> OnRefusedAsync(SigningContext context, string reason, CancellationToken cancellationToken)
    {
        if (context.Request.SubjectId is not { } jobId)
        {
            return [];
        }

        var reasonText = SafeText.Cut(reason, 500);
        var endpointIds = await context.Db.Jobs.IgnoreQueryFilters()
            .Where(j => j.Id == jobId && j.ClientId == context.Request.ClientId && j.State == JobState.PendingSignature)
            .Select(j => j.EndpointId)
            .ToListAsync(cancellationToken);
        await context.Db.Jobs.IgnoreQueryFilters()
            .Where(j => j.Id == jobId && j.ClientId == context.Request.ClientId && j.State == JobState.PendingSignature)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.State, JobState.Refused)
                .SetProperty(j => j.RefusalReason, reasonText)
                .SetProperty(j => j.CompletedAt, context.Now), cancellationToken);
        return endpointIds.Select(id => new PendingNotification(NotificationChannels.Jobs, id.ToString())).ToList();
    }

    /// <summary>The permission the initiator of a job of this type must still hold (0.6.0).</summary>
    internal static string PermissionFor(JobType type) => type switch
    {
        JobType.Action1Agent => Permissions.Action1AgentInstall,
        JobType.Action1AgentRemoval => Permissions.Action1AgentRemove,
        JobType.Restart => Permissions.EndpointsRestart,
        JobType.PatchInstall => Permissions.PatchesDeploy,
        JobType.RecoverAgent or JobType.RecoverWatchdog => Permissions.EndpointsRecover,
        _ => Permissions.ScriptsRun
    };
}
