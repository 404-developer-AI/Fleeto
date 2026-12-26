//go:build !windows && !linux

package storage

import (
	"errors"
	"io"
	"os"
)

// platformLister reads folders with the standard library on other platforms: sizes are the file sizes, links are not entered.
func platformLister(string) (lister, error) {
	return func(path string, each func(entry) error) error {
		f, err := os.Open(path)
		if err != nil {
			return err
		}
		defer f.Close()
		for {
			items, err := f.ReadDir(listBatch)
			for _, item := range items {
				info, err := item.Info()
				if err != nil {
					continue
				}
				e := entry{name: item.Name(), modified: info.ModTime()}
				switch {
				case info.Mode()&os.ModeSymlink != 0:
				case info.IsDir():
					e.dir = true
				default:
					e.size = uint64(max(info.Size(), 0))
				}
				if err := each(e); err != nil {
					return err
				}
			}
			if errors.Is(err, io.EOF) {
				return nil
			}
			if err != nil {
				return err
			}
		}
	}, nil
}
