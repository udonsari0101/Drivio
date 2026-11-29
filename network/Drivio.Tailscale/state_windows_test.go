package main

import (
	"bytes"
	"path/filepath"
	"testing"

	"tailscale.com/ipn"
	"tailscale.com/ipn/store"
	"tailscale.com/types/logger"
)

func TestStateIsEncryptedAndCanBeReopenedOnWindows(t *testing.T) {
	path := filepath.Join(t.TempDir(), "node.state")
	state, err := store.NewFileStore(logger.Discard, path)
	if err != nil {
		t.Fatal(err)
	}
	key := ipn.StateKey("test")
	sample := []byte("synthetic state bytes")
	if err := protectState(state).WriteState(key, sample); err != nil {
		t.Fatal(err)
	}
	reopened, err := store.NewFileStore(logger.Discard, path)
	if err != nil {
		t.Fatal(err)
	}
	raw, err := reopened.ReadState(key)
	if err != nil || bytes.Contains(raw, sample) {
		t.Fatalf("plain state was present in the FileStore or could not be read: %v", err)
	}
	plain, err := protectState(reopened).ReadState(key)
	if err != nil || !bytes.Equal(plain, sample) {
		t.Fatalf("state did not survive protected storage: %v", err)
	}
}
