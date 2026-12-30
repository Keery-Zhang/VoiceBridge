package main

import (
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"syscall"
	"unsafe"
)

var kernel32 = syscall.NewLazyDLL("kernel32.dll")
var user32 = syscall.NewLazyDLL("user32.dll")

func lockPreparation(root string) (func(), error) {
	name, err := syscall.UTF16PtrFromString(filepath.Join(root, ".voicebridge.prepare.lock"))
	if err != nil {
		return nil, err
	}
	// A denied share mode is an OS-managed lock and is released even if the process crashes.
	handle, err := syscall.CreateFile(name, syscall.GENERIC_WRITE, 0, nil, syscall.OPEN_ALWAYS, syscall.FILE_ATTRIBUTE_NORMAL, 0)
	if err != nil {
		if errors.Is(err, syscall.Errno(32)) {
			return nil, errors.New("another VoiceBridge window is preparing this folder")
		}
		return nil, err
	}
	return func() { syscall.CloseHandle(handle) }, nil
}

func showPreparation() io.Writer {
	if os.Getenv("VOICEBRIDGE_CI") == "1" {
		return os.Stderr
	}
	kernel32.NewProc("AllocConsole").Call()
	file, err := os.OpenFile("CONOUT$", os.O_WRONLY, 0)
	if err != nil {
		return io.Discard
	}
	return file
}

func showFailure(err error) {
	if os.Getenv("VOICEBRIDGE_CI") == "1" {
		fmt.Fprintln(os.Stderr, err)
		return
	}
	message, _ := syscall.UTF16PtrFromString(err.Error())
	title, _ := syscall.UTF16PtrFromString("VoiceBridge")
	user32.NewProc("MessageBoxW").Call(0, uintptr(unsafe.Pointer(message)), uintptr(unsafe.Pointer(title)), 0x10)
}

func launchApplication(root string, args []string, wait bool, windowLease *os.File) error {
	runtime := filepath.Join(root, "runtime")
	cmd := exec.Command(filepath.Join(runtime, "dotnet.exe"), args...)
	cmd.Dir = root
	cmd.Env = append(os.Environ(), "DOTNET_ROOT="+runtime)
	cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: 0x08000000}
	if windowLease != nil {
		handle := syscall.Handle(windowLease.Fd())
		if err := syscall.SetHandleInformation(handle, syscall.HANDLE_FLAG_INHERIT, syscall.HANDLE_FLAG_INHERIT); err != nil {
			return fmt.Errorf("pass the caption window lease to the application: %w", err)
		}
		cmd.SysProcAttr.AdditionalInheritedHandles = []syscall.Handle{handle}
		cmd.Args = append(cmd.Args, "--window-lease", strconv.FormatUint(uint64(handle), 10))
	}
	if wait {
		return cmd.Run()
	}
	if err := cmd.Start(); err != nil {
		return err
	}
	return cmd.Process.Release()
}
