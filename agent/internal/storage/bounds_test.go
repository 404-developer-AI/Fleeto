package storage

import (
	"context"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func manyFolders(count int) lister {
	return func(path string, each func(entry) error) error {
		if strings.Contains(path, "folder") {
			return nil
		}
		for i := range count {
			if err := each(entry{name: fmt.Sprintf("folder%07d", i), dir: true}); err != nil {
				return err
			}
		}
		return nil
	}
}

func TestAWalkKeepsNoFullPathsOfWaitingFolders(t *testing.T) {
	const folders = 20_000
	tr := newTree("/"+strings.Repeat("x", 4000), "/")
	inner := manyFolders(folders)
	var before, peak runtime.MemStats
	runtime.GC()
	runtime.ReadMemStats(&before)
	visited := 0
	_, err := walk(context.Background(), tr, func(path string, each func(entry) error) error {
		if visited++; visited == 2 {
			// Every folder waits now.
			runtime.GC()
			runtime.ReadMemStats(&peak)
		}
		return inner(path, each)
	})
	if err != nil || visited != folders+1 {
		t.Fatalf("visited %d folders: %v", visited, err)
	}
	if perFolder := (int64(peak.HeapAlloc) - int64(before.HeapAlloc)) / folders; perFolder > 300 {
		t.Fatalf("%d bytes per waiting folder", perFolder)
	}
}

func TestAWalkStopsAtTheMostFoldersItKeeps(t *testing.T) {
	for _, bound := range []func(*tree){func(tr *tree) { tr.maxDirs = 100 }, func(tr *tree) { tr.maxNameBytes = 100 * len("folder0000000") }} {
		tr := newTree("/", "/")
		bound(tr)
		_, err := walk(context.Background(), tr, manyFolders(5000))
		if !errors.Is(err, errTooManyFolders) {
			t.Fatalf("err = %v", err)
		}
		if res := tr.result(); res.FolderCount < 90 || res.FolderCount > 110 {
			t.Fatalf("what was read is still reported: %d folders", res.FolderCount)
		}
	}
}

func TestOneLargeFolderIsStoppedOnTheDeadline(t *testing.T) {
	ctx, cancel := context.WithCancel(context.Background())
	seen := 0
	_, err := walk(ctx, newTree("/", "/"), func(_ string, each func(entry) error) error {
		for ; seen < 1_000_000; seen++ {
			if seen == 5000 {
				cancel()
			}
			if err := each(entry{name: "f"}); err != nil {
				return err
			}
		}
		return nil
	})
	if !errors.Is(err, context.Canceled) || seen > 5000+2*listBatch {
		t.Fatalf("stopped after %d items: %v", seen, err)
	}
}

func TestAFolderOfSeveralBatchesIsReadWhole(t *testing.T) {
	root := t.TempDir()
	const files = 2*listBatch + 10
	for i := range files {
		if err := os.WriteFile(filepath.Join(root, fmt.Sprintf("%05d", i)), nil, 0o600); err != nil {
			t.Fatal(err)
		}
	}
	list, err := platformLister(root)
	if err != nil {
		t.Fatal(err)
	}
	tr := newTree(root, string(os.PathSeparator))
	if incomplete, err := walk(context.Background(), tr, list); err != nil || incomplete != "" || tr.result().FileCount != files {
		t.Fatalf("files = %d, %q, %v", tr.result().FileCount, incomplete, err)
	}
}

func TestTheTableCollectorIsBounded(t *testing.T) {
	tr := newTree(`C:\`, `\`)
	tr.maxDirs = 50
	c := newMFTCollector(tr)
	added := 0
	for n := uint64(firstUserRecord); n < 1000 && !c.full(); n++ {
		c.add(n, dirRecord(1, ref(rootRecord, rootRecord), fmt.Sprintf("folder%d", n)))
		added++
	}
	c.finish()
	if added < 50 || added > 52 || tr.nameBytes == 0 {
		t.Fatalf("added %d folders, %d bytes of names", added, tr.nameBytes)
	}
}

func TestADeepPathIsCutWithoutItsWholeLength(t *testing.T) {
	tr := newTree("/", "/")
	i := int32(0)
	for range 2000 {
		i = tr.addDir(i, "abc")
	}
	tr.addFile(i, "f", 1, time.Time{})
	res := tr.result()
	want := strings.Repeat("/abc", 2000)[:MaxPathLength]
	if got := tr.path(i); got != want || res.Files[0].Path != want {
		t.Fatalf("path of %d bytes, file of %d", len(got), len(res.Files[0].Path))
	}
	if got := tr.fullPath(i, 0); got != strings.Repeat("/abc", 2000) {
		t.Fatalf("a walk needs the whole path, got %d bytes", len(got))
	}
}
