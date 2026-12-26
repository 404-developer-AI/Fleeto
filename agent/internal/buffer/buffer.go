// Package buffer keeps check results on disk until the gateway acknowledges them.
//
// Results enter the pending bucket. A batch takes up to 500 of the oldest pending results and gets the next sequence
// number in the same transaction, so a sequence number can never be reused for different content, not even after a
// crash. At most one batch exists at a time; it is deleted only when a BatchAck with its sequence arrives, and it is
// resent unchanged after a reconnect. The buffer is bounded in results and in bytes (script output can be large, 0.9.0): when
// full, the oldest pending results are evicted. A batch also stops at MaxBatchBytes, so it fits in one protocol message.
package buffer

import (
	"encoding/binary"
	"errors"
	"fmt"
	"log/slog"
	"sync"
	"time"

	bolt "go.etcd.io/bbolt"
	"google.golang.org/protobuf/proto"

	"github.com/404-developer-AI/Fleeto/agent/internal/limits"
	"github.com/404-developer-AI/Fleeto/agent/internal/protocol/agentv1"
)

const (
	// DefaultMaxResults bounds the number of results kept on disk.
	DefaultMaxResults = 50000
	// MaxBatchResults is the protocol limit of results per batch.
	MaxBatchResults = 500
	// DefaultMaxBytes bounds the bytes of results kept on disk.
	DefaultMaxBytes = 256 * 1024 * 1024
	// MaxBatchBytes bounds the encoded results of one batch, well below the 4 MiB protocol limit of a message; a batch always
	// holds at least one result.
	MaxBatchBytes = 2 * 1024 * 1024
	// MaxResultBytes bounds one encoded result, so a batch of one always fits in a message. A real result is at most a few hundred KiB.
	MaxResultBytes = MaxBatchBytes
)

var (
	bucketPending = []byte("pending")
	bucketBatches = []byte("batches")
	bucketMeta    = []byte("meta")
	keyNextSeq    = []byte("nextSequence")
	keyNextID     = []byte("nextResultId")
)

// Buffer is the on-disk result queue.
type Buffer struct {
	db       *bolt.DB
	max      int
	maxBytes int64
	logger   *slog.Logger
	mu       sync.Mutex
	pending  int
	batched  int
	// bytes is the size of every result on disk, pending and batched.
	bytes   int64
	evicted uint64
}

// Open opens or creates the buffer file.
func Open(path string, maxResults int, logger *slog.Logger) (*Buffer, error) {
	if maxResults <= 0 {
		maxResults = DefaultMaxResults
	}
	db, err := bolt.Open(path, 0o600, &bolt.Options{Timeout: 3 * time.Second})
	if err != nil {
		if errors.Is(err, bolt.ErrTimeout) {
			return nil, fmt.Errorf("the result buffer %s is in use by another agent process", path)
		}
		return nil, fmt.Errorf("open result buffer %s: %w", path, err)
	}
	b := &Buffer{db: db, max: maxResults, maxBytes: DefaultMaxBytes, logger: logger}
	err = db.Update(func(tx *bolt.Tx) error {
		for _, name := range [][]byte{bucketPending, bucketBatches, bucketMeta} {
			if _, err := tx.CreateBucketIfNotExists(name); err != nil {
				return err
			}
		}
		meta := tx.Bucket(bucketMeta)
		if meta.Get(keyNextSeq) == nil {
			if err := meta.Put(keyNextSeq, u64(1)); err != nil {
				return err
			}
		}
		return nil
	})
	if err != nil {
		_ = db.Close()
		return nil, fmt.Errorf("initialize result buffer %s: %w", path, err)
	}
	b.recount()
	return b, nil
}

// Close closes the file.
func (b *Buffer) Close() error {
	return b.db.Close()
}

// SetMaxBytes changes the byte bound; for tests.
func (b *Buffer) SetMaxBytes(maxBytes int64) {
	b.mu.Lock()
	defer b.mu.Unlock()
	b.maxBytes = maxBytes
}

