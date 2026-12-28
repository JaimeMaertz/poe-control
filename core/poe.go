// Package poecontrol reads switches' PoE ports and restarts, turns off or turns on the power on one, for the
// poe-control window. Reads go through net-diagram (its scan, saved logins, collectors and map); changes go
// through internal/switchcli, net-diagram's switch session with configuration mode and save added. Every action is followed by a fresh read of that switch, so what the
// window shows is what the switch says, not what was sent.
package poecontrol

import (
	"errors"
	"fmt"
	"regexp"
	"sort"
	"strings"
	"time"

	netdiagram "github.com/JaimeMaertz/net-diagram"
	"github.com/JaimeMaertz/poe-control/core/internal/switchcli"
)

// Action is what to do to a port's power.
type Action string

const (
	Restart Action = "restart"
	Off     Action = "off"
	On      Action = "on"
)

// Target is one switch, as the scan found it.
type Target struct {
	Host   string `json:"host"`
	MAC    string `json:"mac"` // its login is saved under this MAC (net-diagram's names, shared with it)
	Vendor string `json:"vendor"`
}

// SwitchState is one switch after a read.
type SwitchState struct {
	Target
	Title    string `json:"title"`
	Model    string `json:"model,omitempty"`
	Firmware string `json:"firmware,omitempty"`
	// OffPorts are the ports whose PoE the running configuration turns off.
	OffPorts []string `json:"off_ports,omitempty"`
	// Unsaved are the ports whose PoE setting differs between the running and startup configurations: a
	// restart of the switch would change them back. UnsavedKnown is false when the configurations weren't read.
	Unsaved      []string `json:"unsaved,omitempty"`
	UnsavedKnown bool     `json:"unsaved_known"`
	// Measured is false for a vendor whose PoE commands come only from its CLI guide.
	Measured bool   `json:"measured"`
	Error    string `json:"error,omitempty"`
}

// Row is one switch port in the device list.
type Row struct {
	Switch      string   `json:"switch"` // the switch's host
	SwitchTitle string   `json:"switch_title"`
	Port        string   `json:"port"`
	Up          bool     `json:"up"`
	PoE         bool     `json:"poe"` // the switch lists the port in its PoE table
	Status      string   `json:"status,omitempty"`
	MilliWatts  int      `json:"mw"`
	Class       string   `json:"class,omitempty"`
	OffInConfig bool     `json:"off_in_config,omitempty"`
	Devices     []Device `json:"devices,omitempty"`
	Uplink      string   `json:"uplink,omitempty"` // the switch at the other end of a switch-to-switch link
	Self        bool     `json:"self,omitempty"`   // this PC is on this port
	Beyond      bool     `json:"beyond,omitempty"` // devices seen here sit behind a switch that wasn't read
}

// Device is one box on a port, named from pinger's database.
type Device struct {
	Name         string `json:"name"`
	IP           string `json:"ip,omitempty"`
	MAC          string `json:"mac,omitempty"`
	Model        string `json:"model,omitempty"`
	Manufacturer string `json:"manufacturer,omitempty"`
	AccessPoint  bool   `json:"access_point,omitempty"`
}

// Result is a read: the switches, every port, and the diagram.
type Result struct {
	Switches []SwitchState `json:"switches"`
	Rows     []Row         `json:"rows"`
	SVG      string        `json:"svg,omitempty"`
	// ActionError is set when an action or a save failed after logging in: the read beside it shows the
	// switch as it is now, whatever part of the action went through.
	ActionError string `json:"action_error,omitempty"`
}

// Login is how the switch's saved login is read; Credentials is net-diagram's Credential Manager store.
type Login func(t Target) (user, password string, err error)

// Credentials reads the login net-diagram saved for the switch's MAC (Windows Credential Manager).
func Credentials(t Target) (string, string, error) {
	mac, ok := netdiagram.NormalizeMAC(t.MAC)
	if !ok {
		return "", "", fmt.Errorf("%s: no MAC to find its login by", t.Host)
	}
	return netdiagram.ReadCredential(netdiagram.LoginTarget(mac))
}

