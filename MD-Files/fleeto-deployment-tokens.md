# Fleeto – Deployment tokens with endpoint approval (Intune / Autopilot)

> Status: **decided 2026-11-30** (section 9), built in `v0.9.0-alpha.15`. The flow is summarised in `ARCHITECTURE.md` §4
> (Deployment tokens and approval) and the decision in `CLAUDE.md` (Security requirements).

---

## 1. Problem

New Windows devices are rolled out with **Microsoft Intune and Windows Autopilot**. The Fleeto agent should be installed
automatically as a Win32 app during or right after Autopilot.

Before this change that was not workable:

- An enrollment token lived **at most 30 days** (`EnrollmentService.Lifetimes`: 1 hour, 1 day, 7 days, 30 days).
- The token is baked into the Intune package, so the package would have to be rebuilt and uploaded again **every month**.
- A valid token gave a full agent certificate at once: there was **no approval step**. A token that lasts and can be used many
  times, without approval, would be a standing credential that anyone who reads it can use to add machines to a client.

## 2. Goal

- Build the Intune package **once per site** and never touch it again while the token is not revoked (one exception: section 4, Format).
- Every endpoint that enrolls with such a token **waits for approval** and can do nothing privileged until a user with the right
  permission approves it in Fleeto.
- A leaked token can at most add entries to the list of waiting endpoints. The technician rejects them and revokes the token.

## 3. Non-goals

- **No automatic approval and no check against a tenant, now or later** (decided 2026-11-30): Fleeto is not connected to the
  Microsoft tenants of the clients and is not meant to be. Every endpoint from a deployment token is approved by a person.
  Enrollment through the Entra device identity is out for the same reason.
- Matching a re-imaged device to its old endpoint ("enroll again") automatically.

## 4. Token: the kind "Deployment"

`EnrollmentToken` has:

| Column | Type | Meaning |
|---|---|---|
| `Kind` | `EnrollmentTokenKind` { `Standard`, `Deployment` }, stored by name | Default `Standard`: the behaviour of every token before. |
| `ExpiresAt` | nullable | Null only for a deployment token without expiry. A standard token keeps its required lifetime. |
| `PublicKey` | bytes? | The key the token signs with (second format, `fet2_`); null for a token of the first format. |
| `MaxPending` | int? | Deployment tokens only: how many endpoints from the token may wait at the same time (default 25, 1 to 500). Null for a standard token. |

The check constraint `CK_EnrollmentTokens_Kind` holds the rules: a standard token has an expiry and no `MaxPending`; a deployment
token has no `MaxUses`, is never bound to an endpoint (enroll again stays standard and single-use) and has a `MaxPending` of 1 to 500.

- A deployment token never expires by default; "In 1 year" can be chosen instead (`EndpointApprovalRules.DeploymentLifetime`).
- `IsUsable(now)`: not revoked, not expired (`ExpiresAt` null or later than now), and `MaxUses` null or not reached. The gateway's
  pre-check (`EnrollmentTokenValidator`) reads a null expiry.
- Creating one needs Add endpoints (`endpoints.enroll`) and the whole site, like every token. **No fresh TOTP** (decided by the
  developer 2026-11-30).
- The token list of a site shows the kind, "Never" as expiry, and how many endpoints wait of `MaxPending`.
- Audit: `enrollment_token.created` holds `Kind`, `ExpiresAt`, `MaxUses` and `MaxPending`, never the token.
- **Format** (decided 2026-12-26): the agent never sends a token of the second format, it signs its request with it (`ARCHITECTURE.md` §4,
  Enrollment). A deployment token of the first format (`fet_`) works until 30 days after the update that brought the second. The token list
  marks it "Replace", and Instance health names the day: create a new token, rebuild the package once and revoke the old token.
- Retention deletes a revoked token after 30 days as before; a token without expiry that is not revoked is never deleted.

## 5. Endpoint: approval state

`Endpoint` has:

| Column | Type | Meaning |
|---|---|---|
| `ApprovalState` | `EndpointApprovalState` { `Approved`, `Pending` }, stored by name | Default `Approved`: every existing endpoint and every enrollment with a standard token. |
| `EnrolledWithTokenId` | Guid? | The deployment token it enrolled with, for `MaxPending` and for rejecting what waits from a revoked token. No foreign key. |
| `ApprovedAt`, `ApprovedByUserId`, `ApprovedByName` | nullable | Set on approval. |
| `ApprovalNotifiedAt` | DateTime? | When the workers told the notification channels that it waits. |

A **rejected** endpoint is not kept: it is deleted with its certificates, so the gateway drops its connection and it can never
connect again (the gateway uses `AgentCertificates` as an allow list). The agent stays installed on the device.

## 6. Enrollment with a deployment token (signer)

`AgentEnrollmentHandler` checks the token, CSR and host name as for every token, then for a deployment token:

