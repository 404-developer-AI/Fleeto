package enroll

import (
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"fmt"
	"strings"

	"google.golang.org/protobuf/proto"
	"google.golang.org/protobuf/types/known/timestamppb"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

const (
	// tokenKeyContext separates the key of a token from every other use of its secret; the server derives the same key (EnrollmentTokens).
	tokenKeyContext = "fleeto-enrollment-key-v1"
	// requestContext must equal SignatureContexts.EnrollRequest on the server.
	requestContext = "fleeto-enroll-request-v1"
	// EnrollmentContext must equal SignatureContexts.Enrollment on the server.
	EnrollmentContext = "fleeto-enrollment-v1"
	tokenSecretBytes  = 32
)

var errTokenShape = errors.New("--token is not a complete enrollment token; copy the install command from the site page again")

// tokenKey reads a token of the second format, fet2_<id>_<secret>, and derives the key its holder signs with.
func tokenKey(token string) (id string, key ed25519.PrivateKey, err error) {
	parts := strings.SplitN(token, "_", 3)
	if len(parts) != 3 || parts[0]+"_" != TokenPrefix {
		return "", nil, errTokenShape
	}
	if raw, err := hex.DecodeString(parts[1]); err != nil || len(raw) != 16 {
		return "", nil, errTokenShape
	}
	secret, err := base64.RawURLEncoding.Strict().DecodeString(parts[2])
	if err != nil || len(secret) != tokenSecretBytes {
		return "", nil, errTokenShape
	}
	seed := sha256.Sum256(join(tokenKeyContext, secret))
	return parts[1], ed25519.NewKeyFromSeed(seed[:]), nil
}

// buildRequest builds what is sent to the gateway. With a token of the second format that is the signed request and the id of the token,
// never the token: the gateway can neither use the token nor put another key in the request. A token of the first format is sent as it is.
func buildRequest(req Request, csr []byte) (*agentv1.EnrollRequest, error) {
	if !strings.HasPrefix(req.Token, TokenPrefix) {
		return &agentv1.EnrollRequest{Token: req.Token, CsrDer: csr, Hostname: req.Hostname, Os: req.OS, AgentVersion: req.AgentVersion}, nil
	}
	id, key, err := tokenKey(req.Token)
	if err != nil {
		return nil, err
	}
	payload, err := proto.Marshal(&agentv1.EnrollSignedRequest{
		TokenId: id, CsrDer: csr, Hostname: req.Hostname, Os: req.OS, AgentVersion: req.AgentVersion,
	})
	if err != nil {
		return nil, fmt.Errorf("encode enrollment request: %w", err)
	}
	return &agentv1.EnrollRequest{SignedRequest: payload, TokenSignature: ed25519.Sign(key, join(requestContext, payload))}, nil
}

// join is context || 0x00 || data.
func join(context string, data []byte) []byte {
	return append(append([]byte(context), 0), data...)
}

// EnrollmentMessage is what the instance CA signs for an enrollment: context || 0x00 || instance id || 0x00 || endpoint id || 0x00 ||
// SHA-256 of the agent certificate || seconds || nanoseconds || configuration version, the numbers as 8 bytes big-endian.
func EnrollmentMessage(instanceID, endpointID string, certificateDER []byte, enrolledAt *timestamppb.Timestamp, minimumConfigVersion uint64) []byte {
	msg := []byte(EnrollmentContext + "\x00" + instanceID + "\x00" + endpointID + "\x00")
	certificate := sha256.Sum256(certificateDER)
	msg = append(msg, certificate[:]...)
	msg = binary.BigEndian.AppendUint64(msg, uint64(enrolledAt.GetSeconds()))
	msg = binary.BigEndian.AppendUint64(msg, uint64(enrolledAt.GetNanos()))
	return binary.BigEndian.AppendUint64(msg, minimumConfigVersion)
}
