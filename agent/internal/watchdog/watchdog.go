// Package watchdog is the runtime of fleeto-watchdog (0.2.1): the second service on an endpoint. It keeps the agent service running,
// installs agent updates from verified releases and rolls them back when the new version does not come up, and holds its own gateway
// session with its own certificate, so the instance can tell a stopped agent from an endpoint that is gone. The agent gave it its
// identity; the watchdog renews its certificate itself.
package watchdog

import (
	"context"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"runtime"
	"sync"
	"sync/atomic"
	"time"

	"github.com/coder/websocket"
	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/backoff"
	"github.com/404-developer-AI/Fleeto/agent/internal/enroll"
	"github.com/404-developer-AI/Fleeto/agent/internal/gatewaynet"
	"github.com/404-developer-AI/Fleeto/agent/internal/inventory"
	"github.com/404-developer-AI/Fleeto/agent/internal/jobs"
	"github.com/404-developer-AI/Fleeto/agent/internal/keystore"
	"github.com/404-developer-AI/Fleeto/agent/internal/limits"
	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/release"
	"github.com/404-developer-AI/Fleeto/agent/internal/remote"
	"github.com/404-developer-AI/Fleeto/agent/internal/safego"
	"github.com/404-developer-AI/Fleeto/agent/internal/signedconfig"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
	"github.com/404-developer-AI/Fleeto/agent/internal/svcctl"
	"github.com/404-developer-AI/Fleeto/agent/internal/uninstall"
	"github.com/404-developer-AI/Fleeto/agent/internal/update"
	"github.com/404-developer-AI/Fleeto/agent/internal/version"
)

const (
	// ServiceName is the watchdog service.
	ServiceName = "fleeto-watchdog"
	// AgentServiceName is the agent service the watchdog supervises.
	AgentServiceName = "fleeto-agent"
	// RemoteScriptsDirName is the directory in the watchdog's state where library scripts run in a remote background terminal are
	// staged as SYSTEM or root (0.6.0).
	RemoteScriptsDirName = "remote-scripts"

	connectPath      = "/v1/connect"
	maxMessageBytes  = 4 * 1024 * 1024
	defaultHeartbeat = 30 * time.Second
	renewalWait      = 2 * time.Minute
)

// ErrNotProvisioned means the agent has not given the watchdog an identity yet.
var ErrNotProvisioned = errors.New("the watchdog has no identity yet; the agent provisions it")

// errIdentityReplaced means the agent gave the watchdog another identity than the one it runs with.
var errIdentityReplaced = errors.New("the agent gave the watchdog a new identity")

// errTooLarge means a message can never be sent; it is left out, so the session and what waits behind it go on.
var errTooLarge = errors.New("the message exceeds the protocol limit")

// errNotEncodable means the same for a message that does not fit the protocol, such as text that is not valid.
var errNotEncodable = errors.New("the message cannot be encoded")

// Options configures the watchdog. Zero values get production defaults.
type Options struct {
	Store         *state.Store
	AgentStateDir string
	ProgramDir    string
	Controller    svcctl.Controller
	Logger        *slog.Logger
	Keys          []ed25519.PublicKey
	// UpdateMaxDelay spreads agent updates; negative for none (tests).
	UpdateMaxDelay   time.Duration
	HandshakeTimeout time.Duration
	Now              func() time.Time
	// Uninstall removes the installed agent and watchdog on a verified uninstall command (0.6.0); nil refuses it.
	Uninstall func() error
	// IdentityCheckInterval is how often a revoked watchdog looks for a new identity; default 1 minute (tests shorten it).
	IdentityCheckInterval time.Duration
	// RevokedRetry is how long a revoked watchdog waits before it asks the gateway again; default 1 hour (tests shorten it).
	RevokedRetry time.Duration
}

// Watchdog is a provisioned watchdog.
type Watchdog struct {
	opts       Options
	logger     *slog.Logger
	store      *state.Store
	key        keystore.Key
	st         atomic.Pointer[state.State]
	connected  atomic.Bool
	peer       atomic.Pointer[agentv1.PeerStatus]
	outbox     chan *agentv1.AgentMessage
	supervisor *update.Supervisor
	updater    *update.Updater
	remote     *remote.Server
	// jobs runs the one job the watchdog accepts (0.9.0): a recovery of the agent.
	jobs *jobs.Manager
}

