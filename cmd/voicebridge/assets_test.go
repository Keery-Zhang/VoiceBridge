package main

import (
	"archive/zip"
	"bytes"
	"os"
	"path/filepath"
	"testing"
)

func TestInstallationDetectsMissingFile(t *testing.T) {
	var payload bytes.Buffer
	writer := zip.NewWriter(&payload)
	for _, name := range []string{"bundle/package.json", "bundle/support.dll"} {
		file, err := writer.Create(name)
		if err != nil {
			t.Fatal(err)
		}
		if _, err := file.Write([]byte("content")); err != nil {
			t.Fatal(err)
		}
	}
	if err := writer.Close(); err != nil {
		t.Fatal(err)
	}
	root := t.TempDir()
	entry := asset{ID: "fixture", Checksum: digestSHA256(payload.Bytes()), Prefix: "bundle/", Target: "engine/pkg", Marker: "engine/pkg/package.json"}
	reader, err := zip.NewReader(bytes.NewReader(payload.Bytes()), int64(payload.Len()))
	if err != nil {
		t.Fatal(err)
	}
	files, err := entry.extractZip(root, reader)
	if err != nil {
		t.Fatal(err)
	}
	if err := entry.saveReceipt(root, files); err != nil {
		t.Fatal(err)
	}
	if !entry.installed(root) {
		t.Fatal("complete signed bundle was not reused")
	}
	if err := os.Remove(filepath.Join(root, "engine", "pkg", "support.dll")); err != nil {
		t.Fatal(err)
	}
	if entry.installed(root) {
		t.Fatal("a missing dependency file was not detected")
	}
}

func TestRejectTraversal(t *testing.T) {
	for _, name := range []string{"../escape", "x/../../escape", "/absolute", "x:stream", "x\\escape"} {
		if _, err := localPath(t.TempDir(), name); err == nil {
			t.Fatalf("accepted unsafe path: %s", name)
		}
	}
}
