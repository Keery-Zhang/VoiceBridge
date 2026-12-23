package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"io"
	"os"
	"path/filepath"
)

func legacyInstallations(root string) []string {
	var candidates []string
	if launcher, err := os.Executable(); err == nil {
		candidates = append(candidates, filepath.Dir(launcher))
	}
	if roaming, err := os.UserConfigDir(); err == nil {
		candidates = append(candidates, filepath.Join(roaming, "VoiceBridge"))
	}
	return existingInstallations(root, candidates)
}

func existingInstallations(root string, candidates []string) []string {
	destination, err := os.Stat(root)
	if err != nil {
		return nil
	}
	var existing []string
	for _, candidate := range candidates {
		info, err := os.Stat(candidate)
		if err != nil || os.SameFile(info, destination) {
			continue
		}
		marker := (asset{ID: "application"}).receiptPath(candidate)
		if info, err := os.Stat(marker); err == nil && info.Mode().IsRegular() {
			existing = append(existing, candidate)
		}
	}
	return existing
}

func migrateSettings(root string, legacy []string) error {
	const name = "settings.json"
	const maxSettingsBytes = 64 * 1024
	destination := filepath.Join(root, name)
	if _, err := os.Stat(destination); !errors.Is(err, os.ErrNotExist) {
		return err
	}
	for _, old := range legacy {
		source, err := os.Open(filepath.Join(old, name))
		if err != nil {
			continue
		}
		data, err := io.ReadAll(io.LimitReader(source, maxSettingsBytes+1))
		source.Close()
		var settings map[string]json.RawMessage
		if err == nil && len(data) <= maxSettingsBytes && json.Unmarshal(data, &settings) == nil && settings != nil {
			return atomicWrite(destination, bytes.NewReader(data))
		}
	}
	return nil
}

func (a asset) reuseLocalFile(root string, legacy []string) bool {
	if a.Archive != "" {
		return false
	}
	for _, old := range legacy {
		path, err := localPath(old, a.Target)
		if err != nil {
			return false
		}
		source, err := os.Open(path)
		if err != nil {
			continue
		}
		err = a.installVerified(root, source)
		source.Close()
		if err == nil {
			return true
		}
	}
	return false
}