// JobsDirName is the spool of the recovery jobs of the watchdog, in its state directory.
const JobsDirName = "jobs"

// New loads the identity the agent provisioned.
func New(opts Options) (*Watchdog, error) {
	if opts.Now == nil {
		opts.Now = time.Now
	}
	if opts.IdentityCheckInterval <= 0 {
		opts.IdentityCheckInterval = time.Minute
	}
	if opts.RevokedRetry <= 0 {
		opts.RevokedRetry = state.RevokedRetry
	}
	if opts.HandshakeTimeout <= 0 {
		opts.HandshakeTimeout = 30 * time.Second
	}
	if opts.Keys == nil {
		keys, err := version.ParseReleasePublicKeys(version.ReleasePublicKeys)
		if err != nil {
			return nil, err
		}
		opts.Keys = keys
	}
	st, err := opts.Store.Load()
	if errors.Is(err, state.ErrNotEnrolled) {
		return nil, ErrNotProvisioned
	}
	if err != nil {
		return nil, err
	}
	key, err := keystore.Open(opts.Store.Dir(), st.Key)
	if err != nil {
		return nil, fmt.Errorf("open the watchdog key: %w", err)
	}
	cert, err := st.IssuedCertificate()
	if err != nil || !keystore.SamePublicKey(cert, key) {
		_ = key.Close()
		return nil, errors.New("the watchdog certificate does not match its key; the agent provisions a new identity")
	}
	w := &Watchdog{opts: opts, logger: opts.Logger, store: opts.Store, key: key, outbox: make(chan *agentv1.AgentMessage, 32)}
	w.st.Store(st)
	agentExe := filepath.Join(opts.ProgramDir, platform.BinaryName)
	w.supervisor = &update.Supervisor{Controller: opts.Controller, Service: AgentServiceName, Exe: agentExe, Logger: opts.Logger}
	w.updater = update.NewUpdater(update.UpdaterOptions{
		Target:     update.Target{Component: release.ComponentAgent, Service: AgentServiceName, Exe: agentExe, HealthDir: opts.AgentStateDir},
		Keys:       opts.Keys,
		StateDir:   opts.Store.Dir(),
		Access:     opts.Store.Access(),
		Controller: opts.Controller,
		Client:     w.releaseClient,
		Report:     w.reportUpdate,
		Logger:     opts.Logger,
		Connected:  w.connected.Load,
		InstalledVersion: func(ctx context.Context) (string, error) {
			serviceState, err := opts.Controller.Query(AgentServiceName)
			if err != nil || serviceState == svcctl.StateNotInstalled {
				// Without an agent service there is nothing to update; the watchdog never installs the agent itself.
				return "", err
			}
			return update.ProbeVersion(ctx, agentExe)
		},
		Pause:    w.supervisor.Pause,
		MaxDelay: opts.UpdateMaxDelay,
	})
	// Recover agent (0.9.0): the watchdog verifies, runs once and reports a recovery of the agent like the agent does its jobs, so a
	// restart of the watchdog never runs it twice or loses its result.
	manager, err := jobs.NewManager(jobs.Options{
		Dir:      filepath.Join(opts.Store.Dir(), JobsDirName),
		Access:   opts.Store.Access(),
		Logger:   opts.Logger,
		Now:      opts.Now,
		Watchdog: true,
		Trust: func() signedconfig.Trust {
			trust, _ := w.trust()
			return trust
		},
		Managed: w.agentManaged,
		Recover: func(ctx context.Context, out io.Writer) error {
			return update.RestartPeer(ctx, update.RestartPeerRequest{
				Controller: opts.Controller, Service: AgentServiceName, HealthDir: opts.AgentStateDir, StateDir: opts.Store.Dir(),
				Pause: w.supervisor.Pause, Out: out,
			})
		},
		MaxConcurrent: 1,
	})
	if err != nil {
		_ = key.Close()
		return nil, fmt.Errorf("open the job spool of the watchdog: %w", err)
	}
	w.jobs = manager
	// Library scripts run in a remote background terminal (0.6.0) are staged here; nothing runs yet, so what is left from before a restart
	// is removed.
	scriptsDir := filepath.Join(opts.Store.Dir(), RemoteScriptsDirName)
	_ = os.RemoveAll(scriptsDir)
	// Remote background sessions (0.3.0) are served here, so they also work when the agent is broken.
	w.remote = &remote.Server{
		Component: agentv1.Component_COMPONENT_WATCHDOG,
		Trust:     w.trust,
		Managed:   w.agentManaged,
		Signer:    key,
		CertificatePublicKey: func() ([]byte, error) {
			cert, err := w.st.Load().Certificate()
			if err != nil {
				return nil, err
			}
			return cert.RawSubjectPublicKeyInfo, nil
		},
		Dial: remote.WebSocketDialer(func() (string, *tls.Config, error) {
			st := w.st.Load()
			conf, _, err := w.tlsConfig(st)
			return st.Server, conf, err
		}),
		Hello: func() remote.Hello {
			return remote.Hello{Hostname: inventory.Hostname(), Platform: runtime.GOOS, Shells: remote.Shells(), PTY: remote.PTYAvailable(),
				Version: version.Version}
		},
		Open:       remote.OpenTerminal,
		OpenScript: remote.OpenScript(scriptsDir, opts.Store.Access()),
		Report:     w.reportRemoteAction,
		Logger:     opts.Logger,
		Now:        opts.Now,
	}
	return w, nil
}