// configReads find ports switched off and unsaved changes. The configurations can hold secrets: they are
// searched here for PoE lines and never returned, saved or put in an error message.
var configReads = []string{"show running-config", "show startup-config"}

// collect is net-diagram's read of one switch.
var collect = func(t Target, user, password string) (map[string]string, error) {
	return netdiagram.Collect(t.Vendor, t.Host, user, password)
}

// readConfigs reads the running and startup configurations on a session of their own (NETGEAR, Cisco). Any
// failure is only "not read": its text is dropped, since a timeout's message quotes the configuration's end.
// A configuration with no interface section (a refusal's text, a switch with no startup file) is not read
// either.
var readConfigs = func(t Target, user, password string) (running, startup string, ok bool) {
	if t.Vendor == "TP-Link" {
		return "", "", false
	}
	s, err := open(t, user, password)
	if err != nil {
		return "", "", false
	}
	defer s.Close()
	run, err1 := s.Run(configReads[0])
	start, err2 := s.Run(configReads[1])
	if err1 != nil || err2 != nil || !hasInterface(run) || !hasInterface(start) {
		return "", "", false
	}
	return run, start, true
}

func hasInterface(cfg string) bool {
	for _, ln := range strings.Split(cfg, "\n") {
		if strings.HasPrefix(strings.ToLower(strings.TrimSpace(ln)), "interface ") {
			return true
		}
	}
	return false
}

// Read reads every target and builds the map. A switch that can't be read is listed with its error; the rest
// are still read. db and oui are pinger's database and OUI list; arp gives IPs the switches don't know (the
// scan's sweep); self is this PC's MACs (netdiagram.LocalMACs).
func Read(targets []Target, login Login, db netdiagram.DeviceDB, oui netdiagram.OUI, arp []netdiagram.ARP, self map[string][]string) Result {
	var res Result
	var switches []netdiagram.Switch
	configs := map[string][2]string{}
	for _, t := range targets {
		st := SwitchState{Target: t, Measured: measured[t.Vendor]}
		user, pw, err := login(t)
		if err == nil {
			var out map[string]string
			if out, err = collect(t, user, pw); err == nil {
				var sw netdiagram.Switch
				if sw, err = netdiagram.Parse(t.Vendor, t.Host, out); err == nil {
					switches = append(switches, sw)
					st.Model, st.Firmware = sw.Model, sw.Firmware
					if run, start, ok := readConfigs(t, user, pw); ok {
						configs[t.Host] = [2]string{run, start}
					}
				}
			}
		}
		if err != nil {
			st.Error = err.Error()
		}
		res.Switches = append(res.Switches, st)
	}
	snap := netdiagram.Build(switches, db, oui, arp, self)
	netdiagram.MarkGateways(&snap, db, netdiagram.LocalGateways())
	res.Rows = Rows(snap)
	for i := range res.Switches {
		st := &res.Switches[i]
		for _, sw := range snap.Switches {
			if sw.Host == st.Host {
				st.Title = sw.Title()
			}
		}
		if c, ok := configs[st.Host]; ok {
			st.OffPorts = OffPorts(st.Vendor, c[0])
			st.Unsaved = diff(st.OffPorts, OffPorts(st.Vendor, c[1]))
			st.UnsavedKnown = true
			for j := range res.Rows {
				r := &res.Rows[j]
				if r.Switch == st.Host && contains(st.OffPorts, r.Port) {
					r.OffInConfig = true
				}
			}
		}
	}
	if len(switches) > 0 {
		res.SVG = netdiagram.SVG(snap)
	}
	return res
}

