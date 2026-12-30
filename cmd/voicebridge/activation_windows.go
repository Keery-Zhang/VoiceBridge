package main

import (
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"syscall"
	"time"
	"unsafe"
)

const (
	sharingViolation = syscall.Errno(32)
	activationByte   = byte(1)
)

func beginWindowLaunch() (*os.File, bool, error) {
	profile, err := os.UserCacheDir()
	if err != nil {
		return nil, false, err
	}
	var session uint32
	ok, _, callErr := kernel32.NewProc("ProcessIdToSessionId").Call(uintptr(os.Getpid()), uintptr(unsafe.Pointer(&session)))
	if ok == 0 {
		return nil, false, fmt.Errorf("find the current Windows session: %w", callErr)
	}
	directory := filepath.Join(profile, "VoiceBridge", ".instance")
	if err := os.MkdirAll(directory, 0700); err != nil {
		return nil, false, err
	}
	return acquireWindowLease(filepath.Join(directory, strconv.FormatUint(uint64(session), 10)+".lock"), 8*time.Second)
}

func acquireWindowLease(path string, timeout time.Duration) (*os.File, bool, error) {
	name, err := syscall.UTF16PtrFromString(path)
	if err != nil {
		return nil, false, err
	}
	deadline := time.Now().Add(timeout)
	for {
		handle, err := syscall.CreateFile(name, syscall.GENERIC_READ|syscall.GENERIC_WRITE,
			syscall.FILE_SHARE_READ, nil, syscall.OPEN_ALWAYS, syscall.FILE_ATTRIBUTE_NORMAL, 0)
		if err == nil {
			lease := os.NewFile(uintptr(handle), path)
			var nonce [16]byte
			rand.Read(nonce[:])
			if _, err := lease.WriteString(hex.EncodeToString(nonce[:])); err != nil {
				lease.Close()
				return nil, false, err
			}
			return lease, false, nil
		}
		if !errors.Is(err, sharingViolation) {
			return nil, false, fmt.Errorf("open the caption window lease: %w", err)
		}
		if activateWindowFromLease(name, deadline) {
			return nil, true, nil
		}
		if remaining := time.Until(deadline); remaining > 0 {
			time.Sleep(min(remaining, 75*time.Millisecond))
		} else {
			return nil, false, errors.New("VoiceBridge did not confirm that its caption window is ready. If it is still starting, try again shortly")
		}
	}
}

func activateWindowFromLease(name *uint16, deadline time.Time) bool {
	handle, err := syscall.CreateFile(name, syscall.GENERIC_READ, syscall.FILE_SHARE_READ|syscall.FILE_SHARE_WRITE,
		nil, syscall.OPEN_EXISTING, syscall.FILE_ATTRIBUTE_NORMAL, 0)
	if err != nil {
		return false
	}
	lease := os.NewFile(uintptr(handle), "caption window lease")
	var id [32]byte
	_, err = io.ReadFull(lease, id[:])
	lease.Close()
	if err != nil {
		return false
	}
	if _, err := hex.DecodeString(string(id[:])); err != nil {
		return false
	}

	pipePath := `\\.\pipe\VoiceBridge.Window.` + string(id[:])
	pipeName, err := syscall.UTF16PtrFromString(pipePath)
	if err != nil {
		return false
	}
	// Prevent the server from impersonating the launcher. Overlapped I/O bounds an unresponsive connection.
	const securityIdentification = 0x00110000 // SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION
	handle, err = syscall.CreateFile(pipeName, syscall.GENERIC_READ|syscall.GENERIC_WRITE, 0, nil, syscall.OPEN_EXISTING,
		syscall.FILE_FLAG_OVERLAPPED|securityIdentification, 0)
	if err != nil {
		return false
	}
	pipe := os.NewFile(uintptr(handle), pipePath)
	defer pipe.Close()
	if err := pipe.SetDeadline(time.Now().Add(min(time.Until(deadline), 750*time.Millisecond))); err != nil {
		return false
	}
	if _, err := pipe.Write([]byte{activationByte}); err != nil {
		return false
	}
	var response [1]byte
	_, err = io.ReadFull(pipe, response[:])
	return err == nil && response[0] == activationByte
}