// reportRemoteAction sends an action a technician took in a remote background session to the gateway over the control session, so the
// gateway can audit it. Never a file's content, only the action and its target.
func (w *Watchdog) reportRemoteAction(participantID, action, target, detail string) {
	report := &agentv1.RemoteSessionActionReport{
		ParticipantId: participantID, Action: action, Target: limits.Text(target, 1000), Detail: limits.Text(detail, 1000), Time: timestamppb.New(w.opts.Now()),
	}
	select {
	case w.outbox <- &agentv1.AgentMessage{Body: &agentv1.AgentMessage_RemoteSessionAction{RemoteSessionAction: report}}:
	default:
		w.logger.Warn("could not report a remote session action for the audit log; the outbox is full", "action", action)
	}
}

// trust is the instance trust the agent pinned at enrollment and gave to the watchdog.
func (w *Watchdog) trust() (signedconfig.Trust, error) {
	st := w.st.Load()
	signingKey, err := st.SigningKey()
	if err != nil {
		return signedconfig.Trust{}, err
	}
	return signedconfig.Trust{SigningKey: signingKey, KeyID: st.SigningKeyID, InstanceID: st.InstanceID, EndpointID: st.EndpointID,
		Since: st.SignedSince, MinimumConfigVersion: st.MinimumConfigVersion}, nil
}

// agentManaged reports whether the signed configuration the agent applied verifies and is managed. The watchdog has no configuration of
// its own, so it reads the agent's (tier enforcement, layer 4); without a readable, verified configuration it serves no sessions.
func (w *Watchdog) agentManaged() bool {
	trust, err := w.trust()
	if err != nil {
		return false
	}
	agentState, err := state.NewStore(w.opts.AgentStateDir, w.store.Access()).Load()
	if err != nil || agentState.EndpointID != trust.EndpointID || agentState.InstanceID != trust.InstanceID {
		return false
	}
	return remote.ManagedConfig(agentState.AppliedConfig, trust)
}

// remoteSession starts a remote background session for an offer, or reports why it was refused.
func (w *Watchdog) remoteSession(ctx context.Context, offer *agentv1.RemoteSessionOffer) {
	participantID, refusal := w.remote.Offer(ctx, offer)
	if refusal == "" {
		return
	}
	refusal = limits.Text(refusal, 500)
	select {
	case w.outbox <- &agentv1.AgentMessage{Body: &agentv1.AgentMessage_RemoteSessionRefused{
		RemoteSessionRefused: &agentv1.RemoteSessionRefused{ParticipantId: participantID, Error: refusal},
	}}:
	default:
	}
}

