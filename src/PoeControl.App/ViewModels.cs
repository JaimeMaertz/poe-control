using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using PoeControl.Core;

namespace PoeControl.App;

public abstract class Bindable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class SubnetRow(string text) : Bindable
{
    public string Text { get; } = text;
    bool enabled = true;
    public bool Enabled { get => enabled; set => Set(ref enabled, value); }
}

/// <summary>A switch the scan found: ticked to read when it's a maker net-diagram reads and has telnet or SSH.</summary>
public sealed class FoundRow(FoundSwitch s) : Bindable
{
    public FoundSwitch Switch { get; } = s;
    public string Ip => Switch.Ip;
    public string Title => string.Join(" · ", new[] { Switch.Vendor, Switch.Name ?? Switch.Model }.Where(x => !string.IsNullOrEmpty(x)));
    public bool Readable => Switch.Supported && Switch.Candidate && !string.IsNullOrEmpty(Switch.Mac);
    bool selected;
    public bool Selected { get => selected; set => Set(ref selected, value); }
    bool hasLogin = s.HasLogin;
    public bool HasLogin { get => hasLogin; set { Set(ref hasLogin, value); Raise(nameof(LoginText)); Raise(nameof(LoginButton)); } }
    public string LoginText => !Readable ? "can't be read (no telnet or SSH, or not a switch)" : HasLogin ? "login saved" : "no login saved";
    public string LoginButton => HasLogin ? "Change login…" : "Set login…";
    public Target Target => new(Switch.Ip, Switch.Mac ?? "", Switch.Vendor ?? "");
}

/// <summary>A switch after a read: what it is, and whether it has unsaved PoE changes.</summary>
public sealed class SwitchCard(SwitchState s, bool saving = false)
{
    public SwitchState State { get; } = s;
    public string Title => State.Title ?? State.Host;
    public string Detail => string.Join(" · ", new[] { State.Host, State.Model, State.Firmware }.Where(x => !string.IsNullOrEmpty(x)));
    public bool HasUnsaved => State.Unsaved is { Count: > 0 };
    public string UnsavedText => HasUnsaved
        ? $"Not saved: {string.Join(", ", State.Unsaved!)}. A restart of the switch undoes {(State.Unsaved!.Count == 1 ? "it" : "them")}."
        : "";
    public bool ShowSaved => State.Error is null && State.UnsavedKnown && !HasUnsaved;
    public bool UnknownSaved => State.Error is null && !State.UnsavedKnown;
    public bool CanSave => HasUnsaved && !saving && Present.Writable.Contains(State.Vendor);
    public string? Error => State.Error;
    public bool HasError => State.Error is not null;
    public string MeasuredNote => State.Error is null && !State.Measured
        ? (Present.Writable.Contains(State.Vendor) ? $"{State.Vendor}: commands from its CLI guide, not yet run on a switch" : $"{State.Vendor}: shown, can't be changed yet")
        : "";
    public bool HasMeasuredNote => MeasuredNote.Length > 0;
}

/// <summary>One port in the device list.</summary>
public sealed class PortView(PortRow r, SwitchState? s, string? busy)
{
    public PortRow Row { get; } = r;
    public SwitchState? State { get; } = s;
    public string Switch => Row.SwitchTitle;
    public string Port => Row.Port;
    public string Devices => Present.Devices(Row);
    public string Ips => Present.Ips(Row);
    public string Power => Row.Poe ? Present.Watts(Row.MilliWatts) : "";
    public string Class => Row.Poe && !string.Equals(Row.Class, "Unknown", StringComparison.OrdinalIgnoreCase) ? Row.Class ?? "" : "";
    public string Status => busy ?? Present.StatusText(Row);
    public string Notes => string.Join(" · ", Present.Notes(Row, State));
    public bool HasNotes => Notes.Length > 0;
    public bool CanAct => busy is null && Present.CanAct(State, Row);
    public bool CanOff => CanAct && Present.Kind(Row) != PowerKind.Off;
    public bool CanOn => CanAct && Present.Kind(Row) == PowerKind.Off;
    public string Why => busy ?? Present.WhyNot(State, Row);
    public IBrush Dot => busy is not null ? Brushes.Orange : Present.Kind(Row) switch
    {
        PowerKind.On => new SolidColorBrush(Color.Parse("#16A34A")),
        PowerKind.Fault => new SolidColorBrush(Color.Parse("#DC2626")),
        PowerKind.Off => new SolidColorBrush(Color.Parse("#6B7280")),
        _ => new SolidColorBrush(Color.Parse("#D1D5DB")),
    };
}

/// <summary>A line in the activity feed.</summary>
public sealed record ActivityLine(string Time, string Text, IBrush Color);
