package checks

import (
	"context"
	"crypto/sha1" // #nosec G505 -- the thumbprint only identifies a certificate for people, as Windows shows it.
	"crypto/sha256"
	"crypto/x509"
	"encoding/hex"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strings"
	"sync"
	"time"

	"github.com/404-developer-AI/Fleeto/agent/internal/limits"
)

const (
	// maxCertificates bounds the results of one certificate check.
	maxCertificates = 100
	// maxCertificateName is the longest name of a certificate in a result, in bytes; the server keeps less.
	maxCertificateName = 1000
	// A folder can be writable for an account that the agent must not trust, so what one check reads is bounded.
	maxCertificateFiles     = 2000
	maxCertificateFileBytes = 4 << 20
	maxCertificateBytes     = 64 << 20
	maxCertificateRead      = 30 * time.Second
)

var errNotRegular = errors.New("not a regular file")

var storePattern = regexp.MustCompile(`^LocalMachine\\[A-Za-z0-9 _\-]{1,64}$`)

func certificateCheck(ctx context.Context, params map[string]string, now time.Time) []Measurement {
	subject := strings.TrimSpace(params["subject"])
	if hasControlChars(subject) || len(subject) > 200 {
		return []Measurement{{Error: "the certificate check has an invalid subject parameter"}}
	}
	found := newCertificateSet(subject)
	var err error
	switch params["location"] {
	case "path":
		path := strings.TrimSpace(params["path"])
		if !absolutePath(path) {
			return []Measurement{{Error: "the certificate check needs a full path on this endpoint; network paths are not opened"}}
		}
		err = certificatesFromPath(ctx, path, found)
	case "store", "":
		store := strings.TrimSpace(params["store"])
		if store == "" {
			store = `LocalMachine\My`
		}
		if !storePattern.MatchString(store) {
			return []Measurement{{Error: `the certificate check needs a store such as LocalMachine\My`}}
		}
		err = certificatesFromStore(strings.TrimPrefix(store, `LocalMachine\`), found)
	default:
		return []Measurement{{Error: fmt.Sprintf("the certificate check has an unknown location %q", params["location"])}}
	}
	if err != nil {
		return []Measurement{{Error: err.Error()}}
	}
	selected := found.selected()
	if len(selected) == 0 {
		return []Measurement{{Error: "no certificates found" + subjectSuffix(subject)}}
	}
	out := make([]Measurement, 0, len(selected))
	for _, cert := range selected {
		days := cert.notAfter.Sub(now).Hours() / 24
		out = append(out, Measurement{
			Target: cert.name,
			Value:  round(days, 1),
			Detail: fmt.Sprintf("Expires %s, issued by %s", cert.notAfter.UTC().Format("2006-01-02"), cert.issuer),
		})
	}
	return out
}

func subjectSuffix(subject string) string {
	if subject == "" {
		return ""
	}
	return fmt.Sprintf(" with %q in the subject", subject)
}

// foundCertificate is what a result needs from a certificate. The certificate itself is not kept: a folder can hold very many.
type foundCertificate struct {
	name     string
	issuer   string
	notAfter time.Time
}

// certificateSet collects certificates. It filters on the subject and leaves out a certificate that was replaced by a newer one with
// the same subject (an auto-renewed certificate often stays in the store).
type certificateSet struct {
	subject string
	latest  map[[sha256.Size]byte]foundCertificate
}

func newCertificateSet(subject string) *certificateSet {
	return &certificateSet{subject: strings.ToLower(subject), latest: map[[sha256.Size]byte]foundCertificate{}}
}

func (s *certificateSet) add(cert *x509.Certificate) {
	if cert == nil {
		return
	}
	subject := cert.Subject.String()
	if s.subject != "" && !strings.Contains(strings.ToLower(subject), s.subject) {
		return
	}
	key := sha256.Sum256([]byte(subject))
	if current, ok := s.latest[key]; ok && !cert.NotAfter.After(current.notAfter) {
		return
	}
	s.latest[key] = foundCertificate{
		name:     CertificateName(cert),
		issuer:   displayName(cert.Issuer.CommonName, cert.Issuer.String()),
		notAfter: cert.NotAfter,
	}
}

// selected returns the certificates sorted by expiry, at most maxCertificates.
func (s *certificateSet) selected() []foundCertificate {
	out := make([]foundCertificate, 0, len(s.latest))
	for _, cert := range s.latest {
		out = append(out, cert)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].notAfter.Before(out[j].notAfter) })
	if len(out) > maxCertificates {
		out = out[:maxCertificates]
	}
	return out
}

// CertificateName is the target of a certificate result: its common name (or subject) and the first 8 characters of its thumbprint.
func CertificateName(cert *x509.Certificate) string {
	sum := sha1.Sum(cert.Raw) // #nosec G401 -- identification only.
	thumb := strings.ToUpper(hex.EncodeToString(sum[:]))[:8]
	return fmt.Sprintf("%s (%s)", displayName(cert.Subject.CommonName, cert.Subject.String()), thumb)
}

// displayName is the common name, or the full name without one, at most maxCertificateName bytes: a certificate sets no limit itself.
func displayName(commonName, full string) string {
	if commonName != "" {
		return limits.Text(commonName, maxCertificateName)
	}
	if full != "" {
		return limits.Text(full, maxCertificateName)
	}
	return "unnamed"
}

// certificateReads holds the paths that are being read, so a read that hangs (a network mount that is gone) is never started again
// next to it.
var certificateReads sync.Map

// certificatesFromPath reads PEM or DER certificates from a file, or from the certificate files in a folder (not recursive), into
// found. The read runs apart from the check, so a file system that does not answer never holds the check or the stop of the agent.
func certificatesFromPath(ctx context.Context, path string, found *certificateSet) error {
	if _, busy := certificateReads.LoadOrStore(path, true); busy {
		return fmt.Errorf("%s is still being read by an earlier run of a certificate check", path)
	}
	ctx, cancel := context.WithTimeout(ctx, maxCertificateRead)
	defer cancel()
	done := make(chan error, 1)
	// Its own set: a read that is given up may still write to it.
	read := newCertificateSet(found.subject)
	go func() {
		defer certificateReads.Delete(path)
		defer func() {
			if r := recover(); r != nil {
				done <- fmt.Errorf("%s could not be read: a certificate in it is not usable", path)
			}
		}()
		done <- readCertificates(ctx, path, read)
	}()
	tooSlow := fmt.Errorf("%s could not be read within %d seconds; check a smaller folder", path, int(maxCertificateRead/time.Second))
	select {
	case err := <-done:
		if errors.Is(err, context.DeadlineExceeded) {
			return tooSlow
		}
		if err == nil {
			found.latest = read.latest
		}
		return err
	case <-ctx.Done():
		return tooSlow
	}
}

func readCertificates(ctx context.Context, path string, found *certificateSet) error {
	info, err := os.Stat(path)
	if err != nil {
		return fmt.Errorf("%s could not be read: %v", path, err)
	}
	if !info.IsDir() {
		data, err := readLimited(path, maxCertificateFileBytes)
		if err != nil {
			return fmt.Errorf("%s could not be read: %v", path, err)
		}
		for _, cert := range ParseCertificates(data) {
			found.add(cert)
		}
		return nil
	}
	files, err := certificateFiles(ctx, path)
	if err != nil {
		return err
	}
	total := 0
	for _, file := range files {
		if err := ctx.Err(); err != nil {
			return err
		}
		data, err := readLimited(file, maxCertificateFileBytes)
		if err != nil {
			continue
		}
		if total += len(data); total > maxCertificateBytes {
			return fmt.Errorf("the certificate files in %s are larger than %d MB together; check a smaller folder", path, maxCertificateBytes>>20)
		}
		for _, cert := range ParseCertificates(data) {
			found.add(cert)
		}
	}
	return nil
}

// certificateFiles lists the certificate files of a folder. A folder with more than the limits is refused as a whole: leaving files
// out in silence would hide an expired certificate.
func certificateFiles(ctx context.Context, path string) ([]string, error) {
	dir, err := os.Open(path)
	if err != nil {
		return nil, fmt.Errorf("%s could not be listed: %v", path, err)
	}
	defer dir.Close()
	var files []string
	for seen := 0; ; {
		if err := ctx.Err(); err != nil {
			return nil, err
		}
		entries, err := dir.ReadDir(1000)
		for _, e := range entries {
			switch strings.ToLower(filepath.Ext(e.Name())) {
			case ".pem", ".crt", ".cer", ".der":
				if !e.IsDir() {
					files = append(files, filepath.Join(path, e.Name()))
				}
			}
		}
		if errors.Is(err, io.EOF) {
			sort.Strings(files)
			return files, nil
		}
		if err != nil {
			return nil, fmt.Errorf("%s could not be listed: %v", path, err)
		}
		if len(files) > maxCertificateFiles {
			return nil, fmt.Errorf("%s holds more than %d certificate files; check a smaller folder", path, maxCertificateFiles)
		}
		if seen += len(entries); seen > maxWalkEntries {
			return nil, fmt.Errorf("%s holds more than %d files; check a smaller folder", path, maxWalkEntries)
		}
	}
}

func readLimited(path string, limit int64) ([]byte, error) {
	f, err := openRegular(path)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	return io.ReadAll(io.LimitReader(f, limit))
}

// ParseCertificates reads every PEM CERTIFICATE block, or a single DER certificate when the data is not PEM.
func ParseCertificates(data []byte) []*x509.Certificate {
	var out []*x509.Certificate
	rest := data
	foundPEM := false
	for {
		var block *pem.Block
		block, rest = pem.Decode(rest)
		if block == nil {
			break
		}
		foundPEM = true
		if block.Type != "CERTIFICATE" {
			continue
		}
		if cert, err := x509.ParseCertificate(block.Bytes); err == nil {
			out = append(out, cert)
		}
	}
	if !foundPEM {
		if cert, err := x509.ParseCertificate(data); err == nil {
			out = append(out, cert)
		}
	}
	return out
}
