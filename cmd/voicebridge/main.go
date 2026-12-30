package main

import (
	"archive/zip"
	"bytes"
	"context"
	_ "embed"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"time"
)

//go:embed payload/application.zip
var application []byte

//go:embed payload/windows-x64.json
var dependencyManifest []byte

var version = "development"

func main() {
	if err := run(); err != nil {
		showFailure(err)
		os.Exit(1)
	}
}

func run() error {
	flags := flag.NewFlagSet("VoiceBridge", flag.ContinueOnError)
	root := flags.String("data-dir", "", "Use this directory for the app and offline assets")
	prepareOnly := flags.Bool("prepare-only", false, "Prepare the local installation without opening the window")
	offline := flags.Bool("offline", false, "Fail if a dependency is missing instead of downloading it")
	selfTest := flags.String("self-test", "", "Run the app self-test and write its report here")
	showVersion := flags.Bool("version", false, "Display the launcher version")
	if err := flags.Parse(os.Args[1:]); err != nil {
		return err
	}
	if *showVersion {
		fmt.Println(version)
		return nil
	}
	var windowLease *os.File
	if !*prepareOnly && *selfTest == "" {
		lease, activated, err := beginWindowLaunch()
		if err != nil || activated {
			return err
		}
		windowLease = lease
		if windowLease != nil {
			defer windowLease.Close()
		}
	}
	useProfile := *root == ""
	if useProfile {
		location, err := os.UserCacheDir()
		if err != nil {
			return fmt.Errorf("find the local application data directory: %w", err)
		}
		*root = filepath.Join(location, "VoiceBridge")
	}
	base, err := filepath.Abs(*root)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(base, 0700); err != nil {
		return err
	}
	release, err := lockPreparation(base)
	if err != nil {
		return err
	}
	locked := true
	defer func() {
		if locked {
			release()
		}
	}()

	var manifest manifest
	if err := json.Unmarshal(dependencyManifest, &manifest); err != nil {
		return fmt.Errorf("read embedded dependency manifest: %w", err)
	}
	if manifest.Schema != 1 || manifest.Platform != "windows-amd64" {
		return errors.New("the embedded dependency manifest is not compatible")
	}
	var legacy []string
	if useProfile {
		legacy = legacyInstallations(base)
		if err := migrateSettings(base, legacy); err != nil {
			return fmt.Errorf("migrate VoiceBridge settings: %w", err)
		}
	}
	var pending []asset
	for _, entry := range manifest.Assets {
		if !entry.installed(base) && !entry.reuseLocalFile(base, legacy) {
			pending = append(pending, entry)
		}
	}
	if *offline && len(pending) != 0 {
		return fmt.Errorf("%d components are missing or incomplete, so offline startup is unavailable", len(pending))
	}
	var progress io.Writer = io.Discard
	if len(pending) != 0 {
		progress = showPreparation()
		fmt.Fprintf(progress, "VoiceBridge first-run preparation (%d missing components)\n", len(pending))
		fmt.Fprintf(progress, "Destination: %s\n", base)
	}
	if err := installApplication(base); err != nil {
		return err
	}
	if err := prepareAssets(context.Background(), dependencyClient(), base, pending, progress); err != nil {
		fmt.Fprintln(progress, err)
		return fmt.Errorf("preparation did not finish. Run VoiceBridge again to retry missing files: %w", err)
	}
	release()
	locked = false
	if *prepareOnly {
		return nil
	}
	args := []string{filepath.Join(base, "VoiceBridge.dll")}
	if *selfTest != "" {
		output, err := filepath.Abs(*selfTest)
		if err != nil {
			return err
		}
		args = append(args, "--self-test", output)
	}
	return launchApplication(base, args, *selfTest != "", windowLease)
}

func dependencyClient() *http.Client {
	return &http.Client{
		Timeout: 8 * time.Minute,
		CheckRedirect: func(req *http.Request, chain []*http.Request) error {
			if len(chain) >= 10 || req.URL.Scheme != "https" {
				return errors.New("download redirected outside HTTPS")
			}
			if len(chain) > 0 && strings.EqualFold(chain[0].URL.Hostname(), huggingFaceMirror) &&
				strings.EqualFold(req.URL.Hostname(), huggingFaceHost) {
				return errors.New("HF-Mirror redirected back to huggingface.co")
			}
			return nil
		},
	}
}

func installApplication(root string) error {
	entry := asset{ID: "application", Checksum: digestSHA256(application), Archive: "zip"}
	if entry.installed(root) {
		return nil
	}
	reader, err := zip.NewReader(bytes.NewReader(application), int64(len(application)))
	if err != nil {
		return err
	}
	files, err := entry.extractZip(root, reader)
	if err != nil {
		return err
	}
	return entry.saveReceipt(root, files)
}
