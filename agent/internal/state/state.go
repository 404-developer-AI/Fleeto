// Package state persists the enrollment state of the agent as JSON in the state directory.
//
// The state holds no secrets: the private key lives in the key store, and the enrollment token is never stored.
// Everything in it is public material (certificates, public keys, identifiers) plus the last verified configuration.
package state

import (
	"bytes"
	"crypto/ed25519"
	"crypto/x509"
	"encoding/base64"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"math/rand/v2"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
)

// FileName is the name of the state file inside the state directory.
const FileName = "state.json"

// ErrNotEnrolled is returned when no state file exists.
var ErrNotEnrolled = errors.New("the agent is not enrolled")

// KeyRef says where the identity key lives. It never contains key material.
type KeyRef struct {
	// Kind is "file" or "cng".
	Kind string `json:"kind"`
	// Provider is the CNG key storage provider, e.g. "Microsoft Platform Crypto Provider".
	Provider string `json:"provider,omitempty"`
	// Name is the CNG key name.
	Name string `json:"name,omitempty"`
	// Machine is true for a CNG machine key.
	Machine bool `json:"machine,omitempty"`
	// File is the key file name relative to the state directory.
	File string `json:"file,omitempty"`
}

// MaxRevokedReasonBytes bounds the reason the gateway gives for a revocation, which is stored.
const MaxRevokedReasonBytes = 500

// RevokedRetry is how long a service that was told it is revoked waits before it asks the gateway again.
const RevokedRetry = time.Hour

// RevokedWait is how long to wait before the gateway is asked again: interval after the revocation, and at least minimum. A part of up
// to a sixth is added by chance, so many endpoints do not ask at the same moment.
func (s *State) RevokedWait(now time.Time, interval, minimum time.Duration) time.Duration {
	wait := min(max(s.RevokedAt.Add(interval).Sub(now), minimum), interval)
	return wait + rand.N(interval/6+1)
}

// State is the persisted enrollment state.
type State struct {
	Server           string    `json:"server"`
	EndpointID       string    `json:"endpointId"`
	InstanceID       string    `json:"instanceId"`
	CACertificatePEM string    `json:"caCertificatePem"`
	SigningPublicKey string    `json:"instanceSigningPublicKey"`
	SigningKeyID     string    `json:"instanceSigningKeyId"`
	CertificatePEM   string    `json:"certificatePem"`
	Key              KeyRef    `json:"key"`
	EnrolledAt       time.Time `json:"enrolledAt"`
	// SignedSince and MinimumConfigVersion say from when signed work counts for this enrollment: a job issued earlier or a configuration
	// with a lower version belongs to an earlier enrollment of the endpoint. Empty for an agent that enrolled before they existed.
	SignedSince          time.Time `json:"signedSince,omitzero"`
	MinimumConfigVersion uint64    `json:"minimumConfigVersion,omitempty"`
	AppliedConfig        []byte    `json:"appliedConfig,omitempty"`
	AppliedConfigVersion uint64    `json:"appliedConfigVersion"`
	InventoryHash        string    `json:"inventoryHash,omitempty"`
	// Revoked is what the gateway last said, not a fact: the message is not signed, so the services keep asking.
	Revoked              bool      `json:"revoked,omitempty"`
	RevokedReason        string    `json:"revokedReason,omitempty"`
	RevokedAt            time.Time `json:"revokedAt,omitzero"`
	CertificateRenewedAt time.Time `json:"certificateRenewedAt,omitzero"`
	// StorageScanStartedAt is the start of the last storage scan (0.6.0), so a restart does not scan again.
	StorageScanStartedAt time.Time `json:"storageScanStartedAt,omitzero"`
	// PatchScanStartedAt is the start of the last patch scan (0.9.0), so a restart does not scan again.
	PatchScanStartedAt time.Time `json:"patchScanStartedAt,omitzero"`
	// PatchScanUnfinished is set while a patch scan runs (0.9.0), so the next start knows that it was interrupted; PatchScanRepeat says
	// that scan already was the repeat of an interrupted one.
	PatchScanUnfinished bool `json:"patchScanUnfinished,omitempty"`
	PatchScanRepeat     bool `json:"patchScanRepeat,omitempty"`
	// PatchScanHardStops counts the patch scans in a row that were stopped at their time limit (0.9.0).
	PatchScanHardStops int `json:"patchScanHardStops,omitempty"`
}

// Certificate parses the agent certificate.
func (s *State) Certificate() (*x509.Certificate, error) {
	return parsePEMCertificate(s.CertificatePEM, "agent certificate")
}

