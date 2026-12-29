package main

import (
	"archive/tar"
	"archive/zip"
	"bytes"
	"compress/bzip2"
	"compress/gzip"
	"context"
	"crypto/sha256"
	"crypto/sha512"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"hash"
	"io"
	"net/http"
	"os"
	"path"
	"path/filepath"
	"slices"
	"strings"
	"sync"
)

type manifest struct {
	Schema   int     `json:"schema"`
	Platform string  `json:"platform"`
	Assets   []asset `json:"assets"`
}

type asset struct {
	ID       string            `json:"id"`
	URL      string            `json:"url"`
	Checksum string            `json:"checksum"`
	Archive  string            `json:"archive"`
	Prefix   string            `json:"prefix"`
	Target   string            `json:"target"`
	Marker   string            `json:"marker"`
	Include  []string          `json:"include"`
	Exclude  []string          `json:"exclude"`
	Rename   map[string]string `json:"rename"`
}

type installedFile struct {
	Name string `json:"name"`
	Size int64  `json:"size"`
}

type receipt struct {
	Checksum string          `json:"checksum"`
	Files    []installedFile `json:"files"`
}

var errChecksumMismatch = errors.New("file checksum did not match the release manifest")

const (
	huggingFaceHost   = "huggingface.co"
	huggingFaceMirror = "hf-mirror.com"
)

type downloadBody struct {
	io.Reader
	interrupted bool
}

func (b *downloadBody) Read(buffer []byte) (int, error) {
	count, err := b.Reader.Read(buffer)
	if err != nil && !errors.Is(err, io.EOF) {
		b.interrupted = true
	}
	return count, err
}

func digestSHA256(data []byte) string {
	digest := sha256.Sum256(data)
	return fmt.Sprintf("sha256:%x", digest)
}

func (a asset) receiptPath(root string) string {
	name := sha256.Sum256([]byte(a.ID))
	return filepath.Join(root, ".voicebridge-assets", fmt.Sprintf("%x.json", name))
}

func (a asset) installed(root string) bool {
	data, err := os.ReadFile(a.receiptPath(root))
	if err != nil {
		return false
	}
	var saved receipt
	if json.Unmarshal(data, &saved) != nil || saved.Checksum != a.Checksum || len(saved.Files) == 0 {
		return false
	}
	for _, item := range saved.Files {
		file, err := localPath(root, item.Name)
		if err != nil {
			return false
		}
		info, err := os.Stat(file)
		if err != nil || !info.Mode().IsRegular() || info.Size() != item.Size {
			return false
		}
	}
	return true
}

func (a asset) saveReceipt(root string, files []installedFile) error {
	if len(files) == 0 {
		return errors.New("the archive did not contain any requested files")
	}
	if a.Marker != "" && !slices.ContainsFunc(files, func(file installedFile) bool { return file.Name == a.Marker }) {
		return fmt.Errorf("the archive did not contain %s", a.Marker)
	}
	data, err := json.Marshal(receipt{Checksum: a.Checksum, Files: files})
	if err != nil {
		return err
	}
	return atomicWrite(a.receiptPath(root), bytes.NewReader(data))
}

func prepareAssets(ctx context.Context, client *http.Client, root string, entries []asset, progress io.Writer) error {
	var group sync.WaitGroup
	var mu sync.Mutex
	var failures []error
	queue := make(chan asset)
	report := func(message string) {
		mu.Lock()
		fmt.Fprintln(progress, message)
		mu.Unlock()
	}
	for range min(5, len(entries)) {
		group.Add(1)
		go func() {
			defer group.Done()
			for entry := range queue {
				report("Preparing " + entry.ID)
				if err := entry.prepare(ctx, client, root, func(host string) {
					report("Retrying " + entry.ID + " via " + host)
				}); err != nil {
					mu.Lock()
					failures = append(failures, fmt.Errorf("%s: %w", entry.ID, err))
					mu.Unlock()
				}
			}
		}()
	}
	for _, entry := range entries {
		queue <- entry
	}
	close(queue)
	group.Wait()
	return errors.Join(failures...)
}

func (a asset) prepare(ctx context.Context, client *http.Client, root string, onFallback func(string)) error {
	request, err := http.NewRequestWithContext(ctx, "GET", a.URL, nil)
	if err != nil {
		return err
	}
	if request.URL.Scheme != "https" || request.URL.Hostname() == "" || request.URL.User != nil {
		return errors.New("dependency URL must use HTTPS without embedded credentials")
	}
	retry, err := a.download(client, request, root)
	if err == nil || !retry || !strings.EqualFold(request.URL.Host, huggingFaceHost) || ctx.Err() != nil {
		return err
	}

	mirror := request.Clone(ctx)
	mirror.URL.Host = huggingFaceMirror
	mirror.Host = mirror.URL.Host
	onFallback(mirror.URL.Host)
	if _, mirrorErr := a.download(client, mirror, root); mirrorErr != nil {
		return errors.Join(
			fmt.Errorf("%s: %w", request.URL.Host, err),
			fmt.Errorf("%s: %w", mirror.URL.Host, mirrorErr),
		)
	}
	return nil
}

