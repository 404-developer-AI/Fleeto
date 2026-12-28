package keystore

import (
	"crypto/ecdsa"
	"crypto/rand"
	"crypto/sha256"
	"crypto/x509"
	"os"
	"path/filepath"
	"testing"

	"github.com/404-developer-AI/Fleeto/agent/internal/platform"
	"github.com/404-developer-AI/Fleeto/agent/internal/state"
)

func exerciseKey(t *testing.T, key Key) {
	t.Helper()
	digest := sha256.Sum256([]byte("fleeto"))
	sig, err := key.Sign(rand.Reader, digest[:], nil)
	if err != nil {
		t.Fatalf("sign: %v", err)
	}
	if !ecdsa.VerifyASN1(key.Public().(*ecdsa.PublicKey), digest[:], sig) {
		t.Fatal("signature does not verify")
	}
	csr, err := CreateCSR(rand.Reader, key, "host1")
	if err != nil {
		t.Fatal(err)
	}
	parsed, err := x509.ParseCertificateRequest(csr)
	if err != nil {
		t.Fatal(err)
	}
	if err := parsed.CheckSignature(); err != nil {
		t.Fatalf("CSR signature: %v", err)
	}
}

func TestFileKeyCreateOpenSignDelete(t *testing.T) {
	dir := t.TempDir()
	key, ref, err := Create(dir, state.KeyRef{Kind: KindFile}, platform.AccessCurrentUser)
	if err != nil {
		t.Fatal(err)
	}
	exerciseKey(t, key)
	if _, _, err := Create(dir, ref, platform.AccessCurrentUser); err == nil {
		t.Fatal("creating over an existing key file must fail")
	}
	reopened, err := Open(dir, ref)
	if err != nil {
		t.Fatal(err)
	}
	if !reopened.Public().(*ecdsa.PublicKey).Equal(key.Public()) {
		t.Fatal("reopened key differs")
	}
	if err := Delete(dir, ref); err != nil {
		t.Fatal(err)
	}
	if _, err := Open(dir, ref); err == nil {
		t.Fatal("open after delete must fail")
	}
}

// The file name comes from a state file. One with path components would make Delete remove a file elsewhere with the rights of the caller.
func TestAKeyFileOutsideTheStateDirectoryIsRefused(t *testing.T) {
	root := t.TempDir()
	dir := filepath.Join(root, "state")
	if err := os.MkdirAll(dir, 0o700); err != nil {
		t.Fatal(err)
	}
	other := filepath.Join(root, "other.txt")
	if err := os.WriteFile(other, []byte("kept"), 0o600); err != nil {
		t.Fatal(err)
	}
	for _, kind := range []string{KindFile, KindTPM} {
		for _, name := range []string{"../other.txt", `..\other.txt`, other, "..", ".", "sub/key"} {
			ref := state.KeyRef{Kind: kind, File: name}
			if err := Delete(dir, ref); err == nil {
				t.Errorf("%s: Delete accepted %q", kind, name)
			}
			if _, err := Open(dir, ref); err == nil {
				t.Errorf("%s: Open accepted %q", kind, name)
			}
			if _, _, err := Create(dir, ref, platform.AccessCurrentUser); err == nil {
				t.Errorf("%s: Create accepted %q", kind, name)
			}
		}
	}
	if _, err := os.Stat(other); err != nil {
		t.Fatalf("a file outside the state directory was touched: %v", err)
	}
}
