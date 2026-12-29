// Agent protocol v1 between the Fleeto agent and fleeto-gateway.
//
// Transport:
//   CA:         HTTPS GET https://<agent host>/v1/ca returns the instance CA certificates as a PEM bundle. The agent
//               fetches it without sending anything secret, picks the CA whose SHA-256 (of the DER) equals the
//               fingerprint from the install command, and refuses to continue if none matches. (TLS stacks do not send
//               a self-signed root in the handshake, so the CA cannot be taken from the chain.)
//   Enrollment: HTTPS POST https://<agent host>/v1/enroll, body EnrollRequest, Content-Type application/x-protobuf,
//               over a connection verified normally against that CA as the only root, for the agent host name.
//               200 with EnrollResponse, or a problem+json error (400 invalid, 401 token refused, 429, 503 retry).
//   Recovery:   HTTPS POST https://<agent host>/v1/recover with the expired agent client certificate (mTLS), body
//               RecoverRequest (0.2.0). Only for a certificate that expired at most 365 days ago and was never revoked;
//               200 with RecoverResponse, or a problem+json error (401 refused, 429, 503 retry). /v1/connect answers 401
//               with the header "Fleeto-Certificate: expired" when such a certificate tries to open a session.
//   Release:    HTTPS GET https://<agent host>/v1/releases/<version>/<file> with an agent or watchdog client certificate (mTLS,
//               0.2.1): one agent binary named in the release manifest of UpdateOffer. 200 application/octet-stream, 404 when
//               the file is not part of the current release, 503 with Retry-After when too many downloads run at once.
//   Session:    WebSocket wss://<agent host>/v1/connect with the agent client certificate (mTLS).
//               Every binary WebSocket message is exactly one AgentMessage (agent to server) or ServerMessage
//               (server to agent). The WebSocket frame is the length prefix. Maximum message size 4 MiB.
//
// Signatures (ed25519, instance signing key) cover "fleeto-agent-config-v1" || 0x00 || payload, where payload
// is the exact serialized bytes carried in SignedConfig.payload. The agent never re-serializes before verifying.
// Jobs (0.2.0) use the context "fleeto-job-v1" the same way over SignedJob.payload.
//
// Watchdog (0.2.1): the second service on an endpoint connects to the same /v1/connect with its own certificate (role watchdog,
// issued through WatchdogCertificateRequest over the agent session). A watchdog session only exchanges Hello, HelloAck, Heartbeat,
// Ping, Pong, certificate renewal, UpdateOffer, UpdateStatus, remote background sessions (0.3.0), the jobs of one type (0.9.0, below)
// and Disconnect; the gateway ignores anything else it sends and never sends it configurations, other jobs, check run or inventory
// requests.
//
// Recover (0.9.0): a job of JOB_TYPE_RECOVER_AGENT restarts the agent and is delivered only over the watchdog session; it is the only
// job the watchdog accepts. A job of JOB_TYPE_RECOVER_WATCHDOG restarts the watchdog and is delivered over the agent session like every
// other job; the agent refuses JOB_TYPE_RECOVER_AGENT. The watchdog verifies, runs once and reports its job like the agent does
// (JobStarted, JobOutput, JobCompletion, each until JobAck), and the gateway accepts those messages over the watchdog session only for a
// job of that type.
//
// Remote sessions (0.3.0, ARCHITECTURE.md §4 Remote session): the gateway sends RemoteSessionOffer over the session of the service that
// serves the session (the watchdog for remote background). The service verifies the token (context "fleeto-remote-session-v1"), then
// opens WebSocket wss://<agent host>/v1/relay/<participant id> with its client certificate (mTLS) and sends RelayEndpointHello as the
// first binary message. After it, every binary message on the relay is one AES-256-GCM frame between browser and endpoint that the
// gateway passes on unread. A refused offer is answered with RemoteSessionRefused over the control session instead.
//
// Updates (0.2.1): UpdateOffer carries the release manifest of the instance with its Steaan release signature (ed25519 over the
// exact manifest bytes, without a context prefix, the same signature install.sh verifies). The receiver verifies it against the
// release public keys compiled into its binary, installs only binaries named in it with the listed SHA-256 and size, and never
// a version lower than or equal to the installed one. The agent installs and updates the watchdog; the watchdog updates the agent.
//
// Uninstall (0.6.0): when an endpoint is deleted with "Also uninstall the Fleeto agent", fleeto-signer signs an UninstallCommand
// (context "fleeto-uninstall-v1") and the gateway keeps the certificates of the deleted endpoint for 30 days for this one purpose. A
// live session is closed with DISCONNECT_CODE_RECONNECT; when the agent or the watchdog connects with such a certificate, the gateway
// accepts the session, answers Hello with SignedUninstall and nothing else, waits for UninstallAccepted and closes it with
// DISCONNECT_CODE_REVOKED. The receiver verifies the signature against the pinned instance signing key, the instance and endpoint
// ids and valid_until, answers UninstallAccepted and removes both services, their keys and files, as 'fleeto-agent uninstall' does.
// It does so on agent-only endpoints too: it can only remove Fleeto, never run anything else.

// Code generated by protoc-gen-go. DO NOT EDIT.
// versions:
// 	protoc-gen-go v1.36.12
// 	protoc        v7.35.1
// source: agent.proto

package agentv1

import (
	protoreflect "google.golang.org/protobuf/reflect/protoreflect"
	protoimpl "google.golang.org/protobuf/runtime/protoimpl"
	timestamppb "google.golang.org/protobuf/types/known/timestamppb"
	reflect "reflect"
	sync "sync"
	unsafe "unsafe"
)

const (
	// Verify that this generated code is sufficiently up-to-date.
	_ = protoimpl.EnforceVersion(20 - protoimpl.MinVersion)
	// Verify that runtime/protoimpl is sufficiently up-to-date.
	_ = protoimpl.EnforceVersion(protoimpl.MaxVersion - 20)
)

// The two Fleeto services on an endpoint (0.2.1).
type Component int32

const (
	Component_COMPONENT_UNSPECIFIED Component = 0
	Component_COMPONENT_AGENT       Component = 1
	Component_COMPONENT_WATCHDOG    Component = 2
)

// Enum value maps for Component.
var (
	Component_name = map[int32]string{
		0: "COMPONENT_UNSPECIFIED",
		1: "COMPONENT_AGENT",
		2: "COMPONENT_WATCHDOG",
	}
	Component_value = map[string]int32{
		"COMPONENT_UNSPECIFIED": 0,
		"COMPONENT_AGENT":       1,
		"COMPONENT_WATCHDOG":    2,
	}
)

func (x Component) Enum() *Component {
	p := new(Component)
	*p = x
	return p
}

func (x Component) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (Component) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[0].Descriptor()
}

func (Component) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[0]
}

func (x Component) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use Component.Descriptor instead.
func (Component) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{0}
}

type ServiceState int32

const (
	ServiceState_SERVICE_STATE_UNSPECIFIED ServiceState = 0
	ServiceState_SERVICE_STATE_RUNNING     ServiceState = 1
	ServiceState_SERVICE_STATE_STOPPED     ServiceState = 2
	ServiceState_SERVICE_STATE_STARTING    ServiceState = 3
	ServiceState_SERVICE_STATE_STOPPING    ServiceState = 4
	// Start type disabled by an administrator on the endpoint: never started by the other service.
	ServiceState_SERVICE_STATE_DISABLED      ServiceState = 5
	ServiceState_SERVICE_STATE_NOT_INSTALLED ServiceState = 6
)

// Enum value maps for ServiceState.
var (
	ServiceState_name = map[int32]string{
		0: "SERVICE_STATE_UNSPECIFIED",
		1: "SERVICE_STATE_RUNNING",
		2: "SERVICE_STATE_STOPPED",
		3: "SERVICE_STATE_STARTING",
		4: "SERVICE_STATE_STOPPING",
		5: "SERVICE_STATE_DISABLED",
		6: "SERVICE_STATE_NOT_INSTALLED",
	}
	ServiceState_value = map[string]int32{
		"SERVICE_STATE_UNSPECIFIED":   0,
		"SERVICE_STATE_RUNNING":       1,
		"SERVICE_STATE_STOPPED":       2,
		"SERVICE_STATE_STARTING":      3,
		"SERVICE_STATE_STOPPING":      4,
		"SERVICE_STATE_DISABLED":      5,
		"SERVICE_STATE_NOT_INSTALLED": 6,
	}
)

func (x ServiceState) Enum() *ServiceState {
	p := new(ServiceState)
	*p = x
	return p
}

func (x ServiceState) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (ServiceState) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[1].Descriptor()
}

func (ServiceState) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[1]
}

func (x ServiceState) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use ServiceState.Descriptor instead.
func (ServiceState) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{1}
}

type StorageScanMethod int32

const (
	StorageScanMethod_STORAGE_SCAN_METHOD_UNSPECIFIED StorageScanMethod = 0
	// NTFS master file table read from the raw volume.
	StorageScanMethod_STORAGE_SCAN_METHOD_MFT StorageScanMethod = 1
	// Directory walk.
	StorageScanMethod_STORAGE_SCAN_METHOD_WALK StorageScanMethod = 2
)

// Enum value maps for StorageScanMethod.
var (
	StorageScanMethod_name = map[int32]string{
		0: "STORAGE_SCAN_METHOD_UNSPECIFIED",
		1: "STORAGE_SCAN_METHOD_MFT",
		2: "STORAGE_SCAN_METHOD_WALK",
	}
	StorageScanMethod_value = map[string]int32{
		"STORAGE_SCAN_METHOD_UNSPECIFIED": 0,
		"STORAGE_SCAN_METHOD_MFT":         1,
		"STORAGE_SCAN_METHOD_WALK":        2,
	}
)

func (x StorageScanMethod) Enum() *StorageScanMethod {
	p := new(StorageScanMethod)
	*p = x
	return p
}

func (x StorageScanMethod) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (StorageScanMethod) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[2].Descriptor()
}

func (StorageScanMethod) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[2]
}

func (x StorageScanMethod) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use StorageScanMethod.Descriptor instead.
func (StorageScanMethod) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{2}
}

type PatchScanState int32

const (
	PatchScanState_PATCH_SCAN_STATE_UNSPECIFIED PatchScanState = 0
	// No scan runs.
	PatchScanState_PATCH_SCAN_STATE_IDLE    PatchScanState = 1
	PatchScanState_PATCH_SCAN_STATE_RUNNING PatchScanState = 2
	// The last request started no scan, or its scan was stopped for an installation.
	PatchScanState_PATCH_SCAN_STATE_REFUSED PatchScanState = 3
)

// Enum value maps for PatchScanState.
var (
	PatchScanState_name = map[int32]string{
		0: "PATCH_SCAN_STATE_UNSPECIFIED",
		1: "PATCH_SCAN_STATE_IDLE",
		2: "PATCH_SCAN_STATE_RUNNING",
		3: "PATCH_SCAN_STATE_REFUSED",
	}
	PatchScanState_value = map[string]int32{
		"PATCH_SCAN_STATE_UNSPECIFIED": 0,
		"PATCH_SCAN_STATE_IDLE":        1,
		"PATCH_SCAN_STATE_RUNNING":     2,
		"PATCH_SCAN_STATE_REFUSED":     3,
	}
)

func (x PatchScanState) Enum() *PatchScanState {
	p := new(PatchScanState)
	*p = x
	return p
}

func (x PatchScanState) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (PatchScanState) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[3].Descriptor()
}

func (PatchScanState) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[3]
}

func (x PatchScanState) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use PatchScanState.Descriptor instead.
func (PatchScanState) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{3}
}

type PatchScanReason int32

const (
	PatchScanReason_PATCH_SCAN_REASON_UNSPECIFIED PatchScanReason = 0
	PatchScanReason_PATCH_SCAN_REASON_NOT_MANAGED PatchScanReason = 1
	// The configuration has no patch scan interval.
	PatchScanReason_PATCH_SCAN_REASON_NOT_ON PatchScanReason = 2
	// A scan started less than 15 minutes ago.
	PatchScanReason_PATCH_SCAN_REASON_TOO_SOON PatchScanReason = 3
	// An installation of updates runs; a scan follows it.
	PatchScanReason_PATCH_SCAN_REASON_INSTALLING PatchScanReason = 4
	// The agent or the endpoint stopped during a scan; the agent repeats it once, within 15 minutes of its start.
	PatchScanReason_PATCH_SCAN_REASON_INTERRUPTED PatchScanReason = 5
)

// Enum value maps for PatchScanReason.
var (
	PatchScanReason_name = map[int32]string{
		0: "PATCH_SCAN_REASON_UNSPECIFIED",
		1: "PATCH_SCAN_REASON_NOT_MANAGED",
		2: "PATCH_SCAN_REASON_NOT_ON",
		3: "PATCH_SCAN_REASON_TOO_SOON",
		4: "PATCH_SCAN_REASON_INSTALLING",
		5: "PATCH_SCAN_REASON_INTERRUPTED",
	}
	PatchScanReason_value = map[string]int32{
		"PATCH_SCAN_REASON_UNSPECIFIED": 0,
		"PATCH_SCAN_REASON_NOT_MANAGED": 1,
		"PATCH_SCAN_REASON_NOT_ON":      2,
		"PATCH_SCAN_REASON_TOO_SOON":    3,
		"PATCH_SCAN_REASON_INSTALLING":  4,
		"PATCH_SCAN_REASON_INTERRUPTED": 5,
	}
)

func (x PatchScanReason) Enum() *PatchScanReason {
	p := new(PatchScanReason)
	*p = x
	return p
}

func (x PatchScanReason) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (PatchScanReason) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[4].Descriptor()
}

func (PatchScanReason) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[4]
}

func (x PatchScanReason) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use PatchScanReason.Descriptor instead.
func (PatchScanReason) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{4}
}

type Tier int32

const (
	Tier_TIER_UNSPECIFIED Tier = 0
	Tier_TIER_AGENT_ONLY  Tier = 1
	Tier_TIER_MANAGED     Tier = 2
)

// Enum value maps for Tier.
var (
	Tier_name = map[int32]string{
		0: "TIER_UNSPECIFIED",
		1: "TIER_AGENT_ONLY",
		2: "TIER_MANAGED",
	}
	Tier_value = map[string]int32{
		"TIER_UNSPECIFIED": 0,
		"TIER_AGENT_ONLY":  1,
		"TIER_MANAGED":     2,
	}
)

func (x Tier) Enum() *Tier {
	p := new(Tier)
	*p = x
	return p
}

func (x Tier) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (Tier) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[5].Descriptor()
}

func (Tier) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[5]
}

func (x Tier) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use Tier.Descriptor instead.
func (Tier) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{5}
}

type CheckType int32

const (
	CheckType_CHECK_TYPE_UNSPECIFIED CheckType = 0
	// value: average CPU usage in percent over the sample window.
	CheckType_CHECK_TYPE_CPU_USAGE CheckType = 1
	// value: physical memory in use, in percent.
	CheckType_CHECK_TYPE_MEMORY_USAGE CheckType = 2
	// value: free space in percent. One result per drive, target = drive.
	CheckType_CHECK_TYPE_DISK_FREE CheckType = 3
	// value: 1 running, 0 not running. target = service name. error when the service does not exist.
	CheckType_CHECK_TYPE_SERVICE_RUNNING CheckType = 4
	// value: days since boot, with decimals.
	CheckType_CHECK_TYPE_UPTIME CheckType = 5
	// value: average round-trip time in milliseconds; -1 when no echo reply arrived. target = host.
	CheckType_CHECK_TYPE_PING CheckType = 6
	// value: milliseconds to open the connection; -1 when it failed. target = host:port.
	CheckType_CHECK_TYPE_TCP_PORT CheckType = 7
	// value: response time in milliseconds; -1 when the request failed, the status was unexpected or the text was missing
	// (detail says why). For an https URL a second result with target "certificate": days until the leaf certificate
	// expires (negative when expired).
	CheckType_CHECK_TYPE_HTTP CheckType = 8
	// value: number of running processes with the name (case-insensitive, with or without .exe).
	CheckType_CHECK_TYPE_PROCESS_RUNNING CheckType = 9
	// value: 1 when no restart is pending, 0 when one is (detail lists the reasons).
	CheckType_CHECK_TYPE_PENDING_REBOOT CheckType = 10
	// exists/missing: 1 when the condition holds, 0 otherwise; size: megabytes (a folder counts every file in it);
	// age: hours since the last change (for a folder, of its newest file). target = path.
	CheckType_CHECK_TYPE_FILE CheckType = 11
	// value: days until the certificate expires, negative when expired. One result per certificate, target = its subject
	// common name and short thumbprint. A certificate replaced by a newer one with the same subject is left out.
	CheckType_CHECK_TYPE_CERTIFICATE_EXPIRY CheckType = 12
	// Windows only. value: number of matching events within the window. Messages are never sent (they may hold personal data).
	CheckType_CHECK_TYPE_EVENT_LOG CheckType = 13
	// Windows only. value: 1 when the protection is on (antivirus: on and up to date), 0 otherwise. target = product or
	// firewall profile.
	CheckType_CHECK_TYPE_SECURITY_CENTER CheckType = 14
	// value: the exit code of the script (0 OK, 1 warning, other critical, judged by the server). detail: the first line of output.
	// error when the script timed out, could not start or is unavailable (0.2.0).
	CheckType_CHECK_TYPE_SCRIPT CheckType = 15
	// Linux only (0.8.0). value: 0 healthy, 1 rebuilding (recovery, resync or reshape), 2 degraded (inactive, a member failed or missing).
	// One result per md array of /proc/mdstat, target = array; with "*" on Synology DSM not md0 and md1 (a slot per bay). detail: level,
	// working and total disks, progress.
	CheckType_CHECK_TYPE_RAID_STATE CheckType = 16
	// Linux only (0.8.0). value: 0 healthy, 1 warning (reallocated, pending or uncorrectable sectors, NVMe media errors), 2 failing
	// (SMART FAILED, an attribute failing now, an NVMe critical warning). One result per disk, read with smartctl; a disk in standby is
	// not woken and gets no result. target = disk.
	CheckType_CHECK_TYPE_DISK_HEALTH CheckType = 17
	// Linux only (0.8.0). value: the temperature of the disk in °C from SMART. One result per disk, as CHECK_TYPE_DISK_HEALTH.
	CheckType_CHECK_TYPE_DISK_TEMPERATURE CheckType = 18
	// Hyper-V and Proxmox VE hosts (0.9.0). value: 0 running, 1 paused or between two states, 2 not running. target = the parameter. A virtual
	// machine the host does not have, or whose state it does not know, is an error: it says nothing about the virtual machine.
	CheckType_CHECK_TYPE_VIRTUAL_MACHINE CheckType = 19
)

// Enum value maps for CheckType.
var (
	CheckType_name = map[int32]string{
		0:  "CHECK_TYPE_UNSPECIFIED",
		1:  "CHECK_TYPE_CPU_USAGE",
		2:  "CHECK_TYPE_MEMORY_USAGE",
		3:  "CHECK_TYPE_DISK_FREE",
		4:  "CHECK_TYPE_SERVICE_RUNNING",
		5:  "CHECK_TYPE_UPTIME",
		6:  "CHECK_TYPE_PING",
		7:  "CHECK_TYPE_TCP_PORT",
		8:  "CHECK_TYPE_HTTP",
		9:  "CHECK_TYPE_PROCESS_RUNNING",
		10: "CHECK_TYPE_PENDING_REBOOT",
		11: "CHECK_TYPE_FILE",
		12: "CHECK_TYPE_CERTIFICATE_EXPIRY",
		13: "CHECK_TYPE_EVENT_LOG",
		14: "CHECK_TYPE_SECURITY_CENTER",
		15: "CHECK_TYPE_SCRIPT",
		16: "CHECK_TYPE_RAID_STATE",
		17: "CHECK_TYPE_DISK_HEALTH",
		18: "CHECK_TYPE_DISK_TEMPERATURE",
		19: "CHECK_TYPE_VIRTUAL_MACHINE",
	}
	CheckType_value = map[string]int32{
		"CHECK_TYPE_UNSPECIFIED":        0,
		"CHECK_TYPE_CPU_USAGE":          1,
		"CHECK_TYPE_MEMORY_USAGE":       2,
		"CHECK_TYPE_DISK_FREE":          3,
		"CHECK_TYPE_SERVICE_RUNNING":    4,
		"CHECK_TYPE_UPTIME":             5,
		"CHECK_TYPE_PING":               6,
		"CHECK_TYPE_TCP_PORT":           7,
		"CHECK_TYPE_HTTP":               8,
		"CHECK_TYPE_PROCESS_RUNNING":    9,
		"CHECK_TYPE_PENDING_REBOOT":     10,
		"CHECK_TYPE_FILE":               11,
		"CHECK_TYPE_CERTIFICATE_EXPIRY": 12,
		"CHECK_TYPE_EVENT_LOG":          13,
		"CHECK_TYPE_SECURITY_CENTER":    14,
		"CHECK_TYPE_SCRIPT":             15,
		"CHECK_TYPE_RAID_STATE":         16,
		"CHECK_TYPE_DISK_HEALTH":        17,
		"CHECK_TYPE_DISK_TEMPERATURE":   18,
		"CHECK_TYPE_VIRTUAL_MACHINE":    19,
	}
)

func (x CheckType) Enum() *CheckType {
	p := new(CheckType)
	*p = x
	return p
}

func (x CheckType) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (CheckType) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[6].Descriptor()
}

func (CheckType) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[6]
}

func (x CheckType) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use CheckType.Descriptor instead.
func (CheckType) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{6}
}

type PatchInstallScope int32

const (
	PatchInstallScope_PATCH_INSTALL_SCOPE_UNSPECIFIED PatchInstallScope = 0
	PatchInstallScope_PATCH_INSTALL_SCOPE_ALL_MISSING PatchInstallScope = 1
	PatchInstallScope_PATCH_INSTALL_SCOPE_SPECIFIED   PatchInstallScope = 2
)

// Enum value maps for PatchInstallScope.
var (
	PatchInstallScope_name = map[int32]string{
		0: "PATCH_INSTALL_SCOPE_UNSPECIFIED",
		1: "PATCH_INSTALL_SCOPE_ALL_MISSING",
		2: "PATCH_INSTALL_SCOPE_SPECIFIED",
	}
	PatchInstallScope_value = map[string]int32{
		"PATCH_INSTALL_SCOPE_UNSPECIFIED": 0,
		"PATCH_INSTALL_SCOPE_ALL_MISSING": 1,
		"PATCH_INSTALL_SCOPE_SPECIFIED":   2,
	}
)

func (x PatchInstallScope) Enum() *PatchInstallScope {
	p := new(PatchInstallScope)
	*p = x
	return p
}

func (x PatchInstallScope) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (PatchInstallScope) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[7].Descriptor()
}

func (PatchInstallScope) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[7]
}

func (x PatchInstallScope) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use PatchInstallScope.Descriptor instead.
func (PatchInstallScope) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{7}
}

type PatchRestart int32

const (
	PatchRestart_PATCH_RESTART_UNSPECIFIED PatchRestart = 0
	// Never restart; the job ends with "restart required" when an update needs one.
	PatchRestart_PATCH_RESTART_NEVER PatchRestart = 1
	// Restart after the notice when an installed update needs it.
	PatchRestart_PATCH_RESTART_IF_REQUIRED PatchRestart = 2
)

// Enum value maps for PatchRestart.
var (
	PatchRestart_name = map[int32]string{
		0: "PATCH_RESTART_UNSPECIFIED",
		1: "PATCH_RESTART_NEVER",
		2: "PATCH_RESTART_IF_REQUIRED",
	}
	PatchRestart_value = map[string]int32{
		"PATCH_RESTART_UNSPECIFIED": 0,
		"PATCH_RESTART_NEVER":       1,
		"PATCH_RESTART_IF_REQUIRED": 2,
	}
)

func (x PatchRestart) Enum() *PatchRestart {
	p := new(PatchRestart)
	*p = x
	return p
}

func (x PatchRestart) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (PatchRestart) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[8].Descriptor()
}

func (PatchRestart) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[8]
}

func (x PatchRestart) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use PatchRestart.Descriptor instead.
func (PatchRestart) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{8}
}

type JobRunAs int32

const (
	// SYSTEM on Windows, root on Linux: the account the agent service itself runs as.
	JobRunAs_JOB_RUN_AS_UNSPECIFIED JobRunAs = 0
	JobRunAs_JOB_RUN_AS_SERVICE     JobRunAs = 1
	// The user of the active session. The job fails when nobody is signed in.
	JobRunAs_JOB_RUN_AS_LOGGED_ON_USER JobRunAs = 2
)

// Enum value maps for JobRunAs.
var (
	JobRunAs_name = map[int32]string{
		0: "JOB_RUN_AS_UNSPECIFIED",
		1: "JOB_RUN_AS_SERVICE",
		2: "JOB_RUN_AS_LOGGED_ON_USER",
	}
	JobRunAs_value = map[string]int32{
		"JOB_RUN_AS_UNSPECIFIED":    0,
		"JOB_RUN_AS_SERVICE":        1,
		"JOB_RUN_AS_LOGGED_ON_USER": 2,
	}
)

func (x JobRunAs) Enum() *JobRunAs {
	p := new(JobRunAs)
	*p = x
	return p
}

func (x JobRunAs) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (JobRunAs) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[9].Descriptor()
}

func (JobRunAs) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[9]
}

func (x JobRunAs) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use JobRunAs.Descriptor instead.
func (JobRunAs) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{9}
}

type JobType int32

const (
	JobType_JOB_TYPE_UNSPECIFIED JobType = 0
	JobType_JOB_TYPE_SCRIPT      JobType = 1
	JobType_JOB_TYPE_RESTART     JobType = 2
	// 0.9.0 step 3: PatchInstallJob.
	JobType_JOB_TYPE_PATCH_INSTALL JobType = 3
	// 0.9.0: the watchdog restarts the agent; delivered over the watchdog session only.
	JobType_JOB_TYPE_RECOVER_AGENT JobType = 4
	// 0.9.0: the agent restarts the watchdog.
	JobType_JOB_TYPE_RECOVER_WATCHDOG JobType = 5
)

// Enum value maps for JobType.
var (
	JobType_name = map[int32]string{
		0: "JOB_TYPE_UNSPECIFIED",
		1: "JOB_TYPE_SCRIPT",
		2: "JOB_TYPE_RESTART",
		3: "JOB_TYPE_PATCH_INSTALL",
		4: "JOB_TYPE_RECOVER_AGENT",
		5: "JOB_TYPE_RECOVER_WATCHDOG",
	}
	JobType_value = map[string]int32{
		"JOB_TYPE_UNSPECIFIED":      0,
		"JOB_TYPE_SCRIPT":           1,
		"JOB_TYPE_RESTART":          2,
		"JOB_TYPE_PATCH_INSTALL":    3,
		"JOB_TYPE_RECOVER_AGENT":    4,
		"JOB_TYPE_RECOVER_WATCHDOG": 5,
	}
)

func (x JobType) Enum() *JobType {
	p := new(JobType)
	*p = x
	return p
}

func (x JobType) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (JobType) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[10].Descriptor()
}

func (JobType) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[10]
}

func (x JobType) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use JobType.Descriptor instead.
func (JobType) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{10}
}

type ScriptLanguage int32

const (
	ScriptLanguage_SCRIPT_LANGUAGE_UNSPECIFIED ScriptLanguage = 0
	// Windows PowerShell.
	ScriptLanguage_SCRIPT_LANGUAGE_POWERSHELL ScriptLanguage = 1
	// cmd.exe batch file.
	ScriptLanguage_SCRIPT_LANGUAGE_BATCH ScriptLanguage = 2
	// /bin/sh.
	ScriptLanguage_SCRIPT_LANGUAGE_SHELL ScriptLanguage = 3
	// /bin/bash.
	ScriptLanguage_SCRIPT_LANGUAGE_BASH ScriptLanguage = 4
)

// Enum value maps for ScriptLanguage.
var (
	ScriptLanguage_name = map[int32]string{
		0: "SCRIPT_LANGUAGE_UNSPECIFIED",
		1: "SCRIPT_LANGUAGE_POWERSHELL",
		2: "SCRIPT_LANGUAGE_BATCH",
		3: "SCRIPT_LANGUAGE_SHELL",
		4: "SCRIPT_LANGUAGE_BASH",
	}
	ScriptLanguage_value = map[string]int32{
		"SCRIPT_LANGUAGE_UNSPECIFIED": 0,
		"SCRIPT_LANGUAGE_POWERSHELL":  1,
		"SCRIPT_LANGUAGE_BATCH":       2,
		"SCRIPT_LANGUAGE_SHELL":       3,
		"SCRIPT_LANGUAGE_BASH":        4,
	}
)

func (x ScriptLanguage) Enum() *ScriptLanguage {
	p := new(ScriptLanguage)
	*p = x
	return p
}

func (x ScriptLanguage) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (ScriptLanguage) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[11].Descriptor()
}

func (ScriptLanguage) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[11]
}

func (x ScriptLanguage) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use ScriptLanguage.Descriptor instead.
func (ScriptLanguage) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{11}
}

type JobStream int32

const (
	JobStream_JOB_STREAM_UNSPECIFIED JobStream = 0
	JobStream_JOB_STREAM_STDOUT      JobStream = 1
	JobStream_JOB_STREAM_STDERR      JobStream = 2
)

// Enum value maps for JobStream.
var (
	JobStream_name = map[int32]string{
		0: "JOB_STREAM_UNSPECIFIED",
		1: "JOB_STREAM_STDOUT",
		2: "JOB_STREAM_STDERR",
	}
	JobStream_value = map[string]int32{
		"JOB_STREAM_UNSPECIFIED": 0,
		"JOB_STREAM_STDOUT":      1,
		"JOB_STREAM_STDERR":      2,
	}
)

func (x JobStream) Enum() *JobStream {
	p := new(JobStream)
	*p = x
	return p
}

func (x JobStream) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (JobStream) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[12].Descriptor()
}

func (JobStream) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[12]
}

func (x JobStream) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use JobStream.Descriptor instead.
func (JobStream) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{12}
}

type JobResult int32

const (
	JobResult_JOB_RESULT_UNSPECIFIED JobResult = 0
	// The process exited; exit_code is set.
	JobResult_JOB_RESULT_EXITED JobResult = 1
	// Killed after timeout_seconds.
	JobResult_JOB_RESULT_TIMED_OUT JobResult = 2
	// Not run: signature, addressing, validity, tier or language refused. error says why.
	JobResult_JOB_RESULT_REFUSED JobResult = 3
	// The interpreter could not be started. error says why.
	JobResult_JOB_RESULT_FAILED_TO_START JobResult = 4
	// The agent stopped while the job ran; whether it finished is unknown. It is never run again.
	JobResult_JOB_RESULT_INTERRUPTED JobResult = 5
)

// Enum value maps for JobResult.
var (
	JobResult_name = map[int32]string{
		0: "JOB_RESULT_UNSPECIFIED",
		1: "JOB_RESULT_EXITED",
		2: "JOB_RESULT_TIMED_OUT",
		3: "JOB_RESULT_REFUSED",
		4: "JOB_RESULT_FAILED_TO_START",
		5: "JOB_RESULT_INTERRUPTED",
	}
	JobResult_value = map[string]int32{
		"JOB_RESULT_UNSPECIFIED":     0,
		"JOB_RESULT_EXITED":          1,
		"JOB_RESULT_TIMED_OUT":       2,
		"JOB_RESULT_REFUSED":         3,
		"JOB_RESULT_FAILED_TO_START": 4,
		"JOB_RESULT_INTERRUPTED":     5,
	}
)

func (x JobResult) Enum() *JobResult {
	p := new(JobResult)
	*p = x
	return p
}

func (x JobResult) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (JobResult) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[13].Descriptor()
}

func (JobResult) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[13]
}

func (x JobResult) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use JobResult.Descriptor instead.
func (JobResult) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{13}
}

// What interrupted an installation of updates, decided by the agent after it started again.
type JobInterruption int32

const (
	JobInterruption_JOB_INTERRUPTION_UNSPECIFIED JobInterruption = 0
	// Only the agent stopped, or the boot time is unknown: the package manager may have worked on.
	JobInterruption_JOB_INTERRUPTION_AGENT_STOPPED JobInterruption = 1
	// The endpoint started again after the installation began, so nothing of it runs any more.
	JobInterruption_JOB_INTERRUPTION_ENDPOINT_RESTARTED JobInterruption = 2
)

// Enum value maps for JobInterruption.
var (
	JobInterruption_name = map[int32]string{
		0: "JOB_INTERRUPTION_UNSPECIFIED",
		1: "JOB_INTERRUPTION_AGENT_STOPPED",
		2: "JOB_INTERRUPTION_ENDPOINT_RESTARTED",
	}
	JobInterruption_value = map[string]int32{
		"JOB_INTERRUPTION_UNSPECIFIED":        0,
		"JOB_INTERRUPTION_AGENT_STOPPED":      1,
		"JOB_INTERRUPTION_ENDPOINT_RESTARTED": 2,
	}
)

func (x JobInterruption) Enum() *JobInterruption {
	p := new(JobInterruption)
	*p = x
	return p
}

func (x JobInterruption) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (JobInterruption) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[14].Descriptor()
}

func (JobInterruption) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[14]
}

func (x JobInterruption) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use JobInterruption.Descriptor instead.
func (JobInterruption) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{14}
}

type JobAckKind int32

const (
	JobAckKind_JOB_ACK_KIND_UNSPECIFIED JobAckKind = 0
	JobAckKind_JOB_ACK_KIND_STARTED     JobAckKind = 1
	JobAckKind_JOB_ACK_KIND_OUTPUT      JobAckKind = 2
	JobAckKind_JOB_ACK_KIND_COMPLETION  JobAckKind = 3
)

// Enum value maps for JobAckKind.
var (
	JobAckKind_name = map[int32]string{
		0: "JOB_ACK_KIND_UNSPECIFIED",
		1: "JOB_ACK_KIND_STARTED",
		2: "JOB_ACK_KIND_OUTPUT",
		3: "JOB_ACK_KIND_COMPLETION",
	}
	JobAckKind_value = map[string]int32{
		"JOB_ACK_KIND_UNSPECIFIED": 0,
		"JOB_ACK_KIND_STARTED":     1,
		"JOB_ACK_KIND_OUTPUT":      2,
		"JOB_ACK_KIND_COMPLETION":  3,
	}
)

func (x JobAckKind) Enum() *JobAckKind {
	p := new(JobAckKind)
	*p = x
	return p
}

func (x JobAckKind) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (JobAckKind) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[15].Descriptor()
}

func (JobAckKind) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[15]
}

func (x JobAckKind) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use JobAckKind.Descriptor instead.
func (JobAckKind) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{15}
}

type UpdateState int32

const (
	UpdateState_UPDATE_STATE_UNSPECIFIED UpdateState = 0
	UpdateState_UPDATE_STATE_DOWNLOADING UpdateState = 1
	UpdateState_UPDATE_STATE_INSTALLING  UpdateState = 2
	UpdateState_UPDATE_STATE_INSTALLED   UpdateState = 3
	// Not installed: download, verification or preparation failed. The installed version keeps running.
	UpdateState_UPDATE_STATE_FAILED UpdateState = 4
	// Installed but the new version did not start or connect; the previous version was restored. Not retried for this version.
	UpdateState_UPDATE_STATE_ROLLED_BACK UpdateState = 5
	// Offered and newer, but not installed yet (0.2.2); wait_reason says why. Not a result: the last result stays shown next to it.
	UpdateState_UPDATE_STATE_WAITING UpdateState = 6
)

// Enum value maps for UpdateState.
var (
	UpdateState_name = map[int32]string{
		0: "UPDATE_STATE_UNSPECIFIED",
		1: "UPDATE_STATE_DOWNLOADING",
		2: "UPDATE_STATE_INSTALLING",
		3: "UPDATE_STATE_INSTALLED",
		4: "UPDATE_STATE_FAILED",
		5: "UPDATE_STATE_ROLLED_BACK",
		6: "UPDATE_STATE_WAITING",
	}
	UpdateState_value = map[string]int32{
		"UPDATE_STATE_UNSPECIFIED": 0,
		"UPDATE_STATE_DOWNLOADING": 1,
		"UPDATE_STATE_INSTALLING":  2,
		"UPDATE_STATE_INSTALLED":   3,
		"UPDATE_STATE_FAILED":      4,
		"UPDATE_STATE_ROLLED_BACK": 5,
		"UPDATE_STATE_WAITING":     6,
	}
)

func (x UpdateState) Enum() *UpdateState {
	p := new(UpdateState)
	*p = x
	return p
}

func (x UpdateState) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (UpdateState) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[16].Descriptor()
}

func (UpdateState) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[16]
}

func (x UpdateState) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use UpdateState.Descriptor instead.
func (UpdateState) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{16}
}

// Why an installer holds back an offered newer release (0.2.2).
type UpdateWaitReason int32

const (
	UpdateWaitReason_UPDATE_WAIT_REASON_UNSPECIFIED UpdateWaitReason = 0
	// The update ring of the endpoint has not reached the release, or the release is paused.
	UpdateWaitReason_UPDATE_WAIT_REASON_UPDATE_RING UpdateWaitReason = 1
	// The next attempt after a failed or postponed one; wait_seconds says when.
	UpdateWaitReason_UPDATE_WAIT_REASON_NEXT_ATTEMPT UpdateWaitReason = 2
	// The random delay that spreads downloads over endpoints; wait_seconds says when.
	UpdateWaitReason_UPDATE_WAIT_REASON_RANDOM_DELAY UpdateWaitReason = 3
	// The agent updates the watchdog only once it runs the release itself.
	UpdateWaitReason_UPDATE_WAIT_REASON_INSTALLER_UPDATE UpdateWaitReason = 4
	// This version was rolled back on the endpoint before and is not tried again.
	UpdateWaitReason_UPDATE_WAIT_REASON_ROLLED_BACK UpdateWaitReason = 5
)

// Enum value maps for UpdateWaitReason.
var (
	UpdateWaitReason_name = map[int32]string{
		0: "UPDATE_WAIT_REASON_UNSPECIFIED",
		1: "UPDATE_WAIT_REASON_UPDATE_RING",
		2: "UPDATE_WAIT_REASON_NEXT_ATTEMPT",
		3: "UPDATE_WAIT_REASON_RANDOM_DELAY",
		4: "UPDATE_WAIT_REASON_INSTALLER_UPDATE",
		5: "UPDATE_WAIT_REASON_ROLLED_BACK",
	}
	UpdateWaitReason_value = map[string]int32{
		"UPDATE_WAIT_REASON_UNSPECIFIED":      0,
		"UPDATE_WAIT_REASON_UPDATE_RING":      1,
		"UPDATE_WAIT_REASON_NEXT_ATTEMPT":     2,
		"UPDATE_WAIT_REASON_RANDOM_DELAY":     3,
		"UPDATE_WAIT_REASON_INSTALLER_UPDATE": 4,
		"UPDATE_WAIT_REASON_ROLLED_BACK":      5,
	}
)

func (x UpdateWaitReason) Enum() *UpdateWaitReason {
	p := new(UpdateWaitReason)
	*p = x
	return p
}

func (x UpdateWaitReason) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (UpdateWaitReason) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[17].Descriptor()
}

func (UpdateWaitReason) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[17]
}

func (x UpdateWaitReason) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use UpdateWaitReason.Descriptor instead.
func (UpdateWaitReason) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{17}
}

type RemoteSessionKind int32

const (
	RemoteSessionKind_REMOTE_SESSION_KIND_UNSPECIFIED       RemoteSessionKind = 0
	RemoteSessionKind_REMOTE_SESSION_KIND_REMOTE_CONTROL    RemoteSessionKind = 1
	RemoteSessionKind_REMOTE_SESSION_KIND_REMOTE_BACKGROUND RemoteSessionKind = 2
	// The web interface of Proxmox VE (0.8.0, PROXMOX-WEB.md), served by the agent: Fleeto Connect on the technician's PC carries its
	// connections as tunnel channels, which the agent connects to 127.0.0.1:8006 and nothing else.
	RemoteSessionKind_REMOTE_SESSION_KIND_PROXMOX_WEB RemoteSessionKind = 3
	// The web interface of Synology DSM (0.8.0, PROXMOX-WEB.md §8), served by the agent in the same way: the agent connects the tunnel
	// channels to 127.0.0.1:5001, the default HTTPS port of DSM, and nothing else.
	RemoteSessionKind_REMOTE_SESSION_KIND_SYNOLOGY_WEB RemoteSessionKind = 4
)

// Enum value maps for RemoteSessionKind.
var (
	RemoteSessionKind_name = map[int32]string{
		0: "REMOTE_SESSION_KIND_UNSPECIFIED",
		1: "REMOTE_SESSION_KIND_REMOTE_CONTROL",
		2: "REMOTE_SESSION_KIND_REMOTE_BACKGROUND",
		3: "REMOTE_SESSION_KIND_PROXMOX_WEB",
		4: "REMOTE_SESSION_KIND_SYNOLOGY_WEB",
	}
	RemoteSessionKind_value = map[string]int32{
		"REMOTE_SESSION_KIND_UNSPECIFIED":       0,
		"REMOTE_SESSION_KIND_REMOTE_CONTROL":    1,
		"REMOTE_SESSION_KIND_REMOTE_BACKGROUND": 2,
		"REMOTE_SESSION_KIND_PROXMOX_WEB":       3,
		"REMOTE_SESSION_KIND_SYNOLOGY_WEB":      4,
	}
)

func (x RemoteSessionKind) Enum() *RemoteSessionKind {
	p := new(RemoteSessionKind)
	*p = x
	return p
}

func (x RemoteSessionKind) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (RemoteSessionKind) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[18].Descriptor()
}

func (RemoteSessionKind) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[18]
}

func (x RemoteSessionKind) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use RemoteSessionKind.Descriptor instead.
func (RemoteSessionKind) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{18}
}

type DisconnectCode int32

const (
	DisconnectCode_DISCONNECT_CODE_UNSPECIFIED DisconnectCode = 0
	// Certificate revoked or endpoint deleted. The agent stops its work and asks again every hour, because this message is not signed.
	DisconnectCode_DISCONNECT_CODE_REVOKED DisconnectCode = 1
	// Another live connection uses the same certificate.
	DisconnectCode_DISCONNECT_CODE_DUPLICATE_IDENTITY DisconnectCode = 2
	// Gateway shutting down; reconnect with backoff.
	DisconnectCode_DISCONNECT_CODE_SERVER_SHUTDOWN DisconnectCode = 3
	DisconnectCode_DISCONNECT_CODE_PROTOCOL_ERROR  DisconnectCode = 4
	// Connect again after the usual backoff (0.6.0): the endpoint was deleted and the gateway delivers its uninstall command on the
	// next session. An older agent treats it like DISCONNECT_CODE_UNSPECIFIED and reconnects.
	DisconnectCode_DISCONNECT_CODE_RECONNECT DisconnectCode = 5
)

// Enum value maps for DisconnectCode.
var (
	DisconnectCode_name = map[int32]string{
		0: "DISCONNECT_CODE_UNSPECIFIED",
		1: "DISCONNECT_CODE_REVOKED",
		2: "DISCONNECT_CODE_DUPLICATE_IDENTITY",
		3: "DISCONNECT_CODE_SERVER_SHUTDOWN",
		4: "DISCONNECT_CODE_PROTOCOL_ERROR",
		5: "DISCONNECT_CODE_RECONNECT",
	}
	DisconnectCode_value = map[string]int32{
		"DISCONNECT_CODE_UNSPECIFIED":        0,
		"DISCONNECT_CODE_REVOKED":            1,
		"DISCONNECT_CODE_DUPLICATE_IDENTITY": 2,
		"DISCONNECT_CODE_SERVER_SHUTDOWN":    3,
		"DISCONNECT_CODE_PROTOCOL_ERROR":     4,
		"DISCONNECT_CODE_RECONNECT":          5,
	}
)

func (x DisconnectCode) Enum() *DisconnectCode {
	p := new(DisconnectCode)
	*p = x
	return p
}

func (x DisconnectCode) String() string {
	return protoimpl.X.EnumStringOf(x.Descriptor(), protoreflect.EnumNumber(x))
}

func (DisconnectCode) Descriptor() protoreflect.EnumDescriptor {
	return file_agent_proto_enumTypes[19].Descriptor()
}

func (DisconnectCode) Type() protoreflect.EnumType {
	return &file_agent_proto_enumTypes[19]
}

func (x DisconnectCode) Number() protoreflect.EnumNumber {
	return protoreflect.EnumNumber(x)
}

// Deprecated: Use DisconnectCode.Descriptor instead.
func (DisconnectCode) EnumDescriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{19}
}

type EnrollRequest struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// A token of the first format, fet_<id>_<secret>, sent as it is. Only deployment tokens made before the second format still work this
	// way, for 30 days after the update; the signer refuses it for every other token that has a key.
	Token string `protobuf:"bytes,1,opt,name=token,proto3" json:"token,omitempty"`
	// PKCS#10 certificate signing request, ECDSA P-256, DER.
	CsrDer       []byte  `protobuf:"bytes,2,opt,name=csr_der,json=csrDer,proto3" json:"csr_der,omitempty"`
	Hostname     string  `protobuf:"bytes,3,opt,name=hostname,proto3" json:"hostname,omitempty"`
	Os           *OsInfo `protobuf:"bytes,4,opt,name=os,proto3" json:"os,omitempty"`
	AgentVersion string  `protobuf:"bytes,5,opt,name=agent_version,json=agentVersion,proto3" json:"agent_version,omitempty"`
	// With a token of the second format, fet2_<id>_<secret>, the fields above stay empty: the agent sends the serialized
	// EnrollSignedRequest and its signature, never the token. The signature is ed25519 over "fleeto-enroll-request-v1" || 0x00 ||
	// signed_request, with the key whose 32-byte seed is SHA-256("fleeto-enrollment-key-v1" || 0x00 || the 32 bytes of the secret). The
	// instance keeps only the public key, so nobody between the agent and fleeto-signer can enroll another key with the token.
	SignedRequest  []byte `protobuf:"bytes,6,opt,name=signed_request,json=signedRequest,proto3" json:"signed_request,omitempty"`
	TokenSignature []byte `protobuf:"bytes,7,opt,name=token_signature,json=tokenSignature,proto3" json:"token_signature,omitempty"`
	unknownFields  protoimpl.UnknownFields
	sizeCache      protoimpl.SizeCache
}

func (x *EnrollRequest) Reset() {
	*x = EnrollRequest{}
	mi := &file_agent_proto_msgTypes[0]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *EnrollRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*EnrollRequest) ProtoMessage() {}

func (x *EnrollRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[0]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use EnrollRequest.ProtoReflect.Descriptor instead.
func (*EnrollRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{0}
}

func (x *EnrollRequest) GetToken() string {
	if x != nil {
		return x.Token
	}
	return ""
}

func (x *EnrollRequest) GetCsrDer() []byte {
	if x != nil {
		return x.CsrDer
	}
	return nil
}

func (x *EnrollRequest) GetHostname() string {
	if x != nil {
		return x.Hostname
	}
	return ""
}

func (x *EnrollRequest) GetOs() *OsInfo {
	if x != nil {
		return x.Os
	}
	return nil
}

func (x *EnrollRequest) GetAgentVersion() string {
	if x != nil {
		return x.AgentVersion
	}
	return ""
}

func (x *EnrollRequest) GetSignedRequest() []byte {
	if x != nil {
		return x.SignedRequest
	}
	return nil
}

func (x *EnrollRequest) GetTokenSignature() []byte {
	if x != nil {
		return x.TokenSignature
	}
	return nil
}

// What the holder of an enrollment token asks for. The receiver verifies the exact bytes and never serializes them again.
type EnrollSignedRequest struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// The id in the token, 32 hexadecimal digits. Not a secret.
	TokenId string `protobuf:"bytes,1,opt,name=token_id,json=tokenId,proto3" json:"token_id,omitempty"`
	// PKCS#10 certificate signing request, ECDSA P-256, DER.
	CsrDer        []byte  `protobuf:"bytes,2,opt,name=csr_der,json=csrDer,proto3" json:"csr_der,omitempty"`
	Hostname      string  `protobuf:"bytes,3,opt,name=hostname,proto3" json:"hostname,omitempty"`
	Os            *OsInfo `protobuf:"bytes,4,opt,name=os,proto3" json:"os,omitempty"`
	AgentVersion  string  `protobuf:"bytes,5,opt,name=agent_version,json=agentVersion,proto3" json:"agent_version,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *EnrollSignedRequest) Reset() {
	*x = EnrollSignedRequest{}
	mi := &file_agent_proto_msgTypes[1]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *EnrollSignedRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*EnrollSignedRequest) ProtoMessage() {}

func (x *EnrollSignedRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[1]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use EnrollSignedRequest.ProtoReflect.Descriptor instead.
func (*EnrollSignedRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{1}
}

func (x *EnrollSignedRequest) GetTokenId() string {
	if x != nil {
		return x.TokenId
	}
	return ""
}

func (x *EnrollSignedRequest) GetCsrDer() []byte {
	if x != nil {
		return x.CsrDer
	}
	return nil
}

func (x *EnrollSignedRequest) GetHostname() string {
	if x != nil {
		return x.Hostname
	}
	return ""
}

func (x *EnrollSignedRequest) GetOs() *OsInfo {
	if x != nil {
		return x.Os
	}
	return nil
}

func (x *EnrollSignedRequest) GetAgentVersion() string {
	if x != nil {
		return x.AgentVersion
	}
	return ""
}

type EnrollResponse struct {
	state      protoimpl.MessageState `protogen:"open.v1"`
	EndpointId string                 `protobuf:"bytes,1,opt,name=endpoint_id,json=endpointId,proto3" json:"endpoint_id,omitempty"`
	InstanceId string                 `protobuf:"bytes,2,opt,name=instance_id,json=instanceId,proto3" json:"instance_id,omitempty"`
	// Agent certificate, DER. Valid 90 days.
	CertificateDer []byte `protobuf:"bytes,3,opt,name=certificate_der,json=certificateDer,proto3" json:"certificate_der,omitempty"`
	// Instance CA certificate, DER. The agent pins it.
	CaCertificateDer []byte `protobuf:"bytes,4,opt,name=ca_certificate_der,json=caCertificateDer,proto3" json:"ca_certificate_der,omitempty"`
	// Raw 32-byte ed25519 public key of the instance signing key. The agent pins it.
	InstanceSigningPublicKey []byte `protobuf:"bytes,5,opt,name=instance_signing_public_key,json=instanceSigningPublicKey,proto3" json:"instance_signing_public_key,omitempty"`
	InstanceSigningKeyId     string `protobuf:"bytes,6,opt,name=instance_signing_key_id,json=instanceSigningKeyId,proto3" json:"instance_signing_key_id,omitempty"`
	// ECDSA P-256 signature (ASN.1 DER) with the key of the instance CA over SHA-256("fleeto-instance-signing-key-v1" || 0x00 ||
	// instance_id || 0x00 || instance_signing_key_id || 0x00 || instance_signing_public_key), made by fleeto-signer (0.9.0, security
	// review). The agent pins the signing key only when this verifies against the CA it pinned by fingerprint, so a gateway, which holds a
	// certificate of the CA but never its key, cannot substitute a signing key of its own.
	InstanceSigningKeyCaSignature []byte `protobuf:"bytes,7,opt,name=instance_signing_key_ca_signature,json=instanceSigningKeyCaSignature,proto3" json:"instance_signing_key_ca_signature,omitempty"`
	// From when signed work counts for this enrollment: the agent refuses a job issued before enrolled_at and a configuration with a
	// version below minimum_config_version, so work signed for an earlier enrollment of the same endpoint cannot run again.
	EnrolledAt           *timestamppb.Timestamp `protobuf:"bytes,8,opt,name=enrolled_at,json=enrolledAt,proto3" json:"enrolled_at,omitempty"`
	MinimumConfigVersion uint64                 `protobuf:"varint,9,opt,name=minimum_config_version,json=minimumConfigVersion,proto3" json:"minimum_config_version,omitempty"`
	// ECDSA P-256 signature (ASN.1 DER) with the key of the instance CA over SHA-256("fleeto-enrollment-v1" || 0x00 || instance_id ||
	// 0x00 || endpoint_id || 0x00 || SHA-256(certificate_der) || seconds of enrolled_at || nanoseconds of enrolled_at ||
	// minimum_config_version), the three numbers as 8 bytes big-endian. Required.
	EnrollmentCaSignature []byte `protobuf:"bytes,10,opt,name=enrollment_ca_signature,json=enrollmentCaSignature,proto3" json:"enrollment_ca_signature,omitempty"`
	unknownFields         protoimpl.UnknownFields
	sizeCache             protoimpl.SizeCache
}

func (x *EnrollResponse) Reset() {
	*x = EnrollResponse{}
	mi := &file_agent_proto_msgTypes[2]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *EnrollResponse) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*EnrollResponse) ProtoMessage() {}

func (x *EnrollResponse) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[2]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use EnrollResponse.ProtoReflect.Descriptor instead.
func (*EnrollResponse) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{2}
}

func (x *EnrollResponse) GetEndpointId() string {
	if x != nil {
		return x.EndpointId
	}
	return ""
}

func (x *EnrollResponse) GetInstanceId() string {
	if x != nil {
		return x.InstanceId
	}
	return ""
}

func (x *EnrollResponse) GetCertificateDer() []byte {
	if x != nil {
		return x.CertificateDer
	}
	return nil
}

func (x *EnrollResponse) GetCaCertificateDer() []byte {
	if x != nil {
		return x.CaCertificateDer
	}
	return nil
}

func (x *EnrollResponse) GetInstanceSigningPublicKey() []byte {
	if x != nil {
		return x.InstanceSigningPublicKey
	}
	return nil
}

func (x *EnrollResponse) GetInstanceSigningKeyId() string {
	if x != nil {
		return x.InstanceSigningKeyId
	}
	return ""
}

func (x *EnrollResponse) GetInstanceSigningKeyCaSignature() []byte {
	if x != nil {
		return x.InstanceSigningKeyCaSignature
	}
	return nil
}

func (x *EnrollResponse) GetEnrolledAt() *timestamppb.Timestamp {
	if x != nil {
		return x.EnrolledAt
	}
	return nil
}

func (x *EnrollResponse) GetMinimumConfigVersion() uint64 {
	if x != nil {
		return x.MinimumConfigVersion
	}
	return 0
}

func (x *EnrollResponse) GetEnrollmentCaSignature() []byte {
	if x != nil {
		return x.EnrollmentCaSignature
	}
	return nil
}

// Renewal of an expired certificate (0.2.0). The CSR must use the key of the expired certificate the TLS connection
// authenticated with.
type RecoverRequest struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	CsrDer        []byte                 `protobuf:"bytes,1,opt,name=csr_der,json=csrDer,proto3" json:"csr_der,omitempty"`
	Hostname      string                 `protobuf:"bytes,2,opt,name=hostname,proto3" json:"hostname,omitempty"`
	AgentVersion  string                 `protobuf:"bytes,3,opt,name=agent_version,json=agentVersion,proto3" json:"agent_version,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RecoverRequest) Reset() {
	*x = RecoverRequest{}
	mi := &file_agent_proto_msgTypes[3]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RecoverRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RecoverRequest) ProtoMessage() {}

func (x *RecoverRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[3]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RecoverRequest.ProtoReflect.Descriptor instead.
func (*RecoverRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{3}
}

func (x *RecoverRequest) GetCsrDer() []byte {
	if x != nil {
		return x.CsrDer
	}
	return nil
}

func (x *RecoverRequest) GetHostname() string {
	if x != nil {
		return x.Hostname
	}
	return ""
}

func (x *RecoverRequest) GetAgentVersion() string {
	if x != nil {
		return x.AgentVersion
	}
	return ""
}

type RecoverResponse struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// New agent certificate for the same endpoint and key, DER. Valid 90 days.
	CertificateDer []byte `protobuf:"bytes,1,opt,name=certificate_der,json=certificateDer,proto3" json:"certificate_der,omitempty"`
	unknownFields  protoimpl.UnknownFields
	sizeCache      protoimpl.SizeCache
}

func (x *RecoverResponse) Reset() {
	*x = RecoverResponse{}
	mi := &file_agent_proto_msgTypes[4]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RecoverResponse) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RecoverResponse) ProtoMessage() {}

func (x *RecoverResponse) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[4]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RecoverResponse.ProtoReflect.Descriptor instead.
func (*RecoverResponse) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{4}
}

func (x *RecoverResponse) GetCertificateDer() []byte {
	if x != nil {
		return x.CertificateDer
	}
	return nil
}

type OsInfo struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// windows, linux or darwin.
	Platform string `protobuf:"bytes,1,opt,name=platform,proto3" json:"platform,omitempty"`
	// Product name, e.g. "Windows 11 Pro" or "Windows Server 2022 Standard".
	Name string `protobuf:"bytes,2,opt,name=name,proto3" json:"name,omitempty"`
	// Version and build, e.g. "10.0.26200".
	Version string `protobuf:"bytes,3,opt,name=version,proto3" json:"version,omitempty"`
	// True for server editions.
	IsServer bool `protobuf:"varint,4,opt,name=is_server,json=isServer,proto3" json:"is_server,omitempty"`
	// amd64 or arm64.
	Architecture  string `protobuf:"bytes,5,opt,name=architecture,proto3" json:"architecture,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *OsInfo) Reset() {
	*x = OsInfo{}
	mi := &file_agent_proto_msgTypes[5]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *OsInfo) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*OsInfo) ProtoMessage() {}

func (x *OsInfo) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[5]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use OsInfo.ProtoReflect.Descriptor instead.
func (*OsInfo) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{5}
}

func (x *OsInfo) GetPlatform() string {
	if x != nil {
		return x.Platform
	}
	return ""
}

func (x *OsInfo) GetName() string {
	if x != nil {
		return x.Name
	}
	return ""
}

func (x *OsInfo) GetVersion() string {
	if x != nil {
		return x.Version
	}
	return ""
}

func (x *OsInfo) GetIsServer() bool {
	if x != nil {
		return x.IsServer
	}
	return false
}

func (x *OsInfo) GetArchitecture() string {
	if x != nil {
		return x.Architecture
	}
	return ""
}

type AgentMessage struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Types that are valid to be assigned to Body:
	//
	//	*AgentMessage_Hello
	//	*AgentMessage_Heartbeat
	//	*AgentMessage_Inventory
	//	*AgentMessage_CheckResults
	//	*AgentMessage_RenewCertificate
	//	*AgentMessage_ConfigApplied
	//	*AgentMessage_Pong
	//	*AgentMessage_JobStarted
	//	*AgentMessage_JobOutput
	//	*AgentMessage_JobCompletion
	//	*AgentMessage_WatchdogCertificate
	//	*AgentMessage_UpdateStatus
	//	*AgentMessage_RemoteSessionRefused
	//	*AgentMessage_RemoteSessionAction
	//	*AgentMessage_StorageScan
	//	*AgentMessage_UninstallAccepted
	//	*AgentMessage_PatchScan
	//	*AgentMessage_PatchScanStatus
	Body          isAgentMessage_Body `protobuf_oneof:"body"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *AgentMessage) Reset() {
	*x = AgentMessage{}
	mi := &file_agent_proto_msgTypes[6]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *AgentMessage) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*AgentMessage) ProtoMessage() {}

func (x *AgentMessage) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[6]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use AgentMessage.ProtoReflect.Descriptor instead.
func (*AgentMessage) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{6}
}

func (x *AgentMessage) GetBody() isAgentMessage_Body {
	if x != nil {
		return x.Body
	}
	return nil
}

func (x *AgentMessage) GetHello() *Hello {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_Hello); ok {
			return x.Hello
		}
	}
	return nil
}

func (x *AgentMessage) GetHeartbeat() *Heartbeat {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_Heartbeat); ok {
			return x.Heartbeat
		}
	}
	return nil
}

func (x *AgentMessage) GetInventory() *InventoryReport {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_Inventory); ok {
			return x.Inventory
		}
	}
	return nil
}

func (x *AgentMessage) GetCheckResults() *CheckResultBatch {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_CheckResults); ok {
			return x.CheckResults
		}
	}
	return nil
}

func (x *AgentMessage) GetRenewCertificate() *RenewCertificateRequest {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_RenewCertificate); ok {
			return x.RenewCertificate
		}
	}
	return nil
}

func (x *AgentMessage) GetConfigApplied() *ConfigApplied {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_ConfigApplied); ok {
			return x.ConfigApplied
		}
	}
	return nil
}

func (x *AgentMessage) GetPong() *Pong {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_Pong); ok {
			return x.Pong
		}
	}
	return nil
}

func (x *AgentMessage) GetJobStarted() *JobStarted {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_JobStarted); ok {
			return x.JobStarted
		}
	}
	return nil
}

func (x *AgentMessage) GetJobOutput() *JobOutput {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_JobOutput); ok {
			return x.JobOutput
		}
	}
	return nil
}

func (x *AgentMessage) GetJobCompletion() *JobCompletion {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_JobCompletion); ok {
			return x.JobCompletion
		}
	}
	return nil
}

func (x *AgentMessage) GetWatchdogCertificate() *WatchdogCertificateRequest {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_WatchdogCertificate); ok {
			return x.WatchdogCertificate
		}
	}
	return nil
}

func (x *AgentMessage) GetUpdateStatus() *UpdateStatus {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_UpdateStatus); ok {
			return x.UpdateStatus
		}
	}
	return nil
}

func (x *AgentMessage) GetRemoteSessionRefused() *RemoteSessionRefused {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_RemoteSessionRefused); ok {
			return x.RemoteSessionRefused
		}
	}
	return nil
}

func (x *AgentMessage) GetRemoteSessionAction() *RemoteSessionActionReport {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_RemoteSessionAction); ok {
			return x.RemoteSessionAction
		}
	}
	return nil
}

func (x *AgentMessage) GetStorageScan() *StorageScanReport {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_StorageScan); ok {
			return x.StorageScan
		}
	}
	return nil
}

func (x *AgentMessage) GetUninstallAccepted() *UninstallAccepted {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_UninstallAccepted); ok {
			return x.UninstallAccepted
		}
	}
	return nil
}

func (x *AgentMessage) GetPatchScan() *PatchScanReport {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_PatchScan); ok {
			return x.PatchScan
		}
	}
	return nil
}

func (x *AgentMessage) GetPatchScanStatus() *PatchScanStatus {
	if x != nil {
		if x, ok := x.Body.(*AgentMessage_PatchScanStatus); ok {
			return x.PatchScanStatus
		}
	}
	return nil
}

type isAgentMessage_Body interface {
	isAgentMessage_Body()
}

type AgentMessage_Hello struct {
	Hello *Hello `protobuf:"bytes,1,opt,name=hello,proto3,oneof"`
}

type AgentMessage_Heartbeat struct {
	Heartbeat *Heartbeat `protobuf:"bytes,2,opt,name=heartbeat,proto3,oneof"`
}

type AgentMessage_Inventory struct {
	Inventory *InventoryReport `protobuf:"bytes,3,opt,name=inventory,proto3,oneof"`
}

type AgentMessage_CheckResults struct {
	CheckResults *CheckResultBatch `protobuf:"bytes,4,opt,name=check_results,json=checkResults,proto3,oneof"`
}

type AgentMessage_RenewCertificate struct {
	RenewCertificate *RenewCertificateRequest `protobuf:"bytes,5,opt,name=renew_certificate,json=renewCertificate,proto3,oneof"`
}

type AgentMessage_ConfigApplied struct {
	ConfigApplied *ConfigApplied `protobuf:"bytes,6,opt,name=config_applied,json=configApplied,proto3,oneof"`
}

type AgentMessage_Pong struct {
	Pong *Pong `protobuf:"bytes,7,opt,name=pong,proto3,oneof"`
}

type AgentMessage_JobStarted struct {
	JobStarted *JobStarted `protobuf:"bytes,8,opt,name=job_started,json=jobStarted,proto3,oneof"`
}

type AgentMessage_JobOutput struct {
	JobOutput *JobOutput `protobuf:"bytes,9,opt,name=job_output,json=jobOutput,proto3,oneof"`
}

type AgentMessage_JobCompletion struct {
	JobCompletion *JobCompletion `protobuf:"bytes,10,opt,name=job_completion,json=jobCompletion,proto3,oneof"`
}

type AgentMessage_WatchdogCertificate struct {
	// 0.2.1
	WatchdogCertificate *WatchdogCertificateRequest `protobuf:"bytes,11,opt,name=watchdog_certificate,json=watchdogCertificate,proto3,oneof"`
}

type AgentMessage_UpdateStatus struct {
	UpdateStatus *UpdateStatus `protobuf:"bytes,12,opt,name=update_status,json=updateStatus,proto3,oneof"`
}

type AgentMessage_RemoteSessionRefused struct {
	// 0.3.0
	RemoteSessionRefused *RemoteSessionRefused `protobuf:"bytes,13,opt,name=remote_session_refused,json=remoteSessionRefused,proto3,oneof"`
}

type AgentMessage_RemoteSessionAction struct {
	RemoteSessionAction *RemoteSessionActionReport `protobuf:"bytes,14,opt,name=remote_session_action,json=remoteSessionAction,proto3,oneof"`
}

type AgentMessage_StorageScan struct {
	// 0.6.0
	StorageScan *StorageScanReport `protobuf:"bytes,15,opt,name=storage_scan,json=storageScan,proto3,oneof"`
}

type AgentMessage_UninstallAccepted struct {
	UninstallAccepted *UninstallAccepted `protobuf:"bytes,16,opt,name=uninstall_accepted,json=uninstallAccepted,proto3,oneof"`
}

type AgentMessage_PatchScan struct {
	// 0.9.0
	PatchScan *PatchScanReport `protobuf:"bytes,17,opt,name=patch_scan,json=patchScan,proto3,oneof"`
}

type AgentMessage_PatchScanStatus struct {
	PatchScanStatus *PatchScanStatus `protobuf:"bytes,18,opt,name=patch_scan_status,json=patchScanStatus,proto3,oneof"`
}

func (*AgentMessage_Hello) isAgentMessage_Body() {}

func (*AgentMessage_Heartbeat) isAgentMessage_Body() {}

func (*AgentMessage_Inventory) isAgentMessage_Body() {}

func (*AgentMessage_CheckResults) isAgentMessage_Body() {}

func (*AgentMessage_RenewCertificate) isAgentMessage_Body() {}

func (*AgentMessage_ConfigApplied) isAgentMessage_Body() {}

func (*AgentMessage_Pong) isAgentMessage_Body() {}

func (*AgentMessage_JobStarted) isAgentMessage_Body() {}

func (*AgentMessage_JobOutput) isAgentMessage_Body() {}

func (*AgentMessage_JobCompletion) isAgentMessage_Body() {}

func (*AgentMessage_WatchdogCertificate) isAgentMessage_Body() {}

func (*AgentMessage_UpdateStatus) isAgentMessage_Body() {}

func (*AgentMessage_RemoteSessionRefused) isAgentMessage_Body() {}

func (*AgentMessage_RemoteSessionAction) isAgentMessage_Body() {}

func (*AgentMessage_StorageScan) isAgentMessage_Body() {}

func (*AgentMessage_UninstallAccepted) isAgentMessage_Body() {}

func (*AgentMessage_PatchScan) isAgentMessage_Body() {}

func (*AgentMessage_PatchScanStatus) isAgentMessage_Body() {}

type ServerMessage struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Types that are valid to be assigned to Body:
	//
	//	*ServerMessage_HelloAck
	//	*ServerMessage_BatchAck
	//	*ServerMessage_Config
	//	*ServerMessage_RenewCertificate
	//	*ServerMessage_Ping
	//	*ServerMessage_Disconnect
	//	*ServerMessage_InventoryRequest
	//	*ServerMessage_RunChecksNow
	//	*ServerMessage_Job
	//	*ServerMessage_JobAck
	//	*ServerMessage_UpdateOffer
	//	*ServerMessage_WatchdogCertificate
	//	*ServerMessage_RemoteSessionOffer
	//	*ServerMessage_StorageScanRequest
	//	*ServerMessage_StorageScanAck
	//	*ServerMessage_Uninstall
	//	*ServerMessage_PatchScanRequest
	//	*ServerMessage_PatchScanAck
	Body          isServerMessage_Body `protobuf_oneof:"body"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *ServerMessage) Reset() {
	*x = ServerMessage{}
	mi := &file_agent_proto_msgTypes[7]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *ServerMessage) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*ServerMessage) ProtoMessage() {}

func (x *ServerMessage) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[7]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use ServerMessage.ProtoReflect.Descriptor instead.
func (*ServerMessage) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{7}
}

func (x *ServerMessage) GetBody() isServerMessage_Body {
	if x != nil {
		return x.Body
	}
	return nil
}

func (x *ServerMessage) GetHelloAck() *HelloAck {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_HelloAck); ok {
			return x.HelloAck
		}
	}
	return nil
}

func (x *ServerMessage) GetBatchAck() *BatchAck {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_BatchAck); ok {
			return x.BatchAck
		}
	}
	return nil
}

func (x *ServerMessage) GetConfig() *SignedConfig {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_Config); ok {
			return x.Config
		}
	}
	return nil
}

func (x *ServerMessage) GetRenewCertificate() *RenewCertificateResponse {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_RenewCertificate); ok {
			return x.RenewCertificate
		}
	}
	return nil
}

func (x *ServerMessage) GetPing() *Ping {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_Ping); ok {
			return x.Ping
		}
	}
	return nil
}

func (x *ServerMessage) GetDisconnect() *Disconnect {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_Disconnect); ok {
			return x.Disconnect
		}
	}
	return nil
}

func (x *ServerMessage) GetInventoryRequest() *InventoryRequest {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_InventoryRequest); ok {
			return x.InventoryRequest
		}
	}
	return nil
}

func (x *ServerMessage) GetRunChecksNow() *RunChecksNow {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_RunChecksNow); ok {
			return x.RunChecksNow
		}
	}
	return nil
}

func (x *ServerMessage) GetJob() *SignedJob {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_Job); ok {
			return x.Job
		}
	}
	return nil
}

func (x *ServerMessage) GetJobAck() *JobAck {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_JobAck); ok {
			return x.JobAck
		}
	}
	return nil
}

func (x *ServerMessage) GetUpdateOffer() *UpdateOffer {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_UpdateOffer); ok {
			return x.UpdateOffer
		}
	}
	return nil
}

func (x *ServerMessage) GetWatchdogCertificate() *WatchdogCertificateResponse {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_WatchdogCertificate); ok {
			return x.WatchdogCertificate
		}
	}
	return nil
}

func (x *ServerMessage) GetRemoteSessionOffer() *RemoteSessionOffer {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_RemoteSessionOffer); ok {
			return x.RemoteSessionOffer
		}
	}
	return nil
}

func (x *ServerMessage) GetStorageScanRequest() *StorageScanRequest {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_StorageScanRequest); ok {
			return x.StorageScanRequest
		}
	}
	return nil
}

func (x *ServerMessage) GetStorageScanAck() *StorageScanAck {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_StorageScanAck); ok {
			return x.StorageScanAck
		}
	}
	return nil
}

func (x *ServerMessage) GetUninstall() *SignedUninstall {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_Uninstall); ok {
			return x.Uninstall
		}
	}
	return nil
}

func (x *ServerMessage) GetPatchScanRequest() *PatchScanRequest {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_PatchScanRequest); ok {
			return x.PatchScanRequest
		}
	}
	return nil
}

func (x *ServerMessage) GetPatchScanAck() *PatchScanAck {
	if x != nil {
		if x, ok := x.Body.(*ServerMessage_PatchScanAck); ok {
			return x.PatchScanAck
		}
	}
	return nil
}

type isServerMessage_Body interface {
	isServerMessage_Body()
}

type ServerMessage_HelloAck struct {
	HelloAck *HelloAck `protobuf:"bytes,1,opt,name=hello_ack,json=helloAck,proto3,oneof"`
}

type ServerMessage_BatchAck struct {
	BatchAck *BatchAck `protobuf:"bytes,2,opt,name=batch_ack,json=batchAck,proto3,oneof"`
}

type ServerMessage_Config struct {
	Config *SignedConfig `protobuf:"bytes,3,opt,name=config,proto3,oneof"`
}

type ServerMessage_RenewCertificate struct {
	RenewCertificate *RenewCertificateResponse `protobuf:"bytes,4,opt,name=renew_certificate,json=renewCertificate,proto3,oneof"`
}

type ServerMessage_Ping struct {
	Ping *Ping `protobuf:"bytes,5,opt,name=ping,proto3,oneof"`
}

type ServerMessage_Disconnect struct {
	Disconnect *Disconnect `protobuf:"bytes,6,opt,name=disconnect,proto3,oneof"`
}

type ServerMessage_InventoryRequest struct {
	InventoryRequest *InventoryRequest `protobuf:"bytes,7,opt,name=inventory_request,json=inventoryRequest,proto3,oneof"`
}

type ServerMessage_RunChecksNow struct {
	RunChecksNow *RunChecksNow `protobuf:"bytes,8,opt,name=run_checks_now,json=runChecksNow,proto3,oneof"`
}

type ServerMessage_Job struct {
	Job *SignedJob `protobuf:"bytes,9,opt,name=job,proto3,oneof"`
}

type ServerMessage_JobAck struct {
	JobAck *JobAck `protobuf:"bytes,10,opt,name=job_ack,json=jobAck,proto3,oneof"`
}

type ServerMessage_UpdateOffer struct {
	// 0.2.1
	UpdateOffer *UpdateOffer `protobuf:"bytes,11,opt,name=update_offer,json=updateOffer,proto3,oneof"`
}

type ServerMessage_WatchdogCertificate struct {
	WatchdogCertificate *WatchdogCertificateResponse `protobuf:"bytes,12,opt,name=watchdog_certificate,json=watchdogCertificate,proto3,oneof"`
}

type ServerMessage_RemoteSessionOffer struct {
	// 0.3.0
	RemoteSessionOffer *RemoteSessionOffer `protobuf:"bytes,13,opt,name=remote_session_offer,json=remoteSessionOffer,proto3,oneof"`
}

type ServerMessage_StorageScanRequest struct {
	// 0.6.0
	StorageScanRequest *StorageScanRequest `protobuf:"bytes,14,opt,name=storage_scan_request,json=storageScanRequest,proto3,oneof"`
}

type ServerMessage_StorageScanAck struct {
	StorageScanAck *StorageScanAck `protobuf:"bytes,15,opt,name=storage_scan_ack,json=storageScanAck,proto3,oneof"`
}

type ServerMessage_Uninstall struct {
	Uninstall *SignedUninstall `protobuf:"bytes,16,opt,name=uninstall,proto3,oneof"`
}

type ServerMessage_PatchScanRequest struct {
	// 0.9.0
	PatchScanRequest *PatchScanRequest `protobuf:"bytes,17,opt,name=patch_scan_request,json=patchScanRequest,proto3,oneof"`
}

type ServerMessage_PatchScanAck struct {
	PatchScanAck *PatchScanAck `protobuf:"bytes,18,opt,name=patch_scan_ack,json=patchScanAck,proto3,oneof"`
}

func (*ServerMessage_HelloAck) isServerMessage_Body() {}

func (*ServerMessage_BatchAck) isServerMessage_Body() {}

func (*ServerMessage_Config) isServerMessage_Body() {}

func (*ServerMessage_RenewCertificate) isServerMessage_Body() {}

func (*ServerMessage_Ping) isServerMessage_Body() {}

func (*ServerMessage_Disconnect) isServerMessage_Body() {}

func (*ServerMessage_InventoryRequest) isServerMessage_Body() {}

func (*ServerMessage_RunChecksNow) isServerMessage_Body() {}

func (*ServerMessage_Job) isServerMessage_Body() {}

func (*ServerMessage_JobAck) isServerMessage_Body() {}

func (*ServerMessage_UpdateOffer) isServerMessage_Body() {}

func (*ServerMessage_WatchdogCertificate) isServerMessage_Body() {}

func (*ServerMessage_RemoteSessionOffer) isServerMessage_Body() {}

func (*ServerMessage_StorageScanRequest) isServerMessage_Body() {}

func (*ServerMessage_StorageScanAck) isServerMessage_Body() {}

func (*ServerMessage_Uninstall) isServerMessage_Body() {}

func (*ServerMessage_PatchScanRequest) isServerMessage_Body() {}

func (*ServerMessage_PatchScanAck) isServerMessage_Body() {}

// First message after the WebSocket opens. The server closes the connection if anything else comes first.
type Hello struct {
	state        protoimpl.MessageState `protogen:"open.v1"`
	AgentVersion string                 `protobuf:"bytes,1,opt,name=agent_version,json=agentVersion,proto3" json:"agent_version,omitempty"`
	Hostname     string                 `protobuf:"bytes,2,opt,name=hostname,proto3" json:"hostname,omitempty"`
	Os           *OsInfo                `protobuf:"bytes,3,opt,name=os,proto3" json:"os,omitempty"`
	// Version of the signed configuration currently applied, 0 when none.
	ConfigVersion uint64 `protobuf:"varint,4,opt,name=config_version,json=configVersion,proto3" json:"config_version,omitempty"`
	// Hash of the last inventory the agent sent; the server requests a new report when it differs from its copy.
	InventoryHash string `protobuf:"bytes,5,opt,name=inventory_hash,json=inventoryHash,proto3" json:"inventory_hash,omitempty"`
	// Which service this is (0.2.1). Unspecified means agent (older agents). Must match the role of the certificate.
	Component     Component `protobuf:"varint,6,opt,name=component,proto3,enum=fleeto.agent.v1.Component" json:"component,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *Hello) Reset() {
	*x = Hello{}
	mi := &file_agent_proto_msgTypes[8]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *Hello) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*Hello) ProtoMessage() {}

func (x *Hello) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[8]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use Hello.ProtoReflect.Descriptor instead.
func (*Hello) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{8}
}

func (x *Hello) GetAgentVersion() string {
	if x != nil {
		return x.AgentVersion
	}
	return ""
}

func (x *Hello) GetHostname() string {
	if x != nil {
		return x.Hostname
	}
	return ""
}

func (x *Hello) GetOs() *OsInfo {
	if x != nil {
		return x.Os
	}
	return nil
}

func (x *Hello) GetConfigVersion() uint64 {
	if x != nil {
		return x.ConfigVersion
	}
	return 0
}

func (x *Hello) GetInventoryHash() string {
	if x != nil {
		return x.InventoryHash
	}
	return ""
}

func (x *Hello) GetComponent() Component {
	if x != nil {
		return x.Component
	}
	return Component_COMPONENT_UNSPECIFIED
}

type HelloAck struct {
	state      protoimpl.MessageState `protogen:"open.v1"`
	EndpointId string                 `protobuf:"bytes,1,opt,name=endpoint_id,json=endpointId,proto3" json:"endpoint_id,omitempty"`
	ServerTime *timestamppb.Timestamp `protobuf:"bytes,2,opt,name=server_time,json=serverTime,proto3" json:"server_time,omitempty"`
	// Interval for Heartbeat messages until a signed configuration says otherwise.
	HeartbeatIntervalSeconds uint32 `protobuf:"varint,3,opt,name=heartbeat_interval_seconds,json=heartbeatIntervalSeconds,proto3" json:"heartbeat_interval_seconds,omitempty"`
	unknownFields            protoimpl.UnknownFields
	sizeCache                protoimpl.SizeCache
}

func (x *HelloAck) Reset() {
	*x = HelloAck{}
	mi := &file_agent_proto_msgTypes[9]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *HelloAck) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*HelloAck) ProtoMessage() {}

func (x *HelloAck) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[9]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use HelloAck.ProtoReflect.Descriptor instead.
func (*HelloAck) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{9}
}

func (x *HelloAck) GetEndpointId() string {
	if x != nil {
		return x.EndpointId
	}
	return ""
}

func (x *HelloAck) GetServerTime() *timestamppb.Timestamp {
	if x != nil {
		return x.ServerTime
	}
	return nil
}

func (x *HelloAck) GetHeartbeatIntervalSeconds() uint32 {
	if x != nil {
		return x.HeartbeatIntervalSeconds
	}
	return 0
}

type Heartbeat struct {
	state     protoimpl.MessageState `protogen:"open.v1"`
	AgentTime *timestamppb.Timestamp `protobuf:"bytes,1,opt,name=agent_time,json=agentTime,proto3" json:"agent_time,omitempty"`
	// The state of the other service on the endpoint as this service sees it (0.2.1): the watchdog as seen by the agent, the agent
	// as seen by the watchdog. Sent with the first heartbeat of a session and whenever it changes.
	Peer *PeerStatus `protobuf:"bytes,2,opt,name=peer,proto3" json:"peer,omitempty"`
	// The users signed in on the endpoint (0.2.2), for choosing the user a script runs as. Agent only; sent with the first heartbeat of
	// a session and whenever the list changes. Absent means unchanged; an empty list means nobody is signed in.
	SignedInUsers *SignedInUsers `protobuf:"bytes,3,opt,name=signed_in_users,json=signedInUsers,proto3" json:"signed_in_users,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *Heartbeat) Reset() {
	*x = Heartbeat{}
	mi := &file_agent_proto_msgTypes[10]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *Heartbeat) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*Heartbeat) ProtoMessage() {}

func (x *Heartbeat) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[10]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use Heartbeat.ProtoReflect.Descriptor instead.
func (*Heartbeat) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{10}
}

func (x *Heartbeat) GetAgentTime() *timestamppb.Timestamp {
	if x != nil {
		return x.AgentTime
	}
	return nil
}

func (x *Heartbeat) GetPeer() *PeerStatus {
	if x != nil {
		return x.Peer
	}
	return nil
}

func (x *Heartbeat) GetSignedInUsers() *SignedInUsers {
	if x != nil {
		return x.SignedInUsers
	}
	return nil
}

type SignedInUsers struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Users         []*SignedInUser        `protobuf:"bytes,1,rep,name=users,proto3" json:"users,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *SignedInUsers) Reset() {
	*x = SignedInUsers{}
	mi := &file_agent_proto_msgTypes[11]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *SignedInUsers) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*SignedInUsers) ProtoMessage() {}

func (x *SignedInUsers) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[11]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use SignedInUsers.ProtoReflect.Descriptor instead.
func (*SignedInUsers) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{11}
}

func (x *SignedInUsers) GetUsers() []*SignedInUser {
	if x != nil {
		return x.Users
	}
	return nil
}

// A user with at least one active session. Personal data.
type SignedInUser struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Stable identity of the account, which a job names to run as this user: the SID on Windows, the uid on Linux.
	Id string `protobuf:"bytes,1,opt,name=id,proto3" json:"id,omitempty"`
	// DOMAIN\name on Windows, the user name on Linux.
	Account       string         `protobuf:"bytes,2,opt,name=account,proto3" json:"account,omitempty"`
	Sessions      []*UserSession `protobuf:"bytes,3,rep,name=sessions,proto3" json:"sessions,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *SignedInUser) Reset() {
	*x = SignedInUser{}
	mi := &file_agent_proto_msgTypes[12]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *SignedInUser) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*SignedInUser) ProtoMessage() {}

func (x *SignedInUser) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[12]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use SignedInUser.ProtoReflect.Descriptor instead.
func (*SignedInUser) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{12}
}

func (x *SignedInUser) GetId() string {
	if x != nil {
		return x.Id
	}
	return ""
}

func (x *SignedInUser) GetAccount() string {
	if x != nil {
		return x.Account
	}
	return ""
}

func (x *SignedInUser) GetSessions() []*UserSession {
	if x != nil {
		return x.Sessions
	}
	return nil
}

type UserSession struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// The Windows session number or the systemd-logind session id.
	Id string `protobuf:"bytes,1,opt,name=id,proto3" json:"id,omitempty"`
	// The session on the local screen of the endpoint; otherwise a remote desktop or remote graphical session.
	Console       bool `protobuf:"varint,2,opt,name=console,proto3" json:"console,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *UserSession) Reset() {
	*x = UserSession{}
	mi := &file_agent_proto_msgTypes[13]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *UserSession) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*UserSession) ProtoMessage() {}

func (x *UserSession) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[13]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use UserSession.ProtoReflect.Descriptor instead.
func (*UserSession) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{13}
}

func (x *UserSession) GetId() string {
	if x != nil {
		return x.Id
	}
	return ""
}

func (x *UserSession) GetConsole() bool {
	if x != nil {
		return x.Console
	}
	return false
}

type PeerStatus struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Version of the installed binary; empty when unknown or not installed.
	Version string       `protobuf:"bytes,1,opt,name=version,proto3" json:"version,omitempty"`
	State   ServiceState `protobuf:"varint,2,opt,name=state,proto3,enum=fleeto.agent.v1.ServiceState" json:"state,omitempty"`
	// Why the service is not running, e.g. the error of the last start attempt. Free text, at most 500 characters.
	Detail        string `protobuf:"bytes,3,opt,name=detail,proto3" json:"detail,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *PeerStatus) Reset() {
	*x = PeerStatus{}
	mi := &file_agent_proto_msgTypes[14]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PeerStatus) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PeerStatus) ProtoMessage() {}

func (x *PeerStatus) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[14]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PeerStatus.ProtoReflect.Descriptor instead.
func (*PeerStatus) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{14}
}

func (x *PeerStatus) GetVersion() string {
	if x != nil {
		return x.Version
	}
	return ""
}

func (x *PeerStatus) GetState() ServiceState {
	if x != nil {
		return x.State
	}
	return ServiceState_SERVICE_STATE_UNSPECIFIED
}

func (x *PeerStatus) GetDetail() string {
	if x != nil {
		return x.Detail
	}
	return ""
}

// Liveness probe, e.g. when a second connection with the same certificate arrives.
type Ping struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Nonce         uint64                 `protobuf:"varint,1,opt,name=nonce,proto3" json:"nonce,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *Ping) Reset() {
	*x = Ping{}
	mi := &file_agent_proto_msgTypes[15]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *Ping) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*Ping) ProtoMessage() {}

func (x *Ping) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[15]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use Ping.ProtoReflect.Descriptor instead.
func (*Ping) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{15}
}

func (x *Ping) GetNonce() uint64 {
	if x != nil {
		return x.Nonce
	}
	return 0
}

type Pong struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Nonce         uint64                 `protobuf:"varint,1,opt,name=nonce,proto3" json:"nonce,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *Pong) Reset() {
	*x = Pong{}
	mi := &file_agent_proto_msgTypes[16]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *Pong) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*Pong) ProtoMessage() {}

func (x *Pong) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[16]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use Pong.ProtoReflect.Descriptor instead.
func (*Pong) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{16}
}

func (x *Pong) GetNonce() uint64 {
	if x != nil {
		return x.Nonce
	}
	return 0
}

type InventoryRequest struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *InventoryRequest) Reset() {
	*x = InventoryRequest{}
	mi := &file_agent_proto_msgTypes[17]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *InventoryRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*InventoryRequest) ProtoMessage() {}

func (x *InventoryRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[17]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use InventoryRequest.ProtoReflect.Descriptor instead.
func (*InventoryRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{17}
}

// Asks the agent to run checks of its applied signed configuration now, outside their interval (a technician clicked
// "Run now" or "Reset"). Not signed: it can only start checks the agent already verified in a signed configuration, never
// add or change one, and the agent rate-limits it per check and in total. Unknown ids are ignored. Older agents ignore
// the whole message.
type RunChecksNow struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// CheckSpec ids; at most 100 are honoured.
	CheckIds []string `protobuf:"bytes,1,rep,name=check_ids,json=checkIds,proto3" json:"check_ids,omitempty"`
	// Id of the request in the server database, for logs.
	RequestId     string `protobuf:"bytes,2,opt,name=request_id,json=requestId,proto3" json:"request_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RunChecksNow) Reset() {
	*x = RunChecksNow{}
	mi := &file_agent_proto_msgTypes[18]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RunChecksNow) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RunChecksNow) ProtoMessage() {}

func (x *RunChecksNow) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[18]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RunChecksNow.ProtoReflect.Descriptor instead.
func (*RunChecksNow) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{18}
}

func (x *RunChecksNow) GetCheckIds() []string {
	if x != nil {
		return x.CheckIds
	}
	return nil
}

func (x *RunChecksNow) GetRequestId() string {
	if x != nil {
		return x.RequestId
	}
	return ""
}

type InventoryReport struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Hex SHA-256 over the deterministic serialization of inventory, computed by the agent.
	Hash          string     `protobuf:"bytes,1,opt,name=hash,proto3" json:"hash,omitempty"`
	Inventory     *Inventory `protobuf:"bytes,2,opt,name=inventory,proto3" json:"inventory,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *InventoryReport) Reset() {
	*x = InventoryReport{}
	mi := &file_agent_proto_msgTypes[19]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *InventoryReport) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*InventoryReport) ProtoMessage() {}

func (x *InventoryReport) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[19]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use InventoryReport.ProtoReflect.Descriptor instead.
func (*InventoryReport) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{19}
}

func (x *InventoryReport) GetHash() string {
	if x != nil {
		return x.Hash
	}
	return ""
}

func (x *InventoryReport) GetInventory() *Inventory {
	if x != nil {
		return x.Inventory
	}
	return nil
}

type Inventory struct {
	state                protoimpl.MessageState `protogen:"open.v1"`
	Hostname             string                 `protobuf:"bytes,1,opt,name=hostname,proto3" json:"hostname,omitempty"`
	Os                   *OsInfo                `protobuf:"bytes,2,opt,name=os,proto3" json:"os,omitempty"`
	Manufacturer         string                 `protobuf:"bytes,3,opt,name=manufacturer,proto3" json:"manufacturer,omitempty"`
	Model                string                 `protobuf:"bytes,4,opt,name=model,proto3" json:"model,omitempty"`
	SerialNumber         string                 `protobuf:"bytes,5,opt,name=serial_number,json=serialNumber,proto3" json:"serial_number,omitempty"`
	CpuModel             string                 `protobuf:"bytes,6,opt,name=cpu_model,json=cpuModel,proto3" json:"cpu_model,omitempty"`
	CpuCores             uint32                 `protobuf:"varint,7,opt,name=cpu_cores,json=cpuCores,proto3" json:"cpu_cores,omitempty"`
	CpuLogicalProcessors uint32                 `protobuf:"varint,8,opt,name=cpu_logical_processors,json=cpuLogicalProcessors,proto3" json:"cpu_logical_processors,omitempty"`
	MemoryTotalBytes     uint64                 `protobuf:"varint,9,opt,name=memory_total_bytes,json=memoryTotalBytes,proto3" json:"memory_total_bytes,omitempty"`
	Disks                []*Disk                `protobuf:"bytes,10,rep,name=disks,proto3" json:"disks,omitempty"`
	NetworkInterfaces    []*NetworkInterface    `protobuf:"bytes,11,rep,name=network_interfaces,json=networkInterfaces,proto3" json:"network_interfaces,omitempty"`
	Software             []*SoftwareItem        `protobuf:"bytes,12,rep,name=software,proto3" json:"software,omitempty"`
	BootTime             *timestamppb.Timestamp `protobuf:"bytes,13,opt,name=boot_time,json=bootTime,proto3" json:"boot_time,omitempty"`
	Domain               string                 `protobuf:"bytes,14,opt,name=domain,proto3" json:"domain,omitempty"`
	// User name of the interactive console session, empty when nobody is logged on. Personal data.
	LoggedOnUser string `protobuf:"bytes,15,opt,name=logged_on_user,json=loggedOnUser,proto3" json:"logged_on_user,omitempty"`
	// Services on the endpoint (Windows services, systemd units, launchd jobs), for picking a service in a check. 0.2.0.
	Services []*ServiceItem `protobuf:"bytes,16,rep,name=services,proto3" json:"services,omitempty"`
	// The id of the Action1 agent installed next to the Fleeto agent, read on the endpoint itself (0.4.0). Empty when
	// Action1 is not installed or the id cannot be read. Patch state is matched on it instead of on the host name.
	Action1AgentId string `protobuf:"bytes,17,opt,name=action1_agent_id,json=action1AgentId,proto3" json:"action1_agent_id,omitempty"`
	// Whether the endpoint has a graphical desktop that remote control can show (0.6.0): "graphical" or "none". Linux:
	// graphical when a display manager is installed, the active session of seat0 is graphical or an X server runs. Windows:
	// none on Server Core and Nano Server, graphical otherwise. Empty when an older agent does not report it or it cannot
	// be read; the server then keeps offering remote control as before.
	Desktop string `protobuf:"bytes,18,opt,name=desktop,proto3" json:"desktop,omitempty"`
	// Where automatic Windows Update stands (0.7.0), Windows only: "turned_off" (the agent turned it off), "policy" (the
	// configuration asks for it, but a group policy sets Windows Update, so the agent left it), "no_action1" (the configuration
	// asks for it, but the Action1 agent is not installed) or "untouched" (the configuration does not ask for it). Empty on other
	// platforms and from older agents.
	WindowsUpdate string `protobuf:"bytes,19,opt,name=windows_update,json=windowsUpdate,proto3" json:"windows_update,omitempty"`
	// What vulnerability matching needs of the distribution and its packages (0.8.0), Linux only. Absent from older agents and on
	// other platforms; the server then shows "Update the agent to see vulnerabilities".
	Packages *PackageInfo `protobuf:"bytes,20,opt,name=packages,proto3" json:"packages,omitempty"`
	// The time zone of the endpoint (0.9.0), for patch rounds in the endpoint's own time: the IANA name on Linux (/etc/timezone,
	// else the target of /etc/localtime, e.g. "Europe/Brussels"), the Windows name on Windows (e.g. "Romance Standard Time"). Empty
	// when it cannot be read and from older agents; the server then uses UTC.
	TimeZone string `protobuf:"bytes,21,opt,name=time_zone,json=timeZone,proto3" json:"time_zone,omitempty"`
	// Where the distribution's own automatic updates stand (0.9.0), Linux only: "turned_off" (the agent turned unattended-upgrades or
	// dnf-automatic off), "kept" (the configuration asks for it, but somebody else configured them, so the agent left them), "none"
	// (neither is installed or enabled) or "untouched" (the configuration does not ask for it; the agent undid its own change). Empty
	// on other platforms and from older agents.
	DistributionUpdates string `protobuf:"bytes,22,opt,name=distribution_updates,json=distributionUpdates,proto3" json:"distribution_updates,omitempty"`
	unknownFields       protoimpl.UnknownFields
	sizeCache           protoimpl.SizeCache
}

func (x *Inventory) Reset() {
	*x = Inventory{}
	mi := &file_agent_proto_msgTypes[20]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *Inventory) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*Inventory) ProtoMessage() {}

func (x *Inventory) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[20]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use Inventory.ProtoReflect.Descriptor instead.
func (*Inventory) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{20}
}

func (x *Inventory) GetHostname() string {
	if x != nil {
		return x.Hostname
	}
	return ""
}

func (x *Inventory) GetOs() *OsInfo {
	if x != nil {
		return x.Os
	}
	return nil
}

func (x *Inventory) GetManufacturer() string {
	if x != nil {
		return x.Manufacturer
	}
	return ""
}

func (x *Inventory) GetModel() string {
	if x != nil {
		return x.Model
	}
	return ""
}

func (x *Inventory) GetSerialNumber() string {
	if x != nil {
		return x.SerialNumber
	}
	return ""
}

func (x *Inventory) GetCpuModel() string {
	if x != nil {
		return x.CpuModel
	}
	return ""
}

func (x *Inventory) GetCpuCores() uint32 {
	if x != nil {
		return x.CpuCores
	}
	return 0
}

func (x *Inventory) GetCpuLogicalProcessors() uint32 {
	if x != nil {
		return x.CpuLogicalProcessors
	}
	return 0
}

func (x *Inventory) GetMemoryTotalBytes() uint64 {
	if x != nil {
		return x.MemoryTotalBytes
	}
	return 0
}

func (x *Inventory) GetDisks() []*Disk {
	if x != nil {
		return x.Disks
	}
	return nil
}

func (x *Inventory) GetNetworkInterfaces() []*NetworkInterface {
	if x != nil {
		return x.NetworkInterfaces
	}
	return nil
}

func (x *Inventory) GetSoftware() []*SoftwareItem {
	if x != nil {
		return x.Software
	}
	return nil
}

func (x *Inventory) GetBootTime() *timestamppb.Timestamp {
	if x != nil {
		return x.BootTime
	}
	return nil
}

func (x *Inventory) GetDomain() string {
	if x != nil {
		return x.Domain
	}
	return ""
}

func (x *Inventory) GetLoggedOnUser() string {
	if x != nil {
		return x.LoggedOnUser
	}
	return ""
}

func (x *Inventory) GetServices() []*ServiceItem {
	if x != nil {
		return x.Services
	}
	return nil
}

func (x *Inventory) GetAction1AgentId() string {
	if x != nil {
		return x.Action1AgentId
	}
	return ""
}

func (x *Inventory) GetDesktop() string {
	if x != nil {
		return x.Desktop
	}
	return ""
}

func (x *Inventory) GetWindowsUpdate() string {
	if x != nil {
		return x.WindowsUpdate
	}
	return ""
}

func (x *Inventory) GetPackages() *PackageInfo {
	if x != nil {
		return x.Packages
	}
	return nil
}

func (x *Inventory) GetTimeZone() string {
	if x != nil {
		return x.TimeZone
	}
	return ""
}

func (x *Inventory) GetDistributionUpdates() string {
	if x != nil {
		return x.DistributionUpdates
	}
	return ""
}

// The distribution and the state of its package manager (0.8.0), read on every inventory: a restart that is required or an apt
// update changes it without a reboot.
type PackageInfo struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// ID and VERSION_ID of /etc/os-release, e.g. "ubuntu" and "22.04", "debian" and "12", "almalinux" and "9.4".
	DistributionId      string `protobuf:"bytes,1,opt,name=distribution_id,json=distributionId,proto3" json:"distribution_id,omitempty"`
	DistributionVersion string `protobuf:"bytes,2,opt,name=distribution_version,json=distributionVersion,proto3" json:"distribution_version,omitempty"`
	// "proxmox-ve" on a Proxmox VE host (Debian with pve-manager), empty otherwise.
	DistributionVariant string `protobuf:"bytes,3,opt,name=distribution_variant,json=distributionVariant,proto3" json:"distribution_variant,omitempty"`
	// The pve-manager version on a Proxmox VE host, e.g. "8.2.4".
	DistributionVariantVersion string `protobuf:"bytes,4,opt,name=distribution_variant_version,json=distributionVariantVersion,proto3" json:"distribution_variant_version,omitempty"`
	// "dpkg" or "rpm".
	PackageManager string `protobuf:"bytes,5,opt,name=package_manager,json=packageManager,proto3" json:"package_manager,omitempty"`
	// The Ubuntu Pro services that are enabled, e.g. "esm-infra", "esm-apps", from /var/lib/ubuntu-advantage/status.json.
	UbuntuProServices []string `protobuf:"bytes,6,rep,name=ubuntu_pro_services,json=ubuntuProServices,proto3" json:"ubuntu_pro_services,omitempty"`
	// Canonical Livepatch (Ubuntu) or kpatch (RHEL family) has patched the running kernel.
	LivepatchActive bool `protobuf:"varint,7,opt,name=livepatch_active,json=livepatchActive,proto3" json:"livepatch_active,omitempty"`
	// The CVE identifiers Livepatch reports as fixed in the running kernel, uppercase. Empty for kpatch.
	LivepatchFixes []string `protobuf:"bytes,8,rep,name=livepatch_fixes,json=livepatchFixes,proto3" json:"livepatch_fixes,omitempty"`
	// /var/run/reboot-required exists (dpkg) or needs-restarting -r says so (rpm).
	RestartRequired bool `protobuf:"varint,9,opt,name=restart_required,json=restartRequired,proto3" json:"restart_required,omitempty"`
	// dpkg only: "ok" when the apt lists were read, "missing" when there are none (a minimal image removed them), "unreadable"
	// when they could not be read. Empty on rpm.
	PackageLists string `protobuf:"bytes,10,opt,name=package_lists,json=packageLists,proto3" json:"package_lists,omitempty"`
	// dpkg only: the newest modification time of the apt lists, so the server can show lists that are old.
	PackageListsUpdatedAt *timestamppb.Timestamp `protobuf:"bytes,11,opt,name=package_lists_updated_at,json=packageListsUpdatedAt,proto3" json:"package_lists_updated_at,omitempty"`
	// rpm only: the module streams that are enabled, as "name:stream" (e.g. "container-tools:rhel8"), from /etc/dnf/modules.d. The
	// packages of a stream carry no %{MODULARITYLABEL} on AlmaLinux 8, so the server takes the stream from here (0.8.0).
	ModuleStreams []string `protobuf:"bytes,12,rep,name=module_streams,json=moduleStreams,proto3" json:"module_streams,omitempty"`
	// The installed packages could not be read, so Inventory.software is empty or incomplete and says nothing about what is installed. An
	// older agent does not send it; the server then takes an empty list on a supported distribution the same way (0.9.1).
	PackagesUnreadable bool `protobuf:"varint,13,opt,name=packages_unreadable,json=packagesUnreadable,proto3" json:"packages_unreadable,omitempty"`
	unknownFields      protoimpl.UnknownFields
	sizeCache          protoimpl.SizeCache
}

func (x *PackageInfo) Reset() {
	*x = PackageInfo{}
	mi := &file_agent_proto_msgTypes[21]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PackageInfo) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PackageInfo) ProtoMessage() {}

func (x *PackageInfo) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[21]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PackageInfo.ProtoReflect.Descriptor instead.
func (*PackageInfo) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{21}
}

func (x *PackageInfo) GetDistributionId() string {
	if x != nil {
		return x.DistributionId
	}
	return ""
}

func (x *PackageInfo) GetDistributionVersion() string {
	if x != nil {
		return x.DistributionVersion
	}
	return ""
}

func (x *PackageInfo) GetDistributionVariant() string {
	if x != nil {
		return x.DistributionVariant
	}
	return ""
}

func (x *PackageInfo) GetDistributionVariantVersion() string {
	if x != nil {
		return x.DistributionVariantVersion
	}
	return ""
}

func (x *PackageInfo) GetPackageManager() string {
	if x != nil {
		return x.PackageManager
	}
	return ""
}

func (x *PackageInfo) GetUbuntuProServices() []string {
	if x != nil {
		return x.UbuntuProServices
	}
	return nil
}

func (x *PackageInfo) GetLivepatchActive() bool {
	if x != nil {
		return x.LivepatchActive
	}
	return false
}

func (x *PackageInfo) GetLivepatchFixes() []string {
	if x != nil {
		return x.LivepatchFixes
	}
	return nil
}

func (x *PackageInfo) GetRestartRequired() bool {
	if x != nil {
		return x.RestartRequired
	}
	return false
}

func (x *PackageInfo) GetPackageLists() string {
	if x != nil {
		return x.PackageLists
	}
	return ""
}

func (x *PackageInfo) GetPackageListsUpdatedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.PackageListsUpdatedAt
	}
	return nil
}

func (x *PackageInfo) GetModuleStreams() []string {
	if x != nil {
		return x.ModuleStreams
	}
	return nil
}

func (x *PackageInfo) GetPackagesUnreadable() bool {
	if x != nil {
		return x.PackagesUnreadable
	}
	return false
}

type ServiceItem struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// The name a service check uses: the Windows service name, the systemd unit name or the launchd label.
	Name        string `protobuf:"bytes,1,opt,name=name,proto3" json:"name,omitempty"`
	DisplayName string `protobuf:"bytes,2,opt,name=display_name,json=displayName,proto3" json:"display_name,omitempty"`
	// automatic, automatic_delayed, manual, disabled, or empty when unknown.
	StartType string `protobuf:"bytes,3,opt,name=start_type,json=startType,proto3" json:"start_type,omitempty"`
	// running, stopped, starting, stopping, paused, or empty when unknown.
	State         string `protobuf:"bytes,4,opt,name=state,proto3" json:"state,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *ServiceItem) Reset() {
	*x = ServiceItem{}
	mi := &file_agent_proto_msgTypes[22]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *ServiceItem) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*ServiceItem) ProtoMessage() {}

func (x *ServiceItem) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[22]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use ServiceItem.ProtoReflect.Descriptor instead.
func (*ServiceItem) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{22}
}

func (x *ServiceItem) GetName() string {
	if x != nil {
		return x.Name
	}
	return ""
}

func (x *ServiceItem) GetDisplayName() string {
	if x != nil {
		return x.DisplayName
	}
	return ""
}

func (x *ServiceItem) GetStartType() string {
	if x != nil {
		return x.StartType
	}
	return ""
}

func (x *ServiceItem) GetState() string {
	if x != nil {
		return x.State
	}
	return ""
}

type Disk struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Mount         string                 `protobuf:"bytes,1,opt,name=mount,proto3" json:"mount,omitempty"`
	Filesystem    string                 `protobuf:"bytes,2,opt,name=filesystem,proto3" json:"filesystem,omitempty"`
	TotalBytes    uint64                 `protobuf:"varint,3,opt,name=total_bytes,json=totalBytes,proto3" json:"total_bytes,omitempty"`
	FreeBytes     uint64                 `protobuf:"varint,4,opt,name=free_bytes,json=freeBytes,proto3" json:"free_bytes,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *Disk) Reset() {
	*x = Disk{}
	mi := &file_agent_proto_msgTypes[23]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *Disk) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*Disk) ProtoMessage() {}

func (x *Disk) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[23]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use Disk.ProtoReflect.Descriptor instead.
func (*Disk) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{23}
}

func (x *Disk) GetMount() string {
	if x != nil {
		return x.Mount
	}
	return ""
}

func (x *Disk) GetFilesystem() string {
	if x != nil {
		return x.Filesystem
	}
	return ""
}

func (x *Disk) GetTotalBytes() uint64 {
	if x != nil {
		return x.TotalBytes
	}
	return 0
}

func (x *Disk) GetFreeBytes() uint64 {
	if x != nil {
		return x.FreeBytes
	}
	return 0
}

type NetworkInterface struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Name          string                 `protobuf:"bytes,1,opt,name=name,proto3" json:"name,omitempty"`
	MacAddress    string                 `protobuf:"bytes,2,opt,name=mac_address,json=macAddress,proto3" json:"mac_address,omitempty"`
	IpAddresses   []string               `protobuf:"bytes,3,rep,name=ip_addresses,json=ipAddresses,proto3" json:"ip_addresses,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *NetworkInterface) Reset() {
	*x = NetworkInterface{}
	mi := &file_agent_proto_msgTypes[24]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *NetworkInterface) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*NetworkInterface) ProtoMessage() {}

func (x *NetworkInterface) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[24]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use NetworkInterface.ProtoReflect.Descriptor instead.
func (*NetworkInterface) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{24}
}

func (x *NetworkInterface) GetName() string {
	if x != nil {
		return x.Name
	}
	return ""
}

func (x *NetworkInterface) GetMacAddress() string {
	if x != nil {
		return x.MacAddress
	}
	return ""
}

func (x *NetworkInterface) GetIpAddresses() []string {
	if x != nil {
		return x.IpAddresses
	}
	return nil
}

type SoftwareItem struct {
	state     protoimpl.MessageState `protogen:"open.v1"`
	Name      string                 `protobuf:"bytes,1,opt,name=name,proto3" json:"name,omitempty"`
	Version   string                 `protobuf:"bytes,2,opt,name=version,proto3" json:"version,omitempty"`
	Publisher string                 `protobuf:"bytes,3,opt,name=publisher,proto3" json:"publisher,omitempty"`
	// As reported by the OS, e.g. "20260114". Free text.
	InstallDate string `protobuf:"bytes,4,opt,name=install_date,json=installDate,proto3" json:"install_date,omitempty"`
	// Linux packages (0.8.0); empty from older agents and on other platforms.
	// The source package: ${source:Package} of dpkg, the name part of %{SOURCERPM} of rpm.
	SourceName string `protobuf:"bytes,5,opt,name=source_name,json=sourceName,proto3" json:"source_name,omitempty"`
	// The version of the source package: ${source:Version} of dpkg, the version-release part of %{SOURCERPM} of rpm.
	SourceVersion string `protobuf:"bytes,6,opt,name=source_version,json=sourceVersion,proto3" json:"source_version,omitempty"`
	// The epoch: of the dpkg version, or %{EPOCH} of rpm; 0 when there is none.
	Epoch uint32 `protobuf:"varint,7,opt,name=epoch,proto3" json:"epoch,omitempty"`
	// ${Architecture} of dpkg, %{ARCH} of rpm.
	Architecture string `protobuf:"bytes,8,opt,name=architecture,proto3" json:"architecture,omitempty"`
	// Where the package came from. dpkg: the Origin of the apt list the package belongs to ("Ubuntu", "UbuntuESM",
	// "UbuntuESMApps", "Debian", "Proxmox", "Docker", ...), or "local" when it is in no list. rpm: %{VENDOR} ("AlmaLinux", ...).
	Origin string `protobuf:"bytes,9,opt,name=origin,proto3" json:"origin,omitempty"`
	// %{MODULARITYLABEL} of rpm (AlmaLinux 8 modules), e.g. "nginx:1.20:8070020230215123456:9edba152"; empty otherwise.
	ModuleStream  string `protobuf:"bytes,10,opt,name=module_stream,json=moduleStream,proto3" json:"module_stream,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *SoftwareItem) Reset() {
	*x = SoftwareItem{}
	mi := &file_agent_proto_msgTypes[25]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *SoftwareItem) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*SoftwareItem) ProtoMessage() {}

func (x *SoftwareItem) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[25]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use SoftwareItem.ProtoReflect.Descriptor instead.
func (*SoftwareItem) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{25}
}

func (x *SoftwareItem) GetName() string {
	if x != nil {
		return x.Name
	}
	return ""
}

func (x *SoftwareItem) GetVersion() string {
	if x != nil {
		return x.Version
	}
	return ""
}

func (x *SoftwareItem) GetPublisher() string {
	if x != nil {
		return x.Publisher
	}
	return ""
}

func (x *SoftwareItem) GetInstallDate() string {
	if x != nil {
		return x.InstallDate
	}
	return ""
}

func (x *SoftwareItem) GetSourceName() string {
	if x != nil {
		return x.SourceName
	}
	return ""
}

func (x *SoftwareItem) GetSourceVersion() string {
	if x != nil {
		return x.SourceVersion
	}
	return ""
}

func (x *SoftwareItem) GetEpoch() uint32 {
	if x != nil {
		return x.Epoch
	}
	return 0
}

func (x *SoftwareItem) GetArchitecture() string {
	if x != nil {
		return x.Architecture
	}
	return ""
}

func (x *SoftwareItem) GetOrigin() string {
	if x != nil {
		return x.Origin
	}
	return ""
}

func (x *SoftwareItem) GetModuleStream() string {
	if x != nil {
		return x.ModuleStream
	}
	return ""
}

// A batch of results. The agent keeps the batch on disk until it receives a BatchAck with the same sequence.
// Sequence numbers are per endpoint, start at 1 and increase by one per batch; they survive agent restarts.
// Resending an acknowledged sequence is harmless: the server acknowledges it again without storing it twice.
// At most 500 results per batch.
type CheckResultBatch struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Sequence      uint64                 `protobuf:"varint,1,opt,name=sequence,proto3" json:"sequence,omitempty"`
	Results       []*CheckResult         `protobuf:"bytes,2,rep,name=results,proto3" json:"results,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *CheckResultBatch) Reset() {
	*x = CheckResultBatch{}
	mi := &file_agent_proto_msgTypes[26]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *CheckResultBatch) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*CheckResultBatch) ProtoMessage() {}

func (x *CheckResultBatch) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[26]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use CheckResultBatch.ProtoReflect.Descriptor instead.
func (*CheckResultBatch) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{26}
}

func (x *CheckResultBatch) GetSequence() uint64 {
	if x != nil {
		return x.Sequence
	}
	return 0
}

func (x *CheckResultBatch) GetResults() []*CheckResult {
	if x != nil {
		return x.Results
	}
	return nil
}

type CheckResult struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// CheckSpec.id from the signed configuration.
	CheckId string `protobuf:"bytes,1,opt,name=check_id,json=checkId,proto3" json:"check_id,omitempty"`
	// Configuration version the check ran under.
	ConfigVersion uint64                 `protobuf:"varint,2,opt,name=config_version,json=configVersion,proto3" json:"config_version,omitempty"`
	CollectedAt   *timestamppb.Timestamp `protobuf:"bytes,3,opt,name=collected_at,json=collectedAt,proto3" json:"collected_at,omitempty"`
	Value         float64                `protobuf:"fixed64,4,opt,name=value,proto3" json:"value,omitempty"`
	// Instance of the check, e.g. "C:" for a disk check over every drive; empty when not applicable.
	Target string `protobuf:"bytes,5,opt,name=target,proto3" json:"target,omitempty"`
	// Human-readable detail, e.g. "12.3 GB free of 237 GB".
	Detail string `protobuf:"bytes,6,opt,name=detail,proto3" json:"detail,omitempty"`
	// Non-empty when the check could not run; value is then meaningless.
	Error string `protobuf:"bytes,7,opt,name=error,proto3" json:"error,omitempty"`
	// CPU and memory usage checks only (0.6.0): the processes using the most CPU or memory, at most 10, highest first. Sent
	// when the value reaches "process_list_at" of the check (the lowest of its thresholds, set by the server) and on a manual
	// run, empty otherwise. Holds user names, so it is personal data.
	Processes []*ProcessSample `protobuf:"bytes,8,rep,name=processes,proto3" json:"processes,omitempty"`
	// Script checks only (0.9.0): the output of the script, up to the output limit of the check. Absent from older agents, which
	// report only the first line as detail. Can hold personal data and secrets the script prints.
	ScriptOutput  *ScriptOutput `protobuf:"bytes,9,opt,name=script_output,json=scriptOutput,proto3" json:"script_output,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *CheckResult) Reset() {
	*x = CheckResult{}
	mi := &file_agent_proto_msgTypes[27]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *CheckResult) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*CheckResult) ProtoMessage() {}

func (x *CheckResult) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[27]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use CheckResult.ProtoReflect.Descriptor instead.
func (*CheckResult) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{27}
}

func (x *CheckResult) GetCheckId() string {
	if x != nil {
		return x.CheckId
	}
	return ""
}

func (x *CheckResult) GetConfigVersion() uint64 {
	if x != nil {
		return x.ConfigVersion
	}
	return 0
}

func (x *CheckResult) GetCollectedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.CollectedAt
	}
	return nil
}

func (x *CheckResult) GetValue() float64 {
	if x != nil {
		return x.Value
	}
	return 0
}

func (x *CheckResult) GetTarget() string {
	if x != nil {
		return x.Target
	}
	return ""
}

func (x *CheckResult) GetDetail() string {
	if x != nil {
		return x.Detail
	}
	return ""
}

func (x *CheckResult) GetError() string {
	if x != nil {
		return x.Error
	}
	return ""
}

func (x *CheckResult) GetProcesses() []*ProcessSample {
	if x != nil {
		return x.Processes
	}
	return nil
}

func (x *CheckResult) GetScriptOutput() *ScriptOutput {
	if x != nil {
		return x.ScriptOutput
	}
	return nil
}

// What a script check wrote (0.9.0). stdout is kept first; stderr gets what is left of limit_bytes.
type ScriptOutput struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Valid UTF-8, cut at limit_bytes on a character boundary. Empty when unchanged is true.
	Stdout string `protobuf:"bytes,1,opt,name=stdout,proto3" json:"stdout,omitempty"`
	Stderr string `protobuf:"bytes,2,opt,name=stderr,proto3" json:"stderr,omitempty"`
	// Every byte the script wrote on both streams, also the bytes beyond the limit; more than stdout and stderr together means
	// the output was cut off.
	TotalBytes uint64 `protobuf:"varint,3,opt,name=total_bytes,json=totalBytes,proto3" json:"total_bytes,omitempty"`
	// The output limit the agent applied ("output_limit_kb" of the check, in bytes).
	LimitBytes uint64 `protobuf:"varint,4,opt,name=limit_bytes,json=limitBytes,proto3" json:"limit_bytes,omitempty"`
	// True when stdout and stderr are the same as in the last result of this check the agent sent with output, which is then not
	// sent again. The agent sends the full output at least once a day, so the server finds it within CheckResults retention.
	Unchanged     bool `protobuf:"varint,5,opt,name=unchanged,proto3" json:"unchanged,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *ScriptOutput) Reset() {
	*x = ScriptOutput{}
	mi := &file_agent_proto_msgTypes[28]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *ScriptOutput) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*ScriptOutput) ProtoMessage() {}

func (x *ScriptOutput) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[28]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use ScriptOutput.ProtoReflect.Descriptor instead.
func (*ScriptOutput) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{28}
}

func (x *ScriptOutput) GetStdout() string {
	if x != nil {
		return x.Stdout
	}
	return ""
}

func (x *ScriptOutput) GetStderr() string {
	if x != nil {
		return x.Stderr
	}
	return ""
}

func (x *ScriptOutput) GetTotalBytes() uint64 {
	if x != nil {
		return x.TotalBytes
	}
	return 0
}

func (x *ScriptOutput) GetLimitBytes() uint64 {
	if x != nil {
		return x.LimitBytes
	}
	return 0
}

func (x *ScriptOutput) GetUnchanged() bool {
	if x != nil {
		return x.Unchanged
	}
	return false
}

// One process in the process list of a CPU or memory usage check.
type ProcessSample struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	Pid   uint32                 `protobuf:"varint,1,opt,name=pid,proto3" json:"pid,omitempty"`
	Name  string                 `protobuf:"bytes,2,opt,name=name,proto3" json:"name,omitempty"`
	// Account the process runs as, e.g. "NT AUTHORITY\SYSTEM" or "root"; empty when it cannot be read.
	User string `protobuf:"bytes,3,opt,name=user,proto3" json:"user,omitempty"`
	// CPU usage checks: the process's share of the whole machine over the sample window of the check, in percent.
	CpuPercent float64 `protobuf:"fixed64,4,opt,name=cpu_percent,json=cpuPercent,proto3" json:"cpu_percent,omitempty"`
	// Physical memory in use (working set on Windows, resident set on Linux).
	MemoryBytes   uint64 `protobuf:"varint,5,opt,name=memory_bytes,json=memoryBytes,proto3" json:"memory_bytes,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *ProcessSample) Reset() {
	*x = ProcessSample{}
	mi := &file_agent_proto_msgTypes[29]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *ProcessSample) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*ProcessSample) ProtoMessage() {}

func (x *ProcessSample) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[29]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use ProcessSample.ProtoReflect.Descriptor instead.
func (*ProcessSample) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{29}
}

func (x *ProcessSample) GetPid() uint32 {
	if x != nil {
		return x.Pid
	}
	return 0
}

func (x *ProcessSample) GetName() string {
	if x != nil {
		return x.Name
	}
	return ""
}

func (x *ProcessSample) GetUser() string {
	if x != nil {
		return x.User
	}
	return ""
}

func (x *ProcessSample) GetCpuPercent() float64 {
	if x != nil {
		return x.CpuPercent
	}
	return 0
}

func (x *ProcessSample) GetMemoryBytes() uint64 {
	if x != nil {
		return x.MemoryBytes
	}
	return 0
}

// Sent only after the batch is committed to PostgreSQL.
type BatchAck struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Sequence      uint64                 `protobuf:"varint,1,opt,name=sequence,proto3" json:"sequence,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *BatchAck) Reset() {
	*x = BatchAck{}
	mi := &file_agent_proto_msgTypes[30]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *BatchAck) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*BatchAck) ProtoMessage() {}

func (x *BatchAck) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[30]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use BatchAck.ProtoReflect.Descriptor instead.
func (*BatchAck) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{30}
}

func (x *BatchAck) GetSequence() uint64 {
	if x != nil {
		return x.Sequence
	}
	return 0
}

// Sent when two thirds of the certificate lifetime has passed. Same key pair as the current certificate.
type RenewCertificateRequest struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	CsrDer        []byte                 `protobuf:"bytes,1,opt,name=csr_der,json=csrDer,proto3" json:"csr_der,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RenewCertificateRequest) Reset() {
	*x = RenewCertificateRequest{}
	mi := &file_agent_proto_msgTypes[31]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RenewCertificateRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RenewCertificateRequest) ProtoMessage() {}

func (x *RenewCertificateRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[31]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RenewCertificateRequest.ProtoReflect.Descriptor instead.
func (*RenewCertificateRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{31}
}

func (x *RenewCertificateRequest) GetCsrDer() []byte {
	if x != nil {
		return x.CsrDer
	}
	return nil
}

type RenewCertificateResponse struct {
	state          protoimpl.MessageState `protogen:"open.v1"`
	CertificateDer []byte                 `protobuf:"bytes,1,opt,name=certificate_der,json=certificateDer,proto3" json:"certificate_der,omitempty"`
	// Non-empty when the renewal was refused; the agent keeps its current certificate and retries later.
	Error         string `protobuf:"bytes,2,opt,name=error,proto3" json:"error,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RenewCertificateResponse) Reset() {
	*x = RenewCertificateResponse{}
	mi := &file_agent_proto_msgTypes[32]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RenewCertificateResponse) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RenewCertificateResponse) ProtoMessage() {}

func (x *RenewCertificateResponse) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[32]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RenewCertificateResponse.ProtoReflect.Descriptor instead.
func (*RenewCertificateResponse) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{32}
}

func (x *RenewCertificateResponse) GetCertificateDer() []byte {
	if x != nil {
		return x.CertificateDer
	}
	return nil
}

func (x *RenewCertificateResponse) GetError() string {
	if x != nil {
		return x.Error
	}
	return ""
}

// Asks the agent to scan its volumes now (a technician clicked "Scan now", or a Disk free check turned warning). Not signed:
// it can only start the scan the agent already does, never change what is sent. The agent honours it only on a managed
// configuration, runs at most one scan at a time and ignores a request within 15 minutes of the start of the previous scan.
// Older agents ignore the whole message.
type StorageScanRequest struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Id of the request in the server database, echoed in the reports of the scan it started.
	RequestId     string `protobuf:"bytes,1,opt,name=request_id,json=requestId,proto3" json:"request_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *StorageScanRequest) Reset() {
	*x = StorageScanRequest{}
	mi := &file_agent_proto_msgTypes[33]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *StorageScanRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*StorageScanRequest) ProtoMessage() {}

func (x *StorageScanRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[33]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use StorageScanRequest.ProtoReflect.Descriptor instead.
func (*StorageScanRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{33}
}

func (x *StorageScanRequest) GetRequestId() string {
	if x != nil {
		return x.RequestId
	}
	return ""
}

type StorageScanReport struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Random id of this volume scan (UUID), the idempotency key on the server.
	ScanId string `protobuf:"bytes,1,opt,name=scan_id,json=scanId,proto3" json:"scan_id,omitempty"`
	// "C:" on Windows, the mount point on Linux, as Disk.mount.
	Volume     string                 `protobuf:"bytes,2,opt,name=volume,proto3" json:"volume,omitempty"`
	Filesystem string                 `protobuf:"bytes,3,opt,name=filesystem,proto3" json:"filesystem,omitempty"`
	TotalBytes uint64                 `protobuf:"varint,4,opt,name=total_bytes,json=totalBytes,proto3" json:"total_bytes,omitempty"`
	FreeBytes  uint64                 `protobuf:"varint,5,opt,name=free_bytes,json=freeBytes,proto3" json:"free_bytes,omitempty"`
	StartedAt  *timestamppb.Timestamp `protobuf:"bytes,6,opt,name=started_at,json=startedAt,proto3" json:"started_at,omitempty"`
	DurationMs uint32                 `protobuf:"varint,7,opt,name=duration_ms,json=durationMs,proto3" json:"duration_ms,omitempty"`
	Method     StorageScanMethod      `protobuf:"varint,8,opt,name=method,proto3,enum=fleeto.agent.v1.StorageScanMethod" json:"method,omitempty"`
	// False when the scan stopped early (time limit, error) or skipped parts it could not read; sizes are then at least the
	// values given. error says why.
	Complete bool   `protobuf:"varint,9,opt,name=complete,proto3" json:"complete,omitempty"`
	Error    string `protobuf:"bytes,10,opt,name=error,proto3" json:"error,omitempty"`
	// The largest folders of the volume, at most 300, largest first, the volume root first of all. A folder's size counts
	// everything below it. Because a folder is never smaller than a folder in it, the parent of every folder listed is listed.
	Folders []*StorageFolder `protobuf:"bytes,11,rep,name=folders,proto3" json:"folders,omitempty"`
	// The largest files of the volume, at most 50, largest first.
	Files       []*StorageFile `protobuf:"bytes,12,rep,name=files,proto3" json:"files,omitempty"`
	FileCount   uint64         `protobuf:"varint,13,opt,name=file_count,json=fileCount,proto3" json:"file_count,omitempty"`
	FolderCount uint64         `protobuf:"varint,14,opt,name=folder_count,json=folderCount,proto3" json:"folder_count,omitempty"`
	// StorageScanRequest.request_id of the request that started the scan; empty for a scheduled scan.
	RequestId     string `protobuf:"bytes,15,opt,name=request_id,json=requestId,proto3" json:"request_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *StorageScanReport) Reset() {
	*x = StorageScanReport{}
	mi := &file_agent_proto_msgTypes[34]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *StorageScanReport) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*StorageScanReport) ProtoMessage() {}

func (x *StorageScanReport) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[34]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use StorageScanReport.ProtoReflect.Descriptor instead.
func (*StorageScanReport) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{34}
}

func (x *StorageScanReport) GetScanId() string {
	if x != nil {
		return x.ScanId
	}
	return ""
}

func (x *StorageScanReport) GetVolume() string {
	if x != nil {
		return x.Volume
	}
	return ""
}

func (x *StorageScanReport) GetFilesystem() string {
	if x != nil {
		return x.Filesystem
	}
	return ""
}

func (x *StorageScanReport) GetTotalBytes() uint64 {
	if x != nil {
		return x.TotalBytes
	}
	return 0
}

func (x *StorageScanReport) GetFreeBytes() uint64 {
	if x != nil {
		return x.FreeBytes
	}
	return 0
}

func (x *StorageScanReport) GetStartedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.StartedAt
	}
	return nil
}

func (x *StorageScanReport) GetDurationMs() uint32 {
	if x != nil {
		return x.DurationMs
	}
	return 0
}

func (x *StorageScanReport) GetMethod() StorageScanMethod {
	if x != nil {
		return x.Method
	}
	return StorageScanMethod_STORAGE_SCAN_METHOD_UNSPECIFIED
}

func (x *StorageScanReport) GetComplete() bool {
	if x != nil {
		return x.Complete
	}
	return false
}

func (x *StorageScanReport) GetError() string {
	if x != nil {
		return x.Error
	}
	return ""
}

func (x *StorageScanReport) GetFolders() []*StorageFolder {
	if x != nil {
		return x.Folders
	}
	return nil
}

func (x *StorageScanReport) GetFiles() []*StorageFile {
	if x != nil {
		return x.Files
	}
	return nil
}

func (x *StorageScanReport) GetFileCount() uint64 {
	if x != nil {
		return x.FileCount
	}
	return 0
}

func (x *StorageScanReport) GetFolderCount() uint64 {
	if x != nil {
		return x.FolderCount
	}
	return 0
}

func (x *StorageScanReport) GetRequestId() string {
	if x != nil {
		return x.RequestId
	}
	return ""
}

type StorageFolder struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Full path with the platform separator (C:\Users\Public, /var/log); the volume root is C:\ or the mount point.
	Path string `protobuf:"bytes,1,opt,name=path,proto3" json:"path,omitempty"`
	// Size on disk in bytes of everything below the folder.
	SizeBytes uint64 `protobuf:"varint,2,opt,name=size_bytes,json=sizeBytes,proto3" json:"size_bytes,omitempty"`
	// Files and folders below the folder, at every depth.
	FileCount     uint64 `protobuf:"varint,3,opt,name=file_count,json=fileCount,proto3" json:"file_count,omitempty"`
	FolderCount   uint64 `protobuf:"varint,4,opt,name=folder_count,json=folderCount,proto3" json:"folder_count,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *StorageFolder) Reset() {
	*x = StorageFolder{}
	mi := &file_agent_proto_msgTypes[35]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *StorageFolder) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*StorageFolder) ProtoMessage() {}

func (x *StorageFolder) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[35]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use StorageFolder.ProtoReflect.Descriptor instead.
func (*StorageFolder) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{35}
}

func (x *StorageFolder) GetPath() string {
	if x != nil {
		return x.Path
	}
	return ""
}

func (x *StorageFolder) GetSizeBytes() uint64 {
	if x != nil {
		return x.SizeBytes
	}
	return 0
}

func (x *StorageFolder) GetFileCount() uint64 {
	if x != nil {
		return x.FileCount
	}
	return 0
}

func (x *StorageFolder) GetFolderCount() uint64 {
	if x != nil {
		return x.FolderCount
	}
	return 0
}

type StorageFile struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	Path  string                 `protobuf:"bytes,1,opt,name=path,proto3" json:"path,omitempty"`
	// Size on disk in bytes.
	SizeBytes     uint64                 `protobuf:"varint,2,opt,name=size_bytes,json=sizeBytes,proto3" json:"size_bytes,omitempty"`
	ModifiedAt    *timestamppb.Timestamp `protobuf:"bytes,3,opt,name=modified_at,json=modifiedAt,proto3" json:"modified_at,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *StorageFile) Reset() {
	*x = StorageFile{}
	mi := &file_agent_proto_msgTypes[36]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *StorageFile) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*StorageFile) ProtoMessage() {}

func (x *StorageFile) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[36]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use StorageFile.ProtoReflect.Descriptor instead.
func (*StorageFile) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{36}
}

func (x *StorageFile) GetPath() string {
	if x != nil {
		return x.Path
	}
	return ""
}

func (x *StorageFile) GetSizeBytes() uint64 {
	if x != nil {
		return x.SizeBytes
	}
	return 0
}

func (x *StorageFile) GetModifiedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.ModifiedAt
	}
	return nil
}

// Sent after the StorageScanReport with this scan_id is committed to PostgreSQL (or was already); the agent then deletes it.
type StorageScanAck struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	ScanId        string                 `protobuf:"bytes,1,opt,name=scan_id,json=scanId,proto3" json:"scan_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *StorageScanAck) Reset() {
	*x = StorageScanAck{}
	mi := &file_agent_proto_msgTypes[37]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *StorageScanAck) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*StorageScanAck) ProtoMessage() {}

func (x *StorageScanAck) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[37]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use StorageScanAck.ProtoReflect.Descriptor instead.
func (*StorageScanAck) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{37}
}

func (x *StorageScanAck) GetScanId() string {
	if x != nil {
		return x.ScanId
	}
	return ""
}

// Asks the agent to scan now ("Scan now" on the Patches tab). Not signed: it can only start the scan the agent already does. The
// agent honours it only on a managed configuration with a patch scan interval, runs one scan at a time and ignores a request within
// 15 minutes of the start of the previous scan. It always answers with a PatchScanStatus. Older agents ignore the whole message.
type PatchScanRequest struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Id of the request in the server database, echoed in the report of the scan it started.
	RequestId     string `protobuf:"bytes,1,opt,name=request_id,json=requestId,proto3" json:"request_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *PatchScanRequest) Reset() {
	*x = PatchScanRequest{}
	mi := &file_agent_proto_msgTypes[38]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchScanRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchScanRequest) ProtoMessage() {}

func (x *PatchScanRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[38]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchScanRequest.ProtoReflect.Descriptor instead.
func (*PatchScanRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{38}
}

func (x *PatchScanRequest) GetRequestId() string {
	if x != nil {
		return x.RequestId
	}
	return ""
}

// Where the patch scans of the agent stand, for the Patches tab (0.9.0): sent when it changes and after every connect, never on a
// timer. It decides nothing on the server. An older gateway ignores it.
type PatchScanStatus struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	State PatchScanState         `protobuf:"varint,1,opt,name=state,proto3,enum=fleeto.agent.v1.PatchScanState" json:"state,omitempty"`
	// Why, for REFUSED, and INTERRUPTED for an IDLE agent that repeats an interrupted scan; unspecified otherwise.
	Reason PatchScanReason `protobuf:"varint,2,opt,name=reason,proto3,enum=fleeto.agent.v1.PatchScanReason" json:"reason,omitempty"`
	// PatchScanRequest.request_id this answers, empty for a scheduled scan.
	RequestId string `protobuf:"bytes,3,opt,name=request_id,json=requestId,proto3" json:"request_id,omitempty"`
	// RUNNING: milliseconds since the scan started. The server derives the start from its own clock.
	ElapsedMs     uint64 `protobuf:"varint,4,opt,name=elapsed_ms,json=elapsedMs,proto3" json:"elapsed_ms,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *PatchScanStatus) Reset() {
	*x = PatchScanStatus{}
	mi := &file_agent_proto_msgTypes[39]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchScanStatus) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchScanStatus) ProtoMessage() {}

func (x *PatchScanStatus) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[39]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchScanStatus.ProtoReflect.Descriptor instead.
func (*PatchScanStatus) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{39}
}

func (x *PatchScanStatus) GetState() PatchScanState {
	if x != nil {
		return x.State
	}
	return PatchScanState_PATCH_SCAN_STATE_UNSPECIFIED
}

func (x *PatchScanStatus) GetReason() PatchScanReason {
	if x != nil {
		return x.Reason
	}
	return PatchScanReason_PATCH_SCAN_REASON_UNSPECIFIED
}

func (x *PatchScanStatus) GetRequestId() string {
	if x != nil {
		return x.RequestId
	}
	return ""
}

func (x *PatchScanStatus) GetElapsedMs() uint64 {
	if x != nil {
		return x.ElapsedMs
	}
	return 0
}

type PatchScanReport struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Random id of this scan (UUID), the idempotency key on the server.
	ScanId     string                 `protobuf:"bytes,1,opt,name=scan_id,json=scanId,proto3" json:"scan_id,omitempty"`
	StartedAt  *timestamppb.Timestamp `protobuf:"bytes,2,opt,name=started_at,json=startedAt,proto3" json:"started_at,omitempty"`
	DurationMs uint32                 `protobuf:"varint,3,opt,name=duration_ms,json=durationMs,proto3" json:"duration_ms,omitempty"`
	// "apt" or "dnf" (0.9.0 step 1), "windows_update" (step 2): the Windows Update Agent.
	Engine string `protobuf:"bytes,4,opt,name=engine,proto3" json:"engine,omitempty"`
	// Empty when the scan read everything; otherwise what went wrong, in words for the Patches tab (a held package lock, a repository
	// that could not be read, an interrupted dpkg). updates then holds what could be read, which may be nothing.
	Problem string `protobuf:"bytes,5,opt,name=problem,proto3" json:"problem,omitempty"`
	// The endpoint waits for a restart to finish earlier updates.
	RestartRequired bool `protobuf:"varint,6,opt,name=restart_required,json=restartRequired,proto3" json:"restart_required,omitempty"`
	// The missing updates, at most 2,000.
	Updates []*PatchUpdate `protobuf:"bytes,7,rep,name=updates,proto3" json:"updates,omitempty"`
	// PatchScanRequest.request_id of the request that started the scan; empty for a scheduled scan.
	RequestId string `protobuf:"bytes,8,opt,name=request_id,json=requestId,proto3" json:"request_id,omitempty"`
	// True when updates was cut at 2,000.
	Truncated bool `protobuf:"varint,9,opt,name=truncated,proto3" json:"truncated,omitempty"`
	// Windows: where the Windows Update Agent searched (0.9.0 step 2): "wsus" (a group policy points the endpoint at a WSUS server),
	// "microsoft_update" (the Microsoft Update service is registered, so Office, SQL Server and .NET updates are included) or
	// "windows_update". Empty on Linux.
	Source string `protobuf:"bytes,10,opt,name=source,proto3" json:"source,omitempty"`
	// Windows: the WSUS server of a group policy (WUServer), as host and port only; empty otherwise.
	SourceServer  string `protobuf:"bytes,11,opt,name=source_server,json=sourceServer,proto3" json:"source_server,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *PatchScanReport) Reset() {
	*x = PatchScanReport{}
	mi := &file_agent_proto_msgTypes[40]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchScanReport) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchScanReport) ProtoMessage() {}

func (x *PatchScanReport) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[40]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchScanReport.ProtoReflect.Descriptor instead.
func (*PatchScanReport) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{40}
}

func (x *PatchScanReport) GetScanId() string {
	if x != nil {
		return x.ScanId
	}
	return ""
}

func (x *PatchScanReport) GetStartedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.StartedAt
	}
	return nil
}

func (x *PatchScanReport) GetDurationMs() uint32 {
	if x != nil {
		return x.DurationMs
	}
	return 0
}

func (x *PatchScanReport) GetEngine() string {
	if x != nil {
		return x.Engine
	}
	return ""
}

func (x *PatchScanReport) GetProblem() string {
	if x != nil {
		return x.Problem
	}
	return ""
}

func (x *PatchScanReport) GetRestartRequired() bool {
	if x != nil {
		return x.RestartRequired
	}
	return false
}

func (x *PatchScanReport) GetUpdates() []*PatchUpdate {
	if x != nil {
		return x.Updates
	}
	return nil
}

func (x *PatchScanReport) GetRequestId() string {
	if x != nil {
		return x.RequestId
	}
	return ""
}

func (x *PatchScanReport) GetTruncated() bool {
	if x != nil {
		return x.Truncated
	}
	return false
}

func (x *PatchScanReport) GetSource() string {
	if x != nil {
		return x.Source
	}
	return ""
}

func (x *PatchScanReport) GetSourceServer() string {
	if x != nil {
		return x.SourceServer
	}
	return ""
}

// One missing update. Linux: one package the upgrade would change.
type PatchUpdate struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Linux: "name:architecture" (e.g. "libssl3:amd64", "openssl.x86_64" becomes "openssl:x86_64").
	Id string `protobuf:"bytes,1,opt,name=id,proto3" json:"id,omitempty"`
	// Linux: the package name.
	Name string `protobuf:"bytes,2,opt,name=name,proto3" json:"name,omitempty"`
	// Linux: the version the upgrade would install; empty for a package the upgrade would remove.
	Version string `protobuf:"bytes,3,opt,name=version,proto3" json:"version,omitempty"`
	// Linux: the version installed now; empty for a package the upgrade would newly install (a new dependency).
	InstalledVersion string `protobuf:"bytes,4,opt,name=installed_version,json=installedVersion,proto3" json:"installed_version,omitempty"`
	// Linux: "security" when it comes from a security archive or advisory, "other" otherwise.
	Classification string `protobuf:"bytes,5,opt,name=classification,proto3" json:"classification,omitempty"`
	// Linux: the archive or repository it comes from, such as "jammy-security", "bookworm", "baseos" or "pve-no-subscription".
	Origin string `protobuf:"bytes,6,opt,name=origin,proto3" json:"origin,omitempty"`
	// Linux: the advisory the tool names for it (an ALSA on AlmaLinux), empty when none.
	Advisory string `protobuf:"bytes,7,opt,name=advisory,proto3" json:"advisory,omitempty"`
	// Linux: the severity the tool names for it (AlmaLinux updateinfo: "Critical", "Important", "Moderate", "Low"), empty when none.
	Severity string `protobuf:"bytes,8,opt,name=severity,proto3" json:"severity,omitempty"`
	// Held back by the administrator (apt-mark hold, dnf versionlock): the upgrade leaves it alone.
	Held bool `protobuf:"varint,9,opt,name=held,proto3" json:"held,omitempty"`
	// The upgrade would remove this package (apt dist-upgrade).
	Removal bool `protobuf:"varint,10,opt,name=removal,proto3" json:"removal,omitempty"`
	// Windows (0.9.0 step 2). id is "UpdateID:RevisionNumber" of the Windows Update Agent, name its title, version empty,
	// classification the name of its first update classification category ("Security Updates", "Critical Updates", "Updates",
	// "Update Rollups", "Definition Updates", "Feature Packs", "Service Packs", "Tools", "Drivers", "Upgrades"), severity its
	// MsrcSeverity ("Critical", "Important", "Moderate", "Low", or empty), origin empty.
	// The KB numbers it names, as "KB5031354".
	KbNumbers []string `protobuf:"bytes,11,rep,name=kb_numbers,json=kbNumbers,proto3" json:"kb_numbers,omitempty"`
	// LastDeploymentChangeTime: when Microsoft released this revision.
	ReleasedAt *timestamppb.Timestamp `protobuf:"bytes,12,opt,name=released_at,json=releasedAt,proto3" json:"released_at,omitempty"`
	// The CVE identifiers it fixes (CveIDs), uppercase.
	Cves []string `protobuf:"bytes,13,rep,name=cves,proto3" json:"cves,omitempty"`
	// MaxDownloadSize in bytes; 0 when unknown.
	SizeBytes uint64 `protobuf:"varint,14,opt,name=size_bytes,json=sizeBytes,proto3" json:"size_bytes,omitempty"`
	// IsDownloaded: the files are on the endpoint already.
	Downloaded bool `protobuf:"varint,15,opt,name=downloaded,proto3" json:"downloaded,omitempty"`
	// InstallationBehavior.RebootBehavior is not "never": installing it may need a restart.
	RestartRequired bool `protobuf:"varint,16,opt,name=restart_required,json=restartRequired,proto3" json:"restart_required,omitempty"`
	// IsMandatory.
	Mandatory bool `protobuf:"varint,17,opt,name=mandatory,proto3" json:"mandatory,omitempty"`
	// A driver (Type = 2).
	IsDriver bool `protobuf:"varint,18,opt,name=is_driver,json=isDriver,proto3" json:"is_driver,omitempty"`
	// A feature update or upgrade of Windows itself (classification "Upgrades").
	IsFeatureUpdate bool `protobuf:"varint,19,opt,name=is_feature_update,json=isFeatureUpdate,proto3" json:"is_feature_update,omitempty"`
	unknownFields   protoimpl.UnknownFields
	sizeCache       protoimpl.SizeCache
}

func (x *PatchUpdate) Reset() {
	*x = PatchUpdate{}
	mi := &file_agent_proto_msgTypes[41]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchUpdate) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchUpdate) ProtoMessage() {}

func (x *PatchUpdate) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[41]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchUpdate.ProtoReflect.Descriptor instead.
func (*PatchUpdate) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{41}
}

func (x *PatchUpdate) GetId() string {
	if x != nil {
		return x.Id
	}
	return ""
}

func (x *PatchUpdate) GetName() string {
	if x != nil {
		return x.Name
	}
	return ""
}

func (x *PatchUpdate) GetVersion() string {
	if x != nil {
		return x.Version
	}
	return ""
}

func (x *PatchUpdate) GetInstalledVersion() string {
	if x != nil {
		return x.InstalledVersion
	}
	return ""
}

func (x *PatchUpdate) GetClassification() string {
	if x != nil {
		return x.Classification
	}
	return ""
}

func (x *PatchUpdate) GetOrigin() string {
	if x != nil {
		return x.Origin
	}
	return ""
}

func (x *PatchUpdate) GetAdvisory() string {
	if x != nil {
		return x.Advisory
	}
	return ""
}

func (x *PatchUpdate) GetSeverity() string {
	if x != nil {
		return x.Severity
	}
	return ""
}

func (x *PatchUpdate) GetHeld() bool {
	if x != nil {
		return x.Held
	}
	return false
}

func (x *PatchUpdate) GetRemoval() bool {
	if x != nil {
		return x.Removal
	}
	return false
}

func (x *PatchUpdate) GetKbNumbers() []string {
	if x != nil {
		return x.KbNumbers
	}
	return nil
}

func (x *PatchUpdate) GetReleasedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.ReleasedAt
	}
	return nil
}

func (x *PatchUpdate) GetCves() []string {
	if x != nil {
		return x.Cves
	}
	return nil
}

func (x *PatchUpdate) GetSizeBytes() uint64 {
	if x != nil {
		return x.SizeBytes
	}
	return 0
}

func (x *PatchUpdate) GetDownloaded() bool {
	if x != nil {
		return x.Downloaded
	}
	return false
}

func (x *PatchUpdate) GetRestartRequired() bool {
	if x != nil {
		return x.RestartRequired
	}
	return false
}

func (x *PatchUpdate) GetMandatory() bool {
	if x != nil {
		return x.Mandatory
	}
	return false
}

func (x *PatchUpdate) GetIsDriver() bool {
	if x != nil {
		return x.IsDriver
	}
	return false
}

func (x *PatchUpdate) GetIsFeatureUpdate() bool {
	if x != nil {
		return x.IsFeatureUpdate
	}
	return false
}

// Sent after the PatchScanReport with this scan_id is committed to PostgreSQL (or was already); the agent then deletes it.
type PatchScanAck struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	ScanId        string                 `protobuf:"bytes,1,opt,name=scan_id,json=scanId,proto3" json:"scan_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *PatchScanAck) Reset() {
	*x = PatchScanAck{}
	mi := &file_agent_proto_msgTypes[42]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchScanAck) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchScanAck) ProtoMessage() {}

func (x *PatchScanAck) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[42]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchScanAck.ProtoReflect.Descriptor instead.
func (*PatchScanAck) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{42}
}

func (x *PatchScanAck) GetScanId() string {
	if x != nil {
		return x.ScanId
	}
	return ""
}

type SignedConfig struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Serialized AgentConfig.
	Payload []byte `protobuf:"bytes,1,opt,name=payload,proto3" json:"payload,omitempty"`
	// ed25519 over "fleeto-agent-config-v1" || 0x00 || payload.
	Signature     []byte `protobuf:"bytes,2,opt,name=signature,proto3" json:"signature,omitempty"`
	KeyId         string `protobuf:"bytes,3,opt,name=key_id,json=keyId,proto3" json:"key_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *SignedConfig) Reset() {
	*x = SignedConfig{}
	mi := &file_agent_proto_msgTypes[43]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *SignedConfig) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*SignedConfig) ProtoMessage() {}

func (x *SignedConfig) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[43]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use SignedConfig.ProtoReflect.Descriptor instead.
func (*SignedConfig) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{43}
}

func (x *SignedConfig) GetPayload() []byte {
	if x != nil {
		return x.Payload
	}
	return nil
}

func (x *SignedConfig) GetSignature() []byte {
	if x != nil {
		return x.Signature
	}
	return nil
}

func (x *SignedConfig) GetKeyId() string {
	if x != nil {
		return x.KeyId
	}
	return ""
}

// The agent accepts a configuration only when the signature verifies against the pinned instance signing key,
// instance_id and endpoint_id equal its own, and version is higher than the applied version.
type AgentConfig struct {
	state                    protoimpl.MessageState `protogen:"open.v1"`
	InstanceId               string                 `protobuf:"bytes,1,opt,name=instance_id,json=instanceId,proto3" json:"instance_id,omitempty"`
	EndpointId               string                 `protobuf:"bytes,2,opt,name=endpoint_id,json=endpointId,proto3" json:"endpoint_id,omitempty"`
	Version                  uint64                 `protobuf:"varint,3,opt,name=version,proto3" json:"version,omitempty"`
	IssuedAt                 *timestamppb.Timestamp `protobuf:"bytes,4,opt,name=issued_at,json=issuedAt,proto3" json:"issued_at,omitempty"`
	Tier                     Tier                   `protobuf:"varint,5,opt,name=tier,proto3,enum=fleeto.agent.v1.Tier" json:"tier,omitempty"`
	HeartbeatIntervalSeconds uint32                 `protobuf:"varint,6,opt,name=heartbeat_interval_seconds,json=heartbeatIntervalSeconds,proto3" json:"heartbeat_interval_seconds,omitempty"`
	InventoryIntervalSeconds uint32                 `protobuf:"varint,7,opt,name=inventory_interval_seconds,json=inventoryIntervalSeconds,proto3" json:"inventory_interval_seconds,omitempty"`
	// Always empty for TIER_AGENT_ONLY; the agent ignores checks on an agent-only configuration anyway.
	Checks []*CheckSpec `protobuf:"bytes,8,rep,name=checks,proto3" json:"checks,omitempty"`
	// Hours between two scheduled storage scans (0.6.0); 0 for none. Only on TIER_MANAGED; the agent never scans an agent-only
	// endpoint, also not on a StorageScanRequest.
	StorageScanIntervalHours uint32 `protobuf:"varint,9,opt,name=storage_scan_interval_hours,json=storageScanIntervalHours,proto3" json:"storage_scan_interval_hours,omitempty"`
	// Turn automatic Windows Update off (0.7.0): set by the server only for a managed Windows endpoint whose enabled patch policy
	// asks for it and that Action1 reports. The agent sets NoAutoUpdate = 1 under
	// HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU only when the value is missing and the Action1 agent is installed,
	// remembers that it did, and removes it again when this is false; a value somebody else set (a group policy) wins and is never
	// changed. Never true on TIER_AGENT_ONLY; the agent ignores it there. Older agents ignore the field. From 0.9.0 also set for an
	// endpoint Fleeto patches itself (the configuration then carries patch_scan_interval_hours), where the agent needs no Action1 agent.
	TurnOffWindowsUpdate bool `protobuf:"varint,10,opt,name=turn_off_windows_update,json=turnOffWindowsUpdate,proto3" json:"turn_off_windows_update,omitempty"`
	// Hours between two scheduled patch scans (0.9.0); 0 for none. Set by the server only for a managed endpoint whose patch engine is
	// Fleeto (PatchEngineRules); never on TIER_AGENT_ONLY, where the agent ignores it and also ignores a PatchScanRequest. Older agents
	// ignore the field.
	PatchScanIntervalHours uint32 `protobuf:"varint,11,opt,name=patch_scan_interval_hours,json=patchScanIntervalHours,proto3" json:"patch_scan_interval_hours,omitempty"`
	// Windows (0.9.0): register the Microsoft Update service (Office, SQL Server, .NET) while a patch policy of engine Fleeto asks for
	// it, never when a WSUS is configured. The agent records that it registered it and removes only its own registration when this is
	// false. A scan never registers anything. Only with patch_scan_interval_hours.
	MicrosoftUpdate bool `protobuf:"varint,12,opt,name=microsoft_update,json=microsoftUpdate,proto3" json:"microsoft_update,omitempty"`
	// Linux (0.9.0): turn unattended-upgrades (dpkg) or dnf-automatic (rpm) off while a patch policy of engine Fleeto asks for it, so
	// only its rounds install updates. The agent changes only what it can undo (a marker records it) and never a file or timer
	// somebody else wrote; Inventory.distribution_updates reports the state. Only with patch_scan_interval_hours.
	TurnOffDistributionUpdates bool `protobuf:"varint,13,opt,name=turn_off_distribution_updates,json=turnOffDistributionUpdates,proto3" json:"turn_off_distribution_updates,omitempty"`
	// Windows (0.9.0): the scans also search drivers, because the patch policy of engine Fleeto installs them. Only with
	// patch_scan_interval_hours.
	PatchIncludeDrivers bool `protobuf:"varint,14,opt,name=patch_include_drivers,json=patchIncludeDrivers,proto3" json:"patch_include_drivers,omitempty"`
	unknownFields       protoimpl.UnknownFields
	sizeCache           protoimpl.SizeCache
}

func (x *AgentConfig) Reset() {
	*x = AgentConfig{}
	mi := &file_agent_proto_msgTypes[44]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *AgentConfig) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*AgentConfig) ProtoMessage() {}

func (x *AgentConfig) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[44]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use AgentConfig.ProtoReflect.Descriptor instead.
func (*AgentConfig) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{44}
}

func (x *AgentConfig) GetInstanceId() string {
	if x != nil {
		return x.InstanceId
	}
	return ""
}

func (x *AgentConfig) GetEndpointId() string {
	if x != nil {
		return x.EndpointId
	}
	return ""
}

func (x *AgentConfig) GetVersion() uint64 {
	if x != nil {
		return x.Version
	}
	return 0
}

func (x *AgentConfig) GetIssuedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.IssuedAt
	}
	return nil
}

func (x *AgentConfig) GetTier() Tier {
	if x != nil {
		return x.Tier
	}
	return Tier_TIER_UNSPECIFIED
}

func (x *AgentConfig) GetHeartbeatIntervalSeconds() uint32 {
	if x != nil {
		return x.HeartbeatIntervalSeconds
	}
	return 0
}

func (x *AgentConfig) GetInventoryIntervalSeconds() uint32 {
	if x != nil {
		return x.InventoryIntervalSeconds
	}
	return 0
}

func (x *AgentConfig) GetChecks() []*CheckSpec {
	if x != nil {
		return x.Checks
	}
	return nil
}

func (x *AgentConfig) GetStorageScanIntervalHours() uint32 {
	if x != nil {
		return x.StorageScanIntervalHours
	}
	return 0
}

func (x *AgentConfig) GetTurnOffWindowsUpdate() bool {
	if x != nil {
		return x.TurnOffWindowsUpdate
	}
	return false
}

func (x *AgentConfig) GetPatchScanIntervalHours() uint32 {
	if x != nil {
		return x.PatchScanIntervalHours
	}
	return 0
}

func (x *AgentConfig) GetMicrosoftUpdate() bool {
	if x != nil {
		return x.MicrosoftUpdate
	}
	return false
}

func (x *AgentConfig) GetTurnOffDistributionUpdates() bool {
	if x != nil {
		return x.TurnOffDistributionUpdates
	}
	return false
}

func (x *AgentConfig) GetPatchIncludeDrivers() bool {
	if x != nil {
		return x.PatchIncludeDrivers
	}
	return false
}

type CheckSpec struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// CheckDefinition id.
	Id              string    `protobuf:"bytes,1,opt,name=id,proto3" json:"id,omitempty"`
	Type            CheckType `protobuf:"varint,2,opt,name=type,proto3,enum=fleeto.agent.v1.CheckType" json:"type,omitempty"`
	IntervalSeconds uint32    `protobuf:"varint,3,opt,name=interval_seconds,json=intervalSeconds,proto3" json:"interval_seconds,omitempty"`
	// Type-specific parameters, validated by the server (CheckCatalog) and checked again by the agent:
	//   CHECK_TYPE_DISK_FREE: "drive" ("C:", "/var" or "*").
	//   CHECK_TYPE_SERVICE_RUNNING: "service".
	//   CHECK_TYPE_CPU_USAGE: optional "sample_seconds" (default 60, at most the interval).
	//   CHECK_TYPE_CPU_USAGE and CHECK_TYPE_MEMORY_USAGE: "process_list_at", set by the server only: the value from which the
	//     result carries its process list (CheckResult.processes). Without it only a manual run carries one.
	//   CHECK_TYPE_PING: "host", optional "count" (1-10, default 3).
	//   CHECK_TYPE_TCP_PORT: "host", "port", optional "timeout_seconds" (1-60, default 5).
	//   CHECK_TYPE_HTTP: "url", optional "expected_status" (default "200-399"), "contains", "timeout_seconds" (default 10),
	//     "ignore_certificate_errors" ("true"/"false"); certificate thresholds are applied by the server only.
	//   CHECK_TYPE_PROCESS_RUNNING: "process".
	//   CHECK_TYPE_FILE: "path", "condition" (exists, missing, size, age).
	//   CHECK_TYPE_CERTIFICATE_EXPIRY: "location" (store, path), "store" (LocalMachine\Name) or "path", optional "subject".
	//   CHECK_TYPE_EVENT_LOG: "log", optional "source", "event_ids" (comma-separated), "level" (critical, error, warning, any),
	//     "window_minutes" (1-1440, default 60).
	//   CHECK_TYPE_SECURITY_CENTER: "component" (antivirus, firewall).
	//   CHECK_TYPE_SCRIPT: "script" (script id), "timeout_seconds" (5-300, at most the interval), optional "output_limit_kb"
	//     (1-256, default 8: how much output is reported); the script itself is in `script`.
	//     Without `script` the check cannot run and "unavailable" says why (deleted, not approved, another client).
	//   CHECK_TYPE_RAID_STATE: "array" ("*" or an md array such as md2).
	//   CHECK_TYPE_DISK_HEALTH and CHECK_TYPE_DISK_TEMPERATURE: "disk" ("*" or a disk such as sda, sata1 or nvme0n1).
	//   CHECK_TYPE_VIRTUAL_MACHINE: "vm" (the name of a virtual machine, or its id on Proxmox VE).
	Parameters map[string]string `protobuf:"bytes,4,rep,name=parameters,proto3" json:"parameters,omitempty" protobuf_key:"bytes,1,opt,name=key" protobuf_val:"bytes,2,opt,name=value"`
	// CHECK_TYPE_SCRIPT only: the library script version to run, covered by the configuration signature (0.2.0).
	Script        *ScriptJob `protobuf:"bytes,5,opt,name=script,proto3" json:"script,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *CheckSpec) Reset() {
	*x = CheckSpec{}
	mi := &file_agent_proto_msgTypes[45]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *CheckSpec) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*CheckSpec) ProtoMessage() {}

func (x *CheckSpec) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[45]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use CheckSpec.ProtoReflect.Descriptor instead.
func (*CheckSpec) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{45}
}

func (x *CheckSpec) GetId() string {
	if x != nil {
		return x.Id
	}
	return ""
}

func (x *CheckSpec) GetType() CheckType {
	if x != nil {
		return x.Type
	}
	return CheckType_CHECK_TYPE_UNSPECIFIED
}

func (x *CheckSpec) GetIntervalSeconds() uint32 {
	if x != nil {
		return x.IntervalSeconds
	}
	return 0
}

func (x *CheckSpec) GetParameters() map[string]string {
	if x != nil {
		return x.Parameters
	}
	return nil
}

func (x *CheckSpec) GetScript() *ScriptJob {
	if x != nil {
		return x.Script
	}
	return nil
}

type ConfigApplied struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	ConfigVersion uint64                 `protobuf:"varint,1,opt,name=config_version,json=configVersion,proto3" json:"config_version,omitempty"`
	// Non-empty when the agent refused the configuration (bad signature, wrong endpoint, old version).
	Error         string `protobuf:"bytes,2,opt,name=error,proto3" json:"error,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *ConfigApplied) Reset() {
	*x = ConfigApplied{}
	mi := &file_agent_proto_msgTypes[46]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *ConfigApplied) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*ConfigApplied) ProtoMessage() {}

func (x *ConfigApplied) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[46]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use ConfigApplied.ProtoReflect.Descriptor instead.
func (*ConfigApplied) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{46}
}

func (x *ConfigApplied) GetConfigVersion() uint64 {
	if x != nil {
		return x.ConfigVersion
	}
	return 0
}

func (x *ConfigApplied) GetError() string {
	if x != nil {
		return x.Error
	}
	return ""
}

// A job signed by fleeto-signer. The gateway delivers it while it is queued and valid, again after every reconnect; the
// agent verifies the signature against the pinned instance signing key, the instance and endpoint ids, ValidUntil (5 minutes
// clock tolerance) and its own managed tier, runs a job id at most once, and refuses everything else with a JobCompletion.
type SignedJob struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Serialized JobPayload.
	Payload       []byte `protobuf:"bytes,1,opt,name=payload,proto3" json:"payload,omitempty"`
	Signature     []byte `protobuf:"bytes,2,opt,name=signature,proto3" json:"signature,omitempty"`
	KeyId         string `protobuf:"bytes,3,opt,name=key_id,json=keyId,proto3" json:"key_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *SignedJob) Reset() {
	*x = SignedJob{}
	mi := &file_agent_proto_msgTypes[47]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *SignedJob) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*SignedJob) ProtoMessage() {}

func (x *SignedJob) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[47]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use SignedJob.ProtoReflect.Descriptor instead.
func (*SignedJob) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{47}
}

func (x *SignedJob) GetPayload() []byte {
	if x != nil {
		return x.Payload
	}
	return nil
}

func (x *SignedJob) GetSignature() []byte {
	if x != nil {
		return x.Signature
	}
	return nil
}

func (x *SignedJob) GetKeyId() string {
	if x != nil {
		return x.KeyId
	}
	return ""
}

type JobPayload struct {
	state      protoimpl.MessageState `protogen:"open.v1"`
	JobId      string                 `protobuf:"bytes,1,opt,name=job_id,json=jobId,proto3" json:"job_id,omitempty"`
	InstanceId string                 `protobuf:"bytes,2,opt,name=instance_id,json=instanceId,proto3" json:"instance_id,omitempty"`
	EndpointId string                 `protobuf:"bytes,3,opt,name=endpoint_id,json=endpointId,proto3" json:"endpoint_id,omitempty"`
	Type       JobType                `protobuf:"varint,4,opt,name=type,proto3,enum=fleeto.agent.v1.JobType" json:"type,omitempty"`
	ValidUntil *timestamppb.Timestamp `protobuf:"bytes,5,opt,name=valid_until,json=validUntil,proto3" json:"valid_until,omitempty"`
	// Display name of the technician, for the endpoint's log.
	InitiatedBy    string `protobuf:"bytes,6,opt,name=initiated_by,json=initiatedBy,proto3" json:"initiated_by,omitempty"`
	TimeoutSeconds uint32 `protobuf:"varint,7,opt,name=timeout_seconds,json=timeoutSeconds,proto3" json:"timeout_seconds,omitempty"`
	// The agent sends at most this much output (both streams together) and marks the rest truncated.
	MaxOutputBytes uint64     `protobuf:"varint,8,opt,name=max_output_bytes,json=maxOutputBytes,proto3" json:"max_output_bytes,omitempty"`
	Script         *ScriptJob `protobuf:"bytes,9,opt,name=script,proto3" json:"script,omitempty"`
	// Account the script runs under (0.2.1). Unspecified means the service account.
	RunAs JobRunAs `protobuf:"varint,10,opt,name=run_as,json=runAs,proto3,enum=fleeto.agent.v1.JobRunAs" json:"run_as,omitempty"`
	// With JOB_RUN_AS_LOGGED_ON_USER (0.2.2): the user the technician chose, as SignedInUser.id. The script runs in a session of this
	// user only, the console session first; when the user has no active session the job fails. Empty: the console session first,
	// else the first active session.
	RunAsUserId string `protobuf:"bytes,11,opt,name=run_as_user_id,json=runAsUserId,proto3" json:"run_as_user_id,omitempty"`
	// With JOB_TYPE_RESTART (0.6.0): restart the endpoint for a step of a task, or because a user asked for it (0.9.0). The agent runs a fixed command and completes the job
	// only after the endpoint came back with a newer boot time, or when timeout_seconds passed without a restart.
	Restart *RestartJob `protobuf:"bytes,12,opt,name=restart,proto3" json:"restart,omitempty"`
	// With JOB_TYPE_PATCH_INSTALL (0.9.0 step 3): install missing updates with the Windows Update Agent, apt or dnf of the endpoint.
	PatchInstall *PatchInstallJob `protobuf:"bytes,13,opt,name=patch_install,json=patchInstall,proto3" json:"patch_install,omitempty"`
	// With JOB_TYPE_RECOVER_AGENT or JOB_TYPE_RECOVER_WATCHDOG (0.9.0): restart the other Fleeto service.
	Recover *RecoverJob `protobuf:"bytes,14,opt,name=recover,proto3" json:"recover,omitempty"`
	// When fleeto-signer signed the job. An agent that enrolled with enrolled_at refuses a job without it or issued before it.
	IssuedAt      *timestamppb.Timestamp `protobuf:"bytes,15,opt,name=issued_at,json=issuedAt,proto3" json:"issued_at,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *JobPayload) Reset() {
	*x = JobPayload{}
	mi := &file_agent_proto_msgTypes[48]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *JobPayload) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*JobPayload) ProtoMessage() {}

func (x *JobPayload) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[48]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use JobPayload.ProtoReflect.Descriptor instead.
func (*JobPayload) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{48}
}

func (x *JobPayload) GetJobId() string {
	if x != nil {
		return x.JobId
	}
	return ""
}

func (x *JobPayload) GetInstanceId() string {
	if x != nil {
		return x.InstanceId
	}
	return ""
}

func (x *JobPayload) GetEndpointId() string {
	if x != nil {
		return x.EndpointId
	}
	return ""
}

func (x *JobPayload) GetType() JobType {
	if x != nil {
		return x.Type
	}
	return JobType_JOB_TYPE_UNSPECIFIED
}

func (x *JobPayload) GetValidUntil() *timestamppb.Timestamp {
	if x != nil {
		return x.ValidUntil
	}
	return nil
}

func (x *JobPayload) GetInitiatedBy() string {
	if x != nil {
		return x.InitiatedBy
	}
	return ""
}

func (x *JobPayload) GetTimeoutSeconds() uint32 {
	if x != nil {
		return x.TimeoutSeconds
	}
	return 0
}

func (x *JobPayload) GetMaxOutputBytes() uint64 {
	if x != nil {
		return x.MaxOutputBytes
	}
	return 0
}

func (x *JobPayload) GetScript() *ScriptJob {
	if x != nil {
		return x.Script
	}
	return nil
}

func (x *JobPayload) GetRunAs() JobRunAs {
	if x != nil {
		return x.RunAs
	}
	return JobRunAs_JOB_RUN_AS_UNSPECIFIED
}

func (x *JobPayload) GetRunAsUserId() string {
	if x != nil {
		return x.RunAsUserId
	}
	return ""
}

func (x *JobPayload) GetRestart() *RestartJob {
	if x != nil {
		return x.Restart
	}
	return nil
}

func (x *JobPayload) GetPatchInstall() *PatchInstallJob {
	if x != nil {
		return x.PatchInstall
	}
	return nil
}

func (x *JobPayload) GetRecover() *RecoverJob {
	if x != nil {
		return x.Recover
	}
	return nil
}

func (x *JobPayload) GetIssuedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.IssuedAt
	}
	return nil
}

// A recovery has no input (0.9.0): the service that runs it stops the other Fleeto service, ends its process when it does not stop,
// starts it and waits until it connected again. Everything it does is fixed in the agent and the watchdog.
type RecoverJob struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RecoverJob) Reset() {
	*x = RecoverJob{}
	mi := &file_agent_proto_msgTypes[49]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RecoverJob) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RecoverJob) ProtoMessage() {}

func (x *RecoverJob) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[49]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RecoverJob.ProtoReflect.Descriptor instead.
func (*RecoverJob) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{49}
}

// A restart has no command in it: everything the agent does is fixed in the agent.
type RestartJob struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Restart now (0.9.0): a user asked for it and confirmed it, so the endpoint restarts at once, without the minute of notice, and
	// the job does not wait behind other jobs. An older agent ignores this and gives the minute.
	Immediate     bool `protobuf:"varint,1,opt,name=immediate,proto3" json:"immediate,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RestartJob) Reset() {
	*x = RestartJob{}
	mi := &file_agent_proto_msgTypes[50]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RestartJob) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RestartJob) ProtoMessage() {}

func (x *RestartJob) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[50]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RestartJob.ProtoReflect.Descriptor instead.
func (*RestartJob) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{50}
}

func (x *RestartJob) GetImmediate() bool {
	if x != nil {
		return x.Immediate
	}
	return false
}

// Installs updates with the tools of the operating system (0.9.0, PATCHING.md section 5). fleeto-signer composes it from the
// deployment and, later, the patch policy: identifiers, filters and switches, never a command. The agent validates every name and id
// before it passes them to apt, dnf or the Windows Update Agent as arguments, never through a shell, and refuses the job on an
// agent-only configuration or one without a patch scan interval.
//
// The agent scans first, then selects: exactly the named updates (SCOPE_SPECIFIED; one no longer missing is reported as such, never an
// error) or what the filter allows of everything missing (SCOPE_ALL_MISSING). It writes one line per update to stdout, then the
// restart, in a fixed form the server reads for the deployment history:
//
//	fleeto-patch: <status> <id> <title>     status: installed, failed, not-missing, held, excluded
//	fleeto-patch: restart <state>           state: not-required, required, restarting
//
// The output of apt, dnf or the Windows Update Agent is the rest of the output. Exit code 0 when every selected update was installed
// (also when nothing was missing), 1 when one failed or the tool failed. The package manager is never killed: at the timeout the job
// reports JOB_RESULT_TIMED_OUT and the agent refuses another patch job while the process it started still runs. With
// RESTART_IF_REQUIRED and a result that needs a restart, the agent restarts like a restart job (after the notice) and completes the
// job once the endpoint started again with a newer boot time, then scans.
type PatchInstallJob struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	Scope PatchInstallScope      `protobuf:"varint,1,opt,name=scope,proto3,enum=fleeto.agent.v1.PatchInstallScope" json:"scope,omitempty"`
	// SCOPE_SPECIFIED: exactly these, nothing else; at most 100.
	Updates []*PatchInstallUpdate `protobuf:"bytes,2,rep,name=updates,proto3" json:"updates,omitempty"`
	// SCOPE_ALL_MISSING: what of everything missing is installed.
	Filter  *PatchInstallFilter `protobuf:"bytes,3,opt,name=filter,proto3" json:"filter,omitempty"`
	Restart PatchRestart        `protobuf:"varint,4,opt,name=restart,proto3,enum=fleeto.agent.v1.PatchRestart" json:"restart,omitempty"`
	// Seconds between the notice to a signed-in user and the restart, 60 to 86400. On a workstation with a signed-in user the notice is
	// always shown (decided 2026-11-04).
	RestartNoticeSeconds uint32 `protobuf:"varint,5,opt,name=restart_notice_seconds,json=restartNoticeSeconds,proto3" json:"restart_notice_seconds,omitempty"`
	// The text of the notice; empty for the agent's own wording.
	RestartMessage string `protobuf:"bytes,6,opt,name=restart_message,json=restartMessage,proto3" json:"restart_message,omitempty"`
	// Postponing the restart (0.9.0, PATCHING.md section 17, decided 2026-11-30). restart_notice_seconds is the answer time: how long the
	// countdown of the restart notice of Fleeto runs before the endpoint restarts without an answer. This is how long the user can postpone
	// the restart in total, 0 to 86400 seconds, with restart_notice_seconds plus this at most 86400: the agent fixes the latest restart at
	// the installation plus both, which no answer moves. 0 shows the notice without postponing. An agent older than 0.9.0-alpha.13 ignores
	// the fields and shows the notice of the operating system for restart_notice_seconds.
	RestartPostponeLimitSeconds uint32 `protobuf:"varint,7,opt,name=restart_postpone_limit_seconds,json=restartPostponeLimitSeconds,proto3" json:"restart_postpone_limit_seconds,omitempty"`
	// The title and the labels of the Postpone and Restart now buttons of the notice, as the policy sets them; empty for the English default.
	// Drawn as plain text and cut by the agent (title 60, labels 20 characters).
	RestartTitle         string `protobuf:"bytes,8,opt,name=restart_title,json=restartTitle,proto3" json:"restart_title,omitempty"`
	RestartPostponeLabel string `protobuf:"bytes,9,opt,name=restart_postpone_label,json=restartPostponeLabel,proto3" json:"restart_postpone_label,omitempty"`
	RestartNowLabel      string `protobuf:"bytes,10,opt,name=restart_now_label,json=restartNowLabel,proto3" json:"restart_now_label,omitempty"`
	// True when Fleeto counts the endpoint as a server (the class override counts): the notice then offers Restart now only while one user
	// is signed in, so one user never ends the sessions of others on a terminal server.
	RestartServer bool `protobuf:"varint,11,opt,name=restart_server,json=restartServer,proto3" json:"restart_server,omitempty"`
	// Searching again (0.9.0, PATCHING.md section 18.1): the most searches followed by an installation this job does, 0 or 1 for one, at
	// most 3. SCOPE_ALL_MISSING on Windows only. The agent searches again after a pass that installed something, and after the restart when
	// the job allows one, because some updates only apply then; an update it tried is never tried again by the same job.
	MaxPasses uint32 `protobuf:"varint,12,opt,name=max_passes,json=maxPasses,proto3" json:"max_passes,omitempty"`
	// What a pass after the first installs when filter.restrict_to_ids is set: allowed_ids only knows what the last scan before the job
	// found, so the signer writes the filters of the patch policy here. Unset: filter itself.
	RepeatFilter *PatchInstallFilter `protobuf:"bytes,13,opt,name=repeat_filter,json=repeatFilter,proto3" json:"repeat_filter,omitempty"`
	// True only for the installation of one chosen feature update (a new version of Windows) on a workstation (PATCHING.md section 18.4).
	// Without it the agent refuses to install a feature update, and a Windows Server edition refuses it always.
	FeatureUpdate bool `protobuf:"varint,14,opt,name=feature_update,json=featureUpdate,proto3" json:"feature_update,omitempty"`
	// The warning of a server (0.9.0, PATCHING.md section 17.8, decided 2026-12-16): the card of Fleeto only tells the signed-in users when
	// the server restarts, with an OK button that hides it; no postponing and no Restart now. It shows again 15, 10 and 5 minutes before
	// the restart, and the final minute is the notice of the operating system. Set only with restart_server, restart_notice_seconds the time
	// until the final minute and restart_postpone_limit_seconds 0. An agent older than 0.9.0-alpha.25 ignores it and shows its notice
	// without postponing.
	RestartWarning bool `protobuf:"varint,15,opt,name=restart_warning,json=restartWarning,proto3" json:"restart_warning,omitempty"`
	// True for a round of a patch policy: nobody chose this moment for this endpoint, so the agent never restarts a Proxmox VE host for it,
	// whatever restart says, by what it finds on the endpoint itself (two nodes that restart together can cost a cluster its quorum).
	Round bool `protobuf:"varint,16,opt,name=round,proto3" json:"round,omitempty"`
	// The limits of the patch policy (after 0.9.1), for the search before the installation: filter.allowed_ids is judged from what the server
	// keeps of the last scan, and the agent judges its own search again, so an id alone never brings in what the policy leaves out. An
	// update outside the limits is left out (status excluded). Set for a round whose policy has filters or a wait after release, with
	// SCOPE_ALL_MISSING; unset otherwise. An agent older than 0.9.2 ignores it and compares the ids alone.
	Limits *PatchInstallLimits `protobuf:"bytes,17,opt,name=limits,proto3" json:"limits,omitempty"`
	// The limits of a feature update a round installs (after 0.9.1), with feature_update: the update the search of the agent returns must be a
	// feature update whose own title names this Windows and a version up to this one, or nothing is installed. Unset for one a user chose.
	// An agent older than 0.9.2 ignores it.
	FeatureUpdateLimits *FeatureUpdateLimits `protobuf:"bytes,18,opt,name=feature_update_limits,json=featureUpdateLimits,proto3" json:"feature_update_limits,omitempty"`
	unknownFields       protoimpl.UnknownFields
	sizeCache           protoimpl.SizeCache
}

func (x *PatchInstallJob) Reset() {
	*x = PatchInstallJob{}
	mi := &file_agent_proto_msgTypes[51]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchInstallJob) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchInstallJob) ProtoMessage() {}

func (x *PatchInstallJob) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[51]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchInstallJob.ProtoReflect.Descriptor instead.
func (*PatchInstallJob) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{51}
}

func (x *PatchInstallJob) GetScope() PatchInstallScope {
	if x != nil {
		return x.Scope
	}
	return PatchInstallScope_PATCH_INSTALL_SCOPE_UNSPECIFIED
}

func (x *PatchInstallJob) GetUpdates() []*PatchInstallUpdate {
	if x != nil {
		return x.Updates
	}
	return nil
}

func (x *PatchInstallJob) GetFilter() *PatchInstallFilter {
	if x != nil {
		return x.Filter
	}
	return nil
}

func (x *PatchInstallJob) GetRestart() PatchRestart {
	if x != nil {
		return x.Restart
	}
	return PatchRestart_PATCH_RESTART_UNSPECIFIED
}

func (x *PatchInstallJob) GetRestartNoticeSeconds() uint32 {
	if x != nil {
		return x.RestartNoticeSeconds
	}
	return 0
}

func (x *PatchInstallJob) GetRestartMessage() string {
	if x != nil {
		return x.RestartMessage
	}
	return ""
}

func (x *PatchInstallJob) GetRestartPostponeLimitSeconds() uint32 {
	if x != nil {
		return x.RestartPostponeLimitSeconds
	}
	return 0
}

func (x *PatchInstallJob) GetRestartTitle() string {
	if x != nil {
		return x.RestartTitle
	}
	return ""
}

func (x *PatchInstallJob) GetRestartPostponeLabel() string {
	if x != nil {
		return x.RestartPostponeLabel
	}
	return ""
}

func (x *PatchInstallJob) GetRestartNowLabel() string {
	if x != nil {
		return x.RestartNowLabel
	}
	return ""
}

func (x *PatchInstallJob) GetRestartServer() bool {
	if x != nil {
		return x.RestartServer
	}
	return false
}

func (x *PatchInstallJob) GetMaxPasses() uint32 {
	if x != nil {
		return x.MaxPasses
	}
	return 0
}

func (x *PatchInstallJob) GetRepeatFilter() *PatchInstallFilter {
	if x != nil {
		return x.RepeatFilter
	}
	return nil
}

func (x *PatchInstallJob) GetFeatureUpdate() bool {
	if x != nil {
		return x.FeatureUpdate
	}
	return false
}

func (x *PatchInstallJob) GetRestartWarning() bool {
	if x != nil {
		return x.RestartWarning
	}
	return false
}

func (x *PatchInstallJob) GetRound() bool {
	if x != nil {
		return x.Round
	}
	return false
}

func (x *PatchInstallJob) GetLimits() *PatchInstallLimits {
	if x != nil {
		return x.Limits
	}
	return nil
}

func (x *PatchInstallJob) GetFeatureUpdateLimits() *FeatureUpdateLimits {
	if x != nil {
		return x.FeatureUpdateLimits
	}
	return nil
}

// What the agent can judge of a patch policy by its own search. Empty fields do not limit. What only the server knows is not here: on
// Linux the update type, the severity and since when a version waits.
type PatchInstallLimits struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Windows: only these update classifications; "Unknown" stands for every classification PatchUpdate does not name.
	Classifications []string `protobuf:"bytes,1,rep,name=classifications,proto3" json:"classifications,omitempty"`
	// Windows: only these severities ("Unspecified" for updates without one).
	Severities []string `protobuf:"bytes,2,rep,name=severities,proto3" json:"severities,omitempty"`
	// Never these: case-insensitive patterns over the whole title (Windows) or package name (Linux) with * as a wildcard; at most 20.
	ExcludedPatterns []string `protobuf:"bytes,3,rep,name=excluded_patterns,json=excludedPatterns,proto3" json:"excluded_patterns,omitempty"`
	// Windows: only updates released before this time. An update without a release date passes: the server counts from the day it first
	// saw it, which the agent does not know.
	ReleasedBefore *timestamppb.Timestamp `protobuf:"bytes,4,opt,name=released_before,json=releasedBefore,proto3" json:"released_before,omitempty"`
	unknownFields  protoimpl.UnknownFields
	sizeCache      protoimpl.SizeCache
}

func (x *PatchInstallLimits) Reset() {
	*x = PatchInstallLimits{}
	mi := &file_agent_proto_msgTypes[52]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchInstallLimits) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchInstallLimits) ProtoMessage() {}

func (x *PatchInstallLimits) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[52]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchInstallLimits.ProtoReflect.Descriptor instead.
func (*PatchInstallLimits) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{52}
}

func (x *PatchInstallLimits) GetClassifications() []string {
	if x != nil {
		return x.Classifications
	}
	return nil
}

func (x *PatchInstallLimits) GetSeverities() []string {
	if x != nil {
		return x.Severities
	}
	return nil
}

func (x *PatchInstallLimits) GetExcludedPatterns() []string {
	if x != nil {
		return x.ExcludedPatterns
	}
	return nil
}

func (x *PatchInstallLimits) GetReleasedBefore() *timestamppb.Timestamp {
	if x != nil {
		return x.ReleasedBefore
	}
	return nil
}

type FeatureUpdateLimits struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// 10 or 11: the Windows the endpoint runs.
	Product uint32 `protobuf:"varint,1,opt,name=product,proto3" json:"product,omitempty"`
	// The highest version, such as "26H2".
	MaxVersion string `protobuf:"bytes,2,opt,name=max_version,json=maxVersion,proto3" json:"max_version,omitempty"`
	// As PatchInstallLimits.excluded_patterns.
	ExcludedPatterns []string `protobuf:"bytes,3,rep,name=excluded_patterns,json=excludedPatterns,proto3" json:"excluded_patterns,omitempty"`
	unknownFields    protoimpl.UnknownFields
	sizeCache        protoimpl.SizeCache
}

func (x *FeatureUpdateLimits) Reset() {
	*x = FeatureUpdateLimits{}
	mi := &file_agent_proto_msgTypes[53]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *FeatureUpdateLimits) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*FeatureUpdateLimits) ProtoMessage() {}

func (x *FeatureUpdateLimits) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[53]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use FeatureUpdateLimits.ProtoReflect.Descriptor instead.
func (*FeatureUpdateLimits) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{53}
}

func (x *FeatureUpdateLimits) GetProduct() uint32 {
	if x != nil {
		return x.Product
	}
	return 0
}

func (x *FeatureUpdateLimits) GetMaxVersion() string {
	if x != nil {
		return x.MaxVersion
	}
	return ""
}

func (x *FeatureUpdateLimits) GetExcludedPatterns() []string {
	if x != nil {
		return x.ExcludedPatterns
	}
	return nil
}

// One update a technician chose, as the last scan reported it.
type PatchInstallUpdate struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// PatchUpdate.id: "name:architecture" on Linux, "UpdateID:RevisionNumber" on Windows.
	Id string `protobuf:"bytes,1,opt,name=id,proto3" json:"id,omitempty"`
	// For the output only; never passed to a tool.
	Title string `protobuf:"bytes,2,opt,name=title,proto3" json:"title,omitempty"`
	// Linux: the version to install ("name=version" for apt, "name-version" for dnf). Empty on Windows.
	Version       string `protobuf:"bytes,3,opt,name=version,proto3" json:"version,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *PatchInstallUpdate) Reset() {
	*x = PatchInstallUpdate{}
	mi := &file_agent_proto_msgTypes[54]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchInstallUpdate) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchInstallUpdate) ProtoMessage() {}

func (x *PatchInstallUpdate) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[54]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchInstallUpdate.ProtoReflect.Descriptor instead.
func (*PatchInstallUpdate) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{54}
}

func (x *PatchInstallUpdate) GetId() string {
	if x != nil {
		return x.Id
	}
	return ""
}

func (x *PatchInstallUpdate) GetTitle() string {
	if x != nil {
		return x.Title
	}
	return ""
}

func (x *PatchInstallUpdate) GetVersion() string {
	if x != nil {
		return x.Version
	}
	return ""
}

// What SCOPE_ALL_MISSING installs. Empty fields do not filter.
type PatchInstallFilter struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Linux: only updates the scan classified as security.
	SecurityOnly bool `protobuf:"varint,1,opt,name=security_only,json=securityOnly,proto3" json:"security_only,omitempty"`
	// Windows: only these update classifications (Security Updates, Critical Updates, ...).
	Classifications []string `protobuf:"bytes,2,rep,name=classifications,proto3" json:"classifications,omitempty"`
	// Only these severities (Critical, Important, Moderate, Low; "Unspecified" for updates without one).
	Severities []string `protobuf:"bytes,3,rep,name=severities,proto3" json:"severities,omitempty"`
	// Never these: package names (Linux) or a case-insensitive part of the title (Windows); at most 20.
	ExcludedNames []string `protobuf:"bytes,4,rep,name=excluded_names,json=excludedNames,proto3" json:"excluded_names,omitempty"`
	// Only updates released before this time (deferral of a patch policy); unset installs regardless of release.
	ReleasedBefore *timestamppb.Timestamp `protobuf:"bytes,5,opt,name=released_before,json=releasedBefore,proto3" json:"released_before,omitempty"`
	// Windows: also drivers.
	IncludeDrivers bool `protobuf:"varint,6,opt,name=include_drivers,json=includeDrivers,proto3" json:"include_drivers,omitempty"`
	// With restrict_to_ids (0.9.0): only updates with these PatchUpdate.id values, at most 2000. fleeto-signer lists the missing updates
	// whose deferral of the patch policy has passed and, on Linux, that match its severities, which only the server knows. An update the
	// scan before the installation finds that is not listed is left out (status excluded), so a deferral is never skipped.
	AllowedIds    []string `protobuf:"bytes,7,rep,name=allowed_ids,json=allowedIds,proto3" json:"allowed_ids,omitempty"`
	RestrictToIds bool     `protobuf:"varint,8,opt,name=restrict_to_ids,json=restrictToIds,proto3" json:"restrict_to_ids,omitempty"`
	// Windows (0.9.0): never these titles: case-insensitive patterns over the whole title with * as a wildcard, as a patch policy writes
	// them; at most 20. Only used in PatchInstallJob.repeat_filter.
	ExcludedPatterns []string `protobuf:"bytes,9,rep,name=excluded_patterns,json=excludedPatterns,proto3" json:"excluded_patterns,omitempty"`
	// Linux, with restrict_to_ids: the version fleeto-signer judged of each entry of allowed_ids, in the same order and number. The agent
	// installs that version and no other; an update whose version changed since is left out (status excluded). Set for a policy with a wait
	// after release, empty otherwise. An agent older than 0.9.2 ignores it and compares the id alone.
	AllowedVersions []string `protobuf:"bytes,10,rep,name=allowed_versions,json=allowedVersions,proto3" json:"allowed_versions,omitempty"`
	unknownFields   protoimpl.UnknownFields
	sizeCache       protoimpl.SizeCache
}

func (x *PatchInstallFilter) Reset() {
	*x = PatchInstallFilter{}
	mi := &file_agent_proto_msgTypes[55]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *PatchInstallFilter) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*PatchInstallFilter) ProtoMessage() {}

func (x *PatchInstallFilter) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[55]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use PatchInstallFilter.ProtoReflect.Descriptor instead.
func (*PatchInstallFilter) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{55}
}

func (x *PatchInstallFilter) GetSecurityOnly() bool {
	if x != nil {
		return x.SecurityOnly
	}
	return false
}

func (x *PatchInstallFilter) GetClassifications() []string {
	if x != nil {
		return x.Classifications
	}
	return nil
}

func (x *PatchInstallFilter) GetSeverities() []string {
	if x != nil {
		return x.Severities
	}
	return nil
}

func (x *PatchInstallFilter) GetExcludedNames() []string {
	if x != nil {
		return x.ExcludedNames
	}
	return nil
}

func (x *PatchInstallFilter) GetReleasedBefore() *timestamppb.Timestamp {
	if x != nil {
		return x.ReleasedBefore
	}
	return nil
}

func (x *PatchInstallFilter) GetIncludeDrivers() bool {
	if x != nil {
		return x.IncludeDrivers
	}
	return false
}

func (x *PatchInstallFilter) GetAllowedIds() []string {
	if x != nil {
		return x.AllowedIds
	}
	return nil
}

func (x *PatchInstallFilter) GetRestrictToIds() bool {
	if x != nil {
		return x.RestrictToIds
	}
	return false
}

func (x *PatchInstallFilter) GetExcludedPatterns() []string {
	if x != nil {
		return x.ExcludedPatterns
	}
	return nil
}

func (x *PatchInstallFilter) GetAllowedVersions() []string {
	if x != nil {
		return x.AllowedVersions
	}
	return nil
}

type ScriptJob struct {
	state    protoimpl.MessageState `protogen:"open.v1"`
	Language ScriptLanguage         `protobuf:"varint,1,opt,name=language,proto3,enum=fleeto.agent.v1.ScriptLanguage" json:"language,omitempty"`
	Name     string                 `protobuf:"bytes,2,opt,name=name,proto3" json:"name,omitempty"`
	Version  uint32                 `protobuf:"varint,3,opt,name=version,proto3" json:"version,omitempty"`
	// UTF-8 script body, exactly as signed.
	Body string `protobuf:"bytes,4,opt,name=body,proto3" json:"body,omitempty"`
	// Lowercase hex SHA-256 of body; the agent checks it before running.
	Sha256        string `protobuf:"bytes,5,opt,name=sha256,proto3" json:"sha256,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *ScriptJob) Reset() {
	*x = ScriptJob{}
	mi := &file_agent_proto_msgTypes[56]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *ScriptJob) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*ScriptJob) ProtoMessage() {}

func (x *ScriptJob) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[56]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use ScriptJob.ProtoReflect.Descriptor instead.
func (*ScriptJob) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{56}
}

func (x *ScriptJob) GetLanguage() ScriptLanguage {
	if x != nil {
		return x.Language
	}
	return ScriptLanguage_SCRIPT_LANGUAGE_UNSPECIFIED
}

func (x *ScriptJob) GetName() string {
	if x != nil {
		return x.Name
	}
	return ""
}

func (x *ScriptJob) GetVersion() uint32 {
	if x != nil {
		return x.Version
	}
	return 0
}

func (x *ScriptJob) GetBody() string {
	if x != nil {
		return x.Body
	}
	return ""
}

func (x *ScriptJob) GetSha256() string {
	if x != nil {
		return x.Sha256
	}
	return ""
}

// The agent started the job. Sent until acknowledged.
type JobStarted struct {
	state     protoimpl.MessageState `protogen:"open.v1"`
	JobId     string                 `protobuf:"bytes,1,opt,name=job_id,json=jobId,proto3" json:"job_id,omitempty"`
	StartedAt *timestamppb.Timestamp `protobuf:"bytes,2,opt,name=started_at,json=startedAt,proto3" json:"started_at,omitempty"`
	// The account a script runs under when it runs as the signed-in user (0.2.1), as DOMAIN\name on Windows and the user name on
	// Linux. Empty when it runs as the service account.
	RunAsAccount  string `protobuf:"bytes,3,opt,name=run_as_account,json=runAsAccount,proto3" json:"run_as_account,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *JobStarted) Reset() {
	*x = JobStarted{}
	mi := &file_agent_proto_msgTypes[57]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *JobStarted) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*JobStarted) ProtoMessage() {}

func (x *JobStarted) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[57]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use JobStarted.ProtoReflect.Descriptor instead.
func (*JobStarted) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{57}
}

func (x *JobStarted) GetJobId() string {
	if x != nil {
		return x.JobId
	}
	return ""
}

func (x *JobStarted) GetStartedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.StartedAt
	}
	return nil
}

func (x *JobStarted) GetRunAsAccount() string {
	if x != nil {
		return x.RunAsAccount
	}
	return ""
}

// One piece of output, at most 64 KiB. Sequences start at 0 per stream. The agent keeps a chunk on disk until it is
// acknowledged and resends it after a reconnect; the server stores each (job, stream, sequence) once.
type JobOutput struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	JobId         string                 `protobuf:"bytes,1,opt,name=job_id,json=jobId,proto3" json:"job_id,omitempty"`
	Stream        JobStream              `protobuf:"varint,2,opt,name=stream,proto3,enum=fleeto.agent.v1.JobStream" json:"stream,omitempty"`
	Sequence      uint64                 `protobuf:"varint,3,opt,name=sequence,proto3" json:"sequence,omitempty"`
	Data          []byte                 `protobuf:"bytes,4,opt,name=data,proto3" json:"data,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *JobOutput) Reset() {
	*x = JobOutput{}
	mi := &file_agent_proto_msgTypes[58]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *JobOutput) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*JobOutput) ProtoMessage() {}

func (x *JobOutput) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[58]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use JobOutput.ProtoReflect.Descriptor instead.
func (*JobOutput) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{58}
}

func (x *JobOutput) GetJobId() string {
	if x != nil {
		return x.JobId
	}
	return ""
}

func (x *JobOutput) GetStream() JobStream {
	if x != nil {
		return x.Stream
	}
	return JobStream_JOB_STREAM_UNSPECIFIED
}

func (x *JobOutput) GetSequence() uint64 {
	if x != nil {
		return x.Sequence
	}
	return 0
}

func (x *JobOutput) GetData() []byte {
	if x != nil {
		return x.Data
	}
	return nil
}

type JobStreamSummary struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Number of chunks sent for the stream.
	Chunks uint64 `protobuf:"varint,1,opt,name=chunks,proto3" json:"chunks,omitempty"`
	Bytes  uint64 `protobuf:"varint,2,opt,name=bytes,proto3" json:"bytes,omitempty"`
	// Lowercase hex SHA-256 over the concatenated data of the sent chunks.
	Sha256        string `protobuf:"bytes,3,opt,name=sha256,proto3" json:"sha256,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *JobStreamSummary) Reset() {
	*x = JobStreamSummary{}
	mi := &file_agent_proto_msgTypes[59]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *JobStreamSummary) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*JobStreamSummary) ProtoMessage() {}

func (x *JobStreamSummary) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[59]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use JobStreamSummary.ProtoReflect.Descriptor instead.
func (*JobStreamSummary) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{59}
}

func (x *JobStreamSummary) GetChunks() uint64 {
	if x != nil {
		return x.Chunks
	}
	return 0
}

func (x *JobStreamSummary) GetBytes() uint64 {
	if x != nil {
		return x.Bytes
	}
	return 0
}

func (x *JobStreamSummary) GetSha256() string {
	if x != nil {
		return x.Sha256
	}
	return ""
}

// The job ended. Sent until acknowledged, also before every output chunk is acknowledged.
type JobCompletion struct {
	state           protoimpl.MessageState `protogen:"open.v1"`
	JobId           string                 `protobuf:"bytes,1,opt,name=job_id,json=jobId,proto3" json:"job_id,omitempty"`
	Result          JobResult              `protobuf:"varint,2,opt,name=result,proto3,enum=fleeto.agent.v1.JobResult" json:"result,omitempty"`
	ExitCode        int32                  `protobuf:"varint,3,opt,name=exit_code,json=exitCode,proto3" json:"exit_code,omitempty"`
	Error           string                 `protobuf:"bytes,4,opt,name=error,proto3" json:"error,omitempty"`
	Stdout          *JobStreamSummary      `protobuf:"bytes,5,opt,name=stdout,proto3" json:"stdout,omitempty"`
	Stderr          *JobStreamSummary      `protobuf:"bytes,6,opt,name=stderr,proto3" json:"stderr,omitempty"`
	OutputTruncated bool                   `protobuf:"varint,7,opt,name=output_truncated,json=outputTruncated,proto3" json:"output_truncated,omitempty"`
	FinishedAt      *timestamppb.Timestamp `protobuf:"bytes,8,opt,name=finished_at,json=finishedAt,proto3" json:"finished_at,omitempty"`
	// Only for an installation of updates with JOB_RESULT_INTERRUPTED (0.9.0): why the agent stopped. An older agent leaves it unspecified.
	Interruption  JobInterruption `protobuf:"varint,9,opt,name=interruption,proto3,enum=fleeto.agent.v1.JobInterruption" json:"interruption,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *JobCompletion) Reset() {
	*x = JobCompletion{}
	mi := &file_agent_proto_msgTypes[60]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *JobCompletion) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*JobCompletion) ProtoMessage() {}

func (x *JobCompletion) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[60]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use JobCompletion.ProtoReflect.Descriptor instead.
func (*JobCompletion) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{60}
}

func (x *JobCompletion) GetJobId() string {
	if x != nil {
		return x.JobId
	}
	return ""
}

func (x *JobCompletion) GetResult() JobResult {
	if x != nil {
		return x.Result
	}
	return JobResult_JOB_RESULT_UNSPECIFIED
}

func (x *JobCompletion) GetExitCode() int32 {
	if x != nil {
		return x.ExitCode
	}
	return 0
}

func (x *JobCompletion) GetError() string {
	if x != nil {
		return x.Error
	}
	return ""
}

func (x *JobCompletion) GetStdout() *JobStreamSummary {
	if x != nil {
		return x.Stdout
	}
	return nil
}

func (x *JobCompletion) GetStderr() *JobStreamSummary {
	if x != nil {
		return x.Stderr
	}
	return nil
}

func (x *JobCompletion) GetOutputTruncated() bool {
	if x != nil {
		return x.OutputTruncated
	}
	return false
}

func (x *JobCompletion) GetFinishedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.FinishedAt
	}
	return nil
}

func (x *JobCompletion) GetInterruption() JobInterruption {
	if x != nil {
		return x.Interruption
	}
	return JobInterruption_JOB_INTERRUPTION_UNSPECIFIED
}

// Sent only after the message is committed to PostgreSQL (or is known to be stored already).
type JobAck struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	JobId         string                 `protobuf:"bytes,1,opt,name=job_id,json=jobId,proto3" json:"job_id,omitempty"`
	Kind          JobAckKind             `protobuf:"varint,2,opt,name=kind,proto3,enum=fleeto.agent.v1.JobAckKind" json:"kind,omitempty"`
	Stream        JobStream              `protobuf:"varint,3,opt,name=stream,proto3,enum=fleeto.agent.v1.JobStream" json:"stream,omitempty"`
	Sequence      uint64                 `protobuf:"varint,4,opt,name=sequence,proto3" json:"sequence,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *JobAck) Reset() {
	*x = JobAck{}
	mi := &file_agent_proto_msgTypes[61]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *JobAck) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*JobAck) ProtoMessage() {}

func (x *JobAck) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[61]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use JobAck.ProtoReflect.Descriptor instead.
func (*JobAck) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{61}
}

func (x *JobAck) GetJobId() string {
	if x != nil {
		return x.JobId
	}
	return ""
}

func (x *JobAck) GetKind() JobAckKind {
	if x != nil {
		return x.Kind
	}
	return JobAckKind_JOB_ACK_KIND_UNSPECIFIED
}

func (x *JobAck) GetStream() JobStream {
	if x != nil {
		return x.Stream
	}
	return JobStream_JOB_STREAM_UNSPECIFIED
}

func (x *JobAck) GetSequence() uint64 {
	if x != nil {
		return x.Sequence
	}
	return 0
}

// Sent by the agent (never by the watchdog) to get a certificate for the watchdog of the same endpoint. The key is the watchdog's
// own key and must differ from the agent key. A new watchdog certificate revokes the earlier watchdog certificates of the endpoint.
type WatchdogCertificateRequest struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// PKCS#10, ECDSA P-256, DER, signed with the watchdog key.
	CsrDer []byte `protobuf:"bytes,1,opt,name=csr_der,json=csrDer,proto3" json:"csr_der,omitempty"`
	// The agent vouches for its watchdog (0.3.0 step 7, security review): ECDSA P-256 (ASN.1 DER) with the key of the agent's current
	// certificate over SHA-256("fleeto-watchdog-csr-v1" || 0x00 || csr_der). The signer issues the certificate only with it, so a
	// compromised gateway cannot get a watchdog certificate for a key of its own.
	AgentSignature []byte `protobuf:"bytes,2,opt,name=agent_signature,json=agentSignature,proto3" json:"agent_signature,omitempty"`
	// Filled in by the gateway, never by the agent: the public key (SPKI, DER) of the agent certificate the connection authenticated with.
	// The signer accepts it only when it belongs to a current agent certificate of the endpoint.
	AgentPublicKey []byte `protobuf:"bytes,3,opt,name=agent_public_key,json=agentPublicKey,proto3" json:"agent_public_key,omitempty"`
	unknownFields  protoimpl.UnknownFields
	sizeCache      protoimpl.SizeCache
}

func (x *WatchdogCertificateRequest) Reset() {
	*x = WatchdogCertificateRequest{}
	mi := &file_agent_proto_msgTypes[62]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *WatchdogCertificateRequest) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*WatchdogCertificateRequest) ProtoMessage() {}

func (x *WatchdogCertificateRequest) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[62]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use WatchdogCertificateRequest.ProtoReflect.Descriptor instead.
func (*WatchdogCertificateRequest) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{62}
}

func (x *WatchdogCertificateRequest) GetCsrDer() []byte {
	if x != nil {
		return x.CsrDer
	}
	return nil
}

func (x *WatchdogCertificateRequest) GetAgentSignature() []byte {
	if x != nil {
		return x.AgentSignature
	}
	return nil
}

func (x *WatchdogCertificateRequest) GetAgentPublicKey() []byte {
	if x != nil {
		return x.AgentPublicKey
	}
	return nil
}

type WatchdogCertificateResponse struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Watchdog certificate, DER. Valid 90 days; the watchdog renews it over its own session.
	CertificateDer []byte `protobuf:"bytes,1,opt,name=certificate_der,json=certificateDer,proto3" json:"certificate_der,omitempty"`
	// Non-empty when refused; the agent retries later.
	Error string `protobuf:"bytes,2,opt,name=error,proto3" json:"error,omitempty"`
	// With error (0.2.2): the gateway or signer could not answer right now, so the agent retries within minutes instead of after an hour.
	Temporary     bool `protobuf:"varint,3,opt,name=temporary,proto3" json:"temporary,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *WatchdogCertificateResponse) Reset() {
	*x = WatchdogCertificateResponse{}
	mi := &file_agent_proto_msgTypes[63]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *WatchdogCertificateResponse) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*WatchdogCertificateResponse) ProtoMessage() {}

func (x *WatchdogCertificateResponse) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[63]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use WatchdogCertificateResponse.ProtoReflect.Descriptor instead.
func (*WatchdogCertificateResponse) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{63}
}

func (x *WatchdogCertificateResponse) GetCertificateDer() []byte {
	if x != nil {
		return x.CertificateDer
	}
	return nil
}

func (x *WatchdogCertificateResponse) GetError() string {
	if x != nil {
		return x.Error
	}
	return ""
}

func (x *WatchdogCertificateResponse) GetTemporary() bool {
	if x != nil {
		return x.Temporary
	}
	return false
}

// The current release of the instance, sent after HelloAck and whenever update_allowed or paused changes.
type UpdateOffer struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// The release manifest (manifest.json of the GitHub release), exact bytes.
	Manifest []byte `protobuf:"bytes,1,opt,name=manifest,proto3" json:"manifest,omitempty"`
	// Raw 64-byte ed25519 Steaan release signature over manifest.
	Signature []byte `protobuf:"bytes,2,opt,name=signature,proto3" json:"signature,omitempty"`
	// True when the update ring of the endpoint has reached this release and the release is not paused. A missing watchdog may be
	// installed from the release either way; a newer version only replaces an installed binary when this is true.
	UpdateAllowed bool `protobuf:"varint,3,opt,name=update_allowed,json=updateAllowed,proto3" json:"update_allowed,omitempty"`
	// A user rolled this release out again to the endpoint (0.9.0): a GUID, empty when not. An installer handles each id once: it forgets
	// that this version was rolled back and the wait for its next attempt, and installs it now without the random delay, also when
	// update_allowed is false. The manifest is verified and the version must be newer than the installed one as always. Empty while the
	// release is paused.
	RetryId string `protobuf:"bytes,4,opt,name=retry_id,json=retryId,proto3" json:"retry_id,omitempty"`
	// The release is paused: nothing replaces an installed binary by it, also not an installer that accepted a retry_id before the pause.
	// That retry goes on when the release is resumed. An installer from before this field sees only update_allowed.
	Paused        bool `protobuf:"varint,5,opt,name=paused,proto3" json:"paused,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *UpdateOffer) Reset() {
	*x = UpdateOffer{}
	mi := &file_agent_proto_msgTypes[64]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *UpdateOffer) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*UpdateOffer) ProtoMessage() {}

func (x *UpdateOffer) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[64]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use UpdateOffer.ProtoReflect.Descriptor instead.
func (*UpdateOffer) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{64}
}

func (x *UpdateOffer) GetManifest() []byte {
	if x != nil {
		return x.Manifest
	}
	return nil
}

func (x *UpdateOffer) GetSignature() []byte {
	if x != nil {
		return x.Signature
	}
	return nil
}

func (x *UpdateOffer) GetUpdateAllowed() bool {
	if x != nil {
		return x.UpdateAllowed
	}
	return false
}

func (x *UpdateOffer) GetRetryId() string {
	if x != nil {
		return x.RetryId
	}
	return ""
}

func (x *UpdateOffer) GetPaused() bool {
	if x != nil {
		return x.Paused
	}
	return false
}

// Progress of installing a component, reported by the service that installs it.
type UpdateStatus struct {
	state     protoimpl.MessageState `protogen:"open.v1"`
	Component Component              `protobuf:"varint,1,opt,name=component,proto3,enum=fleeto.agent.v1.Component" json:"component,omitempty"`
	// The version being installed.
	Version string      `protobuf:"bytes,2,opt,name=version,proto3" json:"version,omitempty"`
	State   UpdateState `protobuf:"varint,3,opt,name=state,proto3,enum=fleeto.agent.v1.UpdateState" json:"state,omitempty"`
	// Cause of a failure or rollback. Free text, at most 500 characters.
	Detail string `protobuf:"bytes,4,opt,name=detail,proto3" json:"detail,omitempty"`
	// With UPDATE_STATE_WAITING (0.2.2): why the offered release is not installed yet.
	WaitReason UpdateWaitReason `protobuf:"varint,5,opt,name=wait_reason,json=waitReason,proto3,enum=fleeto.agent.v1.UpdateWaitReason" json:"wait_reason,omitempty"`
	// With UPDATE_STATE_WAITING: seconds until the wait ends, 0 when the installer cannot know (the ring, its own update). A duration
	// instead of a time, so the gateway stamps the end on its own clock.
	WaitSeconds   uint32 `protobuf:"varint,6,opt,name=wait_seconds,json=waitSeconds,proto3" json:"wait_seconds,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *UpdateStatus) Reset() {
	*x = UpdateStatus{}
	mi := &file_agent_proto_msgTypes[65]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *UpdateStatus) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*UpdateStatus) ProtoMessage() {}

func (x *UpdateStatus) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[65]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use UpdateStatus.ProtoReflect.Descriptor instead.
func (*UpdateStatus) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{65}
}

func (x *UpdateStatus) GetComponent() Component {
	if x != nil {
		return x.Component
	}
	return Component_COMPONENT_UNSPECIFIED
}

func (x *UpdateStatus) GetVersion() string {
	if x != nil {
		return x.Version
	}
	return ""
}

func (x *UpdateStatus) GetState() UpdateState {
	if x != nil {
		return x.State
	}
	return UpdateState_UPDATE_STATE_UNSPECIFIED
}

func (x *UpdateStatus) GetDetail() string {
	if x != nil {
		return x.Detail
	}
	return ""
}

func (x *UpdateStatus) GetWaitReason() UpdateWaitReason {
	if x != nil {
		return x.WaitReason
	}
	return UpdateWaitReason_UPDATE_WAIT_REASON_UNSPECIFIED
}

func (x *UpdateStatus) GetWaitSeconds() uint32 {
	if x != nil {
		return x.WaitSeconds
	}
	return 0
}

// A remote session token signed by fleeto-signer for one participant: single use, valid 60 seconds.
type SignedRemoteSession struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Serialized RemoteSessionToken.
	Payload []byte `protobuf:"bytes,1,opt,name=payload,proto3" json:"payload,omitempty"`
	// ed25519 over "fleeto-remote-session-v1" || 0x00 || payload.
	Signature     []byte `protobuf:"bytes,2,opt,name=signature,proto3" json:"signature,omitempty"`
	KeyId         string `protobuf:"bytes,3,opt,name=key_id,json=keyId,proto3" json:"key_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *SignedRemoteSession) Reset() {
	*x = SignedRemoteSession{}
	mi := &file_agent_proto_msgTypes[66]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *SignedRemoteSession) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*SignedRemoteSession) ProtoMessage() {}

func (x *SignedRemoteSession) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[66]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use SignedRemoteSession.ProtoReflect.Descriptor instead.
func (*SignedRemoteSession) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{66}
}

func (x *SignedRemoteSession) GetPayload() []byte {
	if x != nil {
		return x.Payload
	}
	return nil
}

func (x *SignedRemoteSession) GetSignature() []byte {
	if x != nil {
		return x.Signature
	}
	return nil
}

func (x *SignedRemoteSession) GetKeyId() string {
	if x != nil {
		return x.KeyId
	}
	return ""
}

// The endpoint accepts a token only when the signature verifies against the pinned instance signing key, instance_id and endpoint_id
// are its own, component is the service that received it, valid_until has not passed (5 minutes clock tolerance), the participant id
// was not used before, and its own applied signed configuration is managed.
type RemoteSessionToken struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// RemoteSessionParticipant id: one technician's connection. Used once.
	ParticipantId string            `protobuf:"bytes,1,opt,name=participant_id,json=participantId,proto3" json:"participant_id,omitempty"`
	SessionId     string            `protobuf:"bytes,2,opt,name=session_id,json=sessionId,proto3" json:"session_id,omitempty"`
	InstanceId    string            `protobuf:"bytes,3,opt,name=instance_id,json=instanceId,proto3" json:"instance_id,omitempty"`
	EndpointId    string            `protobuf:"bytes,4,opt,name=endpoint_id,json=endpointId,proto3" json:"endpoint_id,omitempty"`
	Kind          RemoteSessionKind `protobuf:"varint,5,opt,name=kind,proto3,enum=fleeto.agent.v1.RemoteSessionKind" json:"kind,omitempty"`
	// The service that serves the session.
	Component    Component `protobuf:"varint,6,opt,name=component,proto3,enum=fleeto.agent.v1.Component" json:"component,omitempty"`
	TechnicianId string    `protobuf:"bytes,7,opt,name=technician_id,json=technicianId,proto3" json:"technician_id,omitempty"`
	// Display name of the technician, for the endpoint's log.
	TechnicianName string `protobuf:"bytes,8,opt,name=technician_name,json=technicianName,proto3" json:"technician_name,omitempty"`
	// The browser's ephemeral X25519 public key, 32 bytes. The endpoint derives the session keys with it and nothing else.
	BrowserPublicKey []byte                 `protobuf:"bytes,9,opt,name=browser_public_key,json=browserPublicKey,proto3" json:"browser_public_key,omitempty"`
	IssuedAt         *timestamppb.Timestamp `protobuf:"bytes,10,opt,name=issued_at,json=issuedAt,proto3" json:"issued_at,omitempty"`
	ValidUntil       *timestamppb.Timestamp `protobuf:"bytes,11,opt,name=valid_until,json=validUntil,proto3" json:"valid_until,omitempty"`
	// From the effective policy of the endpoint: a session without input from the technician closes after this long.
	IdleTimeoutSeconds uint32 `protobuf:"varint,12,opt,name=idle_timeout_seconds,json=idleTimeoutSeconds,proto3" json:"idle_timeout_seconds,omitempty"`
	// From the effective policy: the largest file one transfer may carry.
	MaxFileBytes uint64 `protobuf:"varint,13,opt,name=max_file_bytes,json=maxFileBytes,proto3" json:"max_file_bytes,omitempty"`
	// Remote control on Windows (0.3.0 step 3): the Windows session to show. 0 is the console session (whichever session is attached to
	// the console, including the sign-in screen); any other value is a signed-in session (an RDP session) as the agent reported it.
	WindowsSessionId uint32 `protobuf:"varint,14,opt,name=windows_session_id,json=windowsSessionId,proto3" json:"windows_session_id,omitempty"`
	// Remote control (0.3.0 step 4), decided by the signer from the effective policy and the endpoint class: always false for a server.
	// Ask the person signed in on the shown Windows session to allow the session first; only the first technician of a session is asked.
	ConsentRequired bool `protobuf:"varint,15,opt,name=consent_required,json=consentRequired,proto3" json:"consent_required,omitempty"`
	// Seconds the consent prompt waits for an answer; without one, access is granted.
	ConsentTimeoutSeconds uint32 `protobuf:"varint,16,opt,name=consent_timeout_seconds,json=consentTimeoutSeconds,proto3" json:"consent_timeout_seconds,omitempty"`
	// Show a banner naming every technician in the session on the endpoint's screen. Always false for a server.
	BannerVisible bool `protobuf:"varint,17,opt,name=banner_visible,json=bannerVisible,proto3" json:"banner_visible,omitempty"`
	// Synchronise the clipboard (text both ways, files to the endpoint, copied files offered for download). Missing means off.
	ClipboardEnabled bool `protobuf:"varint,18,opt,name=clipboard_enabled,json=clipboardEnabled,proto3" json:"clipboard_enabled,omitempty"`
	// The texts of the consent prompt (0.8.0), from the effective policy, only when consent_required: plain text, empty means the agent's
	// own English default. The prompt names the technician and shows the seconds left itself, outside these texts. At most 60 characters
	// for the title, 400 characters on at most 8 lines for the message and 20 characters per button; the agent cuts longer texts.
	ConsentTitle      string `protobuf:"bytes,19,opt,name=consent_title,json=consentTitle,proto3" json:"consent_title,omitempty"`
	ConsentMessage    string `protobuf:"bytes,20,opt,name=consent_message,json=consentMessage,proto3" json:"consent_message,omitempty"`
	ConsentAllowLabel string `protobuf:"bytes,21,opt,name=consent_allow_label,json=consentAllowLabel,proto3" json:"consent_allow_label,omitempty"`
	ConsentDenyLabel  string `protobuf:"bytes,22,opt,name=consent_deny_label,json=consentDenyLabel,proto3" json:"consent_deny_label,omitempty"`
	// The web interface kinds only (0.9.1), for Fleeto Connect, which verifies the signature of this token with the instance signing key it
	// pinned: the SHA-256 (32 bytes) of the SubjectPublicKeyInfo of every valid certificate of the serving service, read by the signer from
	// the database. Fleeto Connect accepts the key of the endpoint only with one of these. The endpoint ignores both fields.
	CertificateKeyFingerprints [][]byte `protobuf:"bytes,23,rep,name=certificate_key_fingerprints,json=certificateKeyFingerprints,proto3" json:"certificate_key_fingerprints,omitempty"`
	// The host name of the endpoint as the instance knows it, for the question and the local address of Fleeto Connect.
	EndpointHostname string `protobuf:"bytes,24,opt,name=endpoint_hostname,json=endpointHostname,proto3" json:"endpoint_hostname,omitempty"`
	unknownFields    protoimpl.UnknownFields
	sizeCache        protoimpl.SizeCache
}

func (x *RemoteSessionToken) Reset() {
	*x = RemoteSessionToken{}
	mi := &file_agent_proto_msgTypes[67]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RemoteSessionToken) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RemoteSessionToken) ProtoMessage() {}

func (x *RemoteSessionToken) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[67]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RemoteSessionToken.ProtoReflect.Descriptor instead.
func (*RemoteSessionToken) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{67}
}

func (x *RemoteSessionToken) GetParticipantId() string {
	if x != nil {
		return x.ParticipantId
	}
	return ""
}

func (x *RemoteSessionToken) GetSessionId() string {
	if x != nil {
		return x.SessionId
	}
	return ""
}

func (x *RemoteSessionToken) GetInstanceId() string {
	if x != nil {
		return x.InstanceId
	}
	return ""
}

func (x *RemoteSessionToken) GetEndpointId() string {
	if x != nil {
		return x.EndpointId
	}
	return ""
}

func (x *RemoteSessionToken) GetKind() RemoteSessionKind {
	if x != nil {
		return x.Kind
	}
	return RemoteSessionKind_REMOTE_SESSION_KIND_UNSPECIFIED
}

func (x *RemoteSessionToken) GetComponent() Component {
	if x != nil {
		return x.Component
	}
	return Component_COMPONENT_UNSPECIFIED
}

func (x *RemoteSessionToken) GetTechnicianId() string {
	if x != nil {
		return x.TechnicianId
	}
	return ""
}

func (x *RemoteSessionToken) GetTechnicianName() string {
	if x != nil {
		return x.TechnicianName
	}
	return ""
}

func (x *RemoteSessionToken) GetBrowserPublicKey() []byte {
	if x != nil {
		return x.BrowserPublicKey
	}
	return nil
}

func (x *RemoteSessionToken) GetIssuedAt() *timestamppb.Timestamp {
	if x != nil {
		return x.IssuedAt
	}
	return nil
}

func (x *RemoteSessionToken) GetValidUntil() *timestamppb.Timestamp {
	if x != nil {
		return x.ValidUntil
	}
	return nil
}

func (x *RemoteSessionToken) GetIdleTimeoutSeconds() uint32 {
	if x != nil {
		return x.IdleTimeoutSeconds
	}
	return 0
}

func (x *RemoteSessionToken) GetMaxFileBytes() uint64 {
	if x != nil {
		return x.MaxFileBytes
	}
	return 0
}

func (x *RemoteSessionToken) GetWindowsSessionId() uint32 {
	if x != nil {
		return x.WindowsSessionId
	}
	return 0
}

func (x *RemoteSessionToken) GetConsentRequired() bool {
	if x != nil {
		return x.ConsentRequired
	}
	return false
}

func (x *RemoteSessionToken) GetConsentTimeoutSeconds() uint32 {
	if x != nil {
		return x.ConsentTimeoutSeconds
	}
	return 0
}

func (x *RemoteSessionToken) GetBannerVisible() bool {
	if x != nil {
		return x.BannerVisible
	}
	return false
}

func (x *RemoteSessionToken) GetClipboardEnabled() bool {
	if x != nil {
		return x.ClipboardEnabled
	}
	return false
}

func (x *RemoteSessionToken) GetConsentTitle() string {
	if x != nil {
		return x.ConsentTitle
	}
	return ""
}

func (x *RemoteSessionToken) GetConsentMessage() string {
	if x != nil {
		return x.ConsentMessage
	}
	return ""
}

func (x *RemoteSessionToken) GetConsentAllowLabel() string {
	if x != nil {
		return x.ConsentAllowLabel
	}
	return ""
}

func (x *RemoteSessionToken) GetConsentDenyLabel() string {
	if x != nil {
		return x.ConsentDenyLabel
	}
	return ""
}

func (x *RemoteSessionToken) GetCertificateKeyFingerprints() [][]byte {
	if x != nil {
		return x.CertificateKeyFingerprints
	}
	return nil
}

func (x *RemoteSessionToken) GetEndpointHostname() string {
	if x != nil {
		return x.EndpointHostname
	}
	return ""
}

// The gateway asks the service to connect its side of the relay for a token the browser presented.
type RemoteSessionOffer struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Session       *SignedRemoteSession   `protobuf:"bytes,1,opt,name=session,proto3" json:"session,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RemoteSessionOffer) Reset() {
	*x = RemoteSessionOffer{}
	mi := &file_agent_proto_msgTypes[68]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RemoteSessionOffer) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RemoteSessionOffer) ProtoMessage() {}

func (x *RemoteSessionOffer) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[68]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RemoteSessionOffer.ProtoReflect.Descriptor instead.
func (*RemoteSessionOffer) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{68}
}

func (x *RemoteSessionOffer) GetSession() *SignedRemoteSession {
	if x != nil {
		return x.Session
	}
	return nil
}

// The service refused an offer; the gateway tells the browser why.
type RemoteSessionRefused struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	ParticipantId string                 `protobuf:"bytes,1,opt,name=participant_id,json=participantId,proto3" json:"participant_id,omitempty"`
	// Free text, at most 500 characters.
	Error         string `protobuf:"bytes,2,opt,name=error,proto3" json:"error,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RemoteSessionRefused) Reset() {
	*x = RemoteSessionRefused{}
	mi := &file_agent_proto_msgTypes[69]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RemoteSessionRefused) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RemoteSessionRefused) ProtoMessage() {}

func (x *RemoteSessionRefused) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[69]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RemoteSessionRefused.ProtoReflect.Descriptor instead.
func (*RemoteSessionRefused) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{69}
}

func (x *RemoteSessionRefused) GetParticipantId() string {
	if x != nil {
		return x.ParticipantId
	}
	return ""
}

func (x *RemoteSessionRefused) GetError() string {
	if x != nil {
		return x.Error
	}
	return ""
}

// An action a technician took inside a remote background session (0.3.0, step 2), reported by the endpoint over its own control session
// so the gateway can audit it. The relay carries the session ciphertext the gateway cannot read; this names only the action and its
// target, never a file's content. The gateway looks up the session, client and endpoint from the participant.
type RemoteSessionActionReport struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	ParticipantId string                 `protobuf:"bytes,1,opt,name=participant_id,json=participantId,proto3" json:"participant_id,omitempty"`
	// A short verb, e.g. file.download, file.upload, file.delete, file.rename, file.copy, file.mkdir, service.start, service.stop,
	// service.restart, service.start_type, process.end.
	Action string `protobuf:"bytes,2,opt,name=action,proto3" json:"action,omitempty"`
	// What it acted on: a path, a service name, or a process (name and pid). At most 1000 characters.
	Target string `protobuf:"bytes,3,opt,name=target,proto3" json:"target,omitempty"`
	// Optional extra, at most 1000 characters (e.g. the new name of a rename, the start type set, the outcome).
	Detail        string                 `protobuf:"bytes,4,opt,name=detail,proto3" json:"detail,omitempty"`
	Time          *timestamppb.Timestamp `protobuf:"bytes,5,opt,name=time,proto3" json:"time,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *RemoteSessionActionReport) Reset() {
	*x = RemoteSessionActionReport{}
	mi := &file_agent_proto_msgTypes[70]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RemoteSessionActionReport) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RemoteSessionActionReport) ProtoMessage() {}

func (x *RemoteSessionActionReport) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[70]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RemoteSessionActionReport.ProtoReflect.Descriptor instead.
func (*RemoteSessionActionReport) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{70}
}

func (x *RemoteSessionActionReport) GetParticipantId() string {
	if x != nil {
		return x.ParticipantId
	}
	return ""
}

func (x *RemoteSessionActionReport) GetAction() string {
	if x != nil {
		return x.Action
	}
	return ""
}

func (x *RemoteSessionActionReport) GetTarget() string {
	if x != nil {
		return x.Target
	}
	return ""
}

func (x *RemoteSessionActionReport) GetDetail() string {
	if x != nil {
		return x.Detail
	}
	return ""
}

func (x *RemoteSessionActionReport) GetTime() *timestamppb.Timestamp {
	if x != nil {
		return x.Time
	}
	return nil
}

// First binary message of the endpoint on /v1/relay/<participant id>. The gateway passes the key and signature to the browser.
type RelayEndpointHello struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	ParticipantId string                 `protobuf:"bytes,1,opt,name=participant_id,json=participantId,proto3" json:"participant_id,omitempty"`
	// The endpoint's ephemeral X25519 public key, 32 bytes.
	EndpointPublicKey []byte `protobuf:"bytes,2,opt,name=endpoint_public_key,json=endpointPublicKey,proto3" json:"endpoint_public_key,omitempty"`
	// ECDSA P-256 with SHA-256 by the certificate key of the service, IEEE P1363 (r || s, 64 bytes), over
	// "fleeto-remote-endpoint-key-v1" || 0x00 || SHA-256(RemoteSessionToken payload) || endpoint_public_key.
	Signature []byte `protobuf:"bytes,3,opt,name=signature,proto3" json:"signature,omitempty"`
	// The SubjectPublicKeyInfo (DER) of the service's certificate, exactly as in the certificate. The browser accepts it only when its
	// SHA-256 is the public key fingerprint the instance recorded for a valid certificate of that service; the relay cannot swap it.
	CertificatePublicKey []byte `protobuf:"bytes,4,opt,name=certificate_public_key,json=certificatePublicKey,proto3" json:"certificate_public_key,omitempty"`
	unknownFields        protoimpl.UnknownFields
	sizeCache            protoimpl.SizeCache
}

func (x *RelayEndpointHello) Reset() {
	*x = RelayEndpointHello{}
	mi := &file_agent_proto_msgTypes[71]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *RelayEndpointHello) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*RelayEndpointHello) ProtoMessage() {}

func (x *RelayEndpointHello) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[71]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use RelayEndpointHello.ProtoReflect.Descriptor instead.
func (*RelayEndpointHello) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{71}
}

func (x *RelayEndpointHello) GetParticipantId() string {
	if x != nil {
		return x.ParticipantId
	}
	return ""
}

func (x *RelayEndpointHello) GetEndpointPublicKey() []byte {
	if x != nil {
		return x.EndpointPublicKey
	}
	return nil
}

func (x *RelayEndpointHello) GetSignature() []byte {
	if x != nil {
		return x.Signature
	}
	return nil
}

func (x *RelayEndpointHello) GetCertificatePublicKey() []byte {
	if x != nil {
		return x.CertificatePublicKey
	}
	return nil
}

// An UninstallCommand signed by fleeto-signer.
type SignedUninstall struct {
	state protoimpl.MessageState `protogen:"open.v1"`
	// Serialized UninstallCommand.
	Payload []byte `protobuf:"bytes,1,opt,name=payload,proto3" json:"payload,omitempty"`
	// ed25519 over "fleeto-uninstall-v1" || 0x00 || payload.
	Signature     []byte `protobuf:"bytes,2,opt,name=signature,proto3" json:"signature,omitempty"`
	KeyId         string `protobuf:"bytes,3,opt,name=key_id,json=keyId,proto3" json:"key_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *SignedUninstall) Reset() {
	*x = SignedUninstall{}
	mi := &file_agent_proto_msgTypes[72]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *SignedUninstall) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*SignedUninstall) ProtoMessage() {}

func (x *SignedUninstall) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[72]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use SignedUninstall.ProtoReflect.Descriptor instead.
func (*SignedUninstall) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{72}
}

func (x *SignedUninstall) GetPayload() []byte {
	if x != nil {
		return x.Payload
	}
	return nil
}

func (x *SignedUninstall) GetSignature() []byte {
	if x != nil {
		return x.Signature
	}
	return nil
}

func (x *SignedUninstall) GetKeyId() string {
	if x != nil {
		return x.KeyId
	}
	return ""
}

// Asks the Fleeto services of one endpoint to remove themselves: the endpoint was deleted from the instance.
type UninstallCommand struct {
	state       protoimpl.MessageState `protogen:"open.v1"`
	UninstallId string                 `protobuf:"bytes,1,opt,name=uninstall_id,json=uninstallId,proto3" json:"uninstall_id,omitempty"`
	InstanceId  string                 `protobuf:"bytes,2,opt,name=instance_id,json=instanceId,proto3" json:"instance_id,omitempty"`
	EndpointId  string                 `protobuf:"bytes,3,opt,name=endpoint_id,json=endpointId,proto3" json:"endpoint_id,omitempty"`
	// The command is refused after this moment (5 minutes clock tolerance); at most 31 days after signing.
	ValidUntil *timestamppb.Timestamp `protobuf:"bytes,4,opt,name=valid_until,json=validUntil,proto3" json:"valid_until,omitempty"`
	// Display name of the user who deleted the endpoint, for the endpoint's log.
	RequestedBy   string `protobuf:"bytes,5,opt,name=requested_by,json=requestedBy,proto3" json:"requested_by,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *UninstallCommand) Reset() {
	*x = UninstallCommand{}
	mi := &file_agent_proto_msgTypes[73]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *UninstallCommand) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*UninstallCommand) ProtoMessage() {}

func (x *UninstallCommand) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[73]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use UninstallCommand.ProtoReflect.Descriptor instead.
func (*UninstallCommand) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{73}
}

func (x *UninstallCommand) GetUninstallId() string {
	if x != nil {
		return x.UninstallId
	}
	return ""
}

func (x *UninstallCommand) GetInstanceId() string {
	if x != nil {
		return x.InstanceId
	}
	return ""
}

func (x *UninstallCommand) GetEndpointId() string {
	if x != nil {
		return x.EndpointId
	}
	return ""
}

func (x *UninstallCommand) GetValidUntil() *timestamppb.Timestamp {
	if x != nil {
		return x.ValidUntil
	}
	return nil
}

func (x *UninstallCommand) GetRequestedBy() string {
	if x != nil {
		return x.RequestedBy
	}
	return ""
}

// The receiver verified the command and starts removing both services; the gateway records it and closes the session.
type UninstallAccepted struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	UninstallId   string                 `protobuf:"bytes,1,opt,name=uninstall_id,json=uninstallId,proto3" json:"uninstall_id,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *UninstallAccepted) Reset() {
	*x = UninstallAccepted{}
	mi := &file_agent_proto_msgTypes[74]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *UninstallAccepted) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*UninstallAccepted) ProtoMessage() {}

func (x *UninstallAccepted) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[74]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use UninstallAccepted.ProtoReflect.Descriptor instead.
func (*UninstallAccepted) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{74}
}

func (x *UninstallAccepted) GetUninstallId() string {
	if x != nil {
		return x.UninstallId
	}
	return ""
}

type Disconnect struct {
	state         protoimpl.MessageState `protogen:"open.v1"`
	Code          DisconnectCode         `protobuf:"varint,1,opt,name=code,proto3,enum=fleeto.agent.v1.DisconnectCode" json:"code,omitempty"`
	Reason        string                 `protobuf:"bytes,2,opt,name=reason,proto3" json:"reason,omitempty"`
	unknownFields protoimpl.UnknownFields
	sizeCache     protoimpl.SizeCache
}

func (x *Disconnect) Reset() {
	*x = Disconnect{}
	mi := &file_agent_proto_msgTypes[75]
	ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
	ms.StoreMessageInfo(mi)
}

func (x *Disconnect) String() string {
	return protoimpl.X.MessageStringOf(x)
}

func (*Disconnect) ProtoMessage() {}

func (x *Disconnect) ProtoReflect() protoreflect.Message {
	mi := &file_agent_proto_msgTypes[75]
	if x != nil {
		ms := protoimpl.X.MessageStateOf(protoimpl.Pointer(x))
		if ms.LoadMessageInfo() == nil {
			ms.StoreMessageInfo(mi)
		}
		return ms
	}
	return mi.MessageOf(x)
}

// Deprecated: Use Disconnect.ProtoReflect.Descriptor instead.
func (*Disconnect) Descriptor() ([]byte, []int) {
	return file_agent_proto_rawDescGZIP(), []int{75}
}

func (x *Disconnect) GetCode() DisconnectCode {
	if x != nil {
		return x.Code
	}
	return DisconnectCode_DISCONNECT_CODE_UNSPECIFIED
}

func (x *Disconnect) GetReason() string {
	if x != nil {
		return x.Reason
	}
	return ""
}

var File_agent_proto protoreflect.FileDescriptor

const file_agent_proto_rawDesc = "" +
	"\n" +
	"\vagent.proto\x12\x0ffleeto.agent.v1\x1a\x1fgoogle/protobuf/timestamp.proto\"\xf8\x01\n" +
	"\rEnrollRequest\x12\x14\n" +
	"\x05token\x18\x01 \x01(\tR\x05token\x12\x17\n" +
	"\acsr_der\x18\x02 \x01(\fR\x06csrDer\x12\x1a\n" +
	"\bhostname\x18\x03 \x01(\tR\bhostname\x12'\n" +
	"\x02os\x18\x04 \x01(\v2\x17.fleeto.agent.v1.OsInfoR\x02os\x12#\n" +
	"\ragent_version\x18\x05 \x01(\tR\fagentVersion\x12%\n" +
	"\x0esigned_request\x18\x06 \x01(\fR\rsignedRequest\x12'\n" +
	"\x0ftoken_signature\x18\a \x01(\fR\x0etokenSignature\"\xb3\x01\n" +
	"\x13EnrollSignedRequest\x12\x19\n" +
	"\btoken_id\x18\x01 \x01(\tR\atokenId\x12\x17\n" +
	"\acsr_der\x18\x02 \x01(\fR\x06csrDer\x12\x1a\n" +
	"\bhostname\x18\x03 \x01(\tR\bhostname\x12'\n" +
	"\x02os\x18\x04 \x01(\v2\x17.fleeto.agent.v1.OsInfoR\x02os\x12#\n" +
	"\ragent_version\x18\x05 \x01(\tR\fagentVersion\"\x94\x04\n" +
	"\x0eEnrollResponse\x12\x1f\n" +
	"\vendpoint_id\x18\x01 \x01(\tR\n" +
	"endpointId\x12\x1f\n" +
	"\vinstance_id\x18\x02 \x01(\tR\n" +
	"instanceId\x12'\n" +
	"\x0fcertificate_der\x18\x03 \x01(\fR\x0ecertificateDer\x12,\n" +
	"\x12ca_certificate_der\x18\x04 \x01(\fR\x10caCertificateDer\x12=\n" +
	"\x1binstance_signing_public_key\x18\x05 \x01(\fR\x18instanceSigningPublicKey\x125\n" +
	"\x17instance_signing_key_id\x18\x06 \x01(\tR\x14instanceSigningKeyId\x12H\n" +
	"!instance_signing_key_ca_signature\x18\a \x01(\fR\x1dinstanceSigningKeyCaSignature\x12;\n" +
	"\venrolled_at\x18\b \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"enrolledAt\x124\n" +
	"\x16minimum_config_version\x18\t \x01(\x04R\x14minimumConfigVersion\x126\n" +
	"\x17enrollment_ca_signature\x18\n" +
	" \x01(\fR\x15enrollmentCaSignature\"j\n" +
	"\x0eRecoverRequest\x12\x17\n" +
	"\acsr_der\x18\x01 \x01(\fR\x06csrDer\x12\x1a\n" +
	"\bhostname\x18\x02 \x01(\tR\bhostname\x12#\n" +
	"\ragent_version\x18\x03 \x01(\tR\fagentVersion\":\n" +
	"\x0fRecoverResponse\x12'\n" +
	"\x0fcertificate_der\x18\x01 \x01(\fR\x0ecertificateDer\"\x93\x01\n" +
	"\x06OsInfo\x12\x1a\n" +
	"\bplatform\x18\x01 \x01(\tR\bplatform\x12\x12\n" +
	"\x04name\x18\x02 \x01(\tR\x04name\x12\x18\n" +
	"\aversion\x18\x03 \x01(\tR\aversion\x12\x1b\n" +
	"\tis_server\x18\x04 \x01(\bR\bisServer\x12\"\n" +
	"\farchitecture\x18\x05 \x01(\tR\farchitecture\"\xbd\n" +
	"\n" +
	"\fAgentMessage\x12.\n" +
	"\x05hello\x18\x01 \x01(\v2\x16.fleeto.agent.v1.HelloH\x00R\x05hello\x12:\n" +
	"\theartbeat\x18\x02 \x01(\v2\x1a.fleeto.agent.v1.HeartbeatH\x00R\theartbeat\x12@\n" +
	"\tinventory\x18\x03 \x01(\v2 .fleeto.agent.v1.InventoryReportH\x00R\tinventory\x12H\n" +
	"\rcheck_results\x18\x04 \x01(\v2!.fleeto.agent.v1.CheckResultBatchH\x00R\fcheckResults\x12W\n" +
	"\x11renew_certificate\x18\x05 \x01(\v2(.fleeto.agent.v1.RenewCertificateRequestH\x00R\x10renewCertificate\x12G\n" +
	"\x0econfig_applied\x18\x06 \x01(\v2\x1e.fleeto.agent.v1.ConfigAppliedH\x00R\rconfigApplied\x12+\n" +
	"\x04pong\x18\a \x01(\v2\x15.fleeto.agent.v1.PongH\x00R\x04pong\x12>\n" +
	"\vjob_started\x18\b \x01(\v2\x1b.fleeto.agent.v1.JobStartedH\x00R\n" +
	"jobStarted\x12;\n" +
	"\n" +
	"job_output\x18\t \x01(\v2\x1a.fleeto.agent.v1.JobOutputH\x00R\tjobOutput\x12G\n" +
	"\x0ejob_completion\x18\n" +
	" \x01(\v2\x1e.fleeto.agent.v1.JobCompletionH\x00R\rjobCompletion\x12`\n" +
	"\x14watchdog_certificate\x18\v \x01(\v2+.fleeto.agent.v1.WatchdogCertificateRequestH\x00R\x13watchdogCertificate\x12D\n" +
	"\rupdate_status\x18\f \x01(\v2\x1d.fleeto.agent.v1.UpdateStatusH\x00R\fupdateStatus\x12]\n" +
	"\x16remote_session_refused\x18\r \x01(\v2%.fleeto.agent.v1.RemoteSessionRefusedH\x00R\x14remoteSessionRefused\x12`\n" +
	"\x15remote_session_action\x18\x0e \x01(\v2*.fleeto.agent.v1.RemoteSessionActionReportH\x00R\x13remoteSessionAction\x12G\n" +
	"\fstorage_scan\x18\x0f \x01(\v2\".fleeto.agent.v1.StorageScanReportH\x00R\vstorageScan\x12S\n" +
	"\x12uninstall_accepted\x18\x10 \x01(\v2\".fleeto.agent.v1.UninstallAcceptedH\x00R\x11uninstallAccepted\x12A\n" +
	"\n" +
	"patch_scan\x18\x11 \x01(\v2 .fleeto.agent.v1.PatchScanReportH\x00R\tpatchScan\x12N\n" +
	"\x11patch_scan_status\x18\x12 \x01(\v2 .fleeto.agent.v1.PatchScanStatusH\x00R\x0fpatchScanStatusB\x06\n" +
	"\x04body\"\x88\n" +
	"\n" +
	"\rServerMessage\x128\n" +
	"\thello_ack\x18\x01 \x01(\v2\x19.fleeto.agent.v1.HelloAckH\x00R\bhelloAck\x128\n" +
	"\tbatch_ack\x18\x02 \x01(\v2\x19.fleeto.agent.v1.BatchAckH\x00R\bbatchAck\x127\n" +
	"\x06config\x18\x03 \x01(\v2\x1d.fleeto.agent.v1.SignedConfigH\x00R\x06config\x12X\n" +
	"\x11renew_certificate\x18\x04 \x01(\v2).fleeto.agent.v1.RenewCertificateResponseH\x00R\x10renewCertificate\x12+\n" +
	"\x04ping\x18\x05 \x01(\v2\x15.fleeto.agent.v1.PingH\x00R\x04ping\x12=\n" +
	"\n" +
	"disconnect\x18\x06 \x01(\v2\x1b.fleeto.agent.v1.DisconnectH\x00R\n" +
	"disconnect\x12P\n" +
	"\x11inventory_request\x18\a \x01(\v2!.fleeto.agent.v1.InventoryRequestH\x00R\x10inventoryRequest\x12E\n" +
	"\x0erun_checks_now\x18\b \x01(\v2\x1d.fleeto.agent.v1.RunChecksNowH\x00R\frunChecksNow\x12.\n" +
	"\x03job\x18\t \x01(\v2\x1a.fleeto.agent.v1.SignedJobH\x00R\x03job\x122\n" +
	"\ajob_ack\x18\n" +
	" \x01(\v2\x17.fleeto.agent.v1.JobAckH\x00R\x06jobAck\x12A\n" +
	"\fupdate_offer\x18\v \x01(\v2\x1c.fleeto.agent.v1.UpdateOfferH\x00R\vupdateOffer\x12a\n" +
	"\x14watchdog_certificate\x18\f \x01(\v2,.fleeto.agent.v1.WatchdogCertificateResponseH\x00R\x13watchdogCertificate\x12W\n" +
	"\x14remote_session_offer\x18\r \x01(\v2#.fleeto.agent.v1.RemoteSessionOfferH\x00R\x12remoteSessionOffer\x12W\n" +
	"\x14storage_scan_request\x18\x0e \x01(\v2#.fleeto.agent.v1.StorageScanRequestH\x00R\x12storageScanRequest\x12K\n" +
	"\x10storage_scan_ack\x18\x0f \x01(\v2\x1f.fleeto.agent.v1.StorageScanAckH\x00R\x0estorageScanAck\x12@\n" +
	"\tuninstall\x18\x10 \x01(\v2 .fleeto.agent.v1.SignedUninstallH\x00R\tuninstall\x12Q\n" +
	"\x12patch_scan_request\x18\x11 \x01(\v2!.fleeto.agent.v1.PatchScanRequestH\x00R\x10patchScanRequest\x12E\n" +
	"\x0epatch_scan_ack\x18\x12 \x01(\v2\x1d.fleeto.agent.v1.PatchScanAckH\x00R\fpatchScanAckB\x06\n" +
	"\x04body\"\xf9\x01\n" +
	"\x05Hello\x12#\n" +
	"\ragent_version\x18\x01 \x01(\tR\fagentVersion\x12\x1a\n" +
	"\bhostname\x18\x02 \x01(\tR\bhostname\x12'\n" +
	"\x02os\x18\x03 \x01(\v2\x17.fleeto.agent.v1.OsInfoR\x02os\x12%\n" +
	"\x0econfig_version\x18\x04 \x01(\x04R\rconfigVersion\x12%\n" +
	"\x0einventory_hash\x18\x05 \x01(\tR\rinventoryHash\x128\n" +
	"\tcomponent\x18\x06 \x01(\x0e2\x1a.fleeto.agent.v1.ComponentR\tcomponent\"\xa6\x01\n" +
	"\bHelloAck\x12\x1f\n" +
	"\vendpoint_id\x18\x01 \x01(\tR\n" +
	"endpointId\x12;\n" +
	"\vserver_time\x18\x02 \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"serverTime\x12<\n" +
	"\x1aheartbeat_interval_seconds\x18\x03 \x01(\rR\x18heartbeatIntervalSeconds\"\xbf\x01\n" +
	"\tHeartbeat\x129\n" +
	"\n" +
	"agent_time\x18\x01 \x01(\v2\x1a.google.protobuf.TimestampR\tagentTime\x12/\n" +
	"\x04peer\x18\x02 \x01(\v2\x1b.fleeto.agent.v1.PeerStatusR\x04peer\x12F\n" +
	"\x0fsigned_in_users\x18\x03 \x01(\v2\x1e.fleeto.agent.v1.SignedInUsersR\rsignedInUsers\"D\n" +
	"\rSignedInUsers\x123\n" +
	"\x05users\x18\x01 \x03(\v2\x1d.fleeto.agent.v1.SignedInUserR\x05users\"r\n" +
	"\fSignedInUser\x12\x0e\n" +
	"\x02id\x18\x01 \x01(\tR\x02id\x12\x18\n" +
	"\aaccount\x18\x02 \x01(\tR\aaccount\x128\n" +
	"\bsessions\x18\x03 \x03(\v2\x1c.fleeto.agent.v1.UserSessionR\bsessions\"7\n" +
	"\vUserSession\x12\x0e\n" +
	"\x02id\x18\x01 \x01(\tR\x02id\x12\x18\n" +
	"\aconsole\x18\x02 \x01(\bR\aconsole\"s\n" +
	"\n" +
	"PeerStatus\x12\x18\n" +
	"\aversion\x18\x01 \x01(\tR\aversion\x123\n" +
	"\x05state\x18\x02 \x01(\x0e2\x1d.fleeto.agent.v1.ServiceStateR\x05state\x12\x16\n" +
	"\x06detail\x18\x03 \x01(\tR\x06detail\"\x1c\n" +
	"\x04Ping\x12\x14\n" +
	"\x05nonce\x18\x01 \x01(\x04R\x05nonce\"\x1c\n" +
	"\x04Pong\x12\x14\n" +
	"\x05nonce\x18\x01 \x01(\x04R\x05nonce\"\x12\n" +
	"\x10InventoryRequest\"J\n" +
	"\fRunChecksNow\x12\x1b\n" +
	"\tcheck_ids\x18\x01 \x03(\tR\bcheckIds\x12\x1d\n" +
	"\n" +
	"request_id\x18\x02 \x01(\tR\trequestId\"_\n" +
	"\x0fInventoryReport\x12\x12\n" +
	"\x04hash\x18\x01 \x01(\tR\x04hash\x128\n" +
	"\tinventory\x18\x02 \x01(\v2\x1a.fleeto.agent.v1.InventoryR\tinventory\"\xad\a\n" +
	"\tInventory\x12\x1a\n" +
	"\bhostname\x18\x01 \x01(\tR\bhostname\x12'\n" +
	"\x02os\x18\x02 \x01(\v2\x17.fleeto.agent.v1.OsInfoR\x02os\x12\"\n" +
	"\fmanufacturer\x18\x03 \x01(\tR\fmanufacturer\x12\x14\n" +
	"\x05model\x18\x04 \x01(\tR\x05model\x12#\n" +
	"\rserial_number\x18\x05 \x01(\tR\fserialNumber\x12\x1b\n" +
	"\tcpu_model\x18\x06 \x01(\tR\bcpuModel\x12\x1b\n" +
	"\tcpu_cores\x18\a \x01(\rR\bcpuCores\x124\n" +
	"\x16cpu_logical_processors\x18\b \x01(\rR\x14cpuLogicalProcessors\x12,\n" +
	"\x12memory_total_bytes\x18\t \x01(\x04R\x10memoryTotalBytes\x12+\n" +
	"\x05disks\x18\n" +
	" \x03(\v2\x15.fleeto.agent.v1.DiskR\x05disks\x12P\n" +
	"\x12network_interfaces\x18\v \x03(\v2!.fleeto.agent.v1.NetworkInterfaceR\x11networkInterfaces\x129\n" +
	"\bsoftware\x18\f \x03(\v2\x1d.fleeto.agent.v1.SoftwareItemR\bsoftware\x127\n" +
	"\tboot_time\x18\r \x01(\v2\x1a.google.protobuf.TimestampR\bbootTime\x12\x16\n" +
	"\x06domain\x18\x0e \x01(\tR\x06domain\x12$\n" +
	"\x0elogged_on_user\x18\x0f \x01(\tR\floggedOnUser\x128\n" +
	"\bservices\x18\x10 \x03(\v2\x1c.fleeto.agent.v1.ServiceItemR\bservices\x12(\n" +
	"\x10action1_agent_id\x18\x11 \x01(\tR\x0eaction1AgentId\x12\x18\n" +
	"\adesktop\x18\x12 \x01(\tR\adesktop\x12%\n" +
	"\x0ewindows_update\x18\x13 \x01(\tR\rwindowsUpdate\x128\n" +
	"\bpackages\x18\x14 \x01(\v2\x1c.fleeto.agent.v1.PackageInfoR\bpackages\x12\x1b\n" +
	"\ttime_zone\x18\x15 \x01(\tR\btimeZone\x121\n" +
	"\x14distribution_updates\x18\x16 \x01(\tR\x13distributionUpdates\"\x88\x05\n" +
	"\vPackageInfo\x12'\n" +
	"\x0fdistribution_id\x18\x01 \x01(\tR\x0edistributionId\x121\n" +
	"\x14distribution_version\x18\x02 \x01(\tR\x13distributionVersion\x121\n" +
	"\x14distribution_variant\x18\x03 \x01(\tR\x13distributionVariant\x12@\n" +
	"\x1cdistribution_variant_version\x18\x04 \x01(\tR\x1adistributionVariantVersion\x12'\n" +
	"\x0fpackage_manager\x18\x05 \x01(\tR\x0epackageManager\x12.\n" +
	"\x13ubuntu_pro_services\x18\x06 \x03(\tR\x11ubuntuProServices\x12)\n" +
	"\x10livepatch_active\x18\a \x01(\bR\x0flivepatchActive\x12'\n" +
	"\x0flivepatch_fixes\x18\b \x03(\tR\x0elivepatchFixes\x12)\n" +
	"\x10restart_required\x18\t \x01(\bR\x0frestartRequired\x12#\n" +
	"\rpackage_lists\x18\n" +
	" \x01(\tR\fpackageLists\x12S\n" +
	"\x18package_lists_updated_at\x18\v \x01(\v2\x1a.google.protobuf.TimestampR\x15packageListsUpdatedAt\x12%\n" +
	"\x0emodule_streams\x18\f \x03(\tR\rmoduleStreams\x12/\n" +
	"\x13packages_unreadable\x18\r \x01(\bR\x12packagesUnreadable\"y\n" +
	"\vServiceItem\x12\x12\n" +
	"\x04name\x18\x01 \x01(\tR\x04name\x12!\n" +
	"\fdisplay_name\x18\x02 \x01(\tR\vdisplayName\x12\x1d\n" +
	"\n" +
	"start_type\x18\x03 \x01(\tR\tstartType\x12\x14\n" +
	"\x05state\x18\x04 \x01(\tR\x05state\"|\n" +
	"\x04Disk\x12\x14\n" +
	"\x05mount\x18\x01 \x01(\tR\x05mount\x12\x1e\n" +
	"\n" +
	"filesystem\x18\x02 \x01(\tR\n" +
	"filesystem\x12\x1f\n" +
	"\vtotal_bytes\x18\x03 \x01(\x04R\n" +
	"totalBytes\x12\x1d\n" +
	"\n" +
	"free_bytes\x18\x04 \x01(\x04R\tfreeBytes\"j\n" +
	"\x10NetworkInterface\x12\x12\n" +
	"\x04name\x18\x01 \x01(\tR\x04name\x12\x1f\n" +
	"\vmac_address\x18\x02 \x01(\tR\n" +
	"macAddress\x12!\n" +
	"\fip_addresses\x18\x03 \x03(\tR\vipAddresses\"\xbc\x02\n" +
	"\fSoftwareItem\x12\x12\n" +
	"\x04name\x18\x01 \x01(\tR\x04name\x12\x18\n" +
	"\aversion\x18\x02 \x01(\tR\aversion\x12\x1c\n" +
	"\tpublisher\x18\x03 \x01(\tR\tpublisher\x12!\n" +
	"\finstall_date\x18\x04 \x01(\tR\vinstallDate\x12\x1f\n" +
	"\vsource_name\x18\x05 \x01(\tR\n" +
	"sourceName\x12%\n" +
	"\x0esource_version\x18\x06 \x01(\tR\rsourceVersion\x12\x14\n" +
	"\x05epoch\x18\a \x01(\rR\x05epoch\x12\"\n" +
	"\farchitecture\x18\b \x01(\tR\farchitecture\x12\x16\n" +
	"\x06origin\x18\t \x01(\tR\x06origin\x12#\n" +
	"\rmodule_stream\x18\n" +
	" \x01(\tR\fmoduleStream\"f\n" +
	"\x10CheckResultBatch\x12\x1a\n" +
	"\bsequence\x18\x01 \x01(\x04R\bsequence\x126\n" +
	"\aresults\x18\x02 \x03(\v2\x1c.fleeto.agent.v1.CheckResultR\aresults\"\xec\x02\n" +
	"\vCheckResult\x12\x19\n" +
	"\bcheck_id\x18\x01 \x01(\tR\acheckId\x12%\n" +
	"\x0econfig_version\x18\x02 \x01(\x04R\rconfigVersion\x12=\n" +
	"\fcollected_at\x18\x03 \x01(\v2\x1a.google.protobuf.TimestampR\vcollectedAt\x12\x14\n" +
	"\x05value\x18\x04 \x01(\x01R\x05value\x12\x16\n" +
	"\x06target\x18\x05 \x01(\tR\x06target\x12\x16\n" +
	"\x06detail\x18\x06 \x01(\tR\x06detail\x12\x14\n" +
	"\x05error\x18\a \x01(\tR\x05error\x12<\n" +
	"\tprocesses\x18\b \x03(\v2\x1e.fleeto.agent.v1.ProcessSampleR\tprocesses\x12B\n" +
	"\rscript_output\x18\t \x01(\v2\x1d.fleeto.agent.v1.ScriptOutputR\fscriptOutput\"\x9e\x01\n" +
	"\fScriptOutput\x12\x16\n" +
	"\x06stdout\x18\x01 \x01(\tR\x06stdout\x12\x16\n" +
	"\x06stderr\x18\x02 \x01(\tR\x06stderr\x12\x1f\n" +
	"\vtotal_bytes\x18\x03 \x01(\x04R\n" +
	"totalBytes\x12\x1f\n" +
	"\vlimit_bytes\x18\x04 \x01(\x04R\n" +
	"limitBytes\x12\x1c\n" +
	"\tunchanged\x18\x05 \x01(\bR\tunchanged\"\x8d\x01\n" +
	"\rProcessSample\x12\x10\n" +
	"\x03pid\x18\x01 \x01(\rR\x03pid\x12\x12\n" +
	"\x04name\x18\x02 \x01(\tR\x04name\x12\x12\n" +
	"\x04user\x18\x03 \x01(\tR\x04user\x12\x1f\n" +
	"\vcpu_percent\x18\x04 \x01(\x01R\n" +
	"cpuPercent\x12!\n" +
	"\fmemory_bytes\x18\x05 \x01(\x04R\vmemoryBytes\"&\n" +
	"\bBatchAck\x12\x1a\n" +
	"\bsequence\x18\x01 \x01(\x04R\bsequence\"2\n" +
	"\x17RenewCertificateRequest\x12\x17\n" +
	"\acsr_der\x18\x01 \x01(\fR\x06csrDer\"Y\n" +
	"\x18RenewCertificateResponse\x12'\n" +
	"\x0fcertificate_der\x18\x01 \x01(\fR\x0ecertificateDer\x12\x14\n" +
	"\x05error\x18\x02 \x01(\tR\x05error\"3\n" +
	"\x12StorageScanRequest\x12\x1d\n" +
	"\n" +
	"request_id\x18\x01 \x01(\tR\trequestId\"\xbd\x04\n" +
	"\x11StorageScanReport\x12\x17\n" +
	"\ascan_id\x18\x01 \x01(\tR\x06scanId\x12\x16\n" +
	"\x06volume\x18\x02 \x01(\tR\x06volume\x12\x1e\n" +
	"\n" +
	"filesystem\x18\x03 \x01(\tR\n" +
	"filesystem\x12\x1f\n" +
	"\vtotal_bytes\x18\x04 \x01(\x04R\n" +
	"totalBytes\x12\x1d\n" +
	"\n" +
	"free_bytes\x18\x05 \x01(\x04R\tfreeBytes\x129\n" +
	"\n" +
	"started_at\x18\x06 \x01(\v2\x1a.google.protobuf.TimestampR\tstartedAt\x12\x1f\n" +
	"\vduration_ms\x18\a \x01(\rR\n" +
	"durationMs\x12:\n" +
	"\x06method\x18\b \x01(\x0e2\".fleeto.agent.v1.StorageScanMethodR\x06method\x12\x1a\n" +
	"\bcomplete\x18\t \x01(\bR\bcomplete\x12\x14\n" +
	"\x05error\x18\n" +
	" \x01(\tR\x05error\x128\n" +
	"\afolders\x18\v \x03(\v2\x1e.fleeto.agent.v1.StorageFolderR\afolders\x122\n" +
	"\x05files\x18\f \x03(\v2\x1c.fleeto.agent.v1.StorageFileR\x05files\x12\x1d\n" +
	"\n" +
	"file_count\x18\r \x01(\x04R\tfileCount\x12!\n" +
	"\ffolder_count\x18\x0e \x01(\x04R\vfolderCount\x12\x1d\n" +
	"\n" +
	"request_id\x18\x0f \x01(\tR\trequestId\"\x84\x01\n" +
	"\rStorageFolder\x12\x12\n" +
	"\x04path\x18\x01 \x01(\tR\x04path\x12\x1d\n" +
	"\n" +
	"size_bytes\x18\x02 \x01(\x04R\tsizeBytes\x12\x1d\n" +
	"\n" +
	"file_count\x18\x03 \x01(\x04R\tfileCount\x12!\n" +
	"\ffolder_count\x18\x04 \x01(\x04R\vfolderCount\"}\n" +
	"\vStorageFile\x12\x12\n" +
	"\x04path\x18\x01 \x01(\tR\x04path\x12\x1d\n" +
	"\n" +
	"size_bytes\x18\x02 \x01(\x04R\tsizeBytes\x12;\n" +
	"\vmodified_at\x18\x03 \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"modifiedAt\")\n" +
	"\x0eStorageScanAck\x12\x17\n" +
	"\ascan_id\x18\x01 \x01(\tR\x06scanId\"1\n" +
	"\x10PatchScanRequest\x12\x1d\n" +
	"\n" +
	"request_id\x18\x01 \x01(\tR\trequestId\"\xc0\x01\n" +
	"\x0fPatchScanStatus\x125\n" +
	"\x05state\x18\x01 \x01(\x0e2\x1f.fleeto.agent.v1.PatchScanStateR\x05state\x128\n" +
	"\x06reason\x18\x02 \x01(\x0e2 .fleeto.agent.v1.PatchScanReasonR\x06reason\x12\x1d\n" +
	"\n" +
	"request_id\x18\x03 \x01(\tR\trequestId\x12\x1d\n" +
	"\n" +
	"elapsed_ms\x18\x04 \x01(\x04R\telapsedMs\"\x95\x03\n" +
	"\x0fPatchScanReport\x12\x17\n" +
	"\ascan_id\x18\x01 \x01(\tR\x06scanId\x129\n" +
	"\n" +
	"started_at\x18\x02 \x01(\v2\x1a.google.protobuf.TimestampR\tstartedAt\x12\x1f\n" +
	"\vduration_ms\x18\x03 \x01(\rR\n" +
	"durationMs\x12\x16\n" +
	"\x06engine\x18\x04 \x01(\tR\x06engine\x12\x18\n" +
	"\aproblem\x18\x05 \x01(\tR\aproblem\x12)\n" +
	"\x10restart_required\x18\x06 \x01(\bR\x0frestartRequired\x126\n" +
	"\aupdates\x18\a \x03(\v2\x1c.fleeto.agent.v1.PatchUpdateR\aupdates\x12\x1d\n" +
	"\n" +
	"request_id\x18\b \x01(\tR\trequestId\x12\x1c\n" +
	"\ttruncated\x18\t \x01(\bR\ttruncated\x12\x16\n" +
	"\x06source\x18\n" +
	" \x01(\tR\x06source\x12#\n" +
	"\rsource_server\x18\v \x01(\tR\fsourceServer\"\xdf\x04\n" +
	"\vPatchUpdate\x12\x0e\n" +
	"\x02id\x18\x01 \x01(\tR\x02id\x12\x12\n" +
	"\x04name\x18\x02 \x01(\tR\x04name\x12\x18\n" +
	"\aversion\x18\x03 \x01(\tR\aversion\x12+\n" +
	"\x11installed_version\x18\x04 \x01(\tR\x10installedVersion\x12&\n" +
	"\x0eclassification\x18\x05 \x01(\tR\x0eclassification\x12\x16\n" +
	"\x06origin\x18\x06 \x01(\tR\x06origin\x12\x1a\n" +
	"\badvisory\x18\a \x01(\tR\badvisory\x12\x1a\n" +
	"\bseverity\x18\b \x01(\tR\bseverity\x12\x12\n" +
	"\x04held\x18\t \x01(\bR\x04held\x12\x18\n" +
	"\aremoval\x18\n" +
	" \x01(\bR\aremoval\x12\x1d\n" +
	"\n" +
	"kb_numbers\x18\v \x03(\tR\tkbNumbers\x12;\n" +
	"\vreleased_at\x18\f \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"releasedAt\x12\x12\n" +
	"\x04cves\x18\r \x03(\tR\x04cves\x12\x1d\n" +
	"\n" +
	"size_bytes\x18\x0e \x01(\x04R\tsizeBytes\x12\x1e\n" +
	"\n" +
	"downloaded\x18\x0f \x01(\bR\n" +
	"downloaded\x12)\n" +
	"\x10restart_required\x18\x10 \x01(\bR\x0frestartRequired\x12\x1c\n" +
	"\tmandatory\x18\x11 \x01(\bR\tmandatory\x12\x1b\n" +
	"\tis_driver\x18\x12 \x01(\bR\bisDriver\x12*\n" +
	"\x11is_feature_update\x18\x13 \x01(\bR\x0fisFeatureUpdate\"'\n" +
	"\fPatchScanAck\x12\x17\n" +
	"\ascan_id\x18\x01 \x01(\tR\x06scanId\"]\n" +
	"\fSignedConfig\x12\x18\n" +
	"\apayload\x18\x01 \x01(\fR\apayload\x12\x1c\n" +
	"\tsignature\x18\x02 \x01(\fR\tsignature\x12\x15\n" +
	"\x06key_id\x18\x03 \x01(\tR\x05keyId\"\xd0\x05\n" +
	"\vAgentConfig\x12\x1f\n" +
	"\vinstance_id\x18\x01 \x01(\tR\n" +
	"instanceId\x12\x1f\n" +
	"\vendpoint_id\x18\x02 \x01(\tR\n" +
	"endpointId\x12\x18\n" +
	"\aversion\x18\x03 \x01(\x04R\aversion\x127\n" +
	"\tissued_at\x18\x04 \x01(\v2\x1a.google.protobuf.TimestampR\bissuedAt\x12)\n" +
	"\x04tier\x18\x05 \x01(\x0e2\x15.fleeto.agent.v1.TierR\x04tier\x12<\n" +
	"\x1aheartbeat_interval_seconds\x18\x06 \x01(\rR\x18heartbeatIntervalSeconds\x12<\n" +
	"\x1ainventory_interval_seconds\x18\a \x01(\rR\x18inventoryIntervalSeconds\x122\n" +
	"\x06checks\x18\b \x03(\v2\x1a.fleeto.agent.v1.CheckSpecR\x06checks\x12=\n" +
	"\x1bstorage_scan_interval_hours\x18\t \x01(\rR\x18storageScanIntervalHours\x125\n" +
	"\x17turn_off_windows_update\x18\n" +
	" \x01(\bR\x14turnOffWindowsUpdate\x129\n" +
	"\x19patch_scan_interval_hours\x18\v \x01(\rR\x16patchScanIntervalHours\x12)\n" +
	"\x10microsoft_update\x18\f \x01(\bR\x0fmicrosoftUpdate\x12A\n" +
	"\x1dturn_off_distribution_updates\x18\r \x01(\bR\x1aturnOffDistributionUpdates\x122\n" +
	"\x15patch_include_drivers\x18\x0e \x01(\bR\x13patchIncludeDrivers\"\xb5\x02\n" +
	"\tCheckSpec\x12\x0e\n" +
	"\x02id\x18\x01 \x01(\tR\x02id\x12.\n" +
	"\x04type\x18\x02 \x01(\x0e2\x1a.fleeto.agent.v1.CheckTypeR\x04type\x12)\n" +
	"\x10interval_seconds\x18\x03 \x01(\rR\x0fintervalSeconds\x12J\n" +
	"\n" +
	"parameters\x18\x04 \x03(\v2*.fleeto.agent.v1.CheckSpec.ParametersEntryR\n" +
	"parameters\x122\n" +
	"\x06script\x18\x05 \x01(\v2\x1a.fleeto.agent.v1.ScriptJobR\x06script\x1a=\n" +
	"\x0fParametersEntry\x12\x10\n" +
	"\x03key\x18\x01 \x01(\tR\x03key\x12\x14\n" +
	"\x05value\x18\x02 \x01(\tR\x05value:\x028\x01\"L\n" +
	"\rConfigApplied\x12%\n" +
	"\x0econfig_version\x18\x01 \x01(\x04R\rconfigVersion\x12\x14\n" +
	"\x05error\x18\x02 \x01(\tR\x05error\"Z\n" +
	"\tSignedJob\x12\x18\n" +
	"\apayload\x18\x01 \x01(\fR\apayload\x12\x1c\n" +
	"\tsignature\x18\x02 \x01(\fR\tsignature\x12\x15\n" +
	"\x06key_id\x18\x03 \x01(\tR\x05keyId\"\xbf\x05\n" +
	"\n" +
	"JobPayload\x12\x15\n" +
	"\x06job_id\x18\x01 \x01(\tR\x05jobId\x12\x1f\n" +
	"\vinstance_id\x18\x02 \x01(\tR\n" +
	"instanceId\x12\x1f\n" +
	"\vendpoint_id\x18\x03 \x01(\tR\n" +
	"endpointId\x12,\n" +
	"\x04type\x18\x04 \x01(\x0e2\x18.fleeto.agent.v1.JobTypeR\x04type\x12;\n" +
	"\vvalid_until\x18\x05 \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"validUntil\x12!\n" +
	"\finitiated_by\x18\x06 \x01(\tR\vinitiatedBy\x12'\n" +
	"\x0ftimeout_seconds\x18\a \x01(\rR\x0etimeoutSeconds\x12(\n" +
	"\x10max_output_bytes\x18\b \x01(\x04R\x0emaxOutputBytes\x122\n" +
	"\x06script\x18\t \x01(\v2\x1a.fleeto.agent.v1.ScriptJobR\x06script\x120\n" +
	"\x06run_as\x18\n" +
	" \x01(\x0e2\x19.fleeto.agent.v1.JobRunAsR\x05runAs\x12#\n" +
	"\x0erun_as_user_id\x18\v \x01(\tR\vrunAsUserId\x125\n" +
	"\arestart\x18\f \x01(\v2\x1b.fleeto.agent.v1.RestartJobR\arestart\x12E\n" +
	"\rpatch_install\x18\r \x01(\v2 .fleeto.agent.v1.PatchInstallJobR\fpatchInstall\x125\n" +
	"\arecover\x18\x0e \x01(\v2\x1b.fleeto.agent.v1.RecoverJobR\arecover\x127\n" +
	"\tissued_at\x18\x0f \x01(\v2\x1a.google.protobuf.TimestampR\bissuedAt\"\f\n" +
	"\n" +
	"RecoverJob\"*\n" +
	"\n" +
	"RestartJob\x12\x1c\n" +
	"\timmediate\x18\x01 \x01(\bR\timmediate\"\xb8\a\n" +
	"\x0fPatchInstallJob\x128\n" +
	"\x05scope\x18\x01 \x01(\x0e2\".fleeto.agent.v1.PatchInstallScopeR\x05scope\x12=\n" +
	"\aupdates\x18\x02 \x03(\v2#.fleeto.agent.v1.PatchInstallUpdateR\aupdates\x12;\n" +
	"\x06filter\x18\x03 \x01(\v2#.fleeto.agent.v1.PatchInstallFilterR\x06filter\x127\n" +
	"\arestart\x18\x04 \x01(\x0e2\x1d.fleeto.agent.v1.PatchRestartR\arestart\x124\n" +
	"\x16restart_notice_seconds\x18\x05 \x01(\rR\x14restartNoticeSeconds\x12'\n" +
	"\x0frestart_message\x18\x06 \x01(\tR\x0erestartMessage\x12C\n" +
	"\x1erestart_postpone_limit_seconds\x18\a \x01(\rR\x1brestartPostponeLimitSeconds\x12#\n" +
	"\rrestart_title\x18\b \x01(\tR\frestartTitle\x124\n" +
	"\x16restart_postpone_label\x18\t \x01(\tR\x14restartPostponeLabel\x12*\n" +
	"\x11restart_now_label\x18\n" +
	" \x01(\tR\x0frestartNowLabel\x12%\n" +
	"\x0erestart_server\x18\v \x01(\bR\rrestartServer\x12\x1d\n" +
	"\n" +
	"max_passes\x18\f \x01(\rR\tmaxPasses\x12H\n" +
	"\rrepeat_filter\x18\r \x01(\v2#.fleeto.agent.v1.PatchInstallFilterR\frepeatFilter\x12%\n" +
	"\x0efeature_update\x18\x0e \x01(\bR\rfeatureUpdate\x12'\n" +
	"\x0frestart_warning\x18\x0f \x01(\bR\x0erestartWarning\x12\x14\n" +
	"\x05round\x18\x10 \x01(\bR\x05round\x12;\n" +
	"\x06limits\x18\x11 \x01(\v2#.fleeto.agent.v1.PatchInstallLimitsR\x06limits\x12X\n" +
	"\x15feature_update_limits\x18\x12 \x01(\v2$.fleeto.agent.v1.FeatureUpdateLimitsR\x13featureUpdateLimits\"\xd0\x01\n" +
	"\x12PatchInstallLimits\x12(\n" +
	"\x0fclassifications\x18\x01 \x03(\tR\x0fclassifications\x12\x1e\n" +
	"\n" +
	"severities\x18\x02 \x03(\tR\n" +
	"severities\x12+\n" +
	"\x11excluded_patterns\x18\x03 \x03(\tR\x10excludedPatterns\x12C\n" +
	"\x0freleased_before\x18\x04 \x01(\v2\x1a.google.protobuf.TimestampR\x0ereleasedBefore\"}\n" +
	"\x13FeatureUpdateLimits\x12\x18\n" +
	"\aproduct\x18\x01 \x01(\rR\aproduct\x12\x1f\n" +
	"\vmax_version\x18\x02 \x01(\tR\n" +
	"maxVersion\x12+\n" +
	"\x11excluded_patterns\x18\x03 \x03(\tR\x10excludedPatterns\"T\n" +
	"\x12PatchInstallUpdate\x12\x0e\n" +
	"\x02id\x18\x01 \x01(\tR\x02id\x12\x14\n" +
	"\x05title\x18\x02 \x01(\tR\x05title\x12\x18\n" +
	"\aversion\x18\x03 \x01(\tR\aversion\"\xb9\x03\n" +
	"\x12PatchInstallFilter\x12#\n" +
	"\rsecurity_only\x18\x01 \x01(\bR\fsecurityOnly\x12(\n" +
	"\x0fclassifications\x18\x02 \x03(\tR\x0fclassifications\x12\x1e\n" +
	"\n" +
	"severities\x18\x03 \x03(\tR\n" +
	"severities\x12%\n" +
	"\x0eexcluded_names\x18\x04 \x03(\tR\rexcludedNames\x12C\n" +
	"\x0freleased_before\x18\x05 \x01(\v2\x1a.google.protobuf.TimestampR\x0ereleasedBefore\x12'\n" +
	"\x0finclude_drivers\x18\x06 \x01(\bR\x0eincludeDrivers\x12\x1f\n" +
	"\vallowed_ids\x18\a \x03(\tR\n" +
	"allowedIds\x12&\n" +
	"\x0frestrict_to_ids\x18\b \x01(\bR\rrestrictToIds\x12+\n" +
	"\x11excluded_patterns\x18\t \x03(\tR\x10excludedPatterns\x12)\n" +
	"\x10allowed_versions\x18\n" +
	" \x03(\tR\x0fallowedVersions\"\xa2\x01\n" +
	"\tScriptJob\x12;\n" +
	"\blanguage\x18\x01 \x01(\x0e2\x1f.fleeto.agent.v1.ScriptLanguageR\blanguage\x12\x12\n" +
	"\x04name\x18\x02 \x01(\tR\x04name\x12\x18\n" +
	"\aversion\x18\x03 \x01(\rR\aversion\x12\x12\n" +
	"\x04body\x18\x04 \x01(\tR\x04body\x12\x16\n" +
	"\x06sha256\x18\x05 \x01(\tR\x06sha256\"\x84\x01\n" +
	"\n" +
	"JobStarted\x12\x15\n" +
	"\x06job_id\x18\x01 \x01(\tR\x05jobId\x129\n" +
	"\n" +
	"started_at\x18\x02 \x01(\v2\x1a.google.protobuf.TimestampR\tstartedAt\x12$\n" +
	"\x0erun_as_account\x18\x03 \x01(\tR\frunAsAccount\"\x86\x01\n" +
	"\tJobOutput\x12\x15\n" +
	"\x06job_id\x18\x01 \x01(\tR\x05jobId\x122\n" +
	"\x06stream\x18\x02 \x01(\x0e2\x1a.fleeto.agent.v1.JobStreamR\x06stream\x12\x1a\n" +
	"\bsequence\x18\x03 \x01(\x04R\bsequence\x12\x12\n" +
	"\x04data\x18\x04 \x01(\fR\x04data\"X\n" +
	"\x10JobStreamSummary\x12\x16\n" +
	"\x06chunks\x18\x01 \x01(\x04R\x06chunks\x12\x14\n" +
	"\x05bytes\x18\x02 \x01(\x04R\x05bytes\x12\x16\n" +
	"\x06sha256\x18\x03 \x01(\tR\x06sha256\"\xb1\x03\n" +
	"\rJobCompletion\x12\x15\n" +
	"\x06job_id\x18\x01 \x01(\tR\x05jobId\x122\n" +
	"\x06result\x18\x02 \x01(\x0e2\x1a.fleeto.agent.v1.JobResultR\x06result\x12\x1b\n" +
	"\texit_code\x18\x03 \x01(\x05R\bexitCode\x12\x14\n" +
	"\x05error\x18\x04 \x01(\tR\x05error\x129\n" +
	"\x06stdout\x18\x05 \x01(\v2!.fleeto.agent.v1.JobStreamSummaryR\x06stdout\x129\n" +
	"\x06stderr\x18\x06 \x01(\v2!.fleeto.agent.v1.JobStreamSummaryR\x06stderr\x12)\n" +
	"\x10output_truncated\x18\a \x01(\bR\x0foutputTruncated\x12;\n" +
	"\vfinished_at\x18\b \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"finishedAt\x12D\n" +
	"\finterruption\x18\t \x01(\x0e2 .fleeto.agent.v1.JobInterruptionR\finterruption\"\xa0\x01\n" +
	"\x06JobAck\x12\x15\n" +
	"\x06job_id\x18\x01 \x01(\tR\x05jobId\x12/\n" +
	"\x04kind\x18\x02 \x01(\x0e2\x1b.fleeto.agent.v1.JobAckKindR\x04kind\x122\n" +
	"\x06stream\x18\x03 \x01(\x0e2\x1a.fleeto.agent.v1.JobStreamR\x06stream\x12\x1a\n" +
	"\bsequence\x18\x04 \x01(\x04R\bsequence\"\x88\x01\n" +
	"\x1aWatchdogCertificateRequest\x12\x17\n" +
	"\acsr_der\x18\x01 \x01(\fR\x06csrDer\x12'\n" +
	"\x0fagent_signature\x18\x02 \x01(\fR\x0eagentSignature\x12(\n" +
	"\x10agent_public_key\x18\x03 \x01(\fR\x0eagentPublicKey\"z\n" +
	"\x1bWatchdogCertificateResponse\x12'\n" +
	"\x0fcertificate_der\x18\x01 \x01(\fR\x0ecertificateDer\x12\x14\n" +
	"\x05error\x18\x02 \x01(\tR\x05error\x12\x1c\n" +
	"\ttemporary\x18\x03 \x01(\bR\ttemporary\"\xa1\x01\n" +
	"\vUpdateOffer\x12\x1a\n" +
	"\bmanifest\x18\x01 \x01(\fR\bmanifest\x12\x1c\n" +
	"\tsignature\x18\x02 \x01(\fR\tsignature\x12%\n" +
	"\x0eupdate_allowed\x18\x03 \x01(\bR\rupdateAllowed\x12\x19\n" +
	"\bretry_id\x18\x04 \x01(\tR\aretryId\x12\x16\n" +
	"\x06paused\x18\x05 \x01(\bR\x06paused\"\x95\x02\n" +
	"\fUpdateStatus\x128\n" +
	"\tcomponent\x18\x01 \x01(\x0e2\x1a.fleeto.agent.v1.ComponentR\tcomponent\x12\x18\n" +
	"\aversion\x18\x02 \x01(\tR\aversion\x122\n" +
	"\x05state\x18\x03 \x01(\x0e2\x1c.fleeto.agent.v1.UpdateStateR\x05state\x12\x16\n" +
	"\x06detail\x18\x04 \x01(\tR\x06detail\x12B\n" +
	"\vwait_reason\x18\x05 \x01(\x0e2!.fleeto.agent.v1.UpdateWaitReasonR\n" +
	"waitReason\x12!\n" +
	"\fwait_seconds\x18\x06 \x01(\rR\vwaitSeconds\"d\n" +
	"\x13SignedRemoteSession\x12\x18\n" +
	"\apayload\x18\x01 \x01(\fR\apayload\x12\x1c\n" +
	"\tsignature\x18\x02 \x01(\fR\tsignature\x12\x15\n" +
	"\x06key_id\x18\x03 \x01(\tR\x05keyId\"\xd8\b\n" +
	"\x12RemoteSessionToken\x12%\n" +
	"\x0eparticipant_id\x18\x01 \x01(\tR\rparticipantId\x12\x1d\n" +
	"\n" +
	"session_id\x18\x02 \x01(\tR\tsessionId\x12\x1f\n" +
	"\vinstance_id\x18\x03 \x01(\tR\n" +
	"instanceId\x12\x1f\n" +
	"\vendpoint_id\x18\x04 \x01(\tR\n" +
	"endpointId\x126\n" +
	"\x04kind\x18\x05 \x01(\x0e2\".fleeto.agent.v1.RemoteSessionKindR\x04kind\x128\n" +
	"\tcomponent\x18\x06 \x01(\x0e2\x1a.fleeto.agent.v1.ComponentR\tcomponent\x12#\n" +
	"\rtechnician_id\x18\a \x01(\tR\ftechnicianId\x12'\n" +
	"\x0ftechnician_name\x18\b \x01(\tR\x0etechnicianName\x12,\n" +
	"\x12browser_public_key\x18\t \x01(\fR\x10browserPublicKey\x127\n" +
	"\tissued_at\x18\n" +
	" \x01(\v2\x1a.google.protobuf.TimestampR\bissuedAt\x12;\n" +
	"\vvalid_until\x18\v \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"validUntil\x120\n" +
	"\x14idle_timeout_seconds\x18\f \x01(\rR\x12idleTimeoutSeconds\x12$\n" +
	"\x0emax_file_bytes\x18\r \x01(\x04R\fmaxFileBytes\x12,\n" +
	"\x12windows_session_id\x18\x0e \x01(\rR\x10windowsSessionId\x12)\n" +
	"\x10consent_required\x18\x0f \x01(\bR\x0fconsentRequired\x126\n" +
	"\x17consent_timeout_seconds\x18\x10 \x01(\rR\x15consentTimeoutSeconds\x12%\n" +
	"\x0ebanner_visible\x18\x11 \x01(\bR\rbannerVisible\x12+\n" +
	"\x11clipboard_enabled\x18\x12 \x01(\bR\x10clipboardEnabled\x12#\n" +
	"\rconsent_title\x18\x13 \x01(\tR\fconsentTitle\x12'\n" +
	"\x0fconsent_message\x18\x14 \x01(\tR\x0econsentMessage\x12.\n" +
	"\x13consent_allow_label\x18\x15 \x01(\tR\x11consentAllowLabel\x12,\n" +
	"\x12consent_deny_label\x18\x16 \x01(\tR\x10consentDenyLabel\x12@\n" +
	"\x1ccertificate_key_fingerprints\x18\x17 \x03(\fR\x1acertificateKeyFingerprints\x12+\n" +
	"\x11endpoint_hostname\x18\x18 \x01(\tR\x10endpointHostname\"T\n" +
	"\x12RemoteSessionOffer\x12>\n" +
	"\asession\x18\x01 \x01(\v2$.fleeto.agent.v1.SignedRemoteSessionR\asession\"S\n" +
	"\x14RemoteSessionRefused\x12%\n" +
	"\x0eparticipant_id\x18\x01 \x01(\tR\rparticipantId\x12\x14\n" +
	"\x05error\x18\x02 \x01(\tR\x05error\"\xba\x01\n" +
	"\x19RemoteSessionActionReport\x12%\n" +
	"\x0eparticipant_id\x18\x01 \x01(\tR\rparticipantId\x12\x16\n" +
	"\x06action\x18\x02 \x01(\tR\x06action\x12\x16\n" +
	"\x06target\x18\x03 \x01(\tR\x06target\x12\x16\n" +
	"\x06detail\x18\x04 \x01(\tR\x06detail\x12.\n" +
	"\x04time\x18\x05 \x01(\v2\x1a.google.protobuf.TimestampR\x04time\"\xbf\x01\n" +
	"\x12RelayEndpointHello\x12%\n" +
	"\x0eparticipant_id\x18\x01 \x01(\tR\rparticipantId\x12.\n" +
	"\x13endpoint_public_key\x18\x02 \x01(\fR\x11endpointPublicKey\x12\x1c\n" +
	"\tsignature\x18\x03 \x01(\fR\tsignature\x124\n" +
	"\x16certificate_public_key\x18\x04 \x01(\fR\x14certificatePublicKey\"`\n" +
	"\x0fSignedUninstall\x12\x18\n" +
	"\apayload\x18\x01 \x01(\fR\apayload\x12\x1c\n" +
	"\tsignature\x18\x02 \x01(\fR\tsignature\x12\x15\n" +
	"\x06key_id\x18\x03 \x01(\tR\x05keyId\"\xd7\x01\n" +
	"\x10UninstallCommand\x12!\n" +
	"\funinstall_id\x18\x01 \x01(\tR\vuninstallId\x12\x1f\n" +
	"\vinstance_id\x18\x02 \x01(\tR\n" +
	"instanceId\x12\x1f\n" +
	"\vendpoint_id\x18\x03 \x01(\tR\n" +
	"endpointId\x12;\n" +
	"\vvalid_until\x18\x04 \x01(\v2\x1a.google.protobuf.TimestampR\n" +
	"validUntil\x12!\n" +
	"\frequested_by\x18\x05 \x01(\tR\vrequestedBy\"6\n" +
	"\x11UninstallAccepted\x12!\n" +
	"\funinstall_id\x18\x01 \x01(\tR\vuninstallId\"Y\n" +
	"\n" +
	"Disconnect\x123\n" +
	"\x04code\x18\x01 \x01(\x0e2\x1f.fleeto.agent.v1.DisconnectCodeR\x04code\x12\x16\n" +
	"\x06reason\x18\x02 \x01(\tR\x06reason*S\n" +
	"\tComponent\x12\x19\n" +
	"\x15COMPONENT_UNSPECIFIED\x10\x00\x12\x13\n" +
	"\x0fCOMPONENT_AGENT\x10\x01\x12\x16\n" +
	"\x12COMPONENT_WATCHDOG\x10\x02*\xd8\x01\n" +
	"\fServiceState\x12\x1d\n" +
	"\x19SERVICE_STATE_UNSPECIFIED\x10\x00\x12\x19\n" +
	"\x15SERVICE_STATE_RUNNING\x10\x01\x12\x19\n" +
	"\x15SERVICE_STATE_STOPPED\x10\x02\x12\x1a\n" +
	"\x16SERVICE_STATE_STARTING\x10\x03\x12\x1a\n" +
	"\x16SERVICE_STATE_STOPPING\x10\x04\x12\x1a\n" +
	"\x16SERVICE_STATE_DISABLED\x10\x05\x12\x1f\n" +
	"\x1bSERVICE_STATE_NOT_INSTALLED\x10\x06*s\n" +
	"\x11StorageScanMethod\x12#\n" +
	"\x1fSTORAGE_SCAN_METHOD_UNSPECIFIED\x10\x00\x12\x1b\n" +
	"\x17STORAGE_SCAN_METHOD_MFT\x10\x01\x12\x1c\n" +
	"\x18STORAGE_SCAN_METHOD_WALK\x10\x02*\x89\x01\n" +
	"\x0ePatchScanState\x12 \n" +
	"\x1cPATCH_SCAN_STATE_UNSPECIFIED\x10\x00\x12\x19\n" +
	"\x15PATCH_SCAN_STATE_IDLE\x10\x01\x12\x1c\n" +
	"\x18PATCH_SCAN_STATE_RUNNING\x10\x02\x12\x1c\n" +
	"\x18PATCH_SCAN_STATE_REFUSED\x10\x03*\xda\x01\n" +
	"\x0fPatchScanReason\x12!\n" +
	"\x1dPATCH_SCAN_REASON_UNSPECIFIED\x10\x00\x12!\n" +
	"\x1dPATCH_SCAN_REASON_NOT_MANAGED\x10\x01\x12\x1c\n" +
	"\x18PATCH_SCAN_REASON_NOT_ON\x10\x02\x12\x1e\n" +
	"\x1aPATCH_SCAN_REASON_TOO_SOON\x10\x03\x12 \n" +
	"\x1cPATCH_SCAN_REASON_INSTALLING\x10\x04\x12!\n" +
	"\x1dPATCH_SCAN_REASON_INTERRUPTED\x10\x05*C\n" +
	"\x04Tier\x12\x14\n" +
	"\x10TIER_UNSPECIFIED\x10\x00\x12\x13\n" +
	"\x0fTIER_AGENT_ONLY\x10\x01\x12\x10\n" +
	"\fTIER_MANAGED\x10\x02*\xb2\x04\n" +
	"\tCheckType\x12\x1a\n" +
	"\x16CHECK_TYPE_UNSPECIFIED\x10\x00\x12\x18\n" +
	"\x14CHECK_TYPE_CPU_USAGE\x10\x01\x12\x1b\n" +
	"\x17CHECK_TYPE_MEMORY_USAGE\x10\x02\x12\x18\n" +
	"\x14CHECK_TYPE_DISK_FREE\x10\x03\x12\x1e\n" +
	"\x1aCHECK_TYPE_SERVICE_RUNNING\x10\x04\x12\x15\n" +
	"\x11CHECK_TYPE_UPTIME\x10\x05\x12\x13\n" +
	"\x0fCHECK_TYPE_PING\x10\x06\x12\x17\n" +
	"\x13CHECK_TYPE_TCP_PORT\x10\a\x12\x13\n" +
	"\x0fCHECK_TYPE_HTTP\x10\b\x12\x1e\n" +
	"\x1aCHECK_TYPE_PROCESS_RUNNING\x10\t\x12\x1d\n" +
	"\x19CHECK_TYPE_PENDING_REBOOT\x10\n" +
	"\x12\x13\n" +
	"\x0fCHECK_TYPE_FILE\x10\v\x12!\n" +
	"\x1dCHECK_TYPE_CERTIFICATE_EXPIRY\x10\f\x12\x18\n" +
	"\x14CHECK_TYPE_EVENT_LOG\x10\r\x12\x1e\n" +
	"\x1aCHECK_TYPE_SECURITY_CENTER\x10\x0e\x12\x15\n" +
	"\x11CHECK_TYPE_SCRIPT\x10\x0f\x12\x19\n" +
	"\x15CHECK_TYPE_RAID_STATE\x10\x10\x12\x1a\n" +
	"\x16CHECK_TYPE_DISK_HEALTH\x10\x11\x12\x1f\n" +
	"\x1bCHECK_TYPE_DISK_TEMPERATURE\x10\x12\x12\x1e\n" +
	"\x1aCHECK_TYPE_VIRTUAL_MACHINE\x10\x13*\x80\x01\n" +
	"\x11PatchInstallScope\x12#\n" +
	"\x1fPATCH_INSTALL_SCOPE_UNSPECIFIED\x10\x00\x12#\n" +
	"\x1fPATCH_INSTALL_SCOPE_ALL_MISSING\x10\x01\x12!\n" +
	"\x1dPATCH_INSTALL_SCOPE_SPECIFIED\x10\x02*e\n" +
	"\fPatchRestart\x12\x1d\n" +
	"\x19PATCH_RESTART_UNSPECIFIED\x10\x00\x12\x17\n" +
	"\x13PATCH_RESTART_NEVER\x10\x01\x12\x1d\n" +
	"\x19PATCH_RESTART_IF_REQUIRED\x10\x02*]\n" +
	"\bJobRunAs\x12\x1a\n" +
	"\x16JOB_RUN_AS_UNSPECIFIED\x10\x00\x12\x16\n" +
	"\x12JOB_RUN_AS_SERVICE\x10\x01\x12\x1d\n" +
	"\x19JOB_RUN_AS_LOGGED_ON_USER\x10\x02*\xa5\x01\n" +
	"\aJobType\x12\x18\n" +
	"\x14JOB_TYPE_UNSPECIFIED\x10\x00\x12\x13\n" +
	"\x0fJOB_TYPE_SCRIPT\x10\x01\x12\x14\n" +
	"\x10JOB_TYPE_RESTART\x10\x02\x12\x1a\n" +
	"\x16JOB_TYPE_PATCH_INSTALL\x10\x03\x12\x1a\n" +
	"\x16JOB_TYPE_RECOVER_AGENT\x10\x04\x12\x1d\n" +
	"\x19JOB_TYPE_RECOVER_WATCHDOG\x10\x05*\xa1\x01\n" +
	"\x0eScriptLanguage\x12\x1f\n" +
	"\x1bSCRIPT_LANGUAGE_UNSPECIFIED\x10\x00\x12\x1e\n" +
	"\x1aSCRIPT_LANGUAGE_POWERSHELL\x10\x01\x12\x19\n" +
	"\x15SCRIPT_LANGUAGE_BATCH\x10\x02\x12\x19\n" +
	"\x15SCRIPT_LANGUAGE_SHELL\x10\x03\x12\x18\n" +
	"\x14SCRIPT_LANGUAGE_BASH\x10\x04*U\n" +
	"\tJobStream\x12\x1a\n" +
	"\x16JOB_STREAM_UNSPECIFIED\x10\x00\x12\x15\n" +
	"\x11JOB_STREAM_STDOUT\x10\x01\x12\x15\n" +
	"\x11JOB_STREAM_STDERR\x10\x02*\xac\x01\n" +
	"\tJobResult\x12\x1a\n" +
	"\x16JOB_RESULT_UNSPECIFIED\x10\x00\x12\x15\n" +
	"\x11JOB_RESULT_EXITED\x10\x01\x12\x18\n" +
	"\x14JOB_RESULT_TIMED_OUT\x10\x02\x12\x16\n" +
	"\x12JOB_RESULT_REFUSED\x10\x03\x12\x1e\n" +
	"\x1aJOB_RESULT_FAILED_TO_START\x10\x04\x12\x1a\n" +
	"\x16JOB_RESULT_INTERRUPTED\x10\x05*\x80\x01\n" +
	"\x0fJobInterruption\x12 \n" +
	"\x1cJOB_INTERRUPTION_UNSPECIFIED\x10\x00\x12\"\n" +
	"\x1eJOB_INTERRUPTION_AGENT_STOPPED\x10\x01\x12'\n" +
	"#JOB_INTERRUPTION_ENDPOINT_RESTARTED\x10\x02*z\n" +
	"\n" +
	"JobAckKind\x12\x1c\n" +
	"\x18JOB_ACK_KIND_UNSPECIFIED\x10\x00\x12\x18\n" +
	"\x14JOB_ACK_KIND_STARTED\x10\x01\x12\x17\n" +
	"\x13JOB_ACK_KIND_OUTPUT\x10\x02\x12\x1b\n" +
	"\x17JOB_ACK_KIND_COMPLETION\x10\x03*\xd3\x01\n" +
	"\vUpdateState\x12\x1c\n" +
	"\x18UPDATE_STATE_UNSPECIFIED\x10\x00\x12\x1c\n" +
	"\x18UPDATE_STATE_DOWNLOADING\x10\x01\x12\x1b\n" +
	"\x17UPDATE_STATE_INSTALLING\x10\x02\x12\x1a\n" +
	"\x16UPDATE_STATE_INSTALLED\x10\x03\x12\x17\n" +
	"\x13UPDATE_STATE_FAILED\x10\x04\x12\x1c\n" +
	"\x18UPDATE_STATE_ROLLED_BACK\x10\x05\x12\x18\n" +
	"\x14UPDATE_STATE_WAITING\x10\x06*\xf1\x01\n" +
	"\x10UpdateWaitReason\x12\"\n" +
	"\x1eUPDATE_WAIT_REASON_UNSPECIFIED\x10\x00\x12\"\n" +
	"\x1eUPDATE_WAIT_REASON_UPDATE_RING\x10\x01\x12#\n" +
	"\x1fUPDATE_WAIT_REASON_NEXT_ATTEMPT\x10\x02\x12#\n" +
	"\x1fUPDATE_WAIT_REASON_RANDOM_DELAY\x10\x03\x12'\n" +
	"#UPDATE_WAIT_REASON_INSTALLER_UPDATE\x10\x04\x12\"\n" +
	"\x1eUPDATE_WAIT_REASON_ROLLED_BACK\x10\x05*\xd6\x01\n" +
	"\x11RemoteSessionKind\x12#\n" +
	"\x1fREMOTE_SESSION_KIND_UNSPECIFIED\x10\x00\x12&\n" +
	"\"REMOTE_SESSION_KIND_REMOTE_CONTROL\x10\x01\x12)\n" +
	"%REMOTE_SESSION_KIND_REMOTE_BACKGROUND\x10\x02\x12#\n" +
	"\x1fREMOTE_SESSION_KIND_PROXMOX_WEB\x10\x03\x12$\n" +
	" REMOTE_SESSION_KIND_SYNOLOGY_WEB\x10\x04*\xde\x01\n" +
	"\x0eDisconnectCode\x12\x1f\n" +
	"\x1bDISCONNECT_CODE_UNSPECIFIED\x10\x00\x12\x1b\n" +
	"\x17DISCONNECT_CODE_REVOKED\x10\x01\x12&\n" +
	"\"DISCONNECT_CODE_DUPLICATE_IDENTITY\x10\x02\x12#\n" +
	"\x1fDISCONNECT_CODE_SERVER_SHUTDOWN\x10\x03\x12\"\n" +
	"\x1eDISCONNECT_CODE_PROTOCOL_ERROR\x10\x04\x12\x1d\n" +
	"\x19DISCONNECT_CODE_RECONNECT\x10\x05BgZJgithub.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1;agentv1\xaa\x02\x18Fleeto.Protocol.Agent.V1b\x06proto3"

var (
	file_agent_proto_rawDescOnce sync.Once
	file_agent_proto_rawDescData []byte
)

func file_agent_proto_rawDescGZIP() []byte {
	file_agent_proto_rawDescOnce.Do(func() {
		file_agent_proto_rawDescData = protoimpl.X.CompressGZIP(unsafe.Slice(unsafe.StringData(file_agent_proto_rawDesc), len(file_agent_proto_rawDesc)))
	})
	return file_agent_proto_rawDescData
}

var file_agent_proto_enumTypes = make([]protoimpl.EnumInfo, 20)
var file_agent_proto_msgTypes = make([]protoimpl.MessageInfo, 77)
var file_agent_proto_goTypes = []any{
	(Component)(0),                      // 0: fleeto.agent.v1.Component
	(ServiceState)(0),                   // 1: fleeto.agent.v1.ServiceState
	(StorageScanMethod)(0),              // 2: fleeto.agent.v1.StorageScanMethod
	(PatchScanState)(0),                 // 3: fleeto.agent.v1.PatchScanState
	(PatchScanReason)(0),                // 4: fleeto.agent.v1.PatchScanReason
	(Tier)(0),                           // 5: fleeto.agent.v1.Tier
	(CheckType)(0),                      // 6: fleeto.agent.v1.CheckType
	(PatchInstallScope)(0),              // 7: fleeto.agent.v1.PatchInstallScope
	(PatchRestart)(0),                   // 8: fleeto.agent.v1.PatchRestart
	(JobRunAs)(0),                       // 9: fleeto.agent.v1.JobRunAs
	(JobType)(0),                        // 10: fleeto.agent.v1.JobType
	(ScriptLanguage)(0),                 // 11: fleeto.agent.v1.ScriptLanguage
	(JobStream)(0),                      // 12: fleeto.agent.v1.JobStream
	(JobResult)(0),                      // 13: fleeto.agent.v1.JobResult
	(JobInterruption)(0),                // 14: fleeto.agent.v1.JobInterruption
	(JobAckKind)(0),                     // 15: fleeto.agent.v1.JobAckKind
	(UpdateState)(0),                    // 16: fleeto.agent.v1.UpdateState
	(UpdateWaitReason)(0),               // 17: fleeto.agent.v1.UpdateWaitReason
	(RemoteSessionKind)(0),              // 18: fleeto.agent.v1.RemoteSessionKind
	(DisconnectCode)(0),                 // 19: fleeto.agent.v1.DisconnectCode
	(*EnrollRequest)(nil),               // 20: fleeto.agent.v1.EnrollRequest
	(*EnrollSignedRequest)(nil),         // 21: fleeto.agent.v1.EnrollSignedRequest
	(*EnrollResponse)(nil),              // 22: fleeto.agent.v1.EnrollResponse
	(*RecoverRequest)(nil),              // 23: fleeto.agent.v1.RecoverRequest
	(*RecoverResponse)(nil),             // 24: fleeto.agent.v1.RecoverResponse
	(*OsInfo)(nil),                      // 25: fleeto.agent.v1.OsInfo
	(*AgentMessage)(nil),                // 26: fleeto.agent.v1.AgentMessage
	(*ServerMessage)(nil),               // 27: fleeto.agent.v1.ServerMessage
	(*Hello)(nil),                       // 28: fleeto.agent.v1.Hello
	(*HelloAck)(nil),                    // 29: fleeto.agent.v1.HelloAck
	(*Heartbeat)(nil),                   // 30: fleeto.agent.v1.Heartbeat
	(*SignedInUsers)(nil),               // 31: fleeto.agent.v1.SignedInUsers
	(*SignedInUser)(nil),                // 32: fleeto.agent.v1.SignedInUser
	(*UserSession)(nil),                 // 33: fleeto.agent.v1.UserSession
	(*PeerStatus)(nil),                  // 34: fleeto.agent.v1.PeerStatus
	(*Ping)(nil),                        // 35: fleeto.agent.v1.Ping
	(*Pong)(nil),                        // 36: fleeto.agent.v1.Pong
	(*InventoryRequest)(nil),            // 37: fleeto.agent.v1.InventoryRequest
	(*RunChecksNow)(nil),                // 38: fleeto.agent.v1.RunChecksNow
	(*InventoryReport)(nil),             // 39: fleeto.agent.v1.InventoryReport
	(*Inventory)(nil),                   // 40: fleeto.agent.v1.Inventory
	(*PackageInfo)(nil),                 // 41: fleeto.agent.v1.PackageInfo
	(*ServiceItem)(nil),                 // 42: fleeto.agent.v1.ServiceItem
	(*Disk)(nil),                        // 43: fleeto.agent.v1.Disk
	(*NetworkInterface)(nil),            // 44: fleeto.agent.v1.NetworkInterface
	(*SoftwareItem)(nil),                // 45: fleeto.agent.v1.SoftwareItem
	(*CheckResultBatch)(nil),            // 46: fleeto.agent.v1.CheckResultBatch
	(*CheckResult)(nil),                 // 47: fleeto.agent.v1.CheckResult
	(*ScriptOutput)(nil),                // 48: fleeto.agent.v1.ScriptOutput
	(*ProcessSample)(nil),               // 49: fleeto.agent.v1.ProcessSample
	(*BatchAck)(nil),                    // 50: fleeto.agent.v1.BatchAck
	(*RenewCertificateRequest)(nil),     // 51: fleeto.agent.v1.RenewCertificateRequest
	(*RenewCertificateResponse)(nil),    // 52: fleeto.agent.v1.RenewCertificateResponse
	(*StorageScanRequest)(nil),          // 53: fleeto.agent.v1.StorageScanRequest
	(*StorageScanReport)(nil),           // 54: fleeto.agent.v1.StorageScanReport
	(*StorageFolder)(nil),               // 55: fleeto.agent.v1.StorageFolder
	(*StorageFile)(nil),                 // 56: fleeto.agent.v1.StorageFile
	(*StorageScanAck)(nil),              // 57: fleeto.agent.v1.StorageScanAck
	(*PatchScanRequest)(nil),            // 58: fleeto.agent.v1.PatchScanRequest
	(*PatchScanStatus)(nil),             // 59: fleeto.agent.v1.PatchScanStatus
	(*PatchScanReport)(nil),             // 60: fleeto.agent.v1.PatchScanReport
	(*PatchUpdate)(nil),                 // 61: fleeto.agent.v1.PatchUpdate
	(*PatchScanAck)(nil),                // 62: fleeto.agent.v1.PatchScanAck
	(*SignedConfig)(nil),                // 63: fleeto.agent.v1.SignedConfig
	(*AgentConfig)(nil),                 // 64: fleeto.agent.v1.AgentConfig
	(*CheckSpec)(nil),                   // 65: fleeto.agent.v1.CheckSpec
	(*ConfigApplied)(nil),               // 66: fleeto.agent.v1.ConfigApplied
	(*SignedJob)(nil),                   // 67: fleeto.agent.v1.SignedJob
	(*JobPayload)(nil),                  // 68: fleeto.agent.v1.JobPayload
	(*RecoverJob)(nil),                  // 69: fleeto.agent.v1.RecoverJob
	(*RestartJob)(nil),                  // 70: fleeto.agent.v1.RestartJob
	(*PatchInstallJob)(nil),             // 71: fleeto.agent.v1.PatchInstallJob
	(*PatchInstallLimits)(nil),          // 72: fleeto.agent.v1.PatchInstallLimits
	(*FeatureUpdateLimits)(nil),         // 73: fleeto.agent.v1.FeatureUpdateLimits
	(*PatchInstallUpdate)(nil),          // 74: fleeto.agent.v1.PatchInstallUpdate
	(*PatchInstallFilter)(nil),          // 75: fleeto.agent.v1.PatchInstallFilter
	(*ScriptJob)(nil),                   // 76: fleeto.agent.v1.ScriptJob
	(*JobStarted)(nil),                  // 77: fleeto.agent.v1.JobStarted
	(*JobOutput)(nil),                   // 78: fleeto.agent.v1.JobOutput
	(*JobStreamSummary)(nil),            // 79: fleeto.agent.v1.JobStreamSummary
	(*JobCompletion)(nil),               // 80: fleeto.agent.v1.JobCompletion
	(*JobAck)(nil),                      // 81: fleeto.agent.v1.JobAck
	(*WatchdogCertificateRequest)(nil),  // 82: fleeto.agent.v1.WatchdogCertificateRequest
	(*WatchdogCertificateResponse)(nil), // 83: fleeto.agent.v1.WatchdogCertificateResponse
	(*UpdateOffer)(nil),                 // 84: fleeto.agent.v1.UpdateOffer
	(*UpdateStatus)(nil),                // 85: fleeto.agent.v1.UpdateStatus
	(*SignedRemoteSession)(nil),         // 86: fleeto.agent.v1.SignedRemoteSession
	(*RemoteSessionToken)(nil),          // 87: fleeto.agent.v1.RemoteSessionToken
	(*RemoteSessionOffer)(nil),          // 88: fleeto.agent.v1.RemoteSessionOffer
	(*RemoteSessionRefused)(nil),        // 89: fleeto.agent.v1.RemoteSessionRefused
	(*RemoteSessionActionReport)(nil),   // 90: fleeto.agent.v1.RemoteSessionActionReport
	(*RelayEndpointHello)(nil),          // 91: fleeto.agent.v1.RelayEndpointHello
	(*SignedUninstall)(nil),             // 92: fleeto.agent.v1.SignedUninstall
	(*UninstallCommand)(nil),            // 93: fleeto.agent.v1.UninstallCommand
	(*UninstallAccepted)(nil),           // 94: fleeto.agent.v1.UninstallAccepted
	(*Disconnect)(nil),                  // 95: fleeto.agent.v1.Disconnect
	nil,                                 // 96: fleeto.agent.v1.CheckSpec.ParametersEntry
	(*timestamppb.Timestamp)(nil),       // 97: google.protobuf.Timestamp
}
var file_agent_proto_depIdxs = []int32{
	25,  // 0: fleeto.agent.v1.EnrollRequest.os:type_name -> fleeto.agent.v1.OsInfo
	25,  // 1: fleeto.agent.v1.EnrollSignedRequest.os:type_name -> fleeto.agent.v1.OsInfo
	97,  // 2: fleeto.agent.v1.EnrollResponse.enrolled_at:type_name -> google.protobuf.Timestamp
	28,  // 3: fleeto.agent.v1.AgentMessage.hello:type_name -> fleeto.agent.v1.Hello
	30,  // 4: fleeto.agent.v1.AgentMessage.heartbeat:type_name -> fleeto.agent.v1.Heartbeat
	39,  // 5: fleeto.agent.v1.AgentMessage.inventory:type_name -> fleeto.agent.v1.InventoryReport
	46,  // 6: fleeto.agent.v1.AgentMessage.check_results:type_name -> fleeto.agent.v1.CheckResultBatch
	51,  // 7: fleeto.agent.v1.AgentMessage.renew_certificate:type_name -> fleeto.agent.v1.RenewCertificateRequest
	66,  // 8: fleeto.agent.v1.AgentMessage.config_applied:type_name -> fleeto.agent.v1.ConfigApplied
	36,  // 9: fleeto.agent.v1.AgentMessage.pong:type_name -> fleeto.agent.v1.Pong
	77,  // 10: fleeto.agent.v1.AgentMessage.job_started:type_name -> fleeto.agent.v1.JobStarted
	78,  // 11: fleeto.agent.v1.AgentMessage.job_output:type_name -> fleeto.agent.v1.JobOutput
	80,  // 12: fleeto.agent.v1.AgentMessage.job_completion:type_name -> fleeto.agent.v1.JobCompletion
	82,  // 13: fleeto.agent.v1.AgentMessage.watchdog_certificate:type_name -> fleeto.agent.v1.WatchdogCertificateRequest
	85,  // 14: fleeto.agent.v1.AgentMessage.update_status:type_name -> fleeto.agent.v1.UpdateStatus
	89,  // 15: fleeto.agent.v1.AgentMessage.remote_session_refused:type_name -> fleeto.agent.v1.RemoteSessionRefused
	90,  // 16: fleeto.agent.v1.AgentMessage.remote_session_action:type_name -> fleeto.agent.v1.RemoteSessionActionReport
	54,  // 17: fleeto.agent.v1.AgentMessage.storage_scan:type_name -> fleeto.agent.v1.StorageScanReport
	94,  // 18: fleeto.agent.v1.AgentMessage.uninstall_accepted:type_name -> fleeto.agent.v1.UninstallAccepted
	60,  // 19: fleeto.agent.v1.AgentMessage.patch_scan:type_name -> fleeto.agent.v1.PatchScanReport
	59,  // 20: fleeto.agent.v1.AgentMessage.patch_scan_status:type_name -> fleeto.agent.v1.PatchScanStatus
	29,  // 21: fleeto.agent.v1.ServerMessage.hello_ack:type_name -> fleeto.agent.v1.HelloAck
	50,  // 22: fleeto.agent.v1.ServerMessage.batch_ack:type_name -> fleeto.agent.v1.BatchAck
	63,  // 23: fleeto.agent.v1.ServerMessage.config:type_name -> fleeto.agent.v1.SignedConfig
	52,  // 24: fleeto.agent.v1.ServerMessage.renew_certificate:type_name -> fleeto.agent.v1.RenewCertificateResponse
	35,  // 25: fleeto.agent.v1.ServerMessage.ping:type_name -> fleeto.agent.v1.Ping
	95,  // 26: fleeto.agent.v1.ServerMessage.disconnect:type_name -> fleeto.agent.v1.Disconnect
	37,  // 27: fleeto.agent.v1.ServerMessage.inventory_request:type_name -> fleeto.agent.v1.InventoryRequest
	38,  // 28: fleeto.agent.v1.ServerMessage.run_checks_now:type_name -> fleeto.agent.v1.RunChecksNow
	67,  // 29: fleeto.agent.v1.ServerMessage.job:type_name -> fleeto.agent.v1.SignedJob
	81,  // 30: fleeto.agent.v1.ServerMessage.job_ack:type_name -> fleeto.agent.v1.JobAck
	84,  // 31: fleeto.agent.v1.ServerMessage.update_offer:type_name -> fleeto.agent.v1.UpdateOffer
	83,  // 32: fleeto.agent.v1.ServerMessage.watchdog_certificate:type_name -> fleeto.agent.v1.WatchdogCertificateResponse
	88,  // 33: fleeto.agent.v1.ServerMessage.remote_session_offer:type_name -> fleeto.agent.v1.RemoteSessionOffer
	53,  // 34: fleeto.agent.v1.ServerMessage.storage_scan_request:type_name -> fleeto.agent.v1.StorageScanRequest
	57,  // 35: fleeto.agent.v1.ServerMessage.storage_scan_ack:type_name -> fleeto.agent.v1.StorageScanAck
	92,  // 36: fleeto.agent.v1.ServerMessage.uninstall:type_name -> fleeto.agent.v1.SignedUninstall
	58,  // 37: fleeto.agent.v1.ServerMessage.patch_scan_request:type_name -> fleeto.agent.v1.PatchScanRequest
	62,  // 38: fleeto.agent.v1.ServerMessage.patch_scan_ack:type_name -> fleeto.agent.v1.PatchScanAck
	25,  // 39: fleeto.agent.v1.Hello.os:type_name -> fleeto.agent.v1.OsInfo
	0,   // 40: fleeto.agent.v1.Hello.component:type_name -> fleeto.agent.v1.Component
	97,  // 41: fleeto.agent.v1.HelloAck.server_time:type_name -> google.protobuf.Timestamp
	97,  // 42: fleeto.agent.v1.Heartbeat.agent_time:type_name -> google.protobuf.Timestamp
	34,  // 43: fleeto.agent.v1.Heartbeat.peer:type_name -> fleeto.agent.v1.PeerStatus
	31,  // 44: fleeto.agent.v1.Heartbeat.signed_in_users:type_name -> fleeto.agent.v1.SignedInUsers
	32,  // 45: fleeto.agent.v1.SignedInUsers.users:type_name -> fleeto.agent.v1.SignedInUser
	33,  // 46: fleeto.agent.v1.SignedInUser.sessions:type_name -> fleeto.agent.v1.UserSession
	1,   // 47: fleeto.agent.v1.PeerStatus.state:type_name -> fleeto.agent.v1.ServiceState
	40,  // 48: fleeto.agent.v1.InventoryReport.inventory:type_name -> fleeto.agent.v1.Inventory
	25,  // 49: fleeto.agent.v1.Inventory.os:type_name -> fleeto.agent.v1.OsInfo
	43,  // 50: fleeto.agent.v1.Inventory.disks:type_name -> fleeto.agent.v1.Disk
	44,  // 51: fleeto.agent.v1.Inventory.network_interfaces:type_name -> fleeto.agent.v1.NetworkInterface
	45,  // 52: fleeto.agent.v1.Inventory.software:type_name -> fleeto.agent.v1.SoftwareItem
	97,  // 53: fleeto.agent.v1.Inventory.boot_time:type_name -> google.protobuf.Timestamp
	42,  // 54: fleeto.agent.v1.Inventory.services:type_name -> fleeto.agent.v1.ServiceItem
	41,  // 55: fleeto.agent.v1.Inventory.packages:type_name -> fleeto.agent.v1.PackageInfo
	97,  // 56: fleeto.agent.v1.PackageInfo.package_lists_updated_at:type_name -> google.protobuf.Timestamp
	47,  // 57: fleeto.agent.v1.CheckResultBatch.results:type_name -> fleeto.agent.v1.CheckResult
	97,  // 58: fleeto.agent.v1.CheckResult.collected_at:type_name -> google.protobuf.Timestamp
	49,  // 59: fleeto.agent.v1.CheckResult.processes:type_name -> fleeto.agent.v1.ProcessSample
	48,  // 60: fleeto.agent.v1.CheckResult.script_output:type_name -> fleeto.agent.v1.ScriptOutput
	97,  // 61: fleeto.agent.v1.StorageScanReport.started_at:type_name -> google.protobuf.Timestamp
	2,   // 62: fleeto.agent.v1.StorageScanReport.method:type_name -> fleeto.agent.v1.StorageScanMethod
	55,  // 63: fleeto.agent.v1.StorageScanReport.folders:type_name -> fleeto.agent.v1.StorageFolder
	56,  // 64: fleeto.agent.v1.StorageScanReport.files:type_name -> fleeto.agent.v1.StorageFile
	97,  // 65: fleeto.agent.v1.StorageFile.modified_at:type_name -> google.protobuf.Timestamp
	3,   // 66: fleeto.agent.v1.PatchScanStatus.state:type_name -> fleeto.agent.v1.PatchScanState
	4,   // 67: fleeto.agent.v1.PatchScanStatus.reason:type_name -> fleeto.agent.v1.PatchScanReason
	97,  // 68: fleeto.agent.v1.PatchScanReport.started_at:type_name -> google.protobuf.Timestamp
	61,  // 69: fleeto.agent.v1.PatchScanReport.updates:type_name -> fleeto.agent.v1.PatchUpdate
	97,  // 70: fleeto.agent.v1.PatchUpdate.released_at:type_name -> google.protobuf.Timestamp
	97,  // 71: fleeto.agent.v1.AgentConfig.issued_at:type_name -> google.protobuf.Timestamp
	5,   // 72: fleeto.agent.v1.AgentConfig.tier:type_name -> fleeto.agent.v1.Tier
	65,  // 73: fleeto.agent.v1.AgentConfig.checks:type_name -> fleeto.agent.v1.CheckSpec
	6,   // 74: fleeto.agent.v1.CheckSpec.type:type_name -> fleeto.agent.v1.CheckType
	96,  // 75: fleeto.agent.v1.CheckSpec.parameters:type_name -> fleeto.agent.v1.CheckSpec.ParametersEntry
	76,  // 76: fleeto.agent.v1.CheckSpec.script:type_name -> fleeto.agent.v1.ScriptJob
	10,  // 77: fleeto.agent.v1.JobPayload.type:type_name -> fleeto.agent.v1.JobType
	97,  // 78: fleeto.agent.v1.JobPayload.valid_until:type_name -> google.protobuf.Timestamp
	76,  // 79: fleeto.agent.v1.JobPayload.script:type_name -> fleeto.agent.v1.ScriptJob
	9,   // 80: fleeto.agent.v1.JobPayload.run_as:type_name -> fleeto.agent.v1.JobRunAs
	70,  // 81: fleeto.agent.v1.JobPayload.restart:type_name -> fleeto.agent.v1.RestartJob
	71,  // 82: fleeto.agent.v1.JobPayload.patch_install:type_name -> fleeto.agent.v1.PatchInstallJob
	69,  // 83: fleeto.agent.v1.JobPayload.recover:type_name -> fleeto.agent.v1.RecoverJob
	97,  // 84: fleeto.agent.v1.JobPayload.issued_at:type_name -> google.protobuf.Timestamp
	7,   // 85: fleeto.agent.v1.PatchInstallJob.scope:type_name -> fleeto.agent.v1.PatchInstallScope
	74,  // 86: fleeto.agent.v1.PatchInstallJob.updates:type_name -> fleeto.agent.v1.PatchInstallUpdate
	75,  // 87: fleeto.agent.v1.PatchInstallJob.filter:type_name -> fleeto.agent.v1.PatchInstallFilter
	8,   // 88: fleeto.agent.v1.PatchInstallJob.restart:type_name -> fleeto.agent.v1.PatchRestart
	75,  // 89: fleeto.agent.v1.PatchInstallJob.repeat_filter:type_name -> fleeto.agent.v1.PatchInstallFilter
	72,  // 90: fleeto.agent.v1.PatchInstallJob.limits:type_name -> fleeto.agent.v1.PatchInstallLimits
	73,  // 91: fleeto.agent.v1.PatchInstallJob.feature_update_limits:type_name -> fleeto.agent.v1.FeatureUpdateLimits
	97,  // 92: fleeto.agent.v1.PatchInstallLimits.released_before:type_name -> google.protobuf.Timestamp
	97,  // 93: fleeto.agent.v1.PatchInstallFilter.released_before:type_name -> google.protobuf.Timestamp
	11,  // 94: fleeto.agent.v1.ScriptJob.language:type_name -> fleeto.agent.v1.ScriptLanguage
	97,  // 95: fleeto.agent.v1.JobStarted.started_at:type_name -> google.protobuf.Timestamp
	12,  // 96: fleeto.agent.v1.JobOutput.stream:type_name -> fleeto.agent.v1.JobStream
	13,  // 97: fleeto.agent.v1.JobCompletion.result:type_name -> fleeto.agent.v1.JobResult
	79,  // 98: fleeto.agent.v1.JobCompletion.stdout:type_name -> fleeto.agent.v1.JobStreamSummary
	79,  // 99: fleeto.agent.v1.JobCompletion.stderr:type_name -> fleeto.agent.v1.JobStreamSummary
	97,  // 100: fleeto.agent.v1.JobCompletion.finished_at:type_name -> google.protobuf.Timestamp
	14,  // 101: fleeto.agent.v1.JobCompletion.interruption:type_name -> fleeto.agent.v1.JobInterruption
	15,  // 102: fleeto.agent.v1.JobAck.kind:type_name -> fleeto.agent.v1.JobAckKind
	12,  // 103: fleeto.agent.v1.JobAck.stream:type_name -> fleeto.agent.v1.JobStream
	0,   // 104: fleeto.agent.v1.UpdateStatus.component:type_name -> fleeto.agent.v1.Component
	16,  // 105: fleeto.agent.v1.UpdateStatus.state:type_name -> fleeto.agent.v1.UpdateState
	17,  // 106: fleeto.agent.v1.UpdateStatus.wait_reason:type_name -> fleeto.agent.v1.UpdateWaitReason
	18,  // 107: fleeto.agent.v1.RemoteSessionToken.kind:type_name -> fleeto.agent.v1.RemoteSessionKind
	0,   // 108: fleeto.agent.v1.RemoteSessionToken.component:type_name -> fleeto.agent.v1.Component
	97,  // 109: fleeto.agent.v1.RemoteSessionToken.issued_at:type_name -> google.protobuf.Timestamp
	97,  // 110: fleeto.agent.v1.RemoteSessionToken.valid_until:type_name -> google.protobuf.Timestamp
	86,  // 111: fleeto.agent.v1.RemoteSessionOffer.session:type_name -> fleeto.agent.v1.SignedRemoteSession
	97,  // 112: fleeto.agent.v1.RemoteSessionActionReport.time:type_name -> google.protobuf.Timestamp
	97,  // 113: fleeto.agent.v1.UninstallCommand.valid_until:type_name -> google.protobuf.Timestamp
	19,  // 114: fleeto.agent.v1.Disconnect.code:type_name -> fleeto.agent.v1.DisconnectCode
	115, // [115:115] is the sub-list for method output_type
	115, // [115:115] is the sub-list for method input_type
	115, // [115:115] is the sub-list for extension type_name
	115, // [115:115] is the sub-list for extension extendee
	0,   // [0:115] is the sub-list for field type_name
}

func init() { file_agent_proto_init() }
func file_agent_proto_init() {
	if File_agent_proto != nil {
		return
	}
	file_agent_proto_msgTypes[6].OneofWrappers = []any{
		(*AgentMessage_Hello)(nil),
		(*AgentMessage_Heartbeat)(nil),
		(*AgentMessage_Inventory)(nil),
		(*AgentMessage_CheckResults)(nil),
		(*AgentMessage_RenewCertificate)(nil),
		(*AgentMessage_ConfigApplied)(nil),
		(*AgentMessage_Pong)(nil),
		(*AgentMessage_JobStarted)(nil),
		(*AgentMessage_JobOutput)(nil),
		(*AgentMessage_JobCompletion)(nil),
		(*AgentMessage_WatchdogCertificate)(nil),
		(*AgentMessage_UpdateStatus)(nil),
		(*AgentMessage_RemoteSessionRefused)(nil),
		(*AgentMessage_RemoteSessionAction)(nil),
		(*AgentMessage_StorageScan)(nil),
		(*AgentMessage_UninstallAccepted)(nil),
		(*AgentMessage_PatchScan)(nil),
		(*AgentMessage_PatchScanStatus)(nil),
	}
	file_agent_proto_msgTypes[7].OneofWrappers = []any{
		(*ServerMessage_HelloAck)(nil),
		(*ServerMessage_BatchAck)(nil),
		(*ServerMessage_Config)(nil),
		(*ServerMessage_RenewCertificate)(nil),
		(*ServerMessage_Ping)(nil),
		(*ServerMessage_Disconnect)(nil),
		(*ServerMessage_InventoryRequest)(nil),
		(*ServerMessage_RunChecksNow)(nil),
		(*ServerMessage_Job)(nil),
		(*ServerMessage_JobAck)(nil),
		(*ServerMessage_UpdateOffer)(nil),
		(*ServerMessage_WatchdogCertificate)(nil),
		(*ServerMessage_RemoteSessionOffer)(nil),
		(*ServerMessage_StorageScanRequest)(nil),
		(*ServerMessage_StorageScanAck)(nil),
		(*ServerMessage_Uninstall)(nil),
		(*ServerMessage_PatchScanRequest)(nil),
		(*ServerMessage_PatchScanAck)(nil),
	}
	type x struct{}
	out := protoimpl.TypeBuilder{
		File: protoimpl.DescBuilder{
			GoPackagePath: reflect.TypeOf(x{}).PkgPath(),
			RawDescriptor: unsafe.Slice(unsafe.StringData(file_agent_proto_rawDesc), len(file_agent_proto_rawDesc)),
			NumEnums:      20,
			NumMessages:   77,
			NumExtensions: 0,
			NumServices:   0,
		},
		GoTypes:           file_agent_proto_goTypes,
		DependencyIndexes: file_agent_proto_depIdxs,
		EnumInfos:         file_agent_proto_enumTypes,
		MessageInfos:      file_agent_proto_msgTypes,
	}.Build()
	File_agent_proto = out.File
	file_agent_proto_goTypes = nil
	file_agent_proto_depIdxs = nil
}