// IssuedCertificate parses the agent certificate and checks that the pinned instance CA issued it for this endpoint and instance.
// Validity in time is not checked, so an expired certificate can still be recovered. Whoever could write a state file without the CA
// key cannot make it load: it needs a certificate of this instance for a key it holds (security audit of 0.9.0).
func (s *State) IssuedCertificate() (*x509.Certificate, error) {
	cert, err := s.Certificate()
	if err != nil {
		return nil, err
	}
	ca, err := s.CACertificate()
	if err != nil {
		return nil, err
	}
	if !bytes.Equal(cert.RawIssuer, ca.RawSubject) || cert.CheckSignatureFrom(ca) != nil {
		return nil, errors.New("the stored agent certificate is not issued by the pinned instance CA: enroll the agent again")
	}
	// The signer names the endpoint in the subject and in a URI urn:<product>:endpoint:<id>, the instance in urn:<product>:instance:<id>
	// (the product name changed once, so certificates from before the rename carry another).
	endpoint := strings.EqualFold(cert.Subject.CommonName, s.EndpointID)
	for _, uri := range cert.URIs {
		parts := strings.Split(uri.Opaque, ":")
		if !strings.EqualFold(uri.Scheme, "urn") || len(parts) != 3 {
			continue
		}
		switch strings.ToLower(parts[1]) {
		case "endpoint":
			endpoint = endpoint || strings.EqualFold(parts[2], s.EndpointID)
		case "instance":
			if s.InstanceID != "" && !strings.EqualFold(parts[2], s.InstanceID) {
				return nil, errors.New("the stored agent certificate is issued for another instance: enroll the agent again")
			}
		}
	}
	if !endpoint {
		return nil, errors.New("the stored agent certificate is issued for another endpoint: enroll the agent again")
	}
	return cert, nil
}

// CACertificate parses the pinned instance CA certificate.
func (s *State) CACertificate() (*x509.Certificate, error) {
	return parsePEMCertificate(s.CACertificatePEM, "instance CA certificate")
}

// SigningKey decodes the pinned instance signing public key.
func (s *State) SigningKey() (ed25519.PublicKey, error) {
	raw, err := base64.StdEncoding.DecodeString(s.SigningPublicKey)
	if err != nil || len(raw) != ed25519.PublicKeySize {
		return nil, errors.New("the stored instance signing public key is invalid")
	}
	return ed25519.PublicKey(raw), nil
}

// EncodeCertificatePEM returns DER as a PEM certificate block.
func EncodeCertificatePEM(der []byte) string {
	return string(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}))
}

func parsePEMCertificate(value, what string) (*x509.Certificate, error) {
	block, _ := pem.Decode([]byte(value))
	if block == nil || block.Type != "CERTIFICATE" {
		return nil, fmt.Errorf("the stored %s is missing or not PEM", what)
	}
	cert, err := x509.ParseCertificate(block.Bytes)
	if err != nil {
		return nil, fmt.Errorf("the stored %s cannot be parsed: %w", what, err)
	}
	return cert, nil
}

// Store reads and writes the state file. Updates are serialized.
type Store struct {
	dir    string
	access platform.Access
	mu     sync.Mutex
}

// NewStore returns a store for dir. The directory must exist.
func NewStore(dir string, access platform.Access) *Store {
	return &Store{dir: dir, access: access}
}

// Dir returns the state directory.
func (s *Store) Dir() string { return s.dir }

// Access returns who may read the state directory.
func (s *Store) Access() platform.Access { return s.access }

// Path returns the path of the state file.
func (s *Store) Path() string { return filepath.Join(s.dir, FileName) }

// Load reads the state. It returns ErrNotEnrolled when there is no state file.
func (s *Store) Load() (*State, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.load()
}

func (s *Store) load() (*State, error) {
	data, err := os.ReadFile(s.Path())
	if errors.Is(err, os.ErrNotExist) {
		return nil, ErrNotEnrolled
	}
	if err != nil {
		return nil, fmt.Errorf("read state file %s: %w", s.Path(), err)
	}
	var st State
	if err := json.Unmarshal(data, &st); err != nil {
		return nil, fmt.Errorf("state file %s is damaged: %w", s.Path(), err)
	}
	if st.EndpointID == "" || st.Server == "" {
		return nil, fmt.Errorf("state file %s is incomplete", s.Path())
	}
	return &st, nil
}

// Save writes the state atomically.
func (s *Store) Save(st *State) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.save(st)
}

func (s *Store) save(st *State) error {
	data, err := json.MarshalIndent(st, "", "  ")
	if err != nil {
		return fmt.Errorf("encode state: %w", err)
	}
	return platform.WriteFileAtomic(s.Path(), data, s.access)
}

// Update loads the state, applies fn and saves the result in one serialized step.
func (s *Store) Update(fn func(*State) error) (*State, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	st, err := s.load()
	if err != nil {
		return nil, err
	}
	if err := fn(st); err != nil {
		return nil, err
	}
	if err := s.save(st); err != nil {
		return nil, err
	}
	return st, nil
}

// Delete removes the state file.
func (s *Store) Delete() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	err := os.Remove(s.Path())
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	return err
}