// Rows lists every port that has a device on it or is in the switch's PoE table, switch by switch, in port
// order.
func Rows(snap netdiagram.Snapshot) []Row {
	var rows []Row
	uplink := map[[2]string]string{}
	for _, l := range snap.Links {
		to := l.ToName
		for _, sw := range snap.Switches {
			if sw.Host == l.ToSwitch {
				to = sw.Title()
			}
		}
		if to == "" {
			to = l.ToSwitch
		}
		uplink[[2]string{l.FromSwitch, l.FromPort}] = to
		if l.ToSwitch != "" {
			from := l.FromSwitch
			for _, sw := range snap.Switches {
				if sw.Host == l.FromSwitch {
					from = sw.Title()
				}
			}
			uplink[[2]string{l.ToSwitch, l.ToPort}] = from
		}
	}
	for _, sw := range snap.Switches {
		for _, p := range sw.Ports {
			r := Row{Switch: sw.Host, SwitchTitle: sw.Title(), Port: p.Name, Up: p.Up, PoE: p.PoEStatus != "",
				Status: p.PoEStatus, MilliWatts: p.PoEmW, Class: p.PoEClass, Uplink: uplink[[2]string{sw.Host, p.Name}]}
			for _, d := range snap.Devices {
				if d.Switch != sw.Host || d.Port != p.Name {
					continue
				}
				dev := Device{Name: d.Name, Model: d.Model, Manufacturer: d.Manufacturer, AccessPoint: d.AccessPoint != ""}
				if len(d.Interfaces) > 0 {
					dev.MAC, dev.IP = d.Interfaces[0].MAC, d.Interfaces[0].IP
				}
				r.Devices = append(r.Devices, dev)
				r.Self = r.Self || d.Self
				r.Beyond = r.Beyond || d.Beyond
			}
			if r.PoE || len(r.Devices) > 0 {
				rows = append(rows, r)
			}
		}
	}
	return rows
}

// Lines are the configuration-mode lines for an action, per vendor. A Cisco or TP-Link restart has no single
// command (neither CLI guide has one): it is off, a pause, then on, sent by Do as two batches.
func Lines(vendor, port string, a Action) ([][]string, error) {
	iface := "interface " + port
	var off, on, reset []string
	switch vendor {
	case "Netgear":
		off, on, reset = []string{"no poe"}, []string{"poe"}, []string{"poe reset"}
	case "Cisco":
		off, on = []string{"power inline never"}, []string{"power inline auto"}
	case "TP-Link":
		iface = "interface " + tplinkInterface(port)
		off, on = []string{"power inline supply disable"}, []string{"power inline supply enable"}
	default:
		return nil, fmt.Errorf("PoE control on a %s switch isn't supported", vendor)
	}
	batch := func(l []string) []string { return append(append([]string{iface}, l...), "exit") }
	switch a {
	case Off:
		return [][]string{batch(off)}, nil
	case On:
		return [][]string{batch(on)}, nil
	case Restart:
		if reset != nil {
			return [][]string{batch(reset)}, nil
		}
		return [][]string{batch(off), batch(on)}, nil
	}
	return nil, fmt.Errorf("unknown action %q", a)
}

// measured says which vendors' PoE commands have been run on a real switch (a NETGEAR M4250: poe reset,
// no poe, poe). The others come from their CLI guides: C1300 p. 1020, TL-SG3428XMP
// p. 553.
var measured = map[string]bool{"Netgear": true}

// tplinkInterface turns a port as TP-Link lists it ("Gi1/0/5") into its interface command's form
// ("gigabitEthernet 1/0/5", TL-SG3428XMP CLI guide p. 553).
func tplinkInterface(port string) string {
	m := regexp.MustCompile(`^(?i)(gi|te|tw|fa)[a-z]*\s*([0-9/]+)$`).FindStringSubmatch(port)
	if m == nil {
		return port
	}
	return map[string]string{"gi": "gigabitEthernet", "te": "ten-gigabitEthernet", "tw": "two-point-five-gigabitEthernet", "fa": "fastEthernet"}[strings.ToLower(m[1])] + " " + m[2]
}

// Pause is the time between Off and On in a restart that has no single command, and before the read that
// follows any action (the NETGEAR still reported its old power straight after "no poe").
var Pause = 3 * time.Second

