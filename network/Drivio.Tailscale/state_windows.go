package main

import (
	"os"
	"unsafe"

	"golang.org/x/sys/windows"
	"tailscale.com/ipn"
)

// The state values are DPAPI-protected even when a portable installation's
// directory does not inherit private NTFS permissions.
func protectDirectory(string, os.FileMode) error { return nil }

// DPAPI binds the stored node identity to the Windows user who enrolled it.
// The underlying FileStore still provides atomic writes.
type protectedStore struct{ store ipn.StateStore }

func protectState(store ipn.StateStore) ipn.StateStore { return protectedStore{store: store} }

func (s protectedStore) ReadState(key ipn.StateKey) ([]byte, error) {
	ciphertext, err := s.store.ReadState(key)
	if err != nil {
		return nil, err
	}
	input := dataBlob(ciphertext)
	var output windows.DataBlob
	if err := windows.CryptUnprotectData(&input, nil, nil, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &output); err != nil {
		return nil, err
	}
	defer freeBlob(output)
	return append([]byte{}, unsafe.Slice(output.Data, output.Size)...), nil
}

func (s protectedStore) WriteState(key ipn.StateKey, value []byte) error {
	if value == nil {
		return s.store.WriteState(key, nil)
	}
	input := dataBlob(value)
	var output windows.DataBlob
	if err := windows.CryptProtectData(&input, nil, nil, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &output); err != nil {
		return err
	}
	defer freeBlob(output)
	return s.store.WriteState(key, unsafe.Slice(output.Data, output.Size))
}

func dataBlob(data []byte) windows.DataBlob {
	return windows.DataBlob{Size: uint32(len(data)), Data: unsafe.SliceData(data)}
}

func freeBlob(blob windows.DataBlob) {
	clear(unsafe.Slice(blob.Data, blob.Size))
	_, _ = windows.LocalFree(windows.Handle(unsafe.Pointer(blob.Data)))
}
