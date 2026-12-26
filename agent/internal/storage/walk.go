package storage

import (
	"context"
	"time"
)

// entry is one item of a folder as the platform lister reports it.
type entry struct {
	name string
	dir  bool
	// skip is a folder the walk must not enter: a link, junction, mount point or another volume.
	skip     bool
	size     uint64
	modified time.Time
}

// lister reads the items of one folder and gives them to each one by one, so a folder is never held in memory as a whole. It stops at
// the first error of each and returns it.
type lister func(path string, each func(entry) error) error

// listBatch is how many items of a folder a lister reads at a time.
const listBatch = 1024

// errUnreadable is the note of a walk that skipped folders it could not read.
const errUnreadable = "some folders could not be read"

// walk reads the tree below the root folder into t, depth first without recursion. A folder that cannot be read is skipped. What
// waits is kept as indexes in the tree: with full paths, many folders at the end of a long path would take gigabytes.
func walk(ctx context.Context, t *tree, list lister) (incomplete string, err error) {
	stack := []int32{0}
	unreadable := false
	items := 0
	for len(stack) > 0 {
		if err := ctx.Err(); err != nil {
			return "", err
		}
		cur := stack[len(stack)-1]
		stack = stack[:len(stack)-1]
		var stop error
		err := list(t.fullPath(cur, 0), func(e entry) error {
			if items++; items%listBatch == 0 {
				if stop = ctx.Err(); stop != nil {
					return stop
				}
			}
			switch {
			case e.skip:
			case e.dir:
				if t.full() {
					stop = errTooManyFolders
					return stop
				}
				i := t.addDir(cur, e.name)
				t.dirs[i].size += e.size
				stack = append(stack, i)
			default:
				t.addFile(cur, e.name, e.size, e.modified)
			}
			return nil
		})
		if stop != nil {
			return "", stop
		}
		if err != nil {
			unreadable = true
		}
	}
	if unreadable {
		return errUnreadable, nil
	}
	return "", nil
}