// open logs in for a change: NETGEAR over telnet, else SSH (as net-diagram reads it); Cisco over SSH.
// session is what poe-control needs of a switch session (switchcli's Switch).
type session interface {
	Run(command string) (string, error)
	Configure(commands []string, each func(command, output string)) error
	Save() error
	Close() error
}

var open = func(t Target, user, password string) (session, error) {
	fam, err := family(t.Vendor)
	if err != nil {
		return nil, err
	}
	o := switchcli.Options{Host: t.Host, User: user, Password: password, Family: fam}
	s, err := switchcli.Open(o)
	if err == nil {
		return s, nil
	}
	if errors.Is(err, switchcli.ErrAuth) || t.Vendor != "Netgear" {
		return nil, err
	}
	o.Transport = "ssh"
	s, err2 := switchcli.Open(o)
	if err2 == nil {
		return s, nil
	}
	if errors.Is(err2, switchcli.ErrAuth) {
		return nil, err2
	}
	return nil, fmt.Errorf("telnet: %v; SSH: %v", err, err2)
}

func family(vendor string) (*switchcli.Family, error) {
	switch vendor {
	case "Netgear":
		return switchcli.Netgear, nil
	case "Cisco":
		return switchcli.Cisco, nil
	}
	return nil, fmt.Errorf("changing PoE on a %s switch isn't supported yet (no TP-Link session for changes)", vendor)
}

// Pinger is the pinger executable Identify uses to find the MAC answering at a switch's address.
var Pinger string

// identify checks that the switch answering at t.Host is still the one that was read (its MAC), before
// anything is changed: a DHCP-addressed switch that restarted could have handed its address to another.
var identify = func(t Target) error {
	want, ok := netdiagram.NormalizeMAC(t.MAC)
	if !ok {
		return fmt.Errorf("%s: no MAC to check the switch by", t.Host)
	}
	if Pinger == "" {
		return fmt.Errorf("%s: pinger not found, so the switch can't be checked before changing it", t.Host)
	}
	sw, err := netdiagram.RunSweep(Pinger, []string{t.Host})
	if err != nil {
		return fmt.Errorf("%s: checking the switch: %w", t.Host, err)
	}
	for _, h := range sw.Hosts {
		if h.IP == t.Host {
			if got, _ := netdiagram.NormalizeMAC(h.MAC); got == want {
				return nil
			} else if got != "" {
				return fmt.Errorf("%s now answers from %s, not %s (the switch that was read): scan and read again", t.Host, got, want)
			}
		}
	}
	return fmt.Errorf("%s didn't answer", t.Host)
}

// Do sends an action for one port, then reads the switch again (after Pause) and returns its state. An error
// before anything was sent (no login, wrong switch) is returned as the error. Once logged in, the switch is
// always read again, and a failure is Result.ActionError: a restart whose "on" fails is retried once, and
// otherwise reported as leaving the port off.
func Do(t Target, port string, a Action, login Login, db netdiagram.DeviceDB, oui netdiagram.OUI, arp []netdiagram.ARP, self map[string][]string) (Result, error) {
	batches, err := Lines(t.Vendor, port, a)
	if err != nil {
		return Result{}, err
	}
	user, pw, err := login(t)
	if err != nil {
		return Result{}, err
	}
	if err := identify(t); err != nil {
		return Result{}, err
	}
	s, err := open(t, user, pw)
	if err != nil {
		return Result{}, err
	}
	var actionErr error
	for i, b := range batches {
		if i > 0 {
			time.Sleep(Pause)
		}
		if err := s.Configure(b, nil); err != nil {
			if i == 0 {
				actionErr = fmt.Errorf("%s %s: %w", t.Host, port, err)
				break
			}
			// The off went through: try the on again once, on a new session if this one dropped.
			s.Close()
			if s, err = open(t, user, pw); err == nil {
				err = s.Configure(b, nil)
			}
			if err != nil {
				actionErr = fmt.Errorf("%s %s: turned off, but turning it back on failed, so the port may be left OFF: %w", t.Host, port, err)
				break
			}
		}
	}
	if s != nil {
		s.Close()
	}
	time.Sleep(Pause)
	res := Read([]Target{t}, login, db, oui, arp, self)
	if actionErr != nil {
		res.ActionError = actionErr.Error()
	}
	return res, nil
}

