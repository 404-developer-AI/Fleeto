package agent

import (
	"context"
	"errors"
	"fmt"
	"time"

	"github.com/coder/websocket"

	"github.com/404-developer-AI/Fleeto/agent/internal/keystore"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
	"github.com/404-developer-AI/Fleeto/agent/internal/safego"
	"github.com/404-developer-AI/Fleeto/agent/internal/signedconfig"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
)

// WaitUntilAccepted keeps an agent that was told it is revoked idle, and asks the gateway again every opts.RevokedRetry. The word of the
// gateway is not signed, so it stops the work but never for good: a certificate that is really revoked is refused every time, and
// one that is not is accepted again. It runs nothing meanwhile: no checks, no jobs, no scans, no remote sessions; only a verified uninstall
// command is followed.
//
// It returns nil when the agent may start (also after it was enrolled again), and the error of ctx when that ends first.
func WaitUntilAccepted(ctx context.Context, opts Options) error {
	opts.setDefaults()
	minimum := time.Duration(0)
	for {
		st, err := opts.Store.Load()
		if err != nil {
			return err
		}
		if !st.Revoked {
			return nil
		}
		wait := st.RevokedWait(opts.Now(), opts.RevokedRetry, minimum)
		// After an attempt the whole interval passes again, whatever the clock says.
		minimum = opts.RevokedRetry
		opts.Logger.Error("the gateway says this agent is revoked; it does no work and asks again later. When the endpoint was revoked in Fleeto, "+
			"uninstall the agent or run the install command from Enroll again", "revokedAt", st.RevokedAt.UTC().Format(time.RFC3339),
			"nextAttemptIn", wait.Round(time.Second).String())
		select {
		case <-ctx.Done():
			return ctx.Err()
		case <-time.After(wait):
		}
		err = safego.Call(opts.Logger, "revoked agent", func() error { return askAgain(ctx, opts) })
		if ctx.Err() != nil {
			return ctx.Err()
		}
		if err != nil {
			opts.Logger.Warn("the gateway did not accept the agent", "error", err)
		}
	}
}

// askAgain opens one session that does no work, and clears the revocation when the gateway accepts it.
func askAgain(ctx context.Context, opts Options) error {
	st, err := opts.Store.Load()
	if err != nil {
		return err
	}
	if !st.Revoked {
		return nil
	}
	key, err := keystore.Open(opts.Store.Dir(), st.Key)
	if err != nil {
		return fmt.Errorf("open the identity key: %w", err)
	}
	defer key.Close()
	signingKey, err := st.SigningKey()
	if err != nil {
		return err
	}
	a := &Agent{opts: opts, logger: opts.Logger, store: opts.Store, key: key, st: st, trust: signedconfig.Trust{
		SigningKey: signingKey, KeyID: st.SigningKeyID, InstanceID: st.InstanceID, EndpointID: st.EndpointID,
		Since: st.SignedSince, MinimumConfigVersion: st.MinimumConfigVersion,
	}}
	a.loadAppliedConfig()

	conn, outcome, err := a.dial(ctx)
	if conn == nil && outcome == outcomeRenewed {
		// The certificate expired meanwhile and was recovered, which the instance refuses for a revoked one: connect with the new one.
		conn, _, err = a.dial(ctx)
	}
	if conn == nil {
		if err == nil {
			err = errors.New("no connection")
		}
		return err
	}
	defer conn.CloseNow()
	sessCtx, cancel := context.WithTimeout(ctx, opts.HandshakeTimeout)
	defer cancel()
	s := a.newSession(sessCtx, conn)
	safego.Go(a.logger, "revoked session reader", s.readLoop)
	if err := s.sendHello(); err != nil {
		return err
	}
	for {
		select {
		case <-sessCtx.Done():
			return errors.New("the gateway did not answer Hello in time")
		case err := <-s.readErr:
			return fmt.Errorf("connection lost: %w", err)
		case msg := <-s.incoming:
			switch body := msg.GetBody().(type) {
			case *agentv1.ServerMessage_HelloAck:
				if id := body.HelloAck.GetEndpointId(); id != "" && id != st.EndpointID {
					return errors.New("the gateway answered for another endpoint")
				}
				if err := a.clearRevoked(); err != nil {
					return err
				}
				_ = conn.Close(websocket.StatusNormalClosure, "accepted again")
				a.logger.Info("the gateway accepts this agent again; starting")
				return nil
			case *agentv1.ServerMessage_Disconnect:
				_, _, err := s.handleDisconnect(body.Disconnect)
				if err == nil {
					err = ErrRevoked
				}
				return err
			case *agentv1.ServerMessage_Uninstall:
				if err := s.handleUninstall(body.Uninstall); err != nil {
					return err
				}
			default:
				// Nothing else is followed until the gateway accepted the agent.
			}
		}
	}
}

// clearRevoked forgets the revocation of the certificate this agent connected with.
func (a *Agent) clearRevoked() error {
	own := a.State().CertificatePEM
	st, err := a.store.Update(func(st *state.State) error {
		if st.CertificatePEM != own {
			return errors.New("the identity of the agent changed meanwhile")
		}
		st.Revoked, st.RevokedReason, st.RevokedAt = false, "", time.Time{}
		return nil
	})
	if err != nil {
		return fmt.Errorf("store that the agent is accepted again: %w", err)
	}
	a.mu.Lock()
	a.st = st
	a.mu.Unlock()
	return nil
}
