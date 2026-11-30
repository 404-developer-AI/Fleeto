package enroll

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
	"unicode/utf16"
)

const sampleToken = "fet_0123456789abcdef_SECRETsecretSECRETsecret" // gitleaks:allow (test value, never a real token)

func writeTokenFile(t *testing.T, content []byte) string {
	t.Helper()
	path := filepath.Join(t.TempDir(), "token.txt")
	if err := os.WriteFile(path, content, 0o600); err != nil {
		t.Fatal(err)
	}
	return path
}

func TestReadTokenFileAcceptsPlainBomAndUtf16(t *testing.T) {
	utf16le := []byte{0xFF, 0xFE}
	for _, unit := range utf16.Encode([]rune(sampleToken + "\r\n")) {
		utf16le = append(utf16le, byte(unit), byte(unit>>8))
	}
	cases := map[string][]byte{
		"plain":      []byte(sampleToken),
		"newline":    []byte("  " + sampleToken + "\r\n"),
		"utf8 bom":   append([]byte{0xEF, 0xBB, 0xBF}, []byte(sampleToken+"\n")...),
		"utf16 le":   utf16le,
	}
	for name, content := range cases {
		t.Run(name, func(t *testing.T) {
			got, err := ReadTokenFile(writeTokenFile(t, content))
			if err != nil {
				t.Fatalf("ReadTokenFile: %v", err)
			}
			if got != sampleToken {
				t.Fatalf("got %q, want the token", got)
			}
		})
	}
}

func TestReadTokenFileRefusesWithoutLeakingContent(t *testing.T) {
	cases := map[string][]byte{
		"empty":      []byte("  \n"),
		"not token":  []byte("password=hunter2-hunter2"),
		"two tokens": []byte(sampleToken + " " + sampleToken),
		"too large":  []byte(strings.Repeat("a", maxTokenFileBytes+10)),
	}
	for name, content := range cases {
		t.Run(name, func(t *testing.T) {
			_, err := ReadTokenFile(writeTokenFile(t, content))
			if err == nil {
				t.Fatal("expected an error")
			}
			if strings.Contains(err.Error(), "hunter2") || strings.Contains(err.Error(), "SECRET") {
				t.Fatalf("the error shows the file content: %v", err)
			}
		})
	}
}

func TestReadTokenFileMissingAndLeavesFileInPlace(t *testing.T) {
	if _, err := ReadTokenFile(filepath.Join(t.TempDir(), "missing.txt")); err == nil {
		t.Fatal("expected an error for a missing file")
	}
	if _, err := ReadTokenFile(""); err == nil {
		t.Fatal("expected an error for an empty path")
	}

	path := writeTokenFile(t, []byte(sampleToken))
	if _, err := ReadTokenFile(path); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(path); err != nil {
		t.Fatalf("the token file must stay where it is: %v", err)
	}
}