// Save writes the whole running configuration to startup (every unsaved change on the switch, not only PoE),
// then reads the switch again.
func Save(t Target, login Login, db netdiagram.DeviceDB, oui netdiagram.OUI, arp []netdiagram.ARP, self map[string][]string) (Result, error) {
	user, pw, err := login(t)
	if err != nil {
		return Result{}, err
	}
	if err := identify(t); err != nil {
		return Result{}, err
	}
	s, err := open(t, user, pw)
	if err != nil {
		return Result{}, err
	}
	err = s.Save()
	s.Close()
	res := Read([]Target{t}, login, db, oui, arp, self)
	if err != nil {
		res.ActionError = fmt.Sprintf("%s: save: %v", t.Host, err)
	}
	return res, nil
}

// OffPorts lists the ports a configuration turns PoE off on: NETGEAR "no poe", Cisco "power inline never",
// TP-Link "power inline supply disable", each under its interface. Ports are given in the form the switch's
// port list uses, sorted.
func OffPorts(vendor, config string) []string {
	marker := map[string]string{"Netgear": "no poe", "Cisco": "power inline never", "TP-Link": "power inline supply disable"}[vendor]
	if marker == "" {
		return nil
	}
	var off []string
	iface := ""
	for _, ln := range strings.Split(strings.ReplaceAll(config, "\r", ""), "\n") {
		t := strings.TrimSpace(ln)
		switch {
		case strings.HasPrefix(strings.ToLower(t), "interface "):
			iface = strings.TrimSpace(t[len("interface "):])
		case t == "exit" || t == "!" || t == "#" || t == "":
			iface = ""
		case iface != "" && strings.EqualFold(t, marker):
			off = append(off, PortKey(iface))
		}
	}
	sort.Strings(off)
	return off
}

// PortKey is a port name in one form, whatever form a list or a configuration gives it in: "0/8", "gi1/0/5"
// (from "GigabitEthernet1/0/5", "gi1/0/5", "Gi1/0/5" or "gigabitEthernet 1/0/5").
func PortKey(name string) string {
	m := regexp.MustCompile(`^([A-Za-z-]*)\s*([0-9][0-9/.]*)$`).FindStringSubmatch(strings.TrimSpace(name))
	if m == nil {
		return strings.ToLower(name)
	}
	prefix := strings.ToLower(m[1])
	switch {
	case strings.HasPrefix(prefix, "ten") || strings.HasPrefix(prefix, "te"):
		prefix = "te"
	case strings.HasPrefix(prefix, "two"), strings.HasPrefix(prefix, "tw"):
		prefix = "tw"
	case len(prefix) > 2:
		prefix = prefix[:2]
	}
	return prefix + m[2]
}

func contains(list []string, port string) bool {
	k := PortKey(port)
	for _, p := range list {
		if p == k {
			return true
		}
	}
	return false
}

func diff(a, b []string) []string {
	in := func(l []string, x string) bool {
		for _, y := range l {
			if y == x {
				return true
			}
		}
		return false
	}
	var d []string
	for _, x := range a {
		if !in(b, x) {
			d = append(d, x)
		}
	}
	for _, x := range b {
		if !in(a, x) {
			d = append(d, x)
		}
	}
	sort.Strings(d)
	return d
}

// SweepARP turns a scan's hosts into MAC→IP pairs for Read.
func SweepARP(hosts []netdiagram.Host) []netdiagram.ARP {
	var arp []netdiagram.ARP
	for _, h := range hosts {
		if h.MAC != "" {
			arp = append(arp, netdiagram.ARP{MAC: h.MAC, IP: h.IP})
		}
	}
	return arp
}
