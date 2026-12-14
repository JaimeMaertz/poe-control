using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Svg.Skia;
using Avalonia.Threading;
using PoeControl.Core;

namespace PoeControl.App;

public partial class MainWindow : Window
{
    readonly CoreClient core;
    readonly ObservableCollection<SubnetRow> subnets = [];
    readonly ObservableCollection<FoundRow> found = [];
    readonly ObservableCollection<SwitchCard> cards = [];
    readonly ObservableCollection<PortView> rows = [];
    readonly ObservableCollection<ActivityLine> activity = [];
    ReadResult? current;
    // Ports mid-action, by (switch, port): their status text while the core works or a restart is watched.
    readonly Dictionary<(string, string), string> busy = [];
    int running; // core runs in flight, for the progress bar
    // Each core call's start, so a read that started earlier but ends later can't overwrite a newer one: the last
    // start applied per switch, and the switches being saved.
    long seq;
    readonly Dictionary<string, long> applied = [];
    readonly HashSet<string> saving = [];
    bool fullRead; // a Read switches in flight: actions wait for it

    public MainWindow()
    {
        InitializeComponent();
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "poe-control");
        Directory.CreateDirectory(dir);
        core = new CoreClient(CoreClient.Find(), Path.Combine(dir, "sweep.json"));

        SubnetList.ItemsSource = subnets;
        FoundList.ItemsSource = found;
        CardList.ItemsSource = cards;
        RowList.ItemsSource = rows;
        ActivityList.ItemsSource = activity;

        ScanButton.Click += async (_, _) => await Scan();
        ReadButton.Click += async (_, _) => await ReadSelected();
        AddSubnetButton.Click += (_, _) => AddSubnet();
        SearchBox.TextChanged += (_, _) => Refresh();
        foreach (var t in new[] { FilterPoe, FilterPowered, FilterAll })
            t.IsCheckedChanged += (s, _) => Filter((ToggleButton)s!);

