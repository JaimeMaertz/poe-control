package switchcli

import (
	"errors"
	"slices"
	"strings"
	"testing"
)

// A refusal in new words stops the block, says what the switch answered, and leaves configuration mode.
func TestConfigureStopsOnUnknownReply(t *testing.T) {
	f, addr := startFakeSG250(t)
	s, err := Open(Options{Host: addr, User: "admin", Password: "secret", Family: Cisco, Transport: "telnet"})
	if err != nil {
		t.Fatal(err)
	}
	defer s.Close()
	err = s.Configure([]string{"power inline auto", "hostname av-sw2"}, nil)
	var ce *CommandError
	if !errors.As(err, &ce) || !ce.Unknown || !strings.Contains(err.Error(), "no power budget left") {
		t.Fatalf("want the unknown reply to stop it, got %v", err)
	}
	if s.current != "av-sw1#" {
		t.Errorf("left in a mode: %q", s.current)
	}
	f.mu.Lock()
	defer f.mu.Unlock()
	if slices.Contains(f.received, "hostname av-sw2") {
		t.Error("the line after the unknown reply was sent")
	}
}

// Replies as real switches give them (a Catalyst 1300 and 1200, an M4250), and what must stay unknown.
func TestUnknownLines(t *testing.T) {
	for _, c := range []struct {
		family                   *Family
		command, reply, answered string
		unknown                  int
	}{
		{Cisco, "power inline never", "01-Jan-2026 12:00:00 %LINK-W-Down:  gi1/0/5\npower inline never", "", 0},
		{Cisco, "exit", "01-Jan-2026 12:00:10 %LINK-I-Up:  gi1/0/12\n01-Jan-2026 12:00:10 %STP-W-PORTSTATUS: gi1/0/8: STP status Forwarding\nexit", "", 0},
		{Cisco, "power inline never", "p", "", 0},
		{Cisco, "ip igmp snooping vlan 1 static 224.0.0.230 interface gi1-18",
			"ip igmp snooping vlan 1 static 224.0.0.230 interface SW1(config)#$ping vlan 1 static 224.0.0.230 interface gi1-18", "", 0},
		{Cisco, "write memory", "01-Jan-2026 12:00:01 %COPY-N-TRAP: The copy operation was completed successfully", "Y", 0},
		{Netgear, "write memory", "Config file 'startup-config' created successfully .\n\nConfiguration Saved!", "y", 0},

		{Cisco, "power inline auto", "01-Jan-2026 12:00:03 %AAA-E-SOMETHING: failed", "", 1},
		{Cisco, "power inline auto", "Not enough power", "", 1},
		{Netgear, "poe reset", "Port is busy", "", 1},
		{Netgear, "write memory", "Configuration Not Saved!", "y", 1},
		{Netgear, "write memory", "No space left", "y", 1},
	} {
		if got := (&Switch{Family: c.family}).unknownLines(c.command, c.reply, c.answered); len(got) != c.unknown {
			t.Errorf("%q answered %q: unknown %q, want %d", c.command, c.reply, got, c.unknown)
		}
	}
}

func TestIsShow(t *testing.T) {
	for c, want := range map[string]bool{"show vlan": true, "do show vlan": true, "sh run": true, "s": false, "shutdown": false, "": false} {
		if isShow(c) != want {
			t.Errorf("isShow(%q) = %v", c, !want)
		}
	}
}
