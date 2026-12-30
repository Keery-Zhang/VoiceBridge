//go:build !windows

package main

import (
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
)

func beginWindowLaunch() (*os.File, bool, error) { return nil, false, nil }

func lockPreparation(root string) (func(), error) {
	name := filepath.Join(root, ".voicebridge.prepare.lock")
	file, err := os.OpenFile(name, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return nil, err
	}
	return func() { file.Close(); os.Remove(name) }, nil
}

func showPreparation() io.Writer { return os.Stderr }
func showFailure(err error)      { fmt.Fprintln(os.Stderr, err) }

func launchApplication(string, []string, bool, *os.File) error {
	return errors.New("the Windows launcher cannot start the app on this platform")
}
