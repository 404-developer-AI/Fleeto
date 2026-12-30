package checks

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/asn1"
	"encoding/pem"
	"fmt"
	"log/slog"
	"math/big"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
	"unicode/utf8"

	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

func certificateFolder(ctx context.Context, dir string) []Measurement {
	return SystemCollector{}.Collect(ctx, &agentv1.CheckSpec{Type: agentv1.CheckType_CHECK_TYPE_CERTIFICATE_EXPIRY,
		Parameters: map[string]string{"location": "path", "path": dir}})
}

// longNameCertificate has a common name of size bytes in the old Latin-1 encoding, which doubles as UTF-8.
func longNameCertificate(t *testing.T, size int) []byte {
	t.Helper()
	key, _ := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	name := make([]byte, size)
	for i := range name {
		name[i] = 0xE9
	}
	raw, err := asn1.Marshal(pkix.RDNSequence{{{Type: asn1.ObjectIdentifier{2, 5, 4, 3}, Value: asn1.RawValue{Tag: asn1.TagT61String, Bytes: name}}}})
	if err != nil {
		t.Fatal(err)
	}
	template := &x509.Certificate{SerialNumber: big.NewInt(1), RawSubject: raw, NotBefore: time.Now().Add(-time.Hour), NotAfter: time.Now().Add(240 * time.Hour)}
	der, err := x509.CreateCertificate(rand.Reader, template, template, &key.PublicKey, key)
	if err != nil {
		t.Fatal(err)
	}
	return der
}

func TestALongCertificateNameGivesASmallResult(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(filepath.Join(dir, "long.der"), longNameCertificate(t, 200_000), 0o600); err != nil {
		t.Fatal(err)
	}
	got := certificateFolder(context.Background(), dir)
	if len(got) != 1 || got[0].Error != "" || got[0].Value < 9 {
		t.Fatalf("the certificate must still be measured: %d results", len(got))
	}
	if len(got[0].Target) > 1100 || len(got[0].Detail) > 1100 || !strings.HasSuffix(got[0].Target, ")") {
		t.Fatalf("target of %d bytes, detail of %d bytes", len(got[0].Target), len(got[0].Detail))
	}
}

func TestACertificateFolderWithTooManyFilesIsRefusedAsAWhole(t *testing.T) {
	dir := t.TempDir()
	for i := range maxCertificateFiles + 1 {
		if err := os.WriteFile(filepath.Join(dir, fmt.Sprintf("%05d.pem", i)), nil, 0o600); err != nil {
			t.Fatal(err)
		}
	}
	if got := certificateFolder(context.Background(), dir); len(got) != 1 || !strings.Contains(got[0].Error, "more than 2000 certificate files") {
		t.Fatalf("got %+v", got)
	}
}

func TestACertificateFolderIsReadUpToATotalSize(t *testing.T) {
	dir := t.TempDir()
	content := append(pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: certificate(t, "web.example", time.Now().Add(240*time.Hour))}),
		make([]byte, maxCertificateFileBytes)...)
	first := filepath.Join(dir, "00.pem")
	if err := os.WriteFile(first, content, 0o600); err != nil {
		t.Fatal(err)
	}
	// Links to one file: many entries without the disk space.
	for i := 1; i <= maxCertificateBytes/maxCertificateFileBytes; i++ {
		if err := os.Link(first, filepath.Join(dir, fmt.Sprintf("%02d.pem", i))); err != nil {
			t.Skipf("no hard links here: %v", err)
		}
	}
	if got := certificateFolder(context.Background(), dir); len(got) != 1 || !strings.Contains(got[0].Error, "larger than 64 MB") {
		t.Fatalf("got %+v", got)
	}
}

func TestACertificateReadThatHangsDoesNotHoldTheCheck(t *testing.T) {
	dir := t.TempDir()
	certificateReads.Store(dir, true)
	defer certificateReads.Delete(dir)
	if got := certificateFolder(context.Background(), dir); len(got) != 1 || !strings.Contains(got[0].Error, "earlier run") {
		t.Fatalf("a second read must not start next to one that hangs: %+v", got)
	}
}

type fixedCollector []Measurement

func (c fixedCollector) Collect(context.Context, *agentv1.CheckSpec) []Measurement { return c }

func TestTextOfAResultIsAlwaysValidAndBounded(t *testing.T) {
	bad := "a\xff" + strings.Repeat("é", 1<<20)
	rec := &sinkRecorder{}
	s := NewScheduler(fixedCollector{{Target: bad, Detail: bad, Error: bad}, {Target: "C:", Detail: "12 GB free"}}, rec.sink, slog.New(slog.DiscardHandler))
	defer s.Stop()
	s.runOnce(context.Background(), &runner{spec: &agentv1.CheckSpec{Id: "c"}})
	if len(rec.results) != 2 {
		t.Fatalf("results = %d", len(rec.results))
	}
	for _, r := range rec.results {
		data, err := proto.Marshal(r)
		if err != nil || len(data) > 16*1024 {
			t.Fatalf("a result must always be possible to encode and small: %d bytes, %v", len(data), err)
		}
	}
	if r := rec.results[1]; r.GetTarget() != "C:" || r.GetDetail() != "12 GB free" {
		t.Fatalf("ordinary text must not change: %v", r)
	}
	if !utf8.ValidString(rec.results[0].GetTarget()) {
		t.Fatal("not valid UTF-8")
	}
}

func TestACertificateFolderIsGivenUpAfterItsTime(t *testing.T) {
	ctx, cancel := context.WithDeadline(context.Background(), time.Now().Add(-time.Second))
	defer cancel()
	if got := certificateFolder(ctx, t.TempDir()); len(got) != 1 || !strings.Contains(got[0].Error, "within 30 seconds") {
		t.Fatalf("got %+v", got)
	}
}
