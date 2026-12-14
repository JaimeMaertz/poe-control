namespace PoeControl.Core;

/// <summary>How a port's PoE reads: the switches word it differently (NETGEAR "Delivering Power", Cisco "on",
/// TP-Link "ON").</summary>
public enum PowerKind { On, Off, Searching, Fault, None }

/// <summary>What the window shows and asks, worked out from the core's answers. No Avalonia here, so it's tested.</summary>
public static class Present
{
    /// <summary>Vendors whose changes poe-control can send today (internal/switchcli has their sessions).</summary>
    public static readonly string[] Writable = ["Netgear", "Cisco"];

    public static bool CanAct(SwitchState? s, PortRow r) => r.Poe && s is not null && Writable.Contains(s.Vendor);

    public static string WhyNot(SwitchState? s, PortRow r) =>
        !r.Poe ? "This port has no PoE."
        : s is null ? "The switch wasn't read."
        : !Writable.Contains(s.Vendor) ? $"Changing PoE on a {s.Vendor} switch isn't supported yet (no session for changes on it)."
        : "";

    public static string Watts(int mw) => mw <= 0 ? "0 W" : $"{mw / 1000.0:0.0} W";

    public static PowerKind Kind(PortRow r)
    {
        var s = (r.Status ?? "").Trim().ToLowerInvariant();
        if (s.Length == 0) return PowerKind.None;
        if (s.Contains("fault") || s.Contains("denied") || s.Contains("overload") || s.Contains("short")) return PowerKind.Fault;
        if (s.Contains("deliver") || s == "on") return PowerKind.On;
        if (s.Contains("search")) return PowerKind.Searching;
        // Cisco's oper "off" and TP-Link's "OFF" also mean nothing is plugged in: only a port the configuration
        // turns off, or NETGEAR's "Disabled", is off on purpose.
        if (s == "off" && r.MilliWatts == 0 && !r.OffInConfig) return PowerKind.Searching;
        return PowerKind.Off;
    }

    public static string StatusText(PortRow r) => Kind(r) switch
    {
        PowerKind.On => "On",
        PowerKind.Off => r.OffInConfig ? "Off" : "Off (" + (r.Status ?? "") + ")",
        PowerKind.Searching => "No device",
        PowerKind.Fault => "Fault: " + r.Status,
        _ => "",
    };

    public static string Devices(PortRow r) =>
        r.Devices is { Count: > 0 } d ? string.Join(", ", d.Select(x => x.Name)) : r.Up ? "(nothing seen)" : "";

    public static string Ips(PortRow r) =>
        r.Devices is { Count: > 0 } d ? string.Join(", ", d.Select(x => x.Ip).Where(x => !string.IsNullOrEmpty(x))) : "";

    /// <summary>The row's notes, most important first.</summary>
    public static List<string> Notes(PortRow r, SwitchState? s)
    {
        var n = new List<string>();
        if (r.Self) n.Add("This computer is on this port");
        if (!string.IsNullOrEmpty(r.Uplink)) n.Add("Uplink to " + r.Uplink);
        if (r.Beyond) n.Add("Behind a switch that wasn't read");
        if (r.Devices?.Any(d => d.AccessPoint) == true) n.Add("Wi-Fi access point");
        if (r.OffInConfig) n.Add(Unsaved(s, r.Port) ? "Off, not saved: a switch restart turns it back on" : "Off, saved");
        else if (Unsaved(s, r.Port)) n.Add("Changed, not saved");
        return n;
    }