// Add stores results. When the buffer is full the oldest pending results are evicted, and the eviction is logged.
// An error (a full disk) means the results were not stored; the caller logs it and carries on.
func (b *Buffer) Add(results ...*agentv1.CheckResult) error {
	if len(results) == 0 {
		return nil
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	if len(results) > b.max {
		results = results[len(results)-b.max:]
	}
	encoded := make([][]byte, 0, len(results))
	for _, r := range results {
		data, err := proto.Marshal(r)
		if err != nil || len(data) > MaxResultBytes {
			// Left out alone, never with the results next to it, and the check says so instead of keeping its last state.
			b.logger.Error("a check result cannot be sent; an error takes its place", "checkId", limits.Text(r.GetCheckId(), 100), "bytes", len(data), "error", err)
			if data, err = proto.Marshal(replacement(r)); err != nil {
				return fmt.Errorf("store check results: %w", err)
			}
		}
		encoded = append(encoded, data)
	}
	var evicted int
	var evictedBytes, addedBytes int64
	err := b.db.Update(func(tx *bolt.Tx) error {
		pending := tx.Bucket(bucketPending)
		meta := tx.Bucket(bucketMeta)
		var newBytes int64
		for _, data := range encoded {
			newBytes += int64(len(data))
		}
		overflow := b.pending + b.batched + len(encoded) - b.max
		full := func() bool {
			return evicted < overflow || b.bytes-evictedBytes+newBytes > b.maxBytes
		}
		c := pending.Cursor()
		for k, v := c.First(); k != nil && full(); k, v = c.First() {
			size := int64(len(v))
			if err := c.Delete(); err != nil {
				return err
			}
			evicted++
			evictedBytes += size
		}
		// Everything left is in the outstanding batch; keep the newest results that fit.
		for len(encoded) > 0 && full() {
			newBytes -= int64(len(encoded[0]))
			encoded = encoded[1:]
			overflow--
		}
		if len(encoded) == 0 {
			return errDropped
		}
		nextID := uint64(1)
		if v := meta.Get(keyNextID); v != nil {
			nextID = binary.BigEndian.Uint64(v)
		}
		for _, data := range encoded {
			if err := pending.Put(u64(nextID), data); err != nil {
				return err
			}
			nextID++
		}
		addedBytes = newBytes
		return meta.Put(keyNextID, u64(nextID))
	})
	if errors.Is(err, errDropped) {
		b.logger.Warn("result buffer is full; dropped new check results", "dropped", len(results))
		return nil
	}
	if err != nil {
		return fmt.Errorf("store check results: %w", err)
	}
	b.pending += len(encoded) - evicted
	b.bytes += addedBytes - evictedBytes
	if evicted > 0 {
		b.evicted += uint64(evicted)
		b.logger.Warn("result buffer is full; evicted the oldest check results", "evicted", evicted, "evictedTotal", b.evicted, "max", b.max)
	}
	return nil
}

// replacement is the error result in the place of a result that cannot be sent.
func replacement(r *agentv1.CheckResult) *agentv1.CheckResult {
	return &agentv1.CheckResult{
		CheckId: limits.Text(r.GetCheckId(), 100), ConfigVersion: r.GetConfigVersion(), CollectedAt: r.GetCollectedAt(),
		Target: limits.Text(r.GetTarget(), 1024), Error: "the result of this check could not be sent; see the agent log",
	}
}

var errDropped = errors.New("dropped")

// Pending returns the number of results waiting for a batch.
func (b *Buffer) Pending() int {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.pending
}

// Total returns the number of results on disk, pending and batched.
func (b *Buffer) Total() int {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.pending + b.batched
}

// Outstanding returns the unacknowledged batch, or nil.
func (b *Buffer) Outstanding() (*agentv1.CheckResultBatch, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	var batch *agentv1.CheckResultBatch
	err := b.db.View(func(tx *bolt.Tx) error {
		var err error
		batch, err = firstBatch(tx)
		return err
	})
	return batch, err
}

// NextBatch returns the outstanding batch if there is one; otherwise it moves up to maxResults of the oldest pending
// results, and at most MaxBatchBytes of them, into a new batch with the next sequence number. It returns nil when there is
// nothing to send.
func (b *Buffer) NextBatch(maxResults int) (*agentv1.CheckResultBatch, error) {
	if maxResults <= 0 || maxResults > MaxBatchResults {
		maxResults = MaxBatchResults
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	var batch *agentv1.CheckResultBatch
	created := false
	discarded := false
	err := b.db.Update(func(tx *bolt.Tx) error {
		existing, err := firstBatch(tx)
		if err != nil {
			// A batch that cannot be read can never be sent: drop it so the queue keeps moving. Its sequence
			// number stays consumed and is never reused.
			b.logger.Error("discarded an unreadable check result batch", "error", err)
			discarded = true
			k, _ := tx.Bucket(bucketBatches).Cursor().First()
			return tx.Bucket(bucketBatches).Delete(k)
		}
		if existing != nil {
			batch = existing
			return nil
		}
		pending := tx.Bucket(bucketPending)
		if k, _ := pending.Cursor().First(); k == nil {
			return nil
		}
		meta := tx.Bucket(bucketMeta)
		seq := binary.BigEndian.Uint64(meta.Get(keyNextSeq))
		batch = &agentv1.CheckResultBatch{Sequence: seq}
		c := pending.Cursor()
		size := 0
		for k, v := c.First(); k != nil && len(batch.Results) < maxResults; k, v = c.First() {
			if len(batch.Results) > 0 && size+len(v) > MaxBatchBytes {
				break
			}
			size += len(v)
			var r agentv1.CheckResult
			if err := proto.Unmarshal(v, &r); err == nil {
				batch.Results = append(batch.Results, &r)
			} else {
				b.logger.Warn("discarded an unreadable buffered check result", "error", err)
			}
			if err := c.Delete(); err != nil {
				return err
			}
			b.pending--
		}
		if len(batch.Results) == 0 {
			batch = nil
			return nil
		}
		data, err := proto.MarshalOptions{Deterministic: true}.Marshal(batch)
		if err != nil {
			return err
		}
		if err := tx.Bucket(bucketBatches).Put(u64(seq), data); err != nil {
			return err
		}
		created = true
		return meta.Put(keyNextSeq, u64(seq+1))
	})
	if err != nil {
		// The transaction rolled back; recount so the cached counters match the file again.
		b.recount()
		return nil, fmt.Errorf("create check result batch: %w", err)
	}
	if discarded {
		b.recount()
	}
	if created {
		b.batched += len(batch.GetResults())
	}
	return batch, nil
}

// Ack deletes the batch with this sequence. It returns false when no such batch is outstanding (a duplicate ack).
func (b *Buffer) Ack(sequence uint64) (bool, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	removed := 0
	var removedBytes int64
	found := false
	err := b.db.Update(func(tx *bolt.Tx) error {
		batches := tx.Bucket(bucketBatches)
		v := batches.Get(u64(sequence))
		if v == nil {
			return nil
		}
		var batch agentv1.CheckResultBatch
		if err := proto.Unmarshal(v, &batch); err == nil {
			removed = len(batch.GetResults())
			removedBytes = resultBytes(&batch)
		}
		found = true
		return batches.Delete(u64(sequence))
	})
	if err != nil {
		return false, fmt.Errorf("remove acknowledged batch %d: %w", sequence, err)
	}
	b.batched -= removed
	if b.batched < 0 {
		b.batched = 0
	}
	b.bytes -= removedBytes
	if b.bytes < 0 {
		b.bytes = 0
	}
	return found, nil
}

// NextSequence returns the sequence number the next new batch will get.
func (b *Buffer) NextSequence() (uint64, error) {
	var seq uint64
	err := b.db.View(func(tx *bolt.Tx) error {
		seq = binary.BigEndian.Uint64(tx.Bucket(bucketMeta).Get(keyNextSeq))
		return nil
	})
	return seq, err
}

// Reset removes every result and batch and restarts sequences at 1. Used after a new enrollment: sequences are
// per endpoint.
func (b *Buffer) Reset() error {
	b.mu.Lock()
	defer b.mu.Unlock()
	err := b.db.Update(func(tx *bolt.Tx) error {
		for _, name := range [][]byte{bucketPending, bucketBatches, bucketMeta} {
			if err := tx.DeleteBucket(name); err != nil && !errors.Is(err, bolt.ErrBucketNotFound) {
				return err
			}
			if _, err := tx.CreateBucket(name); err != nil {
				return err
			}
		}
		return tx.Bucket(bucketMeta).Put(keyNextSeq, u64(1))
	})
	if err == nil {
		b.pending, b.batched, b.bytes = 0, 0, 0
	}
	return err
}

// recount sets the cached counters from the file.
func (b *Buffer) recount() {
	_ = b.db.View(func(tx *bolt.Tx) error {
		b.pending, b.batched, b.bytes = 0, 0, 0
		if err := tx.Bucket(bucketPending).ForEach(func(_, v []byte) error {
			b.pending++
			b.bytes += int64(len(v))
			return nil
		}); err != nil {
			return err
		}
		return tx.Bucket(bucketBatches).ForEach(func(_, v []byte) error {
			var batch agentv1.CheckResultBatch
			if proto.Unmarshal(v, &batch) == nil {
				b.batched += len(batch.GetResults())
				b.bytes += resultBytes(&batch)
			}
			return nil
		})
	})
}

// Bytes returns the size of the results on disk, pending and batched.
func (b *Buffer) Bytes() int64 {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.bytes
}

// resultBytes is the encoded size of the results of a batch, as they were counted while pending.
func resultBytes(batch *agentv1.CheckResultBatch) int64 {
	var n int64
	for _, r := range batch.GetResults() {
		n += int64(proto.Size(r))
	}
	return n
}

func firstBatch(tx *bolt.Tx) (*agentv1.CheckResultBatch, error) {
	k, v := tx.Bucket(bucketBatches).Cursor().First()
	if k == nil {
		return nil, nil
	}
	var batch agentv1.CheckResultBatch
	if err := proto.Unmarshal(v, &batch); err != nil {
		return nil, fmt.Errorf("batch %d on disk is unreadable: %w", binary.BigEndian.Uint64(k), err)
	}
	return &batch, nil
}

func u64(v uint64) []byte {
	b := make([]byte, 8)
	binary.BigEndian.PutUint64(b, v)
	return b
}
