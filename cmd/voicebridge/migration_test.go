package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestProfileMigration(t *testing.T) {
	root := t.TempDir()
	old := t.TempDir()
	unrelated := t.TempDir()
	settings := filepath.Join(root, "settings.json")
	write := func(name, text string) {
		t.Helper()
		if err := atomicWrite(name, strings.NewReader(text)); err != nil {
			t.Fatal(err)
		}
	}
	write(filepath.Join(unrelated, "settings.json"), `{"Language":"en"}`)
	write(filepath.Join(old, "settings.json"), `{"Language":"zh-CN","Width":1500}`)
	write((asset{ID: "application"}).receiptPath(old), "{}")
	legacy := existingInstallations(root, []string{unrelated, old, root})
	if len(legacy) != 1 || legacy[0] != old {
		t.Fatalf("legacy installations: %v", legacy)
	}
	if err := migrateSettings(root, legacy); err != nil {
		t.Fatal(err)
	}
	if data, err := os.ReadFile(settings); err != nil || !strings.Contains(string(data), "zh-CN") {
		t.Fatalf("migrated settings: %s, %v", data, err)
	}
	write(settings, `{"Language":"en"}`)
	if err := migrateSettings(root, legacy); err != nil {
		t.Fatal(err)
	}
	if data, err := os.ReadFile(settings); err != nil || string(data) != `{"Language":"en"}` {
		t.Fatalf("existing settings changed: %s, %v", data, err)
	}

	model := asset{ID: "voice-model", Target: "engine/models/voice.onnx", Checksum: digestSHA256([]byte("model"))}
	source := filepath.Join(old, filepath.FromSlash(model.Target))
	write(source, "wrong")
	if model.reuseLocalFile(root, legacy) || model.installed(root) {
		t.Fatal("reused a model with the wrong checksum")
	}
	write(source, "model")
	if !model.reuseLocalFile(root, legacy) || !model.installed(root) {
		t.Fatal("verified model was not installed")
	}
	if _, err := os.Stat(source); err != nil {
		t.Fatalf("original model was removed: %v", err)
	}
}
