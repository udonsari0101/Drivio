//go:build !windows

package main

import (
	"errors"
	"os"

	"tailscale.com/ipn"
)

func protectDirectory(directory string, mode os.FileMode) error {
	if mode.Perm() == 0700 {
		return nil
	}
	if err := os.Chmod(directory, 0700); err != nil {
		return err
	}
	state, err := os.Lstat(directory)
	if err != nil {
		return err
	}
	if !state.IsDir() || state.Mode().Perm() != 0700 {
		return errors.New("Tailscale state directory is not private")
	}
	return nil
}

// The Tailscale FileStore uses an owner-only directory and atomic 0600 files.
func protectState(store ipn.StateStore) ipn.StateStore { return store }
