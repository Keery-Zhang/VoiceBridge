package main

import (
	"path/filepath"
	"testing"
	"time"
)

func TestWindowLeaseDoesNotConfirmAnUnresponsiveWindow(t *testing.T) {
	path := filepath.Join(t.TempDir(), "window.lock")
	owner, activated, err := acquireWindowLease(path, time.Second)
	if err != nil || activated || owner == nil {
		t.Fatalf("open first lease: lease=%v activated=%v err=%v", owner, activated, err)
	}
	defer owner.Close()

	lease, activated, err := acquireWindowLease(path, 100*time.Millisecond)
	if lease != nil {
		lease.Close()
	}
	if err == nil || activated || lease != nil {
		t.Fatalf("unconfirmed window was accepted: lease=%v activated=%v err=%v", lease, activated, err)
	}

	if err := owner.Close(); err != nil {
		t.Fatal(err)
	}
	lease, activated, err = acquireWindowLease(path, time.Second)
	if err != nil || activated || lease == nil {
		t.Fatalf("reopen stale lease: lease=%v activated=%v err=%v", lease, activated, err)
	}
	lease.Close()
}
