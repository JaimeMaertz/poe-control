package switchcli

import (
	"bufio"
	"net"
	"strings"
	"sync"
	"testing"
	"time"
)

// fakeSG250 answers like a Cisco SG250 as its CLI guide (Sx250 2.4.5) describes it, logged in over telnet
// with password authentication off, so the switch asks "User Name:" and "Password:" itself, with a banner
// built to look like prompts. Each piece is sent as its own write with a pause, so the client sees a
// prompt-like line at the very end of what it has read:
//
//   - the login banner holds "AVSW1#" and a line ending "login:", then stops until Enter is pressed (a long
//     banner does: "After 510 characters, press <Enter> to continue", admin guide p. 48);
//   - the welcome banner after login holds "=====>" and the real prompt's text;
//   - show running-config holds the banner again, with the same lines;
//   - write memory asks "Overwrite file [startup-config] ?[Yes/press any key for no]...." (CLI guide p. 351),
//     answered with one key.
type fakeSG250 struct {
	mu         sync.Mutex
	received   []string
	intoBanner bool // a line arrived while the login banner was waiting for Enter, and it wasn't Enter
}

const sg250Banner = "**** Example AV network ****\r\nAVSW1#"

func (f *fakeSG250) serve(c net.Conn) {
	defer c.Close()
	r := bufio.NewReader(c)
	say := func(parts ...string) {
		for _, p := range parts {
			c.Write([]byte(p))
			time.Sleep(30 * time.Millisecond) // each piece its own read on the other side
		}
	}
	line := func() string {
		l, err := r.ReadString('\n')
		if err != nil {
			return "\x00eof"
		}
		l = strings.TrimRight(l, "\r\n")
		f.mu.Lock()
		f.received = append(f.received, l)
		f.mu.Unlock()
		return l
	}
	host := "av-sw1"
	say("\r\n"+sg250Banner, "\r\nAuthorized users only. Please login:", "\r\n-- press <Enter> to continue --")
	if l := line(); l != "" {
		f.mu.Lock()
		f.intoBanner = true
		f.mu.Unlock()
		return
	}
	say("\r\n\r\nUser Name:")
	if line() != "admin" {
		return
	}
	say("Password:")
	if line() != "secret" {
		say("\r\n\r\nUser Name:")
		line()
		return
	}
	say("\r\nWelcome!\r\n=====>", "\r\n"+host+"#", "\r\n\r\n"+host+"#")
	mode := ""
	prompt := func() { say("\r\n" + host + mode + "#") }
	for {
		cmd := line()
		if cmd == "\x00eof" {
			return
		}
		say(cmd + "\r\n")
		switch {
		case cmd == "":
		case cmd == "terminal datadump":
		case cmd == "configure terminal" && mode == "":
			mode = "(config)"
		case strings.HasPrefix(cmd, "hostname ") && mode == "(config)":
			host = strings.TrimPrefix(cmd, "hostname ")
		case cmd == "power inline auto" && mode == "(config)":
			say("Port gi4 has no power budget left.\r\n") // a refusal in words no pattern has
		case cmd == "exit" && mode == "(config)":
			mode = ""
		case cmd == "exit" && mode == "":
			return
		case cmd == "show running-config":
			say("config-file-header\r\n"+host+"\r\nbanner login ^C\r\n"+sg250Banner,
				"\r\n"+host+"#",
				"\r\n^C\r\nip igmp snooping\r\n!\r\nend\r\n")
		case cmd == "write memory" && mode == "":
			say("Overwrite file [startup-config] ?[Yes/press any key for no]....")
			// "press any key": one key, no Enter (a Catalyst 1200 takes its answers so)
			if k, err := r.ReadByte(); err == nil && k == 'Y' {
				f.mu.Lock()
				f.received = append(f.received, "key Y")
				f.mu.Unlock()
				say("20-Nov-2026 15:30:01 %COPY-I-FILECPY: Files Copy - source URL running-config destination URL flash://startup-config\r\n",
					"20-Nov-2026 15:30:03 %COPY-N-TRAP: The copy operation was completed successfully\r\nCopy succeeded\r\n")
			}
		default:
			say("% Unrecognized command\r\n")
		}
		prompt()
	}
}

func startFakeSG250(t *testing.T) (*fakeSG250, string) {
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { ln.Close() })
	f := &fakeSG250{}
	go func() {
		for {
			c, err := ln.Accept()
			if err != nil {
				return
			}
			go f.serve(c)
		}
	}()
	return f, ln.Addr().String()
}

// A banner that looks like prompts and questions, at login and in the running configuration, doesn't
// derail the session.
func TestSG250Banner(t *testing.T) {
	old := loginStall
	loginStall = 600 * time.Millisecond
	t.Cleanup(func() { loginStall = old })

	f, addr := startFakeSG250(t)
	s, err := Open(Options{Host: addr, User: "admin", Password: "secret", Family: Cisco, Transport: "telnet"})
	if err != nil {
		f.mu.Lock()
		t.Fatalf("login: %v (sent %q, typed into the banner: %v)", err, f.received, f.intoBanner)
	}
	defer s.Close()
	if s.Prompt != "av-sw1#" {
		t.Errorf("prompt %q", s.Prompt)
	}

	cfg, err := s.RunningConfig()
	if err != nil || !strings.Contains(cfg, "AVSW1#") || !strings.HasSuffix(strings.TrimSpace(cfg), "end") {
		t.Errorf("running config cut short at a banner line: %q, %v", cfg, err)
	}

	// A new hostname: the next prompts start with it, and the session follows.
	if err := s.Configure([]string{"hostname av-sw2"}, nil); err != nil {
		t.Fatalf("configure: %v", err)
	}
	if s.current != "av-sw2#" {
		t.Errorf("after the rename, at %q", s.current)
	}
	if err := s.Save(); err != nil {
		t.Fatalf("save: %v", err)
	}
	if out, err := s.Run("show running-config"); err != nil || !strings.HasPrefix(out, "config-file-header") {
		t.Errorf("after save, next command got %q, %v", out, err)
	}

	f.mu.Lock()
	defer f.mu.Unlock()
	if f.intoBanner {
		t.Error("typed into the login banner")
	}
	got := strings.Join(f.received, "|")
	for _, want := range []string{"|admin|secret|", "write memory|key Y|show running-config"} {
		if !strings.Contains("|"+got, want) {
			t.Errorf("sent %q, missing %q", got, want)
		}
	}
}

// The SG250's save question is one the Cisco family answers.
func TestSG250SaveQuestion(t *testing.T) {
	if !Cisco.Confirm.MatchString("Overwrite file [startup-config] ?[Yes/press any key for no]....") {
		t.Error("the SG250's write question isn't recognised")
	}
	if !Cisco.Confirm.MatchString("Overwrite file [startup-config].... (Y/N)[N] ?") {
		t.Error("the C1300's write question isn't recognised")
	}
}
