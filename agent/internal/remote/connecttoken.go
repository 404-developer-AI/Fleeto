package remote

import (
	"bytes"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"strings"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

// ConnectToken is a session token as Fleeto Connect verified it (0.9.1): what it says about the endpoint comes from fleeto-signer, not from
// web, which only passes it on.
type ConnectToken struct {
	*agentv1.RemoteSessionToken
	// Fingerprints are the lowercase hex SHA-256 of the certificate keys the endpoint may sign its session key with.
	Fingerprints []string
}

// VerifyConnectToken checks a session token on the technician's PC: signed with the instance signing key Fleeto Connect pinned, for this
// participant and for the ephemeral key Fleeto Connect made a moment ago, and of a web interface served by the agent. That key makes the
// token fresh, so the clock of the PC does not matter; the gateway and the endpoint check the validity.
func VerifyConnectToken(payload, signature []byte, signingKey ed25519.PublicKey, participantID string, browserPublicKey []byte) (*ConnectToken, error) {
	if len(payload) == 0 || len(payload) > MaxTokenBytes || len(signature) != ed25519.SignatureSize || len(signingKey) != ed25519.PublicKeySize {
		return nil, errors.New("the session token cannot be read")
	}
	message := make([]byte, 0, len(TokenContext)+1+len(payload))
	message = append(message, TokenContext...)
	message = append(message, 0)
	message = append(message, payload...)
	if !ed25519.Verify(signingKey, message, signature) {
		return nil, errors.New("the session token is not signed with the signing key of the instance")
	}
	var token agentv1.RemoteSessionToken
	if err := (proto.UnmarshalOptions{DiscardUnknown: true}).Unmarshal(payload, &token); err != nil {
		return nil, fmt.Errorf("the session token cannot be parsed: %w", err)
	}
	if !strings.EqualFold(token.GetParticipantId(), participantID) || !bytes.Equal(token.GetBrowserPublicKey(), browserPublicKey) {
		return nil, errors.New("the session token is not for this session")
	}
	if !ValidID(token.GetInstanceId()) || !ValidID(token.GetEndpointId()) || !ValidID(token.GetTechnicianId()) {
		return nil, errors.New("the session token names no valid instance, endpoint or user")
	}
	if WebInterface(token.GetKind()) == "" || token.GetComponent() != agentv1.Component_COMPONENT_AGENT {
		return nil, errors.New("the session token is not for a web interface this Fleeto Connect knows")
	}
	verified := &ConnectToken{RemoteSessionToken: &token}
	for _, fingerprint := range token.GetCertificateKeyFingerprints() {
		if len(fingerprint) != sha256.Size {
			return nil, errors.New("the session token names an invalid key of the endpoint")
		}
		verified.Fingerprints = append(verified.Fingerprints, hex.EncodeToString(fingerprint))
	}
	if len(verified.Fingerprints) == 0 {
		return nil, errors.New("the session token names no key of the endpoint")
	}
	return verified, nil
}
