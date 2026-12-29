package main

import (
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"syscall"
	"unsafe"
)

var kernel32 = syscall.NewLazyDLL("kernel32.dll")
var user32 = syscall.NewLazyDLL("user32.dll")

func beginWindowLaunch() (func(), error) {
	token, err := syscall.OpenCurrentProcessToken()
	if err != nil {
		return nil, err
	}
	defer token.Close()
	user, err := token.GetTokenUser()
	if err != nil {
		return nil, err
	}
	sid, err := user.User.Sid.String()
	if err != nil {
		return nil, err
	}
	prefix := `Local\VoiceBridge-` + sid
	eventName, err := syscall.UTF16PtrFromString(prefix + ".Activate")
	if err != nil {
		return nil, err
	}
	if activateExistingWindow(eventName) {
		return nil, nil
	}

	// Cover concurrent cold launches before the WPF window can publish its activation event.
	launchName, err := syscall.UTF16PtrFromString(prefix + ".Starting")
	if err != nil {
		return nil, err
	}
	handle, _, lastError := kernel32.NewProc("CreateMutexW").Call(0, 0, uintptr(unsafe.Pointer(launchName)))
	if handle == 0 {
		return nil, fmt.Errorf("coordinate VoiceBridge startup: %w", lastError)
	}
	finish := func() { syscall.CloseHandle(syscall.Handle(handle)) }
	activated := activateExistingWindow(eventName)
	if activated || errors.Is(lastError, syscall.ERROR_ALREADY_EXISTS) {
		finish()
		return nil, nil
	}
	return finish, nil
}

func activateExistingWindow(name *uint16) bool {
	const eventModifyState = 0x0002
	handle, _, _ := kernel32.NewProc("OpenEventW").Call(eventModifyState, 0, uintptr(unsafe.Pointer(name)))
	if handle == 0 {
		return false
	}
	defer syscall.CloseHandle(syscall.Handle(handle))
	ok, _, _ := kernel32.NewProc("SetEvent").Call(handle)
	return ok != 0
}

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

func launchApplication(root string, args []string, wait bool) error {
	runtime := filepath.Join(root, "runtime")
	cmd := exec.Command(filepath.Join(runtime, "dotnet.exe"), args...)
	cmd.Dir = root
	cmd.Env = append(os.Environ(), "DOTNET_ROOT="+runtime)
	cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: 0x08000000}
	if wait {
		return cmd.Run()
	}
	if err := cmd.Start(); err != nil {
		return err
	}
	return cmd.Process.Release()
}
