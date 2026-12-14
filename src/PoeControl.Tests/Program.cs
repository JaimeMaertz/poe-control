// The Core checks. Prints PASS/FAIL per check; exit 0 when all pass, 1 otherwise.
// testdata/read-two-switches.json is poe-control-core's answer for net-diagram's two-switch sample (two M4250s
// linked 0/1 to 0/26, an Extron, Tesira, Dante and Sennheiser devices, and this PC).
using PoeControl.Core;

var passed = 0;
var failed = 0;
void Check(string name, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}{(ok || detail.Length == 0 ? "" : "   " + detail)}");
    if (ok) passed++; else failed++;
}

var read = CoreClient.Parse<ReadResult>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", "read-two-switches.json")));
var sw = read.Switches[0];  // 172.22.0.4: the Extron on 0/8, the link to the other switch on 0/1
var sw2 = read.Switches[1]; // 172.22.0.157: Tesira, Dante, Sennheiser, and this PC on 0/23
PortRow Row(string port) => read.Rows!.First(r => r.Switch == sw.Host && r.Port == port);
PortRow Row2(string port) => read.Rows!.First(r => r.Switch == sw2.Host && r.Port == port);

// ---- the core's answers ------------------------------------------------------------------------------------
{
    Check("a read parses: two switches, their ports", read.Switches.Count == 2 && read.Rows!.Count(r => r.Switch == sw.Host) == 8 && sw.Vendor == "Netgear" && sw.Measured);
    Check("the diagram came with it", read.Svg?.Contains("<svg") == true);
    try { CoreClient.Parse<ReadResult>("{\"error\":\"login refused\"}"); Check("an error answer throws", false); }
    catch (CoreException e) { Check("an error answer throws with the core's words", e.Message == "login refused", e.Message); }
    try { CoreClient.Parse<ReadResult>("", "panic: x"); Check("no answer throws", false); }
    catch (CoreException e) { Check("no answer throws, with stderr", e.Message.Contains("panic: x"), e.Message); }
}

// ---- what a row shows --------------------------------------------------------------------------------------
{
    Check("watts", Present.Watts(8300) == "8.3 W" && Present.Watts(0) == "0 W" && Present.Watts(15400) == "15.4 W");
    Check("a delivering port is On", Present.Kind(Row("0/8")) == PowerKind.On && Present.StatusText(Row("0/8")) == "On");
    Check("an empty PoE port reads No device", Present.Kind(Row("0/5")) == PowerKind.Searching);
    var off = Row("0/8") with { Status = "Disabled", MilliWatts = 0, OffInConfig = true };
    Check("a port turned off reads Off", Present.Kind(off) == PowerKind.Off && Present.StatusText(off) == "Off");
    Check("mid-restart reads as a fault", Present.Kind(Row("0/8") with { Status = "Other Fault" }) == PowerKind.Fault);
    Check("Cisco and TP-Link words", Present.Kind(Row("0/8") with { Status = "on" }) == PowerKind.On && Present.Kind(Row("0/8") with { Status = "OFF" }) == PowerKind.Off);
    Check("devices and IPs", Present.Devices(Row2("0/6")).StartsWith("Sennheiser") && Present.Ips(Row2("0/6")) == "172.22.0.161", Present.Devices(Row2("0/6")));
    Check("this PC's port is noted", Present.Notes(Row2("0/23"), sw2).Contains("This computer is on this port"));
    Check("a port with no PoE has no buttons", !Present.CanAct(sw, Row("0/8") with { Poe = false }) && Present.WhyNot(sw, Row("0/8") with { Poe = false }).Contains("no PoE"));
    Check("the link to the other switch is noted", Present.Notes(Row("0/1"), sw).Contains("Uplink to M4250-26G4F-PoE+"));
    Check("a PoE port on a NETGEAR can be changed", Present.CanAct(sw, Row("0/8")));
    var tp = sw with { Vendor = "TP-Link" };
    Check("a TP-Link can't be changed yet, and says why", !Present.CanAct(tp, Row("0/8")) && Present.WhyNot(tp, Row("0/8")).Contains("TP-Link"));
}

// ---- unsaved -----------------------------------------------------------------------------------------------
{
    var unsaved = sw with { Unsaved = ["0/8"], OffPorts = ["0/8"] };
    var off = Row("0/8") with { Status = "Disabled", MilliWatts = 0, OffInConfig = true };
    Check("off and unsaved is warned", Present.Notes(off, unsaved).Any(n => n.StartsWith("Off, not saved")));
    Check("off and saved isn't", Present.Notes(off, sw with { OffPorts = ["0/8"] }).Contains("Off, saved"));
    Check("Cisco port names match the core's form", Present.Unsaved(sw with { Unsaved = ["gi1/0/5"] }, "GigabitEthernet1/0/5"));
}

