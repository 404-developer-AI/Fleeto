package enroll

import (
	"bytes"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
	"unicode/utf16"
)

// maxTokenFileBytes bounds what ReadTokenFile reads: a token is far shorter, so a larger file is not a token file.
const maxTokenFileBytes = 4096

// ReadTokenFile reads an enrollment token from a file (0.9.0, deployment tokens). A deployment for Intune keeps the token in a
// file next to the install script, because Intune writes the install command line of a Win32 app to its log on the device, and a
// token that lasts must not end up there. The file holds the token and nothing else; surrounding white space, a UTF-8 byte order
// mark and UTF-16 written by Windows PowerShell 5.1 (Out-File) are accepted. The file is only read, never changed or removed: Intune
// removes its own content cache. Errors never contain the token.
func ReadTokenFile(path string) (string, error) {
	if strings.TrimSpace(path) == "" {
		return "", errors.New("--token-file needs the path of a file that holds the enrollment token")
	}
	file, err := os.Open(path)
	if err != nil {
		return "", fmt.Errorf("the token file %q cannot be read: %w", path, err)
	}
	defer file.Close()

	raw, err := io.ReadAll(io.LimitReader(file, maxTokenFileBytes+1))
	if err != nil {
		return "", fmt.Errorf("the token file %q cannot be read: %w", path, err)
	}
	if len(raw) > maxTokenFileBytes {
		return "", fmt.Errorf("the token file %q is too large; it must hold only the enrollment token", path)
	}

	token := strings.TrimSpace(decodeText(raw))
	if token == "" {
		return "", fmt.Errorf("the token file %q is empty; put the deployment token from Fleeto in it", path)
	}
	if err := ValidateToken(token); err != nil {
		return "", fmt.Errorf("the token file %q does not hold an enrollment token starting with fet2_; copy the deployment token from Fleeto again", path)
	}
	return token, nil
}

// decodeText turns the bytes of a small text file into a string: UTF-8 with or without a byte order mark, or UTF-16 with one.
func decodeText(raw []byte) string {
	switch {
	case bytes.HasPrefix(raw, []byte{0xEF, 0xBB, 0xBF}):
		return string(raw[3:])
	case bytes.HasPrefix(raw, []byte{0xFF, 0xFE}):
		return decodeUTF16(raw[2:], false)
	case bytes.HasPrefix(raw, []byte{0xFE, 0xFF}):
		return decodeUTF16(raw[2:], true)
	default:
		return string(raw)
	}
}

func decodeUTF16(raw []byte, bigEndian bool) string {
	units := make([]uint16, 0, len(raw)/2)
	for i := 0; i+1 < len(raw); i += 2 {
		if bigEndian {
			units = append(units, uint16(raw[i])<<8|uint16(raw[i+1]))
		} else {
			units = append(units, uint16(raw[i+1])<<8|uint16(raw[i]))
		}
	}
	return string(utf16.Decode(units))
}