func (a asset) download(client *http.Client, request *http.Request, root string) (retry bool, err error) {
	response, err := client.Do(request)
	if err != nil {
		return true, err
	}
	defer response.Body.Close()
	if response.StatusCode != http.StatusOK {
		return true, fmt.Errorf("download returned HTTP %d", response.StatusCode)
	}
	body := &downloadBody{Reader: response.Body}
	err = a.installVerified(root, body)
	return body.interrupted || errors.Is(err, errChecksumMismatch), err
}

func (a asset) installVerified(root string, source io.Reader) error {
	file, err := os.CreateTemp(root, ".voicebridge-download-")
	if err != nil {
		return err
	}
	defer os.Remove(file.Name())
	defer file.Close()
	algo, want, ok := strings.Cut(a.Checksum, ":")
	var digest hash.Hash
	switch algo {
	case "sha256":
		digest = sha256.New()
	case "sha512":
		digest = sha512.New()
	}
	if !ok || digest == nil || len(want) != digest.Size()*2 {
		return errors.New("dependency has an invalid checksum")
	}
	count, err := io.Copy(io.MultiWriter(file, digest), io.LimitReader(source, 1<<30))
	if err != nil {
		return err
	}
	if !strings.EqualFold(hex.EncodeToString(digest.Sum(nil)), want) {
		return errChecksumMismatch
	}
	if _, err := file.Seek(0, io.SeekStart); err != nil {
		return err
	}
	var files []installedFile
	switch a.Archive {
	case "zip":
		reader, err := zip.NewReader(file, count)
		if err != nil {
			return err
		}
		files, err = a.extractZip(root, reader)
		if err != nil {
			return err
		}
	case "tar.gz":
		reader, err := gzip.NewReader(file)
		if err != nil {
			return err
		}
		defer reader.Close()
		files, err = a.extractTar(root, tar.NewReader(reader))
		if err != nil {
			return err
		}
	case "tar.bz2":
		files, err = a.extractTar(root, tar.NewReader(bzip2.NewReader(file)))
		if err != nil {
			return err
		}
	case "":
		entry, err := installFile(root, a.Target, count, file)
		if err != nil {
			return err
		}
		files = []installedFile{entry}
	default:
		return fmt.Errorf("unknown archive format %q", a.Archive)
	}
	return a.saveReceipt(root, files)
}

func (a asset) mapped(name string) (string, bool) {
	if !strings.HasPrefix(name, a.Prefix) {
		return "", false
	}
	name = strings.TrimPrefix(name, a.Prefix)
	for _, excluded := range a.Exclude {
		if strings.HasPrefix(name, excluded) {
			return "", false
		}
	}
	if len(a.Include) != 0 && !slices.Contains(a.Include, name) {
		return "", false
	}
	if len(a.Rename) != 0 {
		mapped, ok := a.Rename[name]
		return a.Target + "/" + mapped, ok
	}
	if a.Target == "" {
		return name, true
	}
	return a.Target + "/" + name, true
}

func (a asset) extractZip(root string, reader *zip.Reader) ([]installedFile, error) {
	var written []installedFile
	for _, entry := range reader.File {
		if !entry.Mode().IsRegular() {
			continue
		}
		name, ok := a.mapped(entry.Name)
		if !ok {
			continue
		}
		data, err := entry.Open()
		if err != nil {
			return nil, err
		}
		file, err := installFile(root, name, int64(entry.UncompressedSize64), data)
		data.Close()
		if err != nil {
			return nil, err
		}
		written = append(written, file)
	}
	return written, nil
}

func (a asset) extractTar(root string, reader *tar.Reader) ([]installedFile, error) {
	var written []installedFile
	for {
		entry, err := reader.Next()
		if err == io.EOF {
			return written, nil
		}
		if err != nil {
			return nil, err
		}
		if entry.Typeflag != tar.TypeReg && entry.Typeflag != tar.TypeRegA {
			continue
		}
		name, ok := a.mapped(strings.TrimPrefix(entry.Name, "./"))
		if !ok {
			continue
		}
		file, err := installFile(root, name, entry.Size, reader)
		if err != nil {
			return nil, err
		}
		written = append(written, file)
	}
}

func localPath(root, name string) (string, error) {
	if name == "" || name == "." || path.Clean(name) != name || strings.HasPrefix(name, "../") ||
		name == ".." || strings.HasPrefix(name, "/") || strings.ContainsAny(name, "\\:") {
		return "", fmt.Errorf("invalid dependency path %q", name)
	}
	return filepath.Join(root, filepath.FromSlash(name)), nil
}

func installFile(root, name string, size int64, source io.Reader) (installedFile, error) {
	file, err := localPath(root, name)
	if err != nil {
		return installedFile{}, err
	}
	if err := atomicWrite(file, source); err != nil {
		return installedFile{}, err
	}
	return installedFile{Name: name, Size: size}, nil
}

func atomicWrite(name string, source io.Reader) error {
	dir := filepath.Dir(name)
	if err := os.MkdirAll(dir, 0700); err != nil {
		return err
	}
	file, err := os.CreateTemp(dir, ".voicebridge-write-")
	if err != nil {
		return err
	}
	defer os.Remove(file.Name())
	_, copyErr := io.Copy(file, source)
	closeErr := file.Close()
	if err := errors.Join(copyErr, closeErr); err != nil {
		return err
	}
	return os.Rename(file.Name(), name)
}