    public static bool Unsaved(SwitchState? s, string port) =>
        s?.Unsaved?.Any(p => string.Equals(p, PortKey(port), StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>The confirm before an action: what will happen, then a warning for each reason to think twice.</summary>
    public static (string Title, string Body, List<string> Warnings) Confirm(PortRow r, SwitchState s, PoeAction a)
    {
        var who = Devices(r) is { Length: > 0 } d && d != "(nothing seen)" ? d : "the device";
        var where = $"port {r.Port} on {r.SwitchTitle} ({r.Switch})";
        var (title, body) = a switch
        {
            PoeAction.Restart => ($"Restart {who}?",
                $"Power to {where} goes off and comes back on. {Cap(who)} restarts; most AV devices take a minute or two to come back."),
            PoeAction.Off => ($"Turn off {who}?",
                $"Power to {where} stays off until you turn it back on. Not saved unless you press Save: a restart of the switch turns it back on."),
            _ => ($"Turn on {who}?", $"Power to {where} comes back on."),
        };
        var w = new List<string>();
        if (a != PoeAction.On)
        {
            if (r.Self) w.Add("This computer is on this port: you'll lose this connection to the switch.");
            if (!string.IsNullOrEmpty(r.Uplink)) w.Add($"This port is the link to {r.Uplink}: everything beyond it loses its connection.");
            if (r.Devices?.Any(x => x.AccessPoint) == true) w.Add("A Wi-Fi access point is on this port: its wireless clients drop too.");
            if (r.Beyond) w.Add("Devices behind another switch are seen on this port.");
            if (r.Devices is { Count: > 1 }) w.Add($"{r.Devices.Count} devices are seen on this port.");
        }
        if (!s.Measured) w.Add($"poe-control's {s.Vendor} commands come from its CLI guide and haven't been run on a switch yet.");
        return (title, body, w);
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public static bool Matches(PortRow r, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var q = query.Trim();
        bool Has(string? x) => x?.Contains(q, StringComparison.OrdinalIgnoreCase) == true;
        return Has(r.Port) || Has(r.SwitchTitle) || Has(r.Switch) || Has(r.Uplink)
               || r.Devices?.Any(d => Has(d.Name) || Has(d.Ip) || Has(d.Mac) || Has(d.Model) || Has(d.Manufacturer)) == true;
    }

    /// <summary>A port name in one form (the core's PortKey): "0/8", "gi1/0/5".</summary>
    public static string PortKey(string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name.Trim(), @"^([A-Za-z-]*)\s*([0-9][0-9/.]*)$");
        if (!m.Success) return name.ToLowerInvariant();
        var p = m.Groups[1].Value.ToLowerInvariant();
        p = p.StartsWith("te") ? "te" : p.StartsWith("tw") ? "tw" : p.Length > 2 ? p[..2] : p;
        return p + m.Groups[2].Value;
    }

    /// <summary>
    /// A one-switch read (after an action) folded into the full picture: that switch's rows and state replaced,
    /// links kept from the full read (one switch alone can't see them), the diagram kept unless it's the only switch.
    /// </summary>
    public static ReadResult Merge(ReadResult all, ReadResult one)
    {
        // A switch whose re-read failed keeps its rows from before; only its state (with the error) is new.
        var hosts = one.Switches.Where(s => s.Error is null).Select(s => s.Host).ToHashSet();
        var old = (all.Rows ?? []).Where(r => hosts.Contains(r.Switch)).ToDictionary(r => (r.Switch, r.Port));
        var rows = (all.Rows ?? []).Where(r => !hosts.Contains(r.Switch)).ToList();
        // One switch read alone sees the devices of the switches beyond it on its uplink. The full read placed
        // those on their own switches' ports: they don't belong on this one.
        var elsewhere = rows.SelectMany(r => r.Devices ?? []).Select(d => d.Mac).Where(m => !string.IsNullOrEmpty(m)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var r in (one.Rows ?? []).Where(r => hosts.Contains(r.Switch)))
        {
            var x = r;
            if (r.Devices is { Count: > 0 } && r.Devices.Any(d => d.Mac is not null && elsewhere.Contains(d.Mac)))
                x = x with { Devices = r.Devices.Where(d => d.Mac is null || !elsewhere.Contains(d.Mac)).ToList() };
            if (string.IsNullOrEmpty(x.Uplink) && old.TryGetValue((r.Switch, r.Port), out var was) && !string.IsNullOrEmpty(was.Uplink))
                x = x with { Uplink = was.Uplink };
            if (!x.Poe && x.Devices is not { Count: > 0 } && string.IsNullOrEmpty(x.Uplink)) continue; // only foreign devices were on it
            rows.Add(x);
        }
        var order = all.Switches.Select(s => s.Host).ToList();
        rows = rows.OrderBy(r => order.IndexOf(r.Switch) is var i && i < 0 ? int.MaxValue : i).ToList();
        var switches = all.Switches.Select(s => one.Switches.FirstOrDefault(n => n.Host == s.Host) ?? s).ToList();
        foreach (var n in one.Switches.Where(n => !order.Contains(n.Host))) switches.Add(n);
        var svg = switches.Count == 1 && hosts.Count == 1 ? one.Svg ?? all.Svg : all.Svg;
        return new ReadResult(switches, rows, svg, one.ActionError);
    }
}