// Close stops a running recovery and releases the key.
func (w *Watchdog) Close() error {
	w.jobs.Close()
	return w.key.Close()
}

// Run supervises the agent and keeps the gateway session until ctx is cancelled. A revoked or expired certificate stops the session
// but not the supervision: the agent gives the watchdog a new identity and restarts it. The word of the gateway that it is revoked is not
// signed, so the watchdog also asks again every hour.
func (w *Watchdog) Run(ctx context.Context) error {
	update.Recover(w.store.Dir(), filepath.Join(w.opts.ProgramDir, platform.BinaryName), w.logger)
	update.CancelPendingUninstall(w.logger)
	background, stopBackground := context.WithCancel(ctx)
	defer stopBackground()
	var running sync.WaitGroup
	running.Add(2)
	safego.Go(w.logger, "agent updater", func() { defer running.Done(); w.updater.Run(background) })
	safego.Go(w.logger, "agent supervisor", func() { defer running.Done(); w.supervise(background) })
	defer w.writeHealth(false)

	bo := backoff.New(time.Second, 5*time.Minute)
	retryMinimum := time.Duration(0)
	for ctx.Err() == nil {
		st := w.st.Load()
		if st.Revoked {
			wait := st.RevokedWait(w.opts.Now(), w.opts.RevokedRetry, retryMinimum)
			w.logger.Error("the gateway says the watchdog certificate was revoked; waiting for a new identity from the agent, and asking again later",
				"nextAttemptIn", wait.Round(time.Second).String())
			replaced := w.waitForNewIdentity(ctx, wait)
			if ctx.Err() != nil {
				return nil
			}
			if !replaced {
				retryMinimum = w.opts.RevokedRetry
				if _, err := w.session(ctx); err != nil && ctx.Err() == nil {
					w.logger.Warn("gateway session ended", "error", err)
				}
				continue
			}
			// The caller starts a watchdog with the new identity. The updater and the supervisor of this one end first, so the two never
			// act on the agent together.
			stopBackground()
			running.Wait()
			return errIdentityReplaced
		}
		retryMinimum = 0
		started := w.opts.Now()
		renewed, err := w.session(ctx)
		if ctx.Err() != nil {
			return nil
		}
		if renewed {
			bo.Reset()
			continue
		}
		if w.opts.Now().Sub(started) > time.Minute {
			bo.Reset()
		}
		delay := bo.Next()
		if err != nil {
			w.logger.Warn("gateway session ended", "error", err, "retryIn", delay.Round(time.Millisecond).String())
		}
		select {
		case <-ctx.Done():
		case <-time.After(delay):
		}
	}
	return nil
}

