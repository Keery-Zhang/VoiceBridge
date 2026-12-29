package main

import (
	"archive/zip"
	"bytes"
	"context"
	"errors"
	"io"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"testing"
	"testing/iotest"
)

type assetTransport func(*http.Request) (*http.Response, error)

func (transport assetTransport) RoundTrip(request *http.Request) (*http.Response, error) {
	return transport(request)
}

func TestHuggingFaceFallback(t *testing.T) {
	const primary = "huggingface.co"
	const mirror = "hf-mirror.com"
	const modelPath = "/org/model/resolve/pinned-revision/onnx/model.onnx"
	const model = "pinned model bytes"
	for _, test := range []struct {
		name          string
		host          string
		primaryStatus int
		primaryBody   string
		primaryErr    error
		interrupted   bool
		mirrorBody    string
		missingFolder bool
		wantHosts     []string
		wantInstalled bool
	}{
		{name: "primary works", primaryBody: model, wantHosts: []string{primary}, wantInstalled: true},
		{name: "DNS failure", primaryErr: &net.DNSError{Err: "no such host", Name: primary}, mirrorBody: model,
			wantHosts: []string{primary, mirror}, wantInstalled: true},
		{name: "HTTP failure", primaryStatus: http.StatusServiceUnavailable, mirrorBody: model,
			wantHosts: []string{primary, mirror}, wantInstalled: true},
		{name: "interrupted download", primaryBody: "partial", interrupted: true, mirrorBody: model,
			wantHosts: []string{primary, mirror}, wantInstalled: true},
		{name: "incorrect primary checksum", primaryBody: "modified", mirrorBody: model,
			wantHosts: []string{primary, mirror}, wantInstalled: true},
		{name: "incorrect mirror checksum", primaryErr: errors.New("network unavailable"), mirrorBody: "modified",
			wantHosts: []string{primary, mirror}},
		{name: "local error", primaryBody: model, mirrorBody: model, missingFolder: true,
			wantHosts: []string{primary}},
		{name: "unrelated host", host: "registry.npmjs.org", primaryStatus: http.StatusBadGateway,
			wantHosts: []string{"registry.npmjs.org"}},
		{name: "similar hostname", host: "huggingface.co.example.com", primaryStatus: http.StatusBadGateway,
			wantHosts: []string{"huggingface.co.example.com"}},
	} {
		t.Run(test.name, func(t *testing.T) {
			host := test.host
			if host == "" {
				host = primary
			}
			root := t.TempDir()
			if test.missingFolder {
				root = filepath.Join(root, "missing")
			}
			entry := asset{ID: "model", URL: "https://" + host + modelPath, Checksum: digestSHA256([]byte(model)),
				Target: "engine/model.onnx"}
			var requested, fallbacks []string
			client := &http.Client{Transport: assetTransport(func(request *http.Request) (*http.Response, error) {
				requested = append(requested, request.URL.Host)
				if request.Method != http.MethodGet || request.URL.Scheme != "https" ||
					request.URL.Path != modelPath || request.Host != request.URL.Host {
					t.Fatalf("incorrect model request: %s %s with host %s", request.Method, request.URL, request.Host)
				}
				status := http.StatusOK
				var body io.Reader = strings.NewReader(test.mirrorBody)
				if request.URL.Host == host {
					if test.primaryErr != nil {
						return nil, test.primaryErr
					}
					if test.primaryStatus != 0 {
						status = test.primaryStatus
					}
					body = strings.NewReader(test.primaryBody)
					if test.interrupted {
						body = io.MultiReader(body, iotest.ErrReader(io.ErrUnexpectedEOF))
					}
				}
				return &http.Response{StatusCode: status, Body: io.NopCloser(body)}, nil
			})}
			err := entry.prepare(context.Background(), client, root, func(host string) { fallbacks = append(fallbacks, host) })
			if !slices.Equal(requested, test.wantHosts) || !slices.Equal(fallbacks, test.wantHosts[1:]) {
				t.Fatalf("unexpected hosts %v or fallback notices %v", requested, fallbacks)
			}
			if test.wantInstalled {
				if err != nil || !entry.installed(root) {
					t.Fatalf("verified fixture was not installed: %v", err)
				}
				data, err := os.ReadFile(filepath.Join(root, filepath.FromSlash(entry.Target)))
				if err != nil || string(data) != model {
					t.Fatalf("incorrect installed model: %q, %v", data, err)
				}
				return
			}
			if err == nil || entry.installed(root) {
				t.Fatalf("failed fixture was accepted: %v", err)
			}
			if _, statErr := os.Stat(filepath.Join(root, filepath.FromSlash(entry.Target))); !errors.Is(statErr, os.ErrNotExist) {
				t.Fatalf("a failed download left an installed file: %v", statErr)
			}
			if len(fallbacks) > 0 && (!errors.Is(err, errChecksumMismatch) ||
				!strings.Contains(err.Error(), primary+":") || !strings.Contains(err.Error(), mirror+":")) {
				t.Fatalf("dual failure did not report both hosts and the checksum error: %v", err)
			}
		})
	}
}

func TestHuggingFaceMirrorRedirects(t *testing.T) {
	const path = "/org/model/resolve/pinned/model.onnx"
	for _, test := range []struct {
		name     string
		location string
		wantErr  string
	}{
		{name: "mirror CDN", location: "https://us.aws.cdn.hf.co/model"},
		{name: "back to primary", location: "https://huggingface.co" + path, wantErr: "redirected back"},
		{name: "insecure redirect", location: "http://us.aws.cdn.hf.co/model", wantErr: "outside HTTPS"},
	} {
		t.Run(test.name, func(t *testing.T) {
			const model = "pinned model bytes"
			client := dependencyClient()
			var requested []string
			client.Transport = assetTransport(func(request *http.Request) (*http.Response, error) {
				host := request.URL.Host
				requested = append(requested, host)
				switch host {
				case huggingFaceHost:
					return nil, &net.DNSError{Err: "no such host", Name: host}
				case huggingFaceMirror:
					return &http.Response{
						StatusCode: http.StatusPermanentRedirect,
						Header:     http.Header{"Location": []string{test.location}},
						Body:       http.NoBody,
					}, nil
				default:
					return &http.Response{StatusCode: http.StatusOK, Body: io.NopCloser(strings.NewReader(model))}, nil
				}
			})
			entry := asset{ID: "model", URL: "https://" + huggingFaceHost + path,
				Checksum: digestSHA256([]byte(model)), Target: "engine/model.onnx"}
			root := t.TempDir()
			err := entry.prepare(context.Background(), client, root, func(string) {})
			wantHosts := []string{huggingFaceHost, huggingFaceMirror}
			if test.wantErr == "" {
				wantHosts = append(wantHosts, "us.aws.cdn.hf.co")
				if err != nil || !entry.installed(root) {
					t.Fatalf("model served by an HTTPS CDN was not installed: %v", err)
				}
			} else if err == nil || !strings.Contains(err.Error(), test.wantErr) || entry.installed(root) {
				t.Fatalf("unexpected error or installed file: %v", err)
			}
			if !slices.Equal(requested, wantHosts) {
				t.Fatalf("unexpected redirect requests: %v", requested)
			}
		})
	}
}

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