1. Counts the endpoints with `EnrolledWithTokenId = token` that wait, under the row lock of the token, and refuses at `MaxPending`
   ("Too many endpoints are waiting for approval for this deployment token. Approve or reject them in Fleeto first."). The gateway
   gives the same answer before it stores a request (0.9.1), and takes at most 120 enrollments a minute with one token.
2. Creates the endpoint agent-only with `ApprovalState = Pending` and `EnrolledWithTokenId`.
3. Issues the agent certificate and signs the first configuration as for every endpoint: the agent connects, reports its inventory
   and can be identified.
4. Audits `endpoint.enrolled_pending_approval` (with the token id, never the token) and `certificate.issued`.

## 7. What a waiting endpoint can and cannot do

A waiting endpoint is **agent-only**, and agent-only already refuses every job, policy, check, patch scan and remote session at
web, fleeto-signer, the gateway and the agent, with tests. So no new check in every handler was needed; what keeps it agent-only:

| Where | Rule |
|---|---|
| Database | `CK_Endpoints_PendingAgentOnly`: a waiting endpoint is agent-only, whatever writes the row. |
| Database | Trigger `TR_Endpoints_Approval` (`EndpointApprovalSql`): only fleeto-signer creates a waiting endpoint, only web approves one, nobody makes an approved endpoint wait again, and the workers delete only waiting endpoints (they got `DELETE` on `Endpoints` for the automatic rejection). |
| `EndpointTierService` | Refuses the switch to managed while an endpoint waits ("Approve it first; it can be switched to managed in the same step."). |
| fleeto-signer | `JobHandler`, `RemoteSessionTokenHandler` and `AgentConfigSigner` refuse a waiting endpoint once more, after the tier check. |

Allowed: the mTLS connection, online state, inventory (host name, serial number, model, operating system, signed-in user),
certificate renewal and agent updates.

## 8. Approve and reject (web)

- New permission **Approve endpoints** (`endpoints.approve`), admins and technicians by default, separate from Add endpoints so
  somebody can roll out without approving their own devices. It needs the whole site of every endpoint. No fresh TOTP.
- Page **Waiting for approval** (`/clients/approvals`): host name and operating system, client and site, serial number,
  manufacturer and model, signed-in user, public address, token, enrolled; online state; bulk select. Linked from a banner above
  the endpoint list, the Summary tab of a waiting endpoint, the dashboard tile and the notifications. In the endpoint list a waiting
  endpoint has the chip "Waiting for approval".
- **Approve**: all or none, `endpoint.approved` with host name and serial number. In the same step, optionally: another site of the
  same client (needs Move endpoints and both sites as a whole) and managed (needs Switch the license tier and a free license). A
  move or switch that fails leaves the endpoints approved and says why.
- **Reject**: deletes each endpoint that still waits with its certificates; `endpoint.rejected` keeps host name, serial number,
  manufacturer, model, site, token and public address.
- **Revoking a deployment token** with endpoints that wait rejects them too, when the user may approve.
- Code: `EndpointApprovalService` (Infrastructure, used by web and the workers) and `PendingEndpointService` (web).

## 9. Agent: the token from a file

Intune writes the **install command line** of a Win32 app to `IntuneManagementExtension.log` on the device, so a token that lasts
must not be on the command line.

- `fleeto-agent install --token-file <path>` reads the token from a file; `--token` and `--token-file` together are refused.
- The file holds the token and nothing else: white space, a UTF-8 byte order mark and UTF-16 (what `Out-File` writes in Windows
  PowerShell 5.1) are accepted, at most 4 KB, validated like `--token`. Errors never show the content.
- The agent only reads the file; it never changes or removes it (decided while building: deleting a file an installer named is a
  risk of its own, and Intune removes its content cache itself).

## 10. Housekeeping and notifications

- The workers (`EndpointApprovalLoop`, every minute) reject an endpoint that waited **14 days** (`EndpointApprovalRules.AutoRejectAfter`),
  audited as `endpoint.rejected` with the system as actor.
- A notification channel can choose "Also send endpoints that wait for approval" (`PendingApprovals`). The same loop tells it about
  the endpoints that started waiting since the last pass, of the clients it routes, in one message per channel (email, Slack, Teams,
  or the generic webhook event `endpoint.pending_approval`), at most 30 listed.
- The dashboard tile **Waiting for approval** (`endpoints.pending-approval`, permission Approve endpoints) is on the default
  dashboard and hidden while nothing waits.

## 11. How it is used with Intune

1. Fleeto → the site → **Add endpoint** → kind **Deployment (Intune, Autopilot)** → name, expiry (Never or In 1 year), how many
   may wait at once → **Create token**.