func (w *Watchdog) supervise(ctx context.Context) {
	ticker := time.NewTicker(30 * time.Second)
	defer ticker.Stop()
	for {
		if status := w.supervisor.Check(ctx); status != nil {
			w.peer.Store(status)
		}
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}

func (w *Watchdog) tlsConfig(st *state.State) (*tls.Config, *x509.Certificate, error) {
	host, _, err := net.SplitHostPort(st.Server)
	if err != nil {
		return nil, nil, fmt.Errorf("the stored server %q is invalid: %w", st.Server, err)
	}
	cert, err := st.Certificate()
	if err != nil {
		return nil, nil, err
	}
	ca, err := st.CACertificate()
	if err != nil {
		return nil, nil, err
	}
	roots := x509.NewCertPool()
	roots.AddCert(ca)
	return &tls.Config{
		MinVersion:   tls.VersionTLS12,
		RootCAs:      roots,
		ServerName:   host,
		Certificates: []tls.Certificate{{Certificate: [][]byte{cert.Raw}, PrivateKey: w.key, Leaf: cert}},
	}, cert, nil
}

// session runs one gateway session. renewed reports that the certificate was renewed and the session must reconnect at once.
func (w *Watchdog) session(ctx context.Context) (renewed bool, err error) {
	st := w.st.Load()
	tlsConf, cert, err := w.tlsConfig(st)
	if err != nil {
		return false, err
	}
	if w.opts.Now().After(cert.NotAfter) {
		// A watchdog does not recover an expired certificate; the agent provisions a new one.
		return false, errors.New("the watchdog certificate has expired; waiting for the agent to provision a new one")
	}
	transport := gatewaynet.Transport(tlsConf, w.opts.HandshakeTimeout)
	defer transport.CloseIdleConnections()
	dialCtx, cancelDial := context.WithTimeout(ctx, w.opts.HandshakeTimeout)
	conn, resp, err := websocket.Dial(dialCtx, "wss://"+st.Server+connectPath, &websocket.DialOptions{HTTPClient: &http.Client{Transport: transport}})
	cancelDial()
	if err != nil {
		if resp != nil {
			return false, fmt.Errorf("the gateway at %s refused the connection (HTTP %d): %w", st.Server, resp.StatusCode, err)
		}
		return false, fmt.Errorf("cannot connect to the gateway at %s: %w", st.Server, err)
	}
	defer conn.CloseNow()
	conn.SetReadLimit(maxMessageBytes)
	defer func() {
		w.connected.Store(false)
		w.writeHealth(false)
	}()

	sessCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	incoming := make(chan *agentv1.ServerMessage, 16)
	readErr := make(chan error, 1)
	safego.Go(w.logger, "watchdog session reader", func() {
		for {
			typ, data, err := conn.Read(sessCtx)
			if err != nil {
				readErr <- err
				return
			}
			if typ != websocket.MessageBinary {
				continue
			}
			var msg agentv1.ServerMessage
			if proto.Unmarshal(data, &msg) != nil {
				continue
			}
			select {
			case incoming <- &msg:
			case <-sessCtx.Done():
				return
			}
		}
	})

	send := func(msg *agentv1.AgentMessage) error {
		data, err := proto.Marshal(msg)
		if err != nil {
			return fmt.Errorf("%w: %v", errNotEncodable, err)
		}
		if len(data) > maxMessageBytes {
			return fmt.Errorf("%w: %d bytes", errTooLarge, len(data))
		}
		writeCtx, cancel := context.WithTimeout(sessCtx, 30*time.Second)
		defer cancel()
		return conn.Write(writeCtx, websocket.MessageBinary, data)
	}
	heartbeat := func() error {
		w.writeHealth(true)
		return send(&agentv1.AgentMessage{Body: &agentv1.AgentMessage_Heartbeat{
			Heartbeat: &agentv1.Heartbeat{AgentTime: timestamppb.New(w.opts.Now()), Peer: w.peer.Load()},
		}})
	}

	osInfo := inventory.OSInfo(sessCtx)
	if err := send(&agentv1.AgentMessage{Body: &agentv1.AgentMessage_Hello{Hello: &agentv1.Hello{
		AgentVersion: version.Version, Hostname: inventory.Hostname(), Os: osInfo, Component: agentv1.Component_COMPONENT_WATCHDOG,
	}}}); err != nil {
		return false, err
	}

	acked := false
	// jobsSent are the job messages sent on this connection; the rest is sent again after a reconnect until acknowledged.
	jobsSent := map[string]bool{}
	sendJobs := func() error {
		if !acked {
			return nil
		}
		for _, message := range w.jobs.Pending(func(key string) bool { return jobsSent[key] }) {
			if err := send(message.Msg); errors.Is(err, errTooLarge) || errors.Is(err, errNotEncodable) {
				w.logger.Error("a job message cannot be sent; it is left out", "message", message.Key, "error", err)
			} else if err != nil {
				return err
			}
			jobsSent[message.Key] = true
		}
		return nil
	}
	helloTimer := time.NewTimer(w.opts.HandshakeTimeout)
	defer helloTimer.Stop()
	ticker := time.NewTicker(time.Hour)
	ticker.Stop()
	defer ticker.Stop()
	renewal := time.NewTicker(time.Minute)
	defer renewal.Stop()
	var renewalSentAt time.Time
	var nextRenewal time.Time

	for {
		var outbox chan *agentv1.AgentMessage
		if acked {
			outbox = w.outbox
		}
		select {
		case <-ctx.Done():
			_ = conn.Close(websocket.StatusGoingAway, "watchdog stopping")
			return false, nil
		case err := <-readErr:
			return false, fmt.Errorf("connection lost: %w", err)
		case <-helloTimer.C:
			if !acked {
				return false, errors.New("the gateway did not answer Hello in time")
			}
		case msg := <-outbox:
			if err := send(msg); errors.Is(err, errTooLarge) || errors.Is(err, errNotEncodable) {
				w.logger.Error("a message cannot be sent; it is left out", "error", err)
			} else if err != nil {
				return false, err
			}
		case <-w.jobs.Notify():
			if err := sendJobs(); err != nil {
				return false, err
			}
		case <-ticker.C:
			if err := heartbeat(); err != nil {
				return false, err
			}
		case <-renewal.C:
			if !acked || !renewalSentAt.IsZero() && w.opts.Now().Sub(renewalSentAt) < renewalWait || w.opts.Now().Before(nextRenewal) {
				continue
			}
			lifetime := cert.NotAfter.Sub(cert.NotBefore)
			if w.opts.Now().Before(cert.NotBefore.Add(lifetime * 2 / 3)) {
				continue
			}
			csr, err := keystore.CreateCSR(rand.Reader, w.key, inventory.Hostname())
			if err != nil {
				nextRenewal = w.opts.Now().Add(time.Hour)
				continue
			}
			if err := send(&agentv1.AgentMessage{Body: &agentv1.AgentMessage_RenewCertificate{RenewCertificate: &agentv1.RenewCertificateRequest{CsrDer: csr}}}); err != nil {
				return false, err
			}
			renewalSentAt = w.opts.Now()
			w.logger.Info("requested renewal of the watchdog certificate", "expires", cert.NotAfter.UTC().Format(time.RFC3339))
		case msg := <-incoming:
			if w.st.Load().Revoked {
				// Nothing else is followed until the gateway accepted the watchdog again.
				switch msg.GetBody().(type) {
				case *agentv1.ServerMessage_HelloAck:
					if err := w.clearRevoked(); err != nil {
						return false, err
					}
					w.logger.Info("the gateway accepts the watchdog again")
				case *agentv1.ServerMessage_Disconnect, *agentv1.ServerMessage_Uninstall:
				default:
					continue
				}
			}
			switch body := msg.GetBody().(type) {
			case *agentv1.ServerMessage_HelloAck:
				acked = true
				interval := time.Duration(body.HelloAck.GetHeartbeatIntervalSeconds()) * time.Second
				if interval <= 0 {
					interval = defaultHeartbeat
				}
				ticker.Reset(interval)
				w.connected.Store(true)
				w.logger.Info("connected to the gateway", "server", st.Server)
				if err := heartbeat(); err != nil {
					return false, err
				}
				if err := sendJobs(); err != nil {
					return false, err
				}
			case *agentv1.ServerMessage_Job:
				// Only a recovery of the agent runs here; the spool refuses every other job with a completion.
				w.jobs.Accept(body.Job)
			case *agentv1.ServerMessage_JobAck:
				w.jobs.Ack(body.JobAck)
			case *agentv1.ServerMessage_Ping:
				if err := send(&agentv1.AgentMessage{Body: &agentv1.AgentMessage_Pong{Pong: &agentv1.Pong{Nonce: body.Ping.GetNonce()}}}); err != nil {
					return false, err
				}
			case *agentv1.ServerMessage_UpdateOffer:
				w.updater.Offer(body.UpdateOffer.GetManifest(), body.UpdateOffer.GetSignature(), body.UpdateOffer.GetUpdateAllowed(),
					body.UpdateOffer.GetRetryId(), body.UpdateOffer.GetPaused())
			case *agentv1.ServerMessage_RemoteSessionOffer:
				// In the background with the service's context: a session outlives a reconnect of this control connection.
				offer := body.RemoteSessionOffer
				safego.Go(w.logger, "remote session offer", func() { w.remoteSession(ctx, offer) })
			case *agentv1.ServerMessage_RenewCertificate:
				renewalSentAt = time.Time{}
				if w.storeRenewal(body.RenewCertificate) {
					_ = conn.Close(websocket.StatusNormalClosure, "certificate renewed")
					return true, nil
				}
				nextRenewal = w.opts.Now().Add(time.Hour)
			case *agentv1.ServerMessage_Uninstall:
				if err := w.handleUninstall(body.Uninstall, send); err != nil {
					return false, err
				}
			case *agentv1.ServerMessage_Disconnect:
				if body.Disconnect.GetCode() == agentv1.DisconnectCode_DISCONNECT_CODE_REVOKED {
					w.markRevoked(body.Disconnect.GetReason())
					_ = conn.Close(websocket.StatusNormalClosure, "revoked")
					return false, nil
				}
				return false, fmt.Errorf("disconnected by the gateway: %s %s", body.Disconnect.GetCode(), body.Disconnect.GetReason())
			default:
				// A watchdog only handles the messages above; anything else is not meant for it.
			}
		}
	}
}

// handleUninstall removes the agent and the watchdog when the instance deleted this endpoint (0.6.0): the watchdog gets the command
// too, so an endpoint whose agent does not run is cleaned up as well. A command that does not verify changes nothing.
func (w *Watchdog) handleUninstall(signed *agentv1.SignedUninstall, send func(*agentv1.AgentMessage) error) error {
	trust, err := w.trust()
	if err != nil {
		w.logger.Warn("refused an uninstall command", "error", err)
		return nil
	}
	command, err := uninstall.Verify(signed, trust, w.opts.Now())
	if err != nil {
		w.logger.Warn("refused an uninstall command", "error", err)
		return nil
	}
	if w.opts.Uninstall == nil {
		w.logger.Warn("the instance asks to uninstall this endpoint, but this watchdog cannot", "requestedBy", command.GetRequestedBy())
		return nil
	}
	w.logger.Warn("the endpoint was deleted from the instance; removing the agent and the watchdog", "requestedBy", command.GetRequestedBy())
	// Accepted only once it runs, as in the agent.
	if err := w.opts.Uninstall(); err != nil {
		w.logger.Error("could not start removing the agent; remove it with 'fleeto-agent uninstall'", "error", err)
		return nil
	}
	return send(&agentv1.AgentMessage{Body: &agentv1.AgentMessage_UninstallAccepted{
		UninstallAccepted: &agentv1.UninstallAccepted{UninstallId: command.GetUninstallId()},
	}})
}

func (w *Watchdog) storeRenewal(resp *agentv1.RenewCertificateResponse) bool {
	if resp.GetError() != "" {
		w.logger.Warn("the gateway refused the watchdog certificate renewal", "reason", resp.GetError())
		return false
	}
	st := w.st.Load()
	ca, err := st.CACertificate()
	if err != nil {
		return false
	}
	current, err := st.Certificate()
	if err != nil {
		return false
	}
	cert, err := enroll.ValidateAgentCertificate(resp.GetCertificateDer(), ca, w.key, st.EndpointID, w.opts.Now())
	if err != nil || !cert.NotAfter.After(current.NotAfter) {
		w.logger.Warn("the renewed watchdog certificate is invalid; keeping the current one", "error", err)
		return false
	}
	updated, err := w.store.Update(func(s *state.State) error {
		if s.CertificatePEM != st.CertificatePEM {
			return errIdentityReplaced
		}
		s.CertificatePEM = state.EncodeCertificatePEM(cert.Raw)
		s.CertificateRenewedAt = w.opts.Now().UTC()
		return nil
	})
	if err != nil {
		w.logger.Warn("could not store the renewed watchdog certificate", "error", err)
		return false
	}
	w.st.Store(updated)
	w.logger.Info("watchdog certificate renewed", "expires", cert.NotAfter.UTC().Format(time.RFC3339))
	return true
}

// markRevoked records that the certificate of this watchdog was revoked. Issuing a new watchdog certificate revokes the one before, so
// the agent may already have stored the new identity when the gateway says so: that one is never marked (0.9.0). This process stops
// connecting in every case, because it still holds the revoked certificate, and asks again every hour.
func (w *Watchdog) markRevoked(reason string) {
	own := *w.st.Load()
	own.Revoked, own.RevokedReason, own.RevokedAt = true, limits.Text(reason, state.MaxRevokedReasonBytes), w.opts.Now().UTC()
	w.st.Store(&own)
	_, err := w.store.Update(func(s *state.State) error {
		if s.CertificatePEM != own.CertificatePEM {
			return errIdentityReplaced
		}
		s.Revoked, s.RevokedReason, s.RevokedAt = own.Revoked, own.RevokedReason, own.RevokedAt
		return nil
	})
	switch {
	case errors.Is(err, errIdentityReplaced):
		w.logger.Info("the revoked watchdog certificate was already replaced by the agent")
	case err != nil:
		w.logger.Error("could not record the revocation", "error", err)
	}
}

// clearRevoked forgets the revocation of the certificate this watchdog connected with.
func (w *Watchdog) clearRevoked() error {
	own := *w.st.Load()
	own.Revoked, own.RevokedReason, own.RevokedAt = false, "", time.Time{}
	if _, err := w.store.Update(func(s *state.State) error {
		if s.CertificatePEM != own.CertificatePEM {
			return errIdentityReplaced
		}
		s.Revoked, s.RevokedReason, s.RevokedAt = false, "", time.Time{}
		return nil
	}); err != nil {
		return fmt.Errorf("store that the watchdog is accepted again: %w", err)
	}
	w.st.Store(&own)
	return nil
}

// waitForNewIdentity waits until the stored identity is another one than this watchdog runs with, and reports false when the time is up or
// ctx ends first. The agent restarts the watchdog after it stored a new identity; this covers a restart that failed, so it has to see the new
// identity twice.
func (w *Watchdog) waitForNewIdentity(ctx context.Context, limit time.Duration) bool {
	timeout := time.NewTimer(limit)
	defer timeout.Stop()
	ticker := time.NewTicker(w.opts.IdentityCheckInterval)
	defer ticker.Stop()
	seen := false
	for {
		select {
		case <-ctx.Done():
			return false
		case <-timeout.C:
			return false
		case <-ticker.C:
		}
		st, err := w.store.Load()
		replaced := err == nil && !st.Revoked && st.CertificatePEM != w.st.Load().CertificatePEM
		if replaced && seen {
			return true
		}
		seen = replaced
	}
}

func (w *Watchdog) releaseClient() (*http.Client, string, error) {
	st := w.st.Load()
	tlsConf, _, err := w.tlsConfig(st)
	if err != nil {
		return nil, "", err
	}
	return &http.Client{
		Transport: &http.Transport{Proxy: nil, TLSClientConfig: tlsConf, TLSHandshakeTimeout: w.opts.HandshakeTimeout},
		Timeout:   15 * time.Minute,
		CheckRedirect: func(*http.Request, []*http.Request) error {
			return errors.New("the gateway answered with a redirect, which downloads do not follow")
		},
	}, st.Server, nil
}

func (w *Watchdog) reportUpdate(s update.Status) {
	select {
	case w.outbox <- &agentv1.AgentMessage{Body: &agentv1.AgentMessage_UpdateStatus{UpdateStatus: s.Message()}}:
	default:
	}
}

func (w *Watchdog) writeHealth(connected bool) {
	now := w.opts.Now().UTC()
	h := update.Health{Component: release.ComponentWatchdog, Version: version.Version, PID: os.Getpid(), Connected: connected, UpdatedAt: now}
	if connected {
		if previous, err := update.ReadHealth(w.store.Dir()); err == nil && previous.Connected && previous.PID == os.Getpid() {
			h.ConnectedAt = previous.ConnectedAt
		} else {
			h.ConnectedAt = now
		}
	}
	_ = update.WriteHealth(w.store.Dir(), w.store.Access(), h)
}
