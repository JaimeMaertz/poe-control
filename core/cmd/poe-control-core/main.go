// poe-control-core is the switch side of the poe-control window: one command per run, its answer one JSON
// object on stdout ({"error": "..."} and exit status 1 on failure).
//
//	poe-control-core init                                   this PC's subnets, where pinger and its database are
//	poe-control-core scan -subnets 172.22.0.0/24 -sweep F    the switches on them (the sweep is kept in F for read)
//	poe-control-core login -mac M -user U                    saves a switch login (password on stdin)
//	poe-control-core read -sweep F < targets.json            reads the switches: their ports, PoE and the diagram
//	poe-control-core do -sweep F -port P -action restart|off|on < target.json
//	poe-control-core save -sweep F < target.json             writes the running configuration to startup
//	poe-control-core version                                 the version, as plain text (also -version)
//
// targets.json is a list of {"host","mac","vendor"}; target.json is one. Logins are net-diagram's, kept in
// Windows Credential Manager as net-diagram:<MAC>, so a switch logged into in either tool works in both.
package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"

	netdiagram "github.com/JaimeMaertz/net-diagram"
	poecontrol "github.com/JaimeMaertz/poe-control/core"
)

// version is stamped at build time: go build -ldflags "-X main.version=v1.0.0". A plain build says dev.
var version = "dev"

func main() {
	if len(os.Args) < 2 {
		fail(errors.New("usage: poe-control-core init|scan|login|read|do|save|version [flags]"))
	}
	cmd := os.Args[1]
	if cmd == "version" || cmd == "-version" || cmd == "--version" {
		fmt.Println(version)
		return
	}
	fs := flag.NewFlagSet(cmd, flag.ExitOnError)
	pinger := fs.String("pinger", findPinger(), "pinger executable; its folder holds devices.json and oui.txt")
	subnets := fs.String("subnets", "", "comma-separated subnets to scan")
	sweepFile := fs.String("sweep", "", "the scan's sweep, saved by scan and read by read, do and save for IPs")
	mac := fs.String("mac", "", "the switch's MAC (login)")
	user := fs.String("user", "", "the login's user name (login)")
	port := fs.String("port", "", "the switch port (do)")
	action := fs.String("action", "", "restart, off or on (do)")
	fs.Parse(os.Args[2:])

	dir := filepath.Dir(*pinger)
	if exists(*pinger) {
		poecontrol.Pinger = *pinger
	}
	switch cmd {
	case "init":
		subs := netdiagram.LocalSubnets()
		if subs == nil {
			subs = []string{} // no IPv4 address yet: an empty list, not null
		}
		emit(map[string]any{"version": version, "subnets": subs, "pinger": *pinger, "pinger_found": exists(*pinger),
			"db": filepath.Join(dir, "devices.json")})
	case "scan":
		if !exists(*pinger) {
			fail(fmt.Errorf("pinger not found (looked for %s)", *pinger))
		}
		list := strings.Split(*subnets, ",")
		sw, err := netdiagram.RunSweep(*pinger, list)
		if err != nil {
			fail(err)
		}
		if *sweepFile != "" {
			b, _ := json.Marshal(sw)
			os.WriteFile(*sweepFile, b, 0o600)
		}
		db, _ := netdiagram.LoadDeviceDB(filepath.Join(dir, "devices.json"))
		netdiagram.FindSwitches(sw.Hosts, db, func(m string) bool {
			_, _, err := netdiagram.ReadCredential(netdiagram.LoginTarget(m))
			return err == nil
		})
		out := []netdiagram.Host{}
		for _, h := range sw.Hosts {
			if h.Vendor != "" {
				out = append(out, h)
			}
		}
		emit(map[string]any{"switches": out, "hosts": len(sw.Hosts)})
	case "login":
		m, ok := netdiagram.NormalizeMAC(*mac)
		if !ok || *user == "" {
			fail(errors.New("login needs -mac and -user, and the password on stdin"))
		}
		pw, _ := bufio.NewReader(os.Stdin).ReadString('\n')
		if err := netdiagram.WriteCredential(netdiagram.CredTarget(m), *user, strings.TrimRight(pw, "\r\n")); err != nil {
			fail(err)
		}
		emit(map[string]any{"saved": netdiagram.CredTarget(m)})
	case "read", "do", "save":
		db, err := netdiagram.LoadDeviceDB(filepath.Join(dir, "devices.json"))
		if err != nil {
			fail(err)
		}
		oui, _ := netdiagram.LoadOUI(filepath.Join(dir, "oui.txt"))
		arp := readSweep(*sweepFile)
		self := netdiagram.LocalMACs()
		in, _ := io.ReadAll(os.Stdin)
		switch cmd {
		case "read":
			var targets []poecontrol.Target
			if err := json.Unmarshal(in, &targets); err != nil || len(targets) == 0 {
				fail(fmt.Errorf("read takes a list of switches on stdin: %v", err))
			}
			emit(poecontrol.Read(targets, poecontrol.Credentials, db, oui, arp, self))
		case "do", "save":
			var t poecontrol.Target
			if err := json.Unmarshal(in, &t); err != nil || t.Host == "" {
				fail(fmt.Errorf("%s takes one switch on stdin: %v", cmd, err))
			}
			var res poecontrol.Result
			if cmd == "do" {
				res, err = poecontrol.Do(t, *port, poecontrol.Action(*action), poecontrol.Credentials, db, oui, arp, self)
			} else {
				res, err = poecontrol.Save(t, poecontrol.Credentials, db, oui, arp, self)
			}
			if err != nil {
				fail(err)
			}
			emit(res)
		}
	default:
		fail(fmt.Errorf("unknown command %q", cmd))
	}
}

func readSweep(path string) []netdiagram.ARP {
	if path == "" {
		return nil
	}
	b, err := os.ReadFile(path)
	if err != nil {
		return nil
	}
	var sw netdiagram.Sweep
	if json.Unmarshal(b, &sw) != nil {
		return nil
	}
	return poecontrol.SweepARP(sw.Hosts)
}

// findPinger looks where net-diagram does: on PATH, beside this program, then a pinger folder next to or above it.
func findPinger() string {
	name := "pinger"
	if runtime.GOOS == "windows" {
		name = "pinger.exe"
	}
	if p, err := exec.LookPath(name); err == nil {
		return p
	}
	exe, _ := os.Executable()
	for _, d := range []string{filepath.Dir(exe), filepath.Join(filepath.Dir(exe), "..", "pinger"),
		filepath.Join(filepath.Dir(exe), "..", "..", "pinger"), filepath.Join(filepath.Dir(exe), "..", "..", "..", "pinger")} {
		if p := filepath.Join(d, name); exists(p) {
			return filepath.Clean(p)
		}
	}
	return name
}

func exists(p string) bool { _, err := os.Stat(p); return err == nil }

func emit(v any) {
	enc := json.NewEncoder(os.Stdout)
	enc.SetEscapeHTML(false)
	enc.Encode(v)
}

func fail(err error) {
	emit(map[string]string{"error": err.Error()})
	os.Exit(1)
}