// ---- the confirm -------------------------------------------------------------------------------------------
{
    var (title, body, warn) = Present.Confirm(Row2("0/6"), sw2, PoeAction.Restart);
    Check("restart names the device and port", title.Contains("Sennheiser") && body.Contains("port 0/6") && warn.Count == 0, title + " | " + body);
    var (_, body2, _) = Present.Confirm(Row2("0/6"), sw2, PoeAction.Off);
    Check("off says it isn't saved", body2.Contains("Not saved"));
    var up = Row2("0/6") with { Uplink = "SW-2" };
    Check("an uplink is warned", Present.Confirm(up, sw, PoeAction.Off).Warnings.Any(w => w.Contains("link to SW-2")));
    Check("this PC is warned", Present.Confirm(Row("0/8") with { Self = true }, sw, PoeAction.Restart).Warnings.Any(w => w.Contains("This computer")));
    Check("turning on carries no port warnings", Present.Confirm(up with { Self = true }, sw, PoeAction.On).Warnings.Count == 0);
    Check("an unmeasured vendor is warned", Present.Confirm(Row2("0/6"), sw2 with { Vendor = "Cisco", Measured = false }, PoeAction.Restart).Warnings.Any(w => w.Contains("CLI guide")));
}

// ---- search and merge --------------------------------------------------------------------------------------
{
    Check("search by name, IP, MAC, port", Present.Matches(Row2("0/6"), "sennheiser") && Present.Matches(Row2("0/6"), "172.22.0.161")
        && Present.Matches(Row("0/8"), "9d:41:57") && Present.Matches(Row("0/8"), "0/8") && !Present.Matches(Row("0/8"), "sennheiser"));

    // sw read alone: its link on 0/1 isn't seen, and 0/8 is now off.
    var after = new ReadResult([sw with { Unsaved = ["0/8"] }], read.Rows!.Where(r => r.Switch == sw.Host)
        .Select(r => r.Port == "0/8" ? r with { Status = "Disabled", MilliWatts = 0 } : r.Port == "0/1" ? r with { Uplink = null } : r).ToList(), null);
    var merged = Present.Merge(read, after);
    Check("merge takes the new port state", merged.Rows!.First(r => r.Switch == sw.Host && r.Port == "0/8").Status == "Disabled");
    Check("merge keeps a link the one-switch read can't see", merged.Rows!.First(r => r.Switch == sw.Host && r.Port == "0/1").Uplink == "M4250-26G4F-PoE+");
    Check("merge takes the new switch state", merged.Switches[0].Unsaved?.Contains("0/8") == true);
    Check("merge keeps the diagram", merged.Svg == read.Svg);

    Check("merge leaves the other switch's rows alone", merged.Rows!.Count(r => r.Switch == sw2.Host) == read.Rows!.Count(r => r.Switch == sw2.Host) && merged.Switches.Count == 2);
}

// ---- the review's findings ---------------------------------------------------------------------------------
{
    var init = CoreClient.Parse<InitInfo>("{\"subnets\":[],\"pinger\":\"p\",\"pinger_found\":false,\"db\":\"d\"}");
    Check("init with no IPv4 address: an empty subnet list", init.Subnets is { Count: 0 });

    var acted = CoreClient.Parse<ReadResult>("{\"switches\":[],\"rows\":[],\"action_error\":\"h gi10: left OFF\"}");
    Check("an action's error comes with the read", acted.ActionError == "h gi10: left OFF");

    var nothing = Row("0/5") with { Status = "OFF", MilliWatts = 0 };
    Check("TP-Link's OFF with nothing plugged in reads No device", Present.Kind(nothing) == PowerKind.Searching && Present.Kind(nothing with { Status = "off" }) == PowerKind.Searching);
    Check("but a port turned off in the configuration is Off", Present.Kind(nothing with { OffInConfig = true }) == PowerKind.Off);
    Check("NETGEAR's Disabled is Off", Present.Kind(nothing with { Status = "Disabled" }) == PowerKind.Off);

    // A one-switch re-read shows the far switch's device on the uplink: it stays only where the full read put it.
    var far = new PortDevice("Camera-1", "10.0.0.9", "AA:BB:CC:00:00:09", null, null, false);
    var b = new SwitchState("10.0.0.5", "BB", "Netgear", "SW-B", null, null, null, null, true, true, null);
    var mine = read.Rows!.Where(r => r.Switch == sw.Host).ToList();
    var full = new ReadResult([sw, b], mine.Select(r => r.Port == "0/1" ? r with { Uplink = "SW-B" } : r)
        .Append(new PortRow("10.0.0.5", "SW-B", "0/3", true, true, "Delivering Power", 4000, "2", false, [far], null, false, false)).ToList(), "<svg/>");
    var oneRead = new ReadResult([sw], mine.Select(r => r.Port == "0/1" ? r with { Devices = [.. r.Devices ?? [], far] } : r).ToList(), null);
    var m = Present.Merge(full, oneRead);
    Check("the far device isn't added to the uplink", m.Rows!.Count(r => r.Devices?.Any(d => d.Mac == far.Mac) == true) == 1
        && m.Rows!.Single(r => r.Devices?.Any(d => d.Mac == far.Mac) == true).Switch == "10.0.0.5");
    Check("the uplink keeps its own devices", (m.Rows!.First(r => r.Switch == sw.Host && r.Port == "0/1").Devices?.Count ?? 0) == (Row("0/1").Devices?.Count ?? 0));

    var failedRead = new ReadResult([sw with { Error = "login refused" }], [], null);
    var kept = Present.Merge(read, failedRead);
    Check("a failed re-read keeps the switch's rows, with the error on its card", kept.Rows!.Count == read.Rows!.Count && kept.Switches[0].Error == "login refused");
}

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