2. The dialog shows, once: the token for `token.txt`, the script `install.ps1` and the settings of the Win32 app. In one folder:
   - `token.txt`: the deployment token and nothing else.
   - `install.ps1`: downloads the agent from the instance for the architecture of Windows (Intune runs 32-bit PowerShell, so the
     script reads `PROCESSOR_ARCHITEW6432`), runs `fleeto-agent.exe install --server <agents host>:<port> --token-file
     (Join-Path $PSScriptRoot 'token.txt') --ca-fingerprint <fingerprint>` and ends with the exit code of the agent. It downloads to
     a new folder below Program Files that only administrators can open, checks the agent with the install key before it starts it
     (`ARCHITECTURE.md` §4, The first program is checked; without an install key in the build the dialog says that it does not), and
     removes the folder afterwards. A package made with 0.9.1 or older keeps working, but downloads to
     the temp folder, which every user of the device can write: rebuild it with the new script.
     A package that checks the agent holds the install key, so it has to be built again when Steaan replaces that key.
   - `IntuneWinAppUtil.exe -c .\source -s install.ps1 -o .\output -q`
3. Intune → Win32 app:
   - Install command: `powershell.exe -NoProfile -ExecutionPolicy Bypass -File install.ps1`
   - Install behavior: **System**
   - Detection rule: file `C:\Program Files\Fleeto\Agent\fleeto-agent.exe` exists
   - Assignment: required, for example to the group of the Autopilot devices
4. A new device appears under **Waiting for approval** → check serial number and model → **Approve** (optionally to another site
   and managed) or **Reject**.
   When a device reports that the list of programs is not signed by Fleeto, do not bypass the check: the web address served something else.
5. Rotation: create a new deployment token, rebuild the package once, upload it, then revoke the old token.

## 12. Security considerations

- The token is still a secret on the device during installation (in the Intune content cache). Accepted: its power is limited to
  creating waiting endpoints, capped by `MaxPending`, visible, rejected after 14 days, and revocable.
- `install.ps1` runs as SYSTEM and starts a program from the web address of the instance for as long as the package exists. With the install
  key it starts only the agent of a release Steaan signed; an older signed release is not refused.
- No shared API keys across agents: every agent still gets its own certificate; the token only starts a waiting identity.
- Approval is a privileged action: a permission of its own, the whole site, and an audit entry. No fresh TOTP (decided by the
  developer): somebody who takes over a technician's session can approve an endpoint of their own and switch it to managed, which
  is no more than that session could do with an enrollment token and "Switch to managed" before.
- A waiting endpoint never receives anything signed that runs code: a check constraint, a trigger, the tier service and the signer
  prove it, not the UI.
- A waiting endpoint stays in the client of its token: only a move to another site of the same client is offered.

## 13. Tests

- Signer (`DeploymentEnrollmentTests`): a deployment token gives a waiting, agent-only endpoint bound to it and audits
  `endpoint.enrolled_pending_approval`; `MaxPending` is enforced and frees up after an approval; no expiry keeps working, one year
  stops, revoked is refused; a waiting endpoint cannot be made managed (check constraint) and its job is refused.
- Infrastructure (`EndpointApprovalTests`): approving is all or none and leaves the endpoint agent-only; rejecting deletes it with
  its certificates and keeps what identifies it; the workers reject only what waited too long; the tier switch is refused; the
  trigger per database role.
- Web (`DeploymentTokenTests`): the Intune package reads the token from a file and holds no token; creating a deployment token;
  listing and approving only with the permission and the whole site, never into another client; revoking a token rejects what waits.
- Web (`InstallScriptTests`): the real script in Windows PowerShell with valid, changed, unsigned and foreign releases; only the agent of the
  signed list starts, and the exit code of the agent is the one Intune gets.
- Workers (`EndpointApprovalLoopTests`): every waiting endpoint is announced once to the channels that chose it and route its client.
- Agent (`tokenfile_test.go`): `--token-file` with plain text, a byte order mark and UTF-16; refusals without the content.
- Updated: the default dashboard keeps its tiles plus Waiting for approval; the gateway may change none of the new endpoint columns.

## 14. Decisions (developer, 2026-11-30)

1. **Version**: built as the next alpha of 0.9.0 (`v0.9.0-alpha.15`), not a separate version.
2. **Permission**: a new permission Approve endpoints (`endpoints.approve`), admin and technician by default, separate from Add endpoints.
3. **Expiry**: a deployment token never expires by default; "1 year" can be chosen instead.
4. **Approval step**: the approver can switch the endpoint to managed and move it to another site of the **same client** in the same
   step. The token already belongs to one site, which is where waiting endpoints land, so there is no separate "default site".
   Deleting that site deletes its tokens and its endpoints, waiting ones included.
5. **Notification**: a dashboard tile plus a notification to the notification channels that choose it, like instance health.
6. **No Entra tenant id on `Client`, no automatic approval**: Fleeto is not connected to the clients' tenants and is not meant to be.
7. **No fresh TOTP** for creating a deployment token or for approving or rejecting.
8. `MaxPending` default 25 (1 to 500), automatic rejection after 14 days.
