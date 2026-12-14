using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PoeControl.Core;

// What poe-control-core answers (core/poe.go and its command): one JSON object per run.

public sealed record InitInfo(
    [property: JsonPropertyName("subnets")] List<string> Subnets,
    [property: JsonPropertyName("pinger")] string Pinger,
    [property: JsonPropertyName("pinger_found")] bool PingerFound,
    [property: JsonPropertyName("db")] string Db);

/// <summary>A switch the scan found (net-diagram's Host).</summary>
public sealed record FoundSwitch(
    [property: JsonPropertyName("ip")] string Ip,
    [property: JsonPropertyName("mac")] string? Mac,
    [property: JsonPropertyName("vendor")] string? Vendor,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("supported")] bool Supported,
    [property: JsonPropertyName("candidate")] bool Candidate,
    [property: JsonPropertyName("has_login")] bool HasLogin,
    [property: JsonPropertyName("ports")] Dictionary<string, bool>? Ports);

public sealed record ScanResult(
    [property: JsonPropertyName("switches")] List<FoundSwitch> Switches,
    [property: JsonPropertyName("hosts")] int Hosts);

/// <summary>A switch to read or act on.</summary>
public sealed record Target(
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("mac")] string Mac,
    [property: JsonPropertyName("vendor")] string Vendor);

public sealed record SwitchState(
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("mac")] string Mac,
    [property: JsonPropertyName("vendor")] string Vendor,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("firmware")] string? Firmware,
    [property: JsonPropertyName("off_ports")] List<string>? OffPorts,
    [property: JsonPropertyName("unsaved")] List<string>? Unsaved,
    [property: JsonPropertyName("unsaved_known")] bool UnsavedKnown,
    [property: JsonPropertyName("measured")] bool Measured,
    [property: JsonPropertyName("error")] string? Error)
{
    public Target Target => new(Host, Mac, Vendor);
}

public sealed record PortDevice(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("ip")] string? Ip,
    [property: JsonPropertyName("mac")] string? Mac,
    [property: JsonPropertyName("model")] string? Model,
    [property: JsonPropertyName("manufacturer")] string? Manufacturer,
    [property: JsonPropertyName("access_point")] bool AccessPoint);

public sealed record PortRow(
    [property: JsonPropertyName("switch")] string Switch,
    [property: JsonPropertyName("switch_title")] string SwitchTitle,
    [property: JsonPropertyName("port")] string Port,
    [property: JsonPropertyName("up")] bool Up,
    [property: JsonPropertyName("poe")] bool Poe,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("mw")] int MilliWatts,
    [property: JsonPropertyName("class")] string? Class,
    [property: JsonPropertyName("off_in_config")] bool OffInConfig,
    [property: JsonPropertyName("devices")] List<PortDevice>? Devices,
    [property: JsonPropertyName("uplink")] string? Uplink,
    [property: JsonPropertyName("self")] bool Self,
    [property: JsonPropertyName("beyond")] bool Beyond);

public sealed record ReadResult(
    [property: JsonPropertyName("switches")] List<SwitchState> Switches,
    [property: JsonPropertyName("rows")] List<PortRow>? Rows,
    [property: JsonPropertyName("svg")] string? Svg,
    // Set when an action or save failed after logging in; the read beside it is the switch as it is now.
    [property: JsonPropertyName("action_error")] string? ActionError = null);

public sealed class CoreException(string message) : Exception(message);

/// <summary>
/// Runs poe-control-core, one command per call, the way net-watch runs pinger: arguments in, JSON on stdout. The
/// scan's sweep is kept in <see cref="SweepFile"/> so later reads know the IPs the switches don't.
/// </summary>
public sealed class CoreClient(string corePath, string sweepFile)
{
    public string CorePath { get; } = corePath;
    public string SweepFile { get; } = sweepFile;

    static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The core beside the app, else in the repo's core folder (a build folder's parents).</summary>
    public static string Find()
    {
        var name = OperatingSystem.IsWindows() ? "poe-control-core.exe" : "poe-control-core";
        var dir = AppContext.BaseDirectory;
        foreach (var d in new[] { dir, Path.Combine(dir, "core") }
                     .Concat(Enumerable.Range(1, 6).Select(n => Path.Combine(Enumerable.Repeat("..", n).Prepend(dir).Append("core").ToArray()))))
        {
            var p = Path.GetFullPath(Path.Combine(d, name));
            if (File.Exists(p)) return p;
        }
        return Path.Combine(dir, name);
    }

    public Task<InitInfo> InitAsync(CancellationToken ct = default) => RunAsync<InitInfo>(["init"], null, ct);

    public Task<ScanResult> ScanAsync(IEnumerable<string> subnets, CancellationToken ct = default) =>
        RunAsync<ScanResult>(["scan", "-subnets", string.Join(",", subnets), "-sweep", SweepFile], null, ct);

    public Task LoginAsync(string mac, string user, string password, CancellationToken ct = default) =>
        RunAsync<JsonElement>(["login", "-mac", mac, "-user", user], password + "\n", ct);

    public Task<ReadResult> ReadAsync(IEnumerable<Target> targets, CancellationToken ct = default) =>
        RunAsync<ReadResult>(["read", "-sweep", SweepFile], JsonSerializer.Serialize(targets.ToList(), Json), ct);

    public Task<ReadResult> DoAsync(Target t, string port, PoeAction action, CancellationToken ct = default) =>
        RunAsync<ReadResult>(["do", "-sweep", SweepFile, "-port", port, "-action", action.ToString().ToLowerInvariant()],
            JsonSerializer.Serialize(t, Json), ct);

    public Task<ReadResult> SaveAsync(Target t, CancellationToken ct = default) =>
        RunAsync<ReadResult>(["save", "-sweep", SweepFile], JsonSerializer.Serialize(t, Json), ct);

    async Task<T> RunAsync<T>(string[] args, string? stdin, CancellationToken ct)
    {
        if (!File.Exists(CorePath)) throw new CoreException($"poe-control-core not found (looked for {CorePath})");
        var psi = new ProcessStartInfo(CorePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new CoreException("poe-control-core didn't start");
        if (stdin is not null) await p.StandardInput.WriteAsync(stdin);
        p.StandardInput.Close();
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return Parse<T>(await stdout, await stderr);
    }

    /// <summary>The core's answer, or its {"error": ...} as an exception.</summary>
    public static T Parse<T>(string stdout, string stderr = "")
    {
        if (string.IsNullOrWhiteSpace(stdout))
            throw new CoreException("poe-control-core gave no answer" + (stderr.Trim().Length > 0 ? ": " + stderr.Trim() : ""));
        using var doc = JsonDocument.Parse(stdout);
        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e))
            throw new CoreException(e.GetString() ?? "error");
        return doc.RootElement.Deserialize<T>(Json) ?? throw new CoreException("poe-control-core's answer was empty");
    }
}

public enum PoeAction { Restart, Off, On }
