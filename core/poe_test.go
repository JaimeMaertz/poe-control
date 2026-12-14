package poecontrol

import (
	"encoding/json"
	"errors"
	"reflect"
	"strings"
	"testing"

	netdiagram "github.com/JaimeMaertz/net-diagram"
)

// An M4250's running configuration after "no poe" on 0/8, cut to the lines that matter.
const netgearRunning = "interface 0/7\ncos-queue strict 5 6 7\nexit\ninterface  0/8\ncos-queue strict 5 6 7\nswitchport mode access\nptp clock e2e-transparent\nno poe\nexit\n"

func TestOffPorts(t *testing.T) {
	cases := []struct {
		vendor, config string
		want           []string
	}{
		{"Netgear", netgearRunning, []string{"0/8"}},
		{"Netgear", "interface 0/8\nno poe\nexit\ninterface 0/9\npoe reset\nexit\n", []string{"0/8"}},
		{"Cisco", "interface GigabitEthernet1/0/4\n power inline never\nexit\ninterface GigabitEthernet1/0/5\n power inline auto\nexit\n", []string{"gi1/0/4"}},
		{"TP-Link", "interface gigabitEthernet 1/0/5\n  power inline supply disable\n#\ninterface gigabitEthernet 1/0/6\n#\n", []string{"gi1/0/5"}},
		{"Netgear", "no poe\n", nil}, // outside any interface
	}
	for _, c := range cases {
		if got := OffPorts(c.vendor, c.config); !reflect.DeepEqual(got, c.want) {
			t.Errorf("%s: %v, want %v", c.vendor, got, c.want)
		}
	}
}

func TestPortKey(t *testing.T) {
	for in, want := range map[string]string{
		"0/8": "0/8", "GigabitEthernet1/0/5": "gi1/0/5", "gi1/0/5": "gi1/0/5", "Gi1/0/5": "gi1/0/5",
		"gigabitEthernet 1/0/5": "gi1/0/5", "Te1/0/25": "te1/0/25", "ten-gigabitEthernet 1/0/25": "te1/0/25",
	} {
		if got := PortKey(in); got != want {
			t.Errorf("PortKey(%q) = %q, want %q", in, got, want)
		}
	}
}

func TestLines(t *testing.T) {
	cases := []struct {
		vendor, port string
		a            Action
		want         [][]string
	}{
		// Measured on an M4250.
		{"Netgear", "0/8", Restart, [][]string{{"interface 0/8", "poe reset", "exit"}}},
		{"Netgear", "0/8", Off, [][]string{{"interface 0/8", "no poe", "exit"}}},
		{"Netgear", "0/8", On, [][]string{{"interface 0/8", "poe", "exit"}}},
		// C1300 CLI guide p. 1020: no reset command, so off then on.
		{"Cisco", "gi1/0/4", Restart, [][]string{{"interface gi1/0/4", "power inline never", "exit"}, {"interface gi1/0/4", "power inline auto", "exit"}}},
		// TL-SG3428XMP CLI guide p. 553.
		{"TP-Link", "Gi1/0/5", Off, [][]string{{"interface gigabitEthernet 1/0/5", "power inline supply disable", "exit"}}},
		{"TP-Link", "Gi1/0/5", Restart, [][]string{{"interface gigabitEthernet 1/0/5", "power inline supply disable", "exit"}, {"interface gigabitEthernet 1/0/5", "power inline supply enable", "exit"}}},
	}
	for _, c := range cases {
		got, err := Lines(c.vendor, c.port, c.a)
		if err != nil || !reflect.DeepEqual(got, c.want) {
			t.Errorf("%s %s %s: %v %v, want %v", c.vendor, c.port, c.a, got, err, c.want)
		}
	}
	if _, err := Lines("Aruba", "1/1/1", Off); err == nil {
		t.Error("an unsupported vendor was given lines")
	}
}

func loadSwitch(t *testing.T, vendor, dir, host string) netdiagram.Switch {
	t.Helper()
	out, err := netdiagram.LoadOutputs("testdata/" + dir)
	if err != nil {
		t.Fatal(err)
	}
	sw, err := netdiagram.Parse(vendor, host, out)
	if err != nil {
		t.Fatal(err)
	}
	return sw
}