        activity.CollectionChanged += (_, _) => NoActivity.IsVisible = activity.Count == 0;
        // The diagram: Ctrl + wheel zooms toward the pointer, a left-button drag moves it. Tunnel, so the
        // ScrollViewer doesn't scroll on a Ctrl + wheel first.
        DiagramScroll.AddHandler(PointerWheelChangedEvent, DiagramWheel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DiagramScroll.AddHandler(PointerPressedEvent, DiagramPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DiagramScroll.AddHandler(PointerMovedEvent, DiagramMoved, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DiagramScroll.AddHandler(PointerReleasedEvent, DiagramReleased, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        DiagramScroll.PointerCaptureLost += (_, _) => dragging = false;
        ZoomReset.Click += (_, _) => SetZoom(1, new Point(0, 0));
        Opened += async (_, _) =>
        {
            // A laptop screen can be smaller than the window: fill it instead of running off the edge.
            if (Screens.ScreenFromWindow(this)?.WorkingArea is { } area && (Bounds.Width * RenderScaling > area.Width || Bounds.Height * RenderScaling > area.Height))
                WindowState = WindowState.Maximized;
            await Init();
        };
    }

    // ---- start, scan, login, read -----------------------------------------------------------------------------

    async Task Init()
    {
        var info = await Run("Starting", () => core.InitAsync());
        if (info is null) return;
        foreach (var s in info.Subnets ?? []) subnets.Add(new SubnetRow(s));
        PingerPath.Text = info.PingerFound ? info.Pinger : $"not found ({info.Pinger}): put pinger on PATH or beside poe-control";
        SetStatus("Ready: scan to find the switches");
    }

    void AddSubnet()
    {
        var t = NewSubnet.Text?.Trim();
        if (string.IsNullOrEmpty(t) || subnets.Any(s => s.Text == t)) return;
        subnets.Add(new SubnetRow(t));
        NewSubnet.Text = "";
    }

    async Task Scan()
    {
        var list = subnets.Where(s => s.Enabled).Select(s => s.Text).ToList();
        if (list.Count == 0) { SetStatus("Tick a subnet to scan"); return; }
        var res = await Run($"Scanning {string.Join(", ", list)}", () => core.ScanAsync(list));
        if (res is null) return;
        var was = found.Where(f => f.Selected).Select(f => f.Ip).ToHashSet();
        found.Clear();
        foreach (var s in res.Switches.OrderBy(s => Version.TryParse(s.Ip, out var v) ? v : new Version()))
        {
            var row = new FoundRow(s);
            // Ticked by default only with a saved login: a scan can find switches on other networks (one on
            // another adapter's subnet), and reading one would ask for its login.
            row.Selected = row.Readable && (was.Count == 0 ? row.HasLogin : was.Contains(s.Ip));
            found.Add(row);
        }
        NoSwitches.IsVisible = found.Count == 0;
        NoSwitches.Text = "No switches found on those subnets.";
        Log($"Scan: {res.Hosts} devices, {res.Switches.Count} switch{(res.Switches.Count == 1 ? "" : "es")}", Mute);
        SetStatus($"{found.Count(f => f.Readable)} switch{(found.Count(f => f.Readable) == 1 ? "" : "es")} to read");
    }

    async void Login_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is FoundRow f) await AskLogin(f);
    }

    async Task<bool> AskLogin(FoundRow f)
    {
        var got = await Dialogs.Login(this, $"Login for {f.Ip}", f.Title);
        if (got is null) return false;
        var ok = await Run($"Saving the login for {f.Ip}", async () => { await core.LoginAsync(f.Switch.Mac!, got.Value.User, got.Value.Password); return true; });
        if (ok) { f.HasLogin = true; Log($"Login saved for {f.Ip}", Mute); }
        return ok;
    }

    async Task ReadSelected()
    {
        var pick = found.Where(f => f.Selected && f.Readable).ToList();
        if (pick.Count == 0) { SetStatus(found.Count == 0 ? "Scan first" : "Tick a switch to read"); return; }
        foreach (var f in pick.Where(f => !f.HasLogin).ToList())
            if (!await AskLogin(f)) pick.Remove(f);
        if (pick.Count == 0) return;
        if (busy.Count > 0) { SetStatus("Wait for the actions in progress to finish, then read"); return; }
        fullRead = true;
        Refresh();
        var start = ++seq;
        var res = await Run($"Reading {pick.Count} switch{(pick.Count == 1 ? "" : "es")}", () => core.ReadAsync(pick.Select(f => f.Target)));
        fullRead = false;
        if (res is null) { Refresh(); return; }
        current = res;
        foreach (var s in res.Switches) applied[s.Host] = start;
        foreach (var s in res.Switches.Where(s => s.Error is not null)) Log($"{s.Host}: {s.Error}", Red);
        var ports = res.Rows?.Count(r => r.Poe) ?? 0;
        Log($"Read {res.Switches.Count(s => s.Error is null)} of {res.Switches.Count}: {ports} PoE ports", Mute);
        ShowDiagram(res.Svg);
        Refresh();
        SetStatus($"{ports} PoE ports, {Present.Watts(res.Rows?.Sum(r => r.MilliWatts) ?? 0)} in use");
    }

    // ---- actions ----------------------------------------------------------------------------------------------

    void Restart_Click(object? s, RoutedEventArgs e) => _ = Act(s, PoeAction.Restart);
    void Off_Click(object? s, RoutedEventArgs e) => _ = Act(s, PoeAction.Off);
    void On_Click(object? s, RoutedEventArgs e) => _ = Act(s, PoeAction.On);

    async Task Act(object? sender, PoeAction a)
    {
        if ((sender as Control)?.Tag is not PortView v || v.State is null || current is null || fullRead) return;
        var (title, body, warnings) = Present.Confirm(v.Row, v.State, a);
        var verb = a switch { PoeAction.Restart => "Restart", PoeAction.Off => "Turn off", _ => "Turn on" };
        if (!await Dialogs.Confirm(this, title, body, warnings, verb, a != PoeAction.On)) return;

        var key = (v.Row.Switch, v.Row.Port);
        var who = $"{Present.Devices(v.Row)} ({v.Row.SwitchTitle} {v.Row.Port})";
        busy[key] = a switch { PoeAction.Restart => "Restarting…", PoeAction.Off => "Turning off…", _ => "Turning on…" };
        Refresh();
        Log($"{verb}: {who}", Blue);
        var start = ++seq;
        var res = await Run($"{verb} {v.Row.Port} on {v.Row.SwitchTitle}", () => core.DoAsync(v.State.Target, v.Row.Port, a));
        busy.Remove(key);
        if (res is null) { Refresh(); return; }
        Fold(res, start);
        if (res.ActionError is not null)
        {
            SetStatus("Failed: " + res.ActionError);
            Log($"{who}: {res.ActionError}", Red);
            return;
        }
        SetStatus($"{verb}: {v.Row.Port} on {v.Row.SwitchTitle} done");
        var now = current!.Rows!.FirstOrDefault(r => r.Switch == key.Item1 && r.Port == key.Item2);
        if (a == PoeAction.Restart && now is not null)
            _ = WatchRestart(v.State.Target, now, who);
        else if (now is not null)
            Log($"{who}: {Present.StatusText(now)}, {Present.Watts(now.MilliWatts)}{(a == PoeAction.Off ? " · not saved" : "")}", a == PoeAction.Off ? Orange : Green);
    }

    /// <summary>
    /// After a restart the first read shows it in progress (measured on a NETGEAR: "Other Fault", 0 mW, no device).
    /// The switch is read again every 10 s, up to 2 min, until the port draws power with a device on it.
    /// </summary>
    async Task WatchRestart(Target t, PortRow first, string who)
    {
        var key = (first.Switch, first.Port);
        busy[key] = "Coming back…";
        Refresh();
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(10));
            ReadResult? res;
            var start = ++seq;
            try { res = await core.ReadAsync([t]); } catch (Exception e) { Log($"{who}: read failed: {e.Message}", Red); continue; }
            Fold(res, start);
            var r = current!.Rows!.FirstOrDefault(x => x.Switch == key.Item1 && x.Port == key.Item2);
            if (r is not null && Present.Kind(r) == PowerKind.On && r.MilliWatts > 0 && r.Devices is { Count: > 0 })
            {
                busy.Remove(key);
                Refresh();
                // The switch's view: power drawn and the device's MAC seen again. The device itself may still be
                // booting (an AV-over-IP decoder answered ping ~45 s later).
                Log($"{who}: power back ({Present.Watts(r.MilliWatts)}, device seen on the port) after {(i + 1) * 10} s", Green);
                SetStatus($"{first.Port} on {first.SwitchTitle}: power back");
                return;
            }
        }
        busy.Remove(key);
        Refresh();
        Log($"{who}: not back after 2 minutes; read the switch again to check", Orange);
    }

    async void Save_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not SwitchCard c || saving.Contains(c.State.Host)) return;
        if (!await Dialogs.Confirm(this, $"Save {c.Title}?",
                $"The whole running configuration is written to startup: the PoE settings ({string.Join(", ", c.State.Unsaved ?? [])}) and any other change made on the switch since its last save. The switch then keeps them after a restart.",
                [], "Save", false)) return;
        saving.Add(c.State.Host);
        Refresh();
        var start = ++seq;
        var res = await Run($"Saving {c.Title}", () => core.SaveAsync(c.State.Target));
        saving.Remove(c.State.Host);
        if (res is null) { Refresh(); return; }
        Fold(res, start);
        if (res.ActionError is not null) { SetStatus("Failed: " + res.ActionError); Log(res.ActionError, Red); return; }
        Log($"Saved {c.Title}", Green);
    }

    // ---- showing ----------------------------------------------------------------------------------------------

    /// <summary>Folds a one-switch read into the list, unless a read that started later was already applied.</summary>
    void Fold(ReadResult one, long start)
    {
        var fresh = one.Switches.Where(s => !applied.TryGetValue(s.Host, out var at) || at <= start).ToList();
        if (fresh.Count == 0) return;
        var hosts = fresh.Select(s => s.Host).ToHashSet();
        one = one with { Switches = fresh, Rows = one.Rows?.Where(r => hosts.Contains(r.Switch)).ToList() };
        foreach (var h in hosts) applied[h] = start;
        foreach (var s in fresh.Where(s => s.Error is not null)) Log($"{s.Title ?? s.Host}: read again failed, showing the last read: {s.Error}", Red);
        current = current is null ? one : Present.Merge(current, one);
        Refresh();
    }

    void Filter(ToggleButton which)
    {
        if (which.IsChecked != true)
        {
            if (new[] { FilterPoe, FilterPowered, FilterAll }.All(t => t.IsChecked != true)) which.IsChecked = true;
            return;
        }
        foreach (var t in new[] { FilterPoe, FilterPowered, FilterAll }) if (t != which) t.IsChecked = false;
        Refresh();
    }

    void Refresh()
    {
        var states = current?.Switches.ToDictionary(s => s.Host) ?? [];
        cards.Clear();
        foreach (var s in current?.Switches ?? []) cards.Add(new SwitchCard(s, saving.Contains(s.Host)));
        ReadButton.IsEnabled = busy.Count == 0 && !fullRead;
        ReadCard.IsVisible = cards.Count > 0;

        var q = SearchBox.Text ?? "";
        rows.Clear();
        foreach (var r in current?.Rows ?? [])
        {
            if (FilterPoe.IsChecked == true && !r.Poe) continue;
            if (FilterPowered.IsChecked == true && r.MilliWatts <= 0 && !busy.ContainsKey((r.Switch, r.Port))) continue;
            if (!Present.Matches(r, q)) continue;
            rows.Add(new PortView(r, states.GetValueOrDefault(r.Switch), busy.GetValueOrDefault((r.Switch, r.Port)) ?? (fullRead ? "Reading…" : null)));
        }
        NoRows.IsVisible = rows.Count == 0;
        if (current is not null && rows.Count == 0) NoRows.Text = "No ports match.";
    }

    // ---- diagram zoom and drag ---------------------------------------------------------------------------------

    double zoom = 1;
    bool dragging;
    Point dragStart;
    Vector dragOffset;

    void DiagramWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
        SetZoom(zoom * (e.Delta.Y > 0 ? 1.15 : 1 / 1.15), e.GetPosition(DiagramScroll));
        e.Handled = true;
    }

    /// <summary>Zooms to z (25-400%), keeping the diagram point under `at` (in the scroll area) where it is.</summary>
    void SetZoom(double z, Point at)
    {
        z = Math.Clamp(z, 0.25, 4);
        var content = (DiagramScroll.Offset + (Vector)at) / zoom; // the diagram point under the pointer, unscaled
        zoom = z;
        DiagramZoom.LayoutTransform = new ScaleTransform(z, z);
        DiagramScroll.UpdateLayout();
        DiagramScroll.Offset = content * z - (Vector)at;
        ZoomText.Text = $"{z * 100:0}%";
    }

    void DiagramPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(DiagramScroll).Properties.IsLeftButtonPressed) return;
        // A press on a scroll bar is the scroll bar's.
        if (e.Source is Visual v && v.FindAncestorOfType<Avalonia.Controls.Primitives.ScrollBar>(true) is not null) return;
        dragging = true;
        dragStart = e.GetPosition(DiagramScroll);
        dragOffset = DiagramScroll.Offset;
        e.Pointer.Capture(DiagramScroll);
        DiagramScroll.Cursor = new Cursor(StandardCursorType.SizeAll);
        e.Handled = true;
    }

    void DiagramMoved(object? sender, PointerEventArgs e)
    {
        if (!dragging) return;
        DiagramScroll.Offset = dragOffset - (e.GetPosition(DiagramScroll) - dragStart);
    }

    void DiagramReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        e.Pointer.Capture(null);
        DiagramScroll.Cursor = new Cursor(StandardCursorType.Hand);
    }

    void ShowDiagram(string? svg)
    {
        NoDiagram.IsVisible = string.IsNullOrEmpty(svg);
        if (string.IsNullOrEmpty(svg)) { Diagram.Source = null; return; }
        try { Diagram.Source = new SvgImage { Source = SvgSource.LoadFromSvg(svg) }; }
        catch (Exception e) { Log($"Diagram: {e.Message}", Red); }
    }

    static readonly IBrush Green = new SolidColorBrush(Color.Parse("#16A34A")), Red = new SolidColorBrush(Color.Parse("#DC2626")),
        Blue = new SolidColorBrush(Color.Parse("#2563EB")), Orange = new SolidColorBrush(Color.Parse("#D97706")),
        Mute = new SolidColorBrush(Color.Parse("#6B7280"));

    void Log(string text, IBrush color) =>
        Dispatcher.UIThread.Post(() => activity.Insert(0, new ActivityLine(DateTime.Now.ToString("HH:mm:ss"), text, color)));

    void SetStatus(string text) => Status.Text = text;

    /// <summary>Runs one core command with the progress bar shown; an error goes to the status line and the feed.</summary>
    async Task<T?> Run<T>(string what, Func<Task<T>> f)
    {
        running++;
        Busy.IsVisible = true;
        SetStatus(what + "…");
        try { return await f(); }
        catch (Exception e)
        {
            SetStatus("Failed: " + e.Message);
            Log($"{what}: {e.Message}", Red);
            return default;
        }
        finally
        {
            if (--running == 0) Busy.IsVisible = false;
        }
    }
}
