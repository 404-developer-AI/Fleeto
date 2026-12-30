package checks

import (
	"context"
	"fmt"
	"os"
	"path/filepath"
	"testing"
	"time"
)

func TestAFolderIsMeasuredInParts(t *testing.T) {
	dir := t.TempDir()
	sub := filepath.Join(dir, "sub", "deeper")
	if err := os.MkdirAll(sub, 0o755); err != nil {
		t.Fatal(err)
	}
	for i := range walkBatch + 5 {
		if err := os.WriteFile(filepath.Join(dir, fmt.Sprint(i)), []byte("ab"), 0o600); err != nil {
			t.Fatal(err)
		}
	}
	last := filepath.Join(sub, "last")
	if err := os.WriteFile(last, []byte("abc"), 0o600); err != nil {
		t.Fatal(err)
	}
	at := time.Now().Add(time.Hour).Truncate(time.Second)
	if err := os.Chtimes(last, at, at); err != nil {
		t.Fatal(err)
	}
	info, err := os.Stat(dir)
	if err != nil {
		t.Fatal(err)
	}
	size, newest, files, err := measureEntry(context.Background(), dir, info)
	if err != nil || size != int64(2*(walkBatch+5)+3) || files != walkBatch+6 || !newest.Equal(at) {
		t.Fatalf("size %d, files %d, newest %v, %v", size, files, newest, err)
	}
	ended, cancel := context.WithCancel(context.Background())
	cancel()
	if _, _, _, err := measureEntry(ended, dir, info); err == nil {
		t.Fatal("a measurement that was ended went on")
	}
}