// An M4250's saved reads (net-diagram's test data): every PoE port is listed, with its power, status and class.
func TestRowsFromSavedReads(t *testing.T) {
	sw := loadSwitch(t, "Netgear", "m4250", "172.22.0.4")
	snap := netdiagram.Build([]netdiagram.Switch{sw}, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil)
	rows := Rows(snap)
	poe, drawing := 0, 0
	for _, r := range rows {
		if r.PoE {
			poe++
			if r.Class == "" || r.Status == "" {
				t.Errorf("%s: PoE port without class or status: %+v", r.Port, r)
			}
		}
		if r.MilliWatts > 0 {
			drawing++
		}
	}
	if poe == 0 || drawing == 0 {
		t.Fatalf("%d PoE ports, %d drawing power, of %d rows", poe, drawing, len(rows))
	}
}

// Three TP-Link switches in a chain (net-diagram's saved reads): each link's two ports are marked uplinks,
// naming the switch at the other end.
func TestRowsMarkUplinks(t *testing.T) {
	a := loadSwitch(t, "TP-Link", "tl-sg3428xmp", "192.0.2.1")
	b := loadSwitch(t, "TP-Link", "tl-sg3428x-b", "192.0.2.2")
	c := loadSwitch(t, "TP-Link", "tl-sg3428x", "192.0.2.3")
	snap := netdiagram.Build([]netdiagram.Switch{a, b, c}, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil)
	if len(snap.Links) == 0 {
		t.Fatal("no links built")
	}
	ends := map[[2]string]bool{}
	for _, l := range snap.Links {
		ends[[2]string{l.FromSwitch, l.FromPort}] = true
		ends[[2]string{l.ToSwitch, l.ToPort}] = true
	}
	up := 0
	for _, r := range Rows(snap) {
		if ends[[2]string{r.Switch, r.Port}] != (r.Uplink != "") {
			t.Errorf("%s %s: uplink %q, link end %v", r.Switch, r.Port, r.Uplink, ends[[2]string{r.Switch, r.Port}])
		}
		if r.Uplink != "" {
			up++
		}
	}
	if up == 0 { // the XMP's Gi1/0/5 is a PoE port and a link (only the 10G links carry no PoE, so aren't rows)
		t.Error("no uplink row")
	}
}

// Read on saved output with configurations: a port off in running but not startup is OffInConfig and unsaved.
func TestReadUnsavedFromConfigs(t *testing.T) {
	out, err := netdiagram.LoadOutputs("testdata/m4250")
	if err != nil {
		t.Fatal(err)
	}
	startup := "interface 0/8\ncos-queue strict 5 6 7\nexit\n"
	stub(t, out, &startup)
	login := func(Target) (string, string, error) { return "u", "p", nil }

	res := Read([]Target{{Host: "172.22.0.4", MAC: "00:00:00:00:00:01", Vendor: "Netgear"}}, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil)
	st := res.Switches[0]
	if st.Error != "" || !st.UnsavedKnown || !reflect.DeepEqual(st.Unsaved, []string{"0/8"}) || !st.Measured {
		t.Fatalf("%+v", st)
	}
	found := false
	for _, r := range res.Rows {
		if r.Port == "0/8" {
			found = r.OffInConfig
		}
	}
	if !found || !strings.Contains(res.SVG, "<svg") {
		t.Errorf("0/8 not marked off, or no diagram (found %v)", found)
	}

	// Saved: nothing unsaved.
	startup = netgearRunning
	if st := Read([]Target{{Host: "172.22.0.4", Vendor: "Netgear"}}, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil).Switches[0]; len(st.Unsaved) != 0 {
		t.Errorf("unsaved after save: %v", st.Unsaved)
	}
}

// stub makes Read use saved output and a fake session whose configurations are netgearRunning and *startup.
func stub(t *testing.T, out map[string]string, startup *string) *fakeSession {
	t.Helper()
	f := &fakeSession{}
	oc, oo, oi, op := collect, open, identify, Pause
	t.Cleanup(func() { collect, open, identify, Pause = oc, oo, oi, op })
	collect = func(Target, string, string) (map[string]string, error) { return out, nil }
	open = func(Target, string, string) (session, error) {
		f.opens++
		if f.openErr != nil {
			return nil, f.openErr
		}
		f.config = map[string]string{configReads[0]: netgearRunning, configReads[1]: *startup}
		return f, nil
	}
	identify = func(Target) error { return f.identifyErr }
	Pause = 0
	return f
}

type fakeSession struct {
	opens       int
	sent        [][]string
	failAt      map[int]error // Configure call number (1-based, across sessions) -> its error
	runErr      error
	openErr     error
	identifyErr error
	config      map[string]string
	saves       int
}

func (f *fakeSession) Run(c string) (string, error) {
	if f.runErr != nil {
		return "", f.runErr
	}
	return f.config[c], nil
}
func (f *fakeSession) Configure(lines []string, _ func(string, string)) error {
	f.sent = append(f.sent, lines)
	return f.failAt[len(f.sent)]
}
func (f *fakeSession) Save() error  { f.saves++; return nil }
func (f *fakeSession) Close() error { return nil }

func m4250(t *testing.T) map[string]string {
	t.Helper()
	out, err := netdiagram.LoadOutputs("testdata/m4250")
	if err != nil {
		t.Fatal(err)
	}
	return out
}

var login = func(Target) (string, string, error) { return "u", "p", nil }

// Review finding: a config read that times out quotes the configuration's end in its error. It must only make
// the configurations "not read", never reach the switch's error, and the PoE rows must still be there.
func TestConfigReadErrorIsDroppedNotShown(t *testing.T) {
	startup := netgearRunning
	f := stub(t, m4250(t), &startup)
	f.runErr = errors.New(`"show running-config": timed out after 30s; last output: "snmp-server community s3cret"`)
	res := Read([]Target{{Host: "h", Vendor: "Netgear"}}, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil)
	st := res.Switches[0]
	b, _ := json.Marshal(res)
	if st.Error != "" || st.UnsavedKnown || strings.Contains(string(b), "s3cret") || len(res.Rows) == 0 {
		t.Errorf("error %q, unsaved known %v, rows %d, secret in JSON %v", st.Error, st.UnsavedKnown, len(res.Rows), strings.Contains(string(b), "s3cret"))
	}
}

// Review finding: a refused config read (its text, no interface section) is "not read", not "saved".
func TestRefusedConfigIsNotRead(t *testing.T) {
	startup := "% Unrecognized command"
	stub(t, m4250(t), &startup)
	if st := Read([]Target{{Host: "h", Vendor: "Netgear"}}, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil).Switches[0]; st.UnsavedKnown {
		t.Errorf("a refused startup read counted as read: %+v", st)
	}
}

// Review finding: a Cisco restart whose "on" fails is retried once; if that fails too, the switch is still
// read again and the port is reported left off.
func TestRestartOnFailsIsRetriedThenReported(t *testing.T) {
	startup := netgearRunning
	f := stub(t, m4250(t), &startup)
	f.failAt = map[int]error{2: errors.New("connection closed by the switch")}
	tgt := Target{Host: "h", MAC: "00:00:00:00:00:01", Vendor: "Cisco"}
	res, err := Do(tgt, "gi10", Restart, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil)
	if res.ActionError != "" || len(f.sent) != 3 || f.sent[2][1] != "power inline auto" {
		t.Errorf("retry: err %v, action error %q, sent %v", err, res.ActionError, f.sent)
	}

	cisco, err := netdiagram.LoadOutputs("testdata/c1300-guide")
	if err != nil {
		t.Fatal(err)
	}
	f = stub(t, cisco, &startup)
	f.failAt = map[int]error{2: errors.New("refused"), 3: errors.New("refused again")}
	res, err = Do(tgt, "gi10", Restart, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil)
	if err != nil || !strings.Contains(res.ActionError, "left OFF") || len(res.Switches) != 1 || len(res.Rows) == 0 {
		t.Errorf("left off: err %v, action error %q, switches %d, rows %d", err, res.ActionError, len(res.Switches), len(res.Rows))
	}
}

// Review finding: nothing is sent when the address now answers from another switch.
func TestWrongSwitchSendsNothing(t *testing.T) {
	startup := netgearRunning
	f := stub(t, m4250(t), &startup)
	f.identifyErr = errors.New("h now answers from 11:22:33:44:55:66")
	if _, err := Do(Target{Host: "h", MAC: "00:00:00:00:00:01", Vendor: "Netgear"}, "0/8", Off, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil); err == nil || len(f.sent) != 0 || f.opens != 0 {
		t.Errorf("err %v, sent %v, opens %d", err, f.sent, f.opens)
	}
	if _, err := Save(Target{Host: "h", MAC: "00:00:00:00:00:01", Vendor: "Netgear"}, login, netdiagram.DeviceDB{}, netdiagram.OUI{}, nil, nil); err == nil || f.saves != 0 {
		t.Errorf("save: err %v, saves %d", err, f.saves)
	}
}
