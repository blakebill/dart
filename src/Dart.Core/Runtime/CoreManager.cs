using System.Buffers;
using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Ccb = Dart.Core.Converter.CoreConfigBuilder;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using static System.IO.Path;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Runtime;

public sealed partial class CoreManager : IDisposable {
    private const int MaxLogs = 400;
    private sealed record CachedVersionEntry(string Fingerprint, string Version);
    private static readonly string[] RetFiles = ["country.mmdb", "ASN.mmdb", "ASN.mmdb.stage"];
    private readonly AppStore _store; private readonly Lock _logLock = new(), _procLock = new();
    private readonly LogEntry[] _logs = new LogEntry[MaxLogs]; private readonly ElevatedTunHelperClient _tunHelper = new();
    private int _logHead, _logCount; private long _logSeq, _cachedBinaryAt, _activeInstanceId;
    private Process? _process; private nint _jobHandle; private volatile bool _runningViaHelper;
    private Action<string>? _helperLineHandler; private Action<int>? _helperExitHandler;
    private string? _cachedBinaryPath; private volatile CachedVersionEntry? _cachedVersion;
    public long ActiveInstanceId => Volatile.Read(ref _activeInstanceId);
    public string RuntimeDirectory { get; } public bool IsRunningViaHelper => _runningViaHelper;
    public string CoreDataDirectory => Combine(RuntimeDirectory, "core"); public string FletchDirectory => Combine(RuntimeDirectory, "fletch");
    public string FletchVersionMarkerPath => Combine(FletchDirectory, "fletch-version.txt");
    public string FletchPreviousBinaryPath => Combine(FletchDirectory, FletchBinaryName + ".prev");
    public string FletchPreviousVersionMarkerPath => Combine(FletchDirectory, "fletch-version.txt.prev");
    public string FletchGeoDataPath => Combine(CoreDataDirectory, FletchGeoDataFileName);
    public string FletchPreviousGeoDataPath => Combine(CoreDataDirectory, FletchGeoDataFileName + ".prev");
    public string ConfigYamlPath => Combine(CoreDataDirectory, "config.yaml");
    public string BundledBinDirectory { get; } public string ClashApiSecret { get; } public bool IsRunning => ProcessId.HasValue;
    public event Action<LogEntry>? LogAdded; public event Action<int>? UnexpectedExit;
    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]")] private static partial Regex AnsiRegex();
    [GeneratedRegex(@"(?:Fletch|version)\s+v?(\S+)|\bv?(\d+\.\d+\.\d+(?:[-.\w]*)?)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionExtractRegex();

    public CoreManager(AppStore store, string? bundledBinDirectory = null) {
        _store = store; RuntimeDirectory = Combine(store.RootDirectory, "runtime");
        Directory.CreateDirectory(CoreDataDirectory); Directory.CreateDirectory(FletchDirectory);
        BundledBinDirectory = bundledBinDirectory ?? ResolveDefaultBundledBinDir();
        ClashApiSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _jobHandle = Win32Native.CreateKillOnCloseJobObject();
        _tunHelper.LogLineReceived += raw => Volatile.Read(ref _helperLineHandler)?.Invoke(raw);
        _tunHelper.RemoteProcessExited += code => Volatile.Read(ref _helperExitHandler)?.Invoke(code);
        CleanupRetiredCoresOnce(); CleanupStaleRuntimeFletchIfBundledNewer();
    }
    public int? ProcessId => _runningViaHelper ? (_tunHelper.IsConnected ? _tunHelper.RemoteCorePid : null) : DirectPid();
    private int? DirectPid() { lock (_procLock) return _process == null ? null : Try(() => _process.HasExited ? (int?)null : _process.Id); }
    public bool CanStartTunWithoutElevation() => ElevatedTunHelperServer.CanStartInstalledServiceWithoutElevation(ResolveBinaryPath());
    public Task EnsureElevatedTunHelperAsync(string lang, CancellationToken ct = default) =>
        _tunHelper.EnsureConnectedAsync(RuntimeDirectory, ResolveBinaryPath(true), lang, ct);
    public Task SyncElevatedGeoDataAsync(CancellationToken ct = default) =>
        _runningViaHelper ? _tunHelper.SyncGeoDataAsync(CoreDataDirectory, ct) : Task.CompletedTask;
    public Task SyncElevatedConfigAsync(CancellationToken ct = default) =>
        _runningViaHelper && ResolveBinaryPath() is { Length: > 0 } bin ? _tunHelper.SyncConfigAsync(new() {
            BinPath = bin, ConfigYamlPath = ConfigYamlPath, CoreDataDirectory = CoreDataDirectory,
            RuntimeDirectory = RuntimeDirectory, EnableTun = true }, ct) : Task.CompletedTask;
    public Task ShutdownHelperAsync() => _tunHelper.DisconnectGracefullyAsync();
    public void InvalidateBinaryCache() { _cachedBinaryPath = null; _cachedVersion = null; }
    public string? GetCachedVersion() => _cachedVersion?.Version;
    public void AppendGuiLog(string message) => AppendLog($"[gui] {message}");
    private void AppendLog(string line) => AppendStructuredLog(DateTimeOffset.Now, DetectLogLevel(line), line);
    public void ClearLogs() { lock (_logLock) { Array.Clear(_logs); _logHead = _logCount = 0; } }
    public static string StripAnsi(string s) => string.IsNullOrEmpty(s) || s.IndexOf('\x1b') < 0 ? s : AnsiRegex().Replace(s, "");
    private string BuildSafePaths() =>
        Environment.GetEnvironmentVariable("SAFE_PATHS") is var ex && HasText(ex) ? $"{ex};{RuntimeDirectory}" : RuntimeDirectory;
    private string RequireFletch() => ResolveBinaryPath() is { Length: > 0 } b && File.Exists(b)
        ? b : throw new FileNotFoundException("Fletch core binary (fletch.exe) is not installed.");
    private void CleanupStaleRuntimeFletchIfBundledNewer() => Try(() => {
        string rt = Combine(FletchDirectory, FletchBinaryName), bun = Combine(BundledBinDirectory, "fletch", FletchBinaryName),
            man = Combine(BundledBinDirectory, "manifest.json");
        if (!File.Exists(rt) || !File.Exists(FletchVersionMarkerPath) || !File.Exists(bun) || !File.Exists(man)
            || File.ReadAllText(FletchVersionMarkerPath).Trim() is not { Length: > 0 } rtVer) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(man));
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("components", out var comps)
            || comps.ValueKind != JsonValueKind.Array) return;
        static string CleanLocal(string s) => s.EndsWith("-local", IC) ? s[..^6] : s;
        foreach (var c in comps.EnumerateArray())
            if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("name", out var n) && EqIc(n.GetString(), "fletch")
                && c.TryGetProperty("version", out var v) && NormalizeVersionString(v.GetString()) is { Length: > 0 } bv
                && UpdateService.CompareVersionTags(CleanLocal(bv), CleanLocal(rtVer)) is var cmp
                && (cmp > 0 || (cmp == 0 && bv.EndsWith("-local", IC) && File.GetLastWriteTimeUtc(bun) > File.GetLastWriteTimeUtc(rt)))) {
                Fu.TryDelete(rt); if (!File.Exists(rt)) Fu.TryDelete(FletchVersionMarkerPath); break;
            }
    });
    private static ProcessStartInfo MakePsi(string file, string workDir, string? safePaths, bool redirectIn, IEnumerable<string>? args = null) {
        var psi = new ProcessStartInfo { FileName = file, WorkingDirectory = workDir, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = redirectIn, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8 };
        if (safePaths != null) psi.Environment["SAFE_PATHS"] = safePaths;
        if (args != null) foreach (var a in args) psi.ArgumentList.Add(a); return psi;
    }
    internal static ProcessStartInfo CreateCoreProcessStartInfo(string binPath, string configPath, string workDir, string safePaths) =>
        MakePsi(binPath, workDir, safePaths, true, ["--config", configPath, "--workdir", workDir, "--log-format", "json", "--graceful-stdin"]);
    internal static Process? SpawnCoreProcess(string binPath, string cfgPath, string workDir, string safePaths, nint jobHandle,
        Action<string?> onLine, Action<Process, int> onExit) {
        var proc = new Process { StartInfo = CreateCoreProcessStartInfo(binPath, cfgPath, workDir, safePaths), EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => onLine(e.Data); proc.ErrorDataReceived += (_, e) => onLine(e.Data);
        proc.Exited += (_, _) => { var code = 0; Try(() => code = proc.ExitCode); onExit(proc, code); };
        if (!proc.Start()) { proc.Dispose(); return null; }
        if (jobHandle != 0) Try(() => Win32Native.AssignProcessToJobObject(jobHandle, proc.Handle));
        proc.BeginOutputReadLine(); proc.BeginErrorReadLine(); return proc;
    }
    public void EmergencyKillSync() {
        _runningViaHelper = false; Volatile.Write(ref _helperExitHandler, null); Volatile.Write(ref _helperLineHandler, null);
        _tunHelper.ShutdownSync(); Process? p; lock (_procLock) { p = _process; _process = null; }
        if (p == null) return;
        Try(() => {
            if (!p.HasExited && p.StartInfo.RedirectStandardInput) Try(() =>
                { p.StandardInput.WriteLine("QUIT"); p.StandardInput.Flush(); p.StandardInput.Close(); p.WaitForExit(350); });
            if (!p.HasExited) p.Kill();
        }); Try(p.Dispose);
    }
    private static string ResolveDefaultBundledBinDir() {
        var (b, direct) = (AppContext.BaseDirectory, Combine(AppContext.BaseDirectory, "bin"));
        if (Directory.Exists(direct)) return direct;
        if (Combine(b, "resources", "bin") is var res && Directory.Exists(res)) return res;
        for (var c = new DirectoryInfo(b); c != null; c = c.Parent)
            if (File.Exists(Combine(c.FullName, "Dart.sln")) && Combine(c.FullName, "bin") is var d && Directory.Exists(d)) return d;
        return direct;
    }
    public string? ResolveBinaryPath(bool bypassCache = false) {
        var now = NowMs();
        if (!bypassCache && _cachedBinaryPath != null && now - _cachedBinaryAt < 5000 && File.Exists(_cachedBinaryPath))
            return _cachedBinaryPath;
        // Preserve runtime-before-bundled precedence.
        string? found = null;
        foreach (var d in (ReadOnlySpan<string>)[FletchDirectory, Combine(FletchDirectory, "bin"), CoreDataDirectory,
            Combine(RuntimeDirectory, "bin"), RuntimeDirectory, Combine(BundledBinDirectory, "fletch"),
            Combine(BundledBinDirectory, "fletch", "bin"), BundledBinDirectory, Combine(BundledBinDirectory, "bin")])
            if (Combine(d, FletchBinaryName) is var p && File.Exists(p)) { found = p; break; }
        found ??= Try(() => GetFullPath(Combine(BundledBinDirectory, "..", "..", "Kernel", "fletch", "target", "release",
            FletchBinaryName)) is var dev && File.Exists(dev) ? dev : null);
        (_cachedBinaryPath, _cachedBinaryAt) = (found, now); return found;
    }
    public async Task<string?> GetCoreVersionAsync(CancellationToken ct = default) {
        var bin = ResolveBinaryPath(); if (bin == null || !File.Exists(bin)) return null;
        var info = new FileInfo(bin); var fp = $"{bin}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        if (_cachedVersion is { } c && c.Fingerprint == fp) return c.Version;
        return await CA(TryAsync(async () => {
            var (_, so, se) = await CA(RunFletchCliAsync(bin, ["--version"], 5000, ct));
            var m = VersionExtractRegex().Match($"{so}\n{se}");
            var ver = m.Success ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) : null;
            if (HasText(ver)) _cachedVersion = new(fp, ver); return ver;
        }));
    }
    private Task<(int Code, string Out, string Err)> RunFletchCliAsync(string bin, IReadOnlyList<string> args, int ms, CancellationToken ct) =>
        RunCapturedProcessAsync(bin, args, ms, ct, safePaths: BuildSafePaths(), jobHandle: _jobHandle, stripAnsi: true);
    public bool RestorePreviousCoreBinaryIfBroken() {
        var cur = Combine(FletchDirectory, FletchBinaryName);
        var prev = FletchPreviousBinaryPath;
        if (File.Exists(cur) && Fu.IsValidPeExecutable(cur, 512 * 1024)) {
            if (File.Exists(prev)) Fu.TryDelete(prev);
            if (File.Exists(FletchPreviousVersionMarkerPath)) Fu.TryDelete(FletchPreviousVersionMarkerPath);
            return false;
        }
        if (!File.Exists(prev) || !Fu.IsValidPeExecutable(prev, 512 * 1024)) return false;
        try {
            Fu.ReplaceFile(prev, cur);
            Try(() => {
                if (File.Exists(FletchPreviousVersionMarkerPath)) Fu.ReplaceFile(FletchPreviousVersionMarkerPath, FletchVersionMarkerPath);
                else Fu.TryDelete(FletchVersionMarkerPath);
            });
            InvalidateBinaryCache();
            return true;
        } catch { return false; }
    }
    public bool RestorePreviousGeoDataIfBroken() {
        var cur = FletchGeoDataPath;
        var prev = FletchPreviousGeoDataPath;
        if (File.Exists(cur) && Fu.IsValidFletchGeoFile(cur)) {
            if (File.Exists(prev)) Fu.TryDelete(prev);
            return false;
        }
        foreach (var cand in (ReadOnlySpan<string>)[prev, Combine(CoreDataDirectory, "fletch.fgd.stage")]) {
            if (!File.Exists(cand) || !Fu.IsValidFletchGeoFile(cand)) continue;
            try {
                Fu.ReplaceFile(cand, cur);
                if (!EqIc(cand, prev)) Fu.TryDelete(prev);
                return true;
            } catch { }
        }
        return false;
    }
    public bool EnsureAndCheckGeoData() {
        Directory.CreateDirectory(CoreDataDirectory); var dest = FletchGeoDataPath; long destSec = 0;
        var valid = File.Exists(dest) && Fu.TryReadFletchGeoHeader(dest, out _, out _, out destSec);
        if (!valid && RestorePreviousGeoDataIfBroken())
            valid = File.Exists(dest) && Fu.TryReadFletchGeoHeader(dest, out _, out _, out destSec);
        if (File.Exists(dest) && !valid) Fu.TryDelete(dest);
        var fullDest = GetFullPath(dest);
        foreach (var src in (ReadOnlySpan<string>)[Combine(BundledBinDirectory, "fletch", FletchGeoDataFileName),
            Combine(BundledBinDirectory, FletchGeoDataFileName), Combine(RuntimeDirectory, FletchGeoDataFileName)]) {
            if (EqIc(GetFullPath(src), fullDest) || !File.Exists(src)
                || !Fu.TryReadFletchGeoHeader(src, out _, out _, out var srcSec)) continue;
            if (!valid || (srcSec > destSec && srcSec > 0)) Try(() => { File.Copy(src, dest, true); valid = true; });
            break;
        }
        return valid;
    }
    public List<GeoDataFileInfo> GetGeoDataInventory() {
        EnsureAndCheckGeoData();
        if (!File.Exists(FletchGeoDataPath)) return [new() { Name = FletchGeoDataFileName, Status = "missing" }];
        var info = new FileInfo(FletchGeoDataPath); var mtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        return [Fu.TryReadFletchGeoHeader(FletchGeoDataPath, out var gs, out var gi, out var bs, out var asn)
            ? new() { Name = FletchGeoDataFileName, Size = info.Length, UpdatedAt = bs > 0 ? bs * 1000L : mtime,
                Status = "compiled", GeositeCategories = gs, GeoipCategories = gi, HasAsn = asn }
            : new() { Name = FletchGeoDataFileName, Size = info.Length, UpdatedAt = mtime, Status = "corrupt" }];
    }
    private async Task<T> RunGeoCliAsync<T>(string bin, string sub, IReadOnlyList<string> args, int ms,
        JsonTypeInfo<T> ti, CancellationToken ct, bool allowErrJson = false) {
        var (code, so, se) = await CA(RunFletchCliAsync(bin, args, ms, ct));
        if (allowErrJson && HasText(so))
            try { if (JsonSerializer.Deserialize(so, ti) is { } parsed) return parsed; } catch when (code != 0) { }
        if (code != 0 || allowErrJson) {
            var tail = (Blank(se) ? so : se) is var err && Blank(err) ? $" with exit code {code}." : $": {err}";
            throw new InvalidOperationException($"fletch geodata {sub} failed{tail}");
        }
        return JsonSerializer.Deserialize(so, ti) ?? throw new InvalidDataException($"fletch geodata {sub} returned empty JSON output.");
    }
    public Task<FletchGeodataInspectResult> InspectFletchGeoDataAsync(string? fgdPath = null, CancellationToken ct = default) {
        var (bin, t) = (RequireFletch(), Blank(fgdPath) ? FletchGeoDataPath : GetFullPath(fgdPath));
        if (!File.Exists(t)) throw new FileNotFoundException($"Fletch GeoData file not found: {t}", t);
        return RunGeoCliAsync(bin, "inspect", ["geodata", "inspect", t], 15_000, Jc.Default.FletchGeodataInspectResult, ct, true);
    }
    public async Task<FletchGeodataInspectResult> UnpackFletchGeoDataOfflineAsync(
        string zstPath, string? outputPath = null, CancellationToken ct = default) {
        var (bin, src) = (RequireFletch(), GetFullPath(zstPath));
        if (!File.Exists(src)) throw new FileNotFoundException($"Compressed Fletch GeoData file not found: {src}", src);
        var target = Blank(outputPath) ? FletchGeoDataPath : GetFullPath(outputPath);
        var res = await CA(RunGeoCliAsync(bin, "unpack", ["geodata", "unpack", src, "-o", target], 60_000,
            Jc.Default.FletchGeodataInspectResult, ct));
        return res.Crc32Ok ? res : throw new InvalidDataException("Unpacked fletch.fgd failed CRC32 integrity verification.");
    }
    public async Task<(bool Ok, string Output)> ValidateConfigYamlAsync(string yamlContent, CancellationToken ct = default) {
        var bin = ResolveBinaryPath(); if (bin == null || !File.Exists(bin)) return (false, "Fletch core binary is not installed.");
        EnsureAndCheckGeoData(); var tmp = Fu.UniqueSibling(ConfigYamlPath, "check") + ".yaml";
        try {
            await CA(File.WriteAllTextAsync(tmp, yamlContent, Utf8NoBom, ct));
            var (code, so, se) = await CA(RunFletchCliAsync(
                bin, ["--check", "--config", tmp, "--workdir", CoreDataDirectory, "--log-format", "json"], 15_000, ct));
            var raw = $"{so}\n{se}".Trim(); string? last = null;
            foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (TryParseFletchLogJson(line, out _, out _, out _, out _, out var msg)) last = msg;
            return (code == 0, last ?? raw);
        } finally { Fu.TryDelete(tmp); }
    }
    private static bool TryParseFletchLogJson(
        string raw, out long ts, out string lvl, out string? comp, out string? evt, out string msg) {
        ts = 0; lvl = "info"; comp = evt = null; msg = ""; var tr = raw.AsSpan().Trim();
        if (tr.Length < 2 || tr[0] != '{' || tr[^1] != '}') return false;
        var maxB = Utf8.GetMaxByteCount(tr.Length); byte[]? rented = maxB > 1024 ? ArrayPool<byte>.Shared.Rent(maxB) : null;
        try {
            Span<byte> buf = rented != null ? rented.AsSpan(0, maxB) : stackalloc byte[1024];
            var r = new Utf8JsonReader(buf[..Utf8.GetBytes(tr, buf)], true, default);
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) return false;
            while (r.Read() && r.TokenType != JsonTokenType.EndObject) {
                if (r.TokenType != JsonTokenType.PropertyName) continue;
                var p = r.ValueSpan; if (!r.Read()) return false;
                if (p.SequenceEqual("ts"u8) && r.TokenType == JsonTokenType.Number) r.TryGetInt64(out ts);
                else if (r.TokenType != JsonTokenType.String) r.Skip();
                else if (p.SequenceEqual("level"u8)) lvl = NormalizeJsonLogLevel(r.ValueSpan);
                else if (p.SequenceEqual("component"u8)) comp = r.GetString();
                else if (p.SequenceEqual("event"u8)) evt = r.GetString();
                else if (p.SequenceEqual("msg"u8)) msg = r.GetString() ?? "";
            }
            return msg.Length > 0;
        } catch (JsonException) { return false; } finally { if (rented != null) ArrayPool<byte>.Shared.Return(rented); }
    }
    private static string NormalizeJsonLogLevel(ReadOnlySpan<byte> l) =>
        Ascii.EqualsIgnoreCase(l, "error"u8) || Ascii.EqualsIgnoreCase(l, "fatal"u8) ? "error"
        : Ascii.EqualsIgnoreCase(l, "warn"u8) || Ascii.EqualsIgnoreCase(l, "warning"u8) ? "warning"
        : Ascii.EqualsIgnoreCase(l, "debug"u8) || Ascii.EqualsIgnoreCase(l, "trace"u8) ? "debug" : "info";

    private void NotifyUnexpectedExit(string label, int code)
        { AppendLog($"[gui] {label} exited unexpectedly (code {code})."); UnexpectedExit?.Invoke(code); }
    public async Task StartAsync(string yamlContent, int mixedPort, int clashApiPort, bool enableTun,
        ClashApiClient apiClient, CancellationToken ct = default) {
        var (lang, isEn) = (_store.CurrentLanguage, EqIc(_store.CurrentLanguage, "en"));
        if (enableTun) await CA(_tunHelper.EnsureConnectedAsync(RuntimeDirectory, ResolveBinaryPath(true), lang, ct));
        await CA(StopAsync());
        var bin = ResolveBinaryPath(true) ?? throw new FileNotFoundException(isEn
            ? "Fletch binary not found. Please check Core settings." : "未找到 Fletch 内核文件，请前往「设置」检查运行内核。");
        foreach (var (p, en, zh) in new[] { (mixedPort, "Mixed proxy port", "混合代理端口"),
            (clashApiPort, "Clash API port", "控制接口端口") })
            if (Win32Native.AreLoopbackTcpPortsListening(p, 0) && await CA(IsPortOpenAsync(p)))
                throw new InvalidOperationException(isEn ? $"{en} {p} is already in use by another process."
                    : $"{zh} {p} 已被其他程序占用。");
        Fu.WriteTextAtomic(ConfigYamlPath, yamlContent);
        Interlocked.Increment(ref _activeInstanceId);
        string? fatalErr = null, lastDiag = null; int tunLogReady = 0, tunRetrying = 0, startState = 0, earlyCode = 0;
        string EarlyErr() => Volatile.Read(ref fatalErr) ?? $"Core exited early (code {Volatile.Read(ref earlyCode)}).";
        bool TryEarly(int c) {
            if (Interlocked.CompareExchange(ref startState, 2, 0) != 0) return false; Volatile.Write(ref earlyCode, c); return true;
        }
        void HandleLine(string? raw) {
            if (string.IsNullOrEmpty(raw)) return; var clean = StripAnsi(raw);
            bool json = TryParseFletchLogJson(clean, out var tsMs, out var lvl, out var comp, out var evt, out var msg);
            var disp = !json ? clean : Blank(comp) ? msg : $"[{comp}] {msg}";
            var at = json && tsMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(tsMs).ToLocalTime() : DateTimeOffset.Now;
            AppendStructuredLog(at, json ? lvl : lvl = DetectLogLevel(clean), disp);
            if (lvl is "warning" or "error") Volatile.Write(ref lastDiag, disp);
            if (!json && clean.Contains("Start Tun interface timeout", IC)) Volatile.Write(ref tunRetrying, 1);
            if (json ? EqIc(evt, "fatal") : IsFatalStartupLine(clean, enableTun))
                Interlocked.CompareExchange(ref fatalErr, disp, null);
            if (enableTun && (json ? EqIc(evt, "tun_ready") : clean.Contains("[TUN]", IC) && clean.Contains("Tun adapter listening at:", IC)))
                { Volatile.Write(ref tunRetrying, 0); Volatile.Write(ref tunLogReady, 1); }
        }
        if (enableTun) {
            Volatile.Write(ref _helperLineHandler, HandleLine);
            Volatile.Write(ref _helperExitHandler, code => {
                if (TryEarly(code) || !_runningViaHelper) return;
                _runningViaHelper = false; NotifyUnexpectedExit("Elevated core process", code);
            });
            _runningViaHelper = true;
            try {
                var st = _store.GetSettings();
                await CA(_tunHelper.StartCoreAsync(new() { BinPath = bin, ConfigYamlPath = ConfigYamlPath,
                    CoreDataDirectory = CoreDataDirectory, RuntimeDirectory = RuntimeDirectory, EnableTun = true,
                    BypassCidrs = st.TunAutoRoute ? st.TunBypassCidrs : [] }, ct));
            } catch { await CA(StopAsync()); throw; }
        } else {
            var proc = SpawnCoreProcess(bin, ConfigYamlPath, CoreDataDirectory, BuildSafePaths(), _jobHandle, HandleLine,
                (p, code) => {
                    if (TryEarly(code)) return;
                    var act = false; lock (_procLock) { if (ReferenceEquals(_process, p)) { _process = null; act = true; } }
                    if (act) { Try(p.Dispose); NotifyUnexpectedExit("Fletch process", code); }
                }) ?? throw new InvalidOperationException($"Failed to spawn {GetFileName(bin)}.");
            lock (_procLock) _process = proc; _runningViaHelper = false;
        }
        var sw = Stopwatch.StartNew(); int maxWait = enableTun ? 35_000 : 12_000, pollMs = 15;
        bool lastMixed = false, lastApi = false, apiOk = false;
        try {
            while (sw.ElapsedMilliseconds < maxWait) {
                ct.ThrowIfCancellationRequested();
                if (Volatile.Read(ref fatalErr) is { } fatal) throw new InvalidOperationException(fatal);
                if (Volatile.Read(ref startState) == 2) {
                    if (Volatile.Read(ref fatalErr) == null) await CA(Task.Delay(150, ct));
                    throw new InvalidOperationException(EarlyErr());
                }
                var pid = ProcessId;
                if (!pid.HasValue) {
                    if (Volatile.Read(ref fatalErr) == null) await CA(Task.Delay(150, ct));
                    throw new InvalidOperationException(EarlyErr());
                }
                var portsOk = Win32Native.AreLoopbackTcpPortsListening(mixedPort, clashApiPort, pid.Value)
                    ? (lastMixed = lastApi = true)
                    : (lastMixed = await CA(IsPortOpenAsync(mixedPort, 80))) && (lastApi = await CA(IsPortOpenAsync(clashApiPort, 80)));
                var tunOk = !enableTun || Volatile.Read(ref tunLogReady) != 0;
                if (!tunOk && portsOk && !(tunOk = TunAdapterService.HasActiveTunInterface()) && Volatile.Read(ref tunRetrying) == 0
                    && await CA(TryAsync(() => apiClient.GetConfigsAsync(1500, ct))) is { } cfg)
                    (apiOk, tunOk) = (true, cfg.Tun?.Enable == true);
                ct.ThrowIfCancellationRequested();
                if (portsOk && tunOk && ProcessId.HasValue
                    && (apiOk || (apiOk = await CA(TryAsync(() => apiClient.GetConfigsAsync(1500, ct))) != null))
                    && ProcessId.HasValue) {
                    if (Interlocked.CompareExchange(ref startState, 1, 0) != 0) throw new InvalidOperationException(EarlyErr());
                    if (enableTun) TunAdapterService.FlushDnsAndNotifyBrowsers(true);
                    AppendLog(enableTun ? "[gui] Dart TUN is ready." : "[gui] Core is ready."); return;
                }
                await CA(Task.Delay(pollMs, ct)); pollMs = Math.Min(120, pollMs * 2);
            }
            var suf = Volatile.Read(ref lastDiag) is var d && HasText(d) ? $" ({d})" : "";
            var det = !lastMixed || !lastApi ? (isEn ? "local proxy/API ports did not open" : "本地代理或控制端口未就绪")
                : !apiOk ? (isEn ? "controller API did not pass identity check" : "控制接口未通过身份校验")
                : (isEn ? "Dart TUN adapter did not become ready" : "Dart TUN 虚拟网卡未就绪");
            throw new TimeoutException(enableTun
                ? (isEn ? $"Timed out waiting for Dart TUN ({det}){suf}" : $"等待 Dart TUN 就绪超时（{det}）{suf}")
                : (isEn ? $"Timed out waiting for local proxy ports to become ready.{suf}" : $"等待本地代理端口就绪超时。{suf}"));
        } catch { await CA(StopAsync()); throw; }
    }
    private static bool IsFatalStartupLine(string c, bool tun) =>
        c.Contains("Start Mixed(http+socks) server error:", IC) || c.Contains("External controller listen error:", IC)
        || c.Contains("level=fatal", IC) || (tun && (c.Contains("Start TUN listening error:", IC)
            || c.Contains("configure tun interface:", IC) || c.Contains("failed to create tun", IC)));
    public async Task StopAsync() {
        Volatile.Write(ref _helperExitHandler, null); Volatile.Write(ref _helperLineHandler, null);
        var wasHelper = _runningViaHelper; _runningViaHelper = false;
        if (wasHelper) await CA(_tunHelper.StopCoreAsync());
        Process? proc; lock (_procLock) { proc = _process; _process = null; }
        if (proc != null) await CA(ElevatedTunHelperServer.TerminateCoreProcessGracefullyAsync(proc));
        if (wasHelper) TunAdapterService.FlushDnsAndNotifyBrowsers(true);
    }
    private void AppendStructuredLog(DateTimeOffset ts, string level, string line) {
        var entry = new LogEntry { Sequence = Interlocked.Increment(ref _logSeq), Timestamp = ts, Level = level,
            Line = line.Length <= 2048 ? line : line[..2048] };
        lock (_logLock) { _logs[(_logHead + _logCount) % MaxLogs] = entry;
            if (_logCount < MaxLogs) _logCount++; else _logHead = (_logHead + 1) % MaxLogs; }
        LogAdded?.Invoke(entry);
    }
    public List<LogEntry> GetRecentLogs() { lock (_logLock) {
        var res = new List<LogEntry>(_logCount);
        for (var i = 0; i < _logCount; i++) res.Add(_logs[(_logHead + i) % MaxLogs]); return res;
    } }
    internal static string DetectLogLevel(string line) =>
        line.Contains("level=error", IC) || line.Contains("level=fatal", IC) || line.Contains("panic:", IC)
        || line.Contains("exited unexpectedly", IC) || line.Contains(" error", IC) ? "error"
        : line.Contains("level=warn", IC) || line.Contains(" warning", IC) ? "warning"
        : line.Contains("level=debug", IC) || line.Contains("level=trace", IC) ? "debug" : "info";
    public static Task<bool> IsPortOpenAsync(int port, int timeoutMs = 250) => TryAsync(async () => {
        using var c = new TcpClient(); using var cts = new CancellationTokenSource(timeoutMs);
        await CA(c.ConnectAsync("127.0.0.1", port, cts.Token)); return true;
    });
    internal static async Task<(int ExitCode, string StdOut, string StdErr)> RunCapturedProcessAsync(
        string fileName, IReadOnlyList<string> args, int timeoutMs, CancellationToken ct = default,
        string? workingDirectory = null, string? safePaths = null, nint jobHandle = 0, bool stripAnsi = false) {
        using var cts = TimeoutCts(timeoutMs, ct);
        var psi = MakePsi(fileName, workingDirectory ?? GetDirectoryName(fileName) ?? "", safePaths, false, args);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {GetFileName(fileName)}.");
        if (jobHandle != 0) Try(() => Win32Native.AssignProcessToJobObject(jobHandle, proc.Handle));
        try {
            var (oT, eT) = (proc.StandardOutput.ReadToEndAsync(cts.Token), proc.StandardError.ReadToEndAsync(cts.Token));
            await CA(Task.WhenAll(oT, eT, proc.WaitForExitAsync(cts.Token)));
            string Clean(string s) => (stripAnsi ? StripAnsi(s) : s).Trim();
            return (proc.ExitCode, Clean(oT.Result), Clean(eT.Result));
        } catch (OperationCanceledException) { Try(() => { if (!proc.HasExited) proc.Kill(true); }); throw; }
    }
    private void CleanupRetiredCoresOnce() {
        var marker = Combine(RuntimeDirectory, ".retired-core-cleanup-v2"); if (File.Exists(marker)) return;
        Try(() => {
            var legDir = Combine(RuntimeDirectory, "mihomo");
            string[] bins = [Combine(CoreDataDirectory, "mihomo.exe"), Combine(RuntimeDirectory, "mihomo.exe"),
                Combine(RuntimeDirectory, "bin", "mihomo.exe")];
            var hasLeg = Directory.Exists(legDir) || bins.Any(File.Exists) || File.Exists(Combine(CoreDataDirectory, "country.mmdb"))
                || File.Exists(Combine(RuntimeDirectory, "country.mmdb"));
            if (Directory.Exists(legDir) && (new DirectoryInfo(legDir).Attributes & FileAttributes.ReparsePoint) == 0) Directory.Delete(legDir, true);
            foreach (var p in bins) Fu.TryDelete(p);
            foreach (var f in RetFiles) { Fu.TryDelete(Combine(CoreDataDirectory, f)); Fu.TryDelete(Combine(RuntimeDirectory, f)); }
            if (hasLeg) foreach (var f in (ReadOnlySpan<string>)["geoip.dat", "geosite.dat", "geodata-meta.json"])
                Fu.TryDelete(Combine(CoreDataDirectory, f));
            File.WriteAllText(marker, "1\n");
        });
    }
    public void Dispose() { StopAsync().GetAwaiter().GetResult(); _tunHelper.Dispose();
        if (Interlocked.Exchange(ref _jobHandle, 0) is not 0 and var job) Win32Native.CloseHandle(job); }
}

public sealed record RunningCoreTopology(
    int Mixed, int Api, bool Tun, string Stack, bool Strict, int Mtu, bool Ipv6,
    bool AutoRoute, bool AutoDetect, bool DnsHijack, string TunDns, string BypassCidrsKey) {
    public static RunningCoreTopology Capture(AppSettings s) => new(
        s.MixedPort, s.ClashApiPort, s.EnableTun, NormalizeTunStack(s.TunStack), s.TunStrictRoute, NormalizeTunMtu(s.TunMtu),
        s.EnableIpv6 && !s.DnsStrategy.Equals("ipv4_only", IC), s.TunAutoRoute, s.TunAutoDetectInterface, s.TunDnsHijack,
        NormalizeTunDnsMode(s.TunDnsMode),
        s.EnableTun && s.TunAutoRoute && s.TunBypassCidrs.Count > 0 ? string.Join(';', s.TunBypassCidrs) : "");
}

public sealed class RuntimeApplyUnknownException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class ApplyAttemptRef { public long TargetCoreGen; }

public sealed record PreparedKernelApply(
    HydratedSubscription Profile, AppSettings Settings, BuiltCoreConfig Built, ConfigInputSnapshot InputSnapshot,
    ManagedNodeOverride? CandidatePinOverride = null, bool UseExplicitPin = false);

/// <summary>
/// Host callbacks for <see cref="RuntimeService"/> (configured by DartController or standalone tests).
/// Lifecycle callbacks run inside CoreLifecycleLane (must not re-enter it) and outside AppStore._gate.
/// Active lane CancellationTokens propagate into async hooks; async hook exceptions trigger rollback/cleanup,
/// while synchronous notification hooks are expected to remain non-throwing.
/// </summary>
public sealed class RuntimeServiceHooks {
    public Func<int> GetCurrentMixedPort { get; init; } = static () => 0;
    public Action<bool>? SetLastRunning { get; init; }
    public Action? PullReflectedTrackerState { get; init; }
    public Func<ConfigInputSnapshot>? CaptureCurrentDesiredSnapshot { get; init; }
    public Func<bool> IsEnglish { get; init; } = static () => true;
    public Action? ClearLastProxyStates { get; init; }
    public Action? ResetLiveCaches { get; init; }
    public Action? StartRuntimeLoops { get; init; }
    public Action? StopRuntimeLoops { get; init; }
    public Action? ClearActiveSweepNodes { get; init; }
    public Action? FlushSmartEngine { get; init; }
    public Action? MarkSavedPendingStartIfStopped { get; init; }
    public Action? TrimIfDeepSleep { get; init; }
    public Action? AfterHotReloadApplied { get; init; }
    public Action? RaiseStateChanged { get; init; }
    public Func<HydratedSubscription, AppSettings, CancellationToken, ManagedNodeOverride?, bool, Task>? ApplyProfileContextAsync { get; init; }
    public Func<ConfigApplyTicket, bool, CancellationToken, Task<bool>>? ConfirmAppliedTicketAsync { get; init; }
    public Func<string, string>? RedactMessage { get; init; }
}

public sealed class RuntimeService {
    public const string CoreLifecycleLane = "core-lifecycle", RoutingSelectionLane = "routing-selection";
    public const string ProbeAndTestLane = "probe-and-test";

    private readonly CoreManager _core;
    private readonly ClashApiClient _api;
    private readonly SystemProxyService _sysProxy;
    private readonly ConnectionSnapshotService _conns;
    private readonly OperationCoordinator _ops;
    private readonly ConfigApplyTracker _tracker;
    private readonly RuntimeServiceHooks _hooks;
    private readonly AsyncLocal<object?> _lifecycleScope = new();
    private readonly Lock _liveGroupsGate = new();
    private volatile object? _activeLifecycleToken;
    private HashSet<string> _liveRoutedSelectGroups = new(ScOrd);
    private RunningCoreTopology? _runningTopology;
    private volatile bool _systemProxyOn, _intendedSysProxy, _coreIntended, _shuttingDown, _fallbackDirty;
    private volatile bool _lastHotReloadOutcomeUnknown, _forceCoreRunningForTest;
    private long _coreGen, _lifecycleEntryCount, _reentrancyViolationCount, _startCallCount, _stopCallCount;
    private long _hotReloadCallCount, _livePatchCallCount;
    private int _runtimeState = (int)CoreRuntimeState.Stopped;

    public RuntimeService(
        CoreManager core, ClashApiClient api, SystemProxyService systemProxy, ConnectionSnapshotService connections,
        OperationCoordinator operations, ConfigApplyTracker applyTracker, RuntimeServiceHooks? hooks = null) {
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _sysProxy = systemProxy ?? throw new ArgumentNullException(nameof(systemProxy));
        _conns = connections ?? throw new ArgumentNullException(nameof(connections));
        _ops = operations ?? throw new ArgumentNullException(nameof(operations));
        _tracker = applyTracker ?? throw new ArgumentNullException(nameof(applyTracker));
        _hooks = hooks ?? new();
    }

    internal Func<HydratedSubscription, AppSettings, BuiltCoreConfig, CancellationToken, Task<bool>>? HotReloadTestHook { get; set; }
    internal int VerifyReloadTimeoutMsForTest { get; set; } = 2500;
    internal Func<PreparedKernelApply, CancellationToken, Task>? StartCoreTestHook { get; set; }
    internal Func<Task>? StopCoreTestHook { get; set; }
    internal bool ForceCoreRunningForTest { get => _forceCoreRunningForTest; set => _forceCoreRunningForTest = value; }

    public CoreRuntimeState RuntimeState {
        get => (CoreRuntimeState)Volatile.Read(ref _runtimeState);
        internal set => Volatile.Write(ref _runtimeState, (int)value);
    }
    public long CurrentCoreGeneration => Volatile.Read(ref _coreGen);
    public long AdvanceCoreGeneration() => Interlocked.Increment(ref _coreGen);
    public RunningCoreTopology? RunningTopology {
        get => Volatile.Read(ref _runningTopology);
        internal set => Volatile.Write(ref _runningTopology, value);
    }
    public bool IsCoreRunning => _core.IsRunning || _forceCoreRunningForTest;
    public bool CoreIntended { get => _coreIntended; internal set => _coreIntended = value; }
    public bool ActiveOrIntended => IsCoreRunning || _coreIntended;
    public bool SystemProxyOn { get => _systemProxyOn; internal set => _systemProxyOn = value; }
    public bool IntendedSysProxy { get => _intendedSysProxy; internal set => _intendedSysProxy = value; }
    public bool HasSystemProxy => _systemProxyOn || _intendedSysProxy;
    public bool ShuttingDown { get => _shuttingDown; internal set => _shuttingDown = value; }
    public bool FallbackDirty { get => _fallbackDirty; internal set => _fallbackDirty = value; }
    public bool LastHotReloadOutcomeUnknown => _lastHotReloadOutcomeUnknown;
    public bool IsInLifecycleLane => _lifecycleScope.Value is { } tok && ReferenceEquals(tok, _activeLifecycleToken);
    public bool IsLifecycleBusy => _ops.IsLaneBusy(CoreLifecycleLane);
    public long LifecycleEntryCount => Volatile.Read(ref _lifecycleEntryCount);
    public long ReentrancyViolationCount => Volatile.Read(ref _reentrancyViolationCount);
    public long StartCallCount => Volatile.Read(ref _startCallCount);
    public long StopCallCount => Volatile.Read(ref _stopCallCount);
    public long HotReloadCallCount => Volatile.Read(ref _hotReloadCallCount);
    public long LivePatchCallCount => Volatile.Read(ref _livePatchCallCount);

    public bool IsSameRunningGeneration(long expectedGen) =>
        !_shuttingDown && IsCoreRunning && Volatile.Read(ref _coreGen) == expectedGen;
    public bool IsLiveRoutedSelectGroup(string groupName) { lock (_liveGroupsGate) return _liveRoutedSelectGroups.Contains(groupName); }

    internal static string MapOutbound(string tok) => tok switch { "direct" => "DIRECT", "reject" => "REJECT", _ => tok };
    internal static string? ResolveOverrideOutbound(string mode, string? def) =>
        (mode switch { "direct" => "DIRECT", "reject" => "REJECT", "proxy" => ProxyGroup, _ => def }) is { } r ? MapOutbound(r) : null;
    internal static async Task<TOut[]> RunBoundedAsync<TIn, TOut>(
        IEnumerable<TIn> items, int max, CancellationToken ct, Func<TIn, Task<TOut>> fn) {
        using var sem = new SemaphoreSlim(max, max);
        return await CA(Task.WhenAll(items.Select(async x => {
            await CA(sem.WaitAsync(ct)); try { return await CA(fn(x)); } finally { sem.Release(); }
        })));
    }

    internal long AttachMockRunningCoreForTest(int apiPort, AppSettings? topologySettings = null) {
        _api.Configure(apiPort, ""); _forceCoreRunningForTest = true;
        var gen = AdvanceCoreGeneration();
        RuntimeState = CoreRuntimeState.Running;
        if (topologySettings != null) RunningTopology = RunningCoreTopology.Capture(topologySettings);
        return gen;
    }
    internal void BeginShutdownState() => (_shuttingDown, _coreIntended, _forceCoreRunningForTest) = (true, false, false);
    internal void FinishShutdownState() { RuntimeState = CoreRuntimeState.Stopped; _tracker.ClearApplied(); }

    private string Redact(string msg) => _hooks.RedactMessage?.Invoke(msg) ?? msg;
    private Task StopCoreBackendAsync() => StopCoreTestHook != null ? StopCoreTestHook() : _core.StopAsync();
    private void EnsureNotReentrantLifecycle() {
        if (!IsInLifecycleLane) return;
        Interlocked.Increment(ref _reentrancyViolationCount);
        throw new InvalidOperationException("Nested re-entry into CoreLifecycleLane is prohibited.");
    }
    private async Task<T> ExecuteInLifecycleScopeAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct) {
        Interlocked.Increment(ref _lifecycleEntryCount);
        var token = new object();
        _activeLifecycleToken = token;
        _lifecycleScope.Value = token;
        try { return await CA(work(ct)); }
        finally {
            _lifecycleScope.Value = null;
            Interlocked.CompareExchange(ref _activeLifecycleToken, null, token);
        }
    }

    public Task RunLifecycleAsync(Func<CancellationToken, Task> work, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunLatestAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync<int>(async t => {
            await CA(work(t)); return 0;
        }, opCt), ct);
    }
    public Task<T> RunLifecycleAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunLatestAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync(work, opCt), ct);
    }
    public Task RunExclusiveStopAsync(bool rememberStopped = true, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunExclusiveAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync<int>(async _ => {
            await CA(CancelAuxLanesAsync());
            await CA(StopUnlockedAsync(rememberStopped));
            return 0;
        }, opCt), cancelInFlight: true, linkShutdown: false, ct: ct);
    }
    public Task RunExclusiveLifecycleAsync(
        Func<CancellationToken, Task> work, bool cancelInFlight = false, bool linkShutdown = true, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        return _ops.RunExclusiveAsync(CoreLifecycleLane, opCt => ExecuteInLifecycleScopeAsync<int>(async t => {
            await CA(work(t)); return 0;
        }, opCt), cancelInFlight, linkShutdown, ct);
    }
    public async Task RunCancellableLifecycleAsync(
        Func<CancellationToken, Task> work, bool cancelInFlight = false, int timeoutMs = Timeout.Infinite,
        CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        using var guard = await CA(_ops.AcquireCancellableGuardAsync(CoreLifecycleLane, cancelInFlight, timeoutMs, ct));
        if (guard == null) return;
        await CA(ExecuteInLifecycleScopeAsync<int>(async t => { await CA(work(t)); return 0; }, guard.Token));
    }
    public async Task<IDisposable?> AcquireExclusiveLifecycleGuardAsync(
        bool cancelInFlight = false, int timeoutMs = Timeout.Infinite, CancellationToken ct = default) {
        EnsureNotReentrantLifecycle();
        var guard = await CA(_ops.AcquireExclusiveGuardAsync(CoreLifecycleLane, cancelInFlight, timeoutMs, ct));
        if (guard != null) Interlocked.Increment(ref _lifecycleEntryCount);
        return guard;
    }
    public Task RunRoutingAsync(Func<CancellationToken, Task> work, CancellationToken ct = default) =>
        _ops.RunLatestAsync(RoutingSelectionLane, work, ct);
    public Task<T> RunRoutingAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default) =>
        _ops.RunLatestAsync(RoutingSelectionLane, work, ct);
    public async Task RunRoutingOrRestartAsync(
        Func<CancellationToken, Task<bool>> work, Func<CancellationToken, Task> restartAsync,
        CancellationToken ct = default, bool raiseAfter = false) {
        if (!await CA(_ops.RunLatestAsync(RoutingSelectionLane, work, ct))) return;
        await CA(restartAsync(ct));
        if (raiseAfter) _hooks.RaiseStateChanged?.Invoke();
    }
    public Task<T> RunProbeAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct = default) =>
        _ops.RunLatestAsync(ProbeAndTestLane, work, ct);
    public Task CancelProbeLaneAsync() => _ops.CancelLaneAsync(ProbeAndTestLane);
    public Task CancelRoutingLaneAsync() => _ops.CancelLaneAsync(RoutingSelectionLane);
    public Task CancelAuxLanesAsync() =>
        Task.WhenAll(_ops.CancelLaneAsync(ProbeAndTestLane), _ops.CancelLaneAsync(RoutingSelectionLane));

    public Task<ConfigApplyTicket?> ApplyCandidateAsync(
        Func<CancellationToken, Task<PreparedKernelApply>> prepareAsync, CancellationToken ct = default,
        bool? preserveSysProxy = null, bool closeConns = false, long? reqSeq = null,
        bool completePendingRecovery = true, bool confirmApplied = true, ApplyAttemptRef? attemptRef = null) =>
        _shuttingDown ? Task.FromResult<ConfigApplyTicket?>(null) : RunLifecycleAsync(async opCt => {
            if (_shuttingDown) return null;
            await CA(CancelProbeLaneAsync());
            var prepared = await CA(prepareAsync(opCt));
            return IsCoreRunning
                ? await CA(ReloadOrRestartCandidateUnlockedAsync(
                    prepared, opCt, preserveSysProxy, closeConns, reqSeq: reqSeq,
                    completePendingRecovery: completePendingRecovery, confirmApplied: confirmApplied, attemptRef: attemptRef))
                : await CA(StartCandidateUnlockedAsync(
                    prepared, opCt, preserveSysProxy, reqSeq, completePendingRecovery, confirmApplied, attemptRef));
        }, ct);

    public async Task<bool> SelectProxySafeAsync(string group, string target, CancellationToken ct, bool swallow = false) {
        try {
            await CA(_api.SelectProxyAsync(group, target, ct));
            Interlocked.Increment(ref _livePatchCallCount);
            _hooks.ClearLastProxyStates?.Invoke();
            return true;
        } catch (OperationCanceledException) { throw; } catch when (swallow) { return false; }
    }
    public async Task PatchModeAsync(string nextMode, CancellationToken ct = default, bool selectGlobalProxy = false) {
        if (selectGlobalProxy && Eq(nextMode, "global")) await CA(SelectProxySafeAsync(GlobalGroup, ProxyGroup, ct));
        await CA(_api.PatchModeAsync(nextMode, ct));
        Interlocked.Increment(ref _livePatchCallCount);
    }
    public async Task PatchLogLevelAsync(string rawOrNormalizedLevel, CancellationToken ct = default) {
        var norm = NormalizeLogLevel(rawOrNormalizedLevel);
        await CA(_api.PatchLogLevelAsync(ToKernelLogLevel(norm), ct));
        Interlocked.Increment(ref _livePatchCallCount);
        _core.AppendGuiLog($"Core log level switched to {norm} (live).");
    }
    public async Task PatchTunMtuAsync(int rawOrNormalizedMtu, CancellationToken ct = default) {
        var norm = NormalizeTunMtu(rawOrNormalizedMtu);
        await CA(_api.PatchTunMtuAsync(norm, ct));
        Interlocked.Increment(ref _livePatchCallCount);
        if (RunningTopology is { } topo) RunningTopology = topo with { Mtu = norm };
        _core.AppendGuiLog($"TUN MTU switched to {norm} (live).");
    }
    public bool ConfirmLivePatch(long expectedCoreGen, Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateSingleField) {
        _hooks.PullReflectedTrackerState?.Invoke();
        var desired = _hooks.CaptureCurrentDesiredSnapshot?.Invoke();
        return desired != null && _tracker.TryConfirmLivePatch(
            expectedCoreGen, CurrentCoreGeneration, mutateSingleField, desired, _hooks.IsEnglish(), out _);
    }
    public async Task<bool> PatchLiveOrRestartAsync(
        bool canPatch, bool changed, Func<Task> patch, long expectedCoreGen,
        Func<ConfigInputSnapshot, ConfigInputSnapshot> mutateApplied,
        Func<CancellationToken, Task> restartFallbackAsync, CancellationToken ct = default) {
        var hot = false;
        if (canPatch) {
            try { await CA(patch()); hot = true; ConfirmLivePatch(expectedCoreGen, mutateApplied); }
            catch (OperationCanceledException) { throw; }
            catch when (changed) { await CA(restartFallbackAsync(ct)); return false; }
            catch { }
        } else if (!ActiveOrIntended) _hooks.MarkSavedPendingStartIfStopped?.Invoke();
        _hooks.RaiseStateChanged?.Invoke();
        return hot;
    }

    public async Task ToggleSysProxyAsync(bool enable, int port, bool setIntended, CancellationToken ct = default) {
        if (enable) {
            if (!await CA(_sysProxy.EnableOwnedProxyAsync(port, ct))) return;
            _systemProxyOn = true; if (setIntended) _intendedSysProxy = true;
            _sysProxy.StartGuard(() => (_systemProxyOn && _core.IsRunning, _hooks.GetCurrentMixedPort())); return;
        }
        _sysProxy.StopGuard();
        if (_systemProxyOn || setIntended) { await CA(_sysProxy.DisableOwnedProxyAsync()); _systemProxyOn = false; }
        if (setIntended) _intendedSysProxy = false;
    }
    public async Task TeardownStoppedUnlockedAsync(bool resetConns, bool keepSysProxy = false) {
        RunningTopology = null; _hooks.StopRuntimeLoops?.Invoke(); _api.ClearDelayCaches(); _api.ResetSessionTraffic();
        if (resetConns) _hooks.ClearActiveSweepNodes?.Invoke();
        if (!keepSysProxy) await CA(ToggleSysProxyAsync(false, 0, false, default));
        if (resetConns) _conns.ResetSession(); else _conns.Invalidate();
        _hooks.FlushSmartEngine?.Invoke();
    }
    public async Task ApplyInitialPolicyGroupSelectionsAsync(
        HydratedSubscription prof, AppSettings s, BuiltCoreConfig built, CancellationToken ct) {
        var liveSelect = new HashSet<string>(ScOrd);
        if (!s.UseBuiltinRules && prof.PolicyGroups.Count > 0) {
            List<(string Group, string Target)> pending = [];
            foreach (var g in built.ExpandedGroups) {
                if (g.Type != "select") continue;
                var ov = built.EffectiveOverrides.GetValueOrDefault(g.Name, "source");
                if (ov == "source") liveSelect.Add(g.Name);
                var first = g.Members.FirstOrDefault();
                var mapped = ResolveOverrideOutbound(ov, !string.IsNullOrEmpty(g.Default) ? g.Default : first);
                if (!string.IsNullOrEmpty(mapped) && !Eq(mapped, first)) pending.Add((g.Name, mapped));
            }
            if (pending.Count > 0) await CA(RunBoundedAsync(pending, 8, ct,
                async it => { await CA(SelectProxySafeAsync(it.Group, it.Target, ct, true)); return 0; }));
        }
        lock (_liveGroupsGate) _liveRoutedSelectGroups = liveSelect;
    }

    private Task<bool> ConfirmTicketAsync(ConfigApplyTicket ticket, bool completePendingRecovery, CancellationToken ct) {
        if (_hooks.ConfirmAppliedTicketAsync is { } fn) return fn(ticket, completePendingRecovery, ct);
        var desired = _hooks.CaptureCurrentDesiredSnapshot?.Invoke() ?? ticket.InputSnapshot;
        return Task.FromResult(_tracker.TryConfirmApplied(
            ticket, CurrentCoreGeneration, desired, _hooks.IsEnglish(), out _, out _));
    }
    private static List<string> BuildVerificationProbeNames(HydratedSubscription prof) {
        List<string> names = [ProxyGroup];
        foreach (var n in prof.Nodes) {
            if (n != null && Ccb.IsNodeSupported(n, out _) && HasText(n.Name)
                && !Ccb.ReservedNodeNamesIgnoreCase.Contains(n.Name) && !names.Contains(n.Name, ScOrd)) {
                names.Add(n.Name);
                if (names.Count >= 4) break;
            }
        }
        return names;
    }

    public async Task<ConfigApplyTicket?> StartCandidateUnlockedAsync(
        PreparedKernelApply prepared, CancellationToken ct, bool? preserveSysProxy = null,
        long? reqSeq = null, bool completePendingRecovery = true, bool confirmApplied = true,
        ApplyAttemptRef? attemptRef = null) {
        if (_shuttingDown) return null; ct.ThrowIfCancellationRequested();
        var (prof, s, built, inputSnap) = (prepared.Profile, prepared.Settings, prepared.Built, prepared.InputSnapshot);
        _hooks.PullReflectedTrackerState?.Invoke();
        var (prevIntended, prevConsistency) = (_coreIntended, _tracker.State);
        _coreIntended = true;
        if (RuntimeState is not (CoreRuntimeState.Restarting or CoreRuntimeState.Recovering))
            RuntimeState = CoreRuntimeState.Starting;
        _tracker.MarkApplying();
        void RestorePendingConsistency() => _tracker.RestoreFromApplying(prevConsistency);
        try {
            Interlocked.Increment(ref _startCallCount);
            _api.Configure(s.ClashApiPort, _core.ClashApiSecret); _api.ClearDelayCaches(); _conns.Invalidate();
            var startGen = AdvanceCoreGeneration();
            if (attemptRef != null) attemptRef.TargetCoreGen = startGen;
            if (StartCoreTestHook != null) await CA(StartCoreTestHook(prepared, ct));
            else await CA(_core.StartAsync(built.Yaml, s.MixedPort, s.ClashApiPort, s.EnableTun, _api, ct));
            (RunningTopology, _fallbackDirty) = (RunningCoreTopology.Capture(s), false);
            await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
            if (_hooks.ApplyProfileContextAsync is { } applyCtx)
                await CA(applyCtx(prof, s, ct, prepared.CandidatePinOverride, prepared.UseExplicitPin));
            if (_shuttingDown || ct.IsCancellationRequested) {
                await CA(StopCoreBackendAsync());
                if (_systemProxyOn) await CA(ToggleSysProxyAsync(false, 0, false, default));
                (RunningTopology, _coreIntended) = (null, !_shuttingDown && prevIntended);
                RuntimeState = CoreRuntimeState.Stopped; _tracker.ClearApplied(); RestorePendingConsistency();
                ct.ThrowIfCancellationRequested(); return null;
            }
            _hooks.SetLastRunning?.Invoke(true);
            var wantSys = _intendedSysProxy = !s.EnableTun && (preserveSysProxy ?? s.AutoSetSystemProxy);
            if (wantSys || _systemProxyOn) await CA(ToggleSysProxyAsync(wantSys, s.MixedPort, false, ct));
            if (s.EnableTun && StartCoreTestHook == null) TunAdapterService.FlushDnsAndNotifyBrowsers(true);
            RuntimeState = CoreRuntimeState.Running;
            var ticket = _tracker.CreateTicket(inputSnap, prof, startGen, reqSeq);
            if (confirmApplied) await CA(ConfirmTicketAsync(ticket, completePendingRecovery, ct));
            _hooks.TrimIfDeepSleep?.Invoke(); _hooks.StartRuntimeLoops?.Invoke(); _hooks.RaiseStateChanged?.Invoke();
            return ticket;
        } catch {
            var alive = StartCoreTestHook != null ? IsCoreRunning : _core.IsRunning;
            if (!alive) {
                _coreIntended = prevIntended;
                RuntimeState = CoreRuntimeState.Stopped; _tracker.ClearApplied();
                if (_systemProxyOn) await CA(TryAsync(() => ToggleSysProxyAsync(false, 0, false, default)));
            }
            RestorePendingConsistency();
            throw;
        }
    }

    public async Task<(bool Reloaded, ConfigApplyTicket? Ticket)> TryHotReloadCandidateUnlockedAsync(
        PreparedKernelApply prepared, CancellationToken ct, bool closeConns = false,
        long? reqSeq = null, bool completePendingRecovery = true, bool confirmApplied = true,
        ApplyAttemptRef? attemptRef = null) {
        _lastHotReloadOutcomeUnknown = false;
        var (prof, s, built, inputSnap) = (prepared.Profile, prepared.Settings, prepared.Built, prepared.InputSnapshot);
        if (_shuttingDown || !IsCoreRunning || RunningTopology is not { } topo) return (false, null);
        if (topo != RunningCoreTopology.Capture(s)) return (false, null);
        if (_core.IsRunningViaHelper && prof.ClashProxyProviders.Values.Any(static r =>
            r != null && r.TryGetValue("type", out var t) && t.ValueKind == JsonValueKind.String && EqIc(t.GetString(), "file")))
            return (false, null);
        _hooks.PullReflectedTrackerState?.Invoke();
        var gen = CurrentCoreGeneration;
        if (attemptRef != null) attemptRef.TargetCoreGen = gen;
        var ticket = _tracker.CreateTicket(inputSnap, prof, gen, reqSeq);
        var (prevRt, prevConsistency) = (RuntimeState, _tracker.State);
        RuntimeState = CoreRuntimeState.Reloading;
        _tracker.MarkApplying();
        var committed = false;
        try {
            Interlocked.Increment(ref _hotReloadCallCount);
            if (_core.IsRunningViaHelper) {
                Try(() => Fu.WriteTextAtomic(_core.ConfigYamlPath, built.Yaml));
                await CA(TryAsync(() => _core.SyncElevatedConfigAsync(ct)));
            }
            var reloaded = false;
            try {
                reloaded = HotReloadTestHook != null
                    ? await CA(HotReloadTestHook(prof, s, built, ct))
                    : await CA(_api.ReloadConfigsAsync(built.Yaml, ct));
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (TimeoutException tex) {
                _core.AppendGuiLog($"Hot config reload timed out; verifying live kernel state ({Redact(tex.Message)}).");
                var probeNames = BuildVerificationProbeNames(prof);
                var expectedKernelMode = EqIc(s.ClashMode, "block") ? "rule" : s.ClashMode;
                var verified = await CA(_api.VerifyRuntimeConfigAsync(
                    expectedKernelMode, probeNames, built.Rules.Count, VerifyReloadTimeoutMsForTest, ct));
                if (verified && IsSameRunningGeneration(gen)) {
                    _core.AppendGuiLog("Hot config reload verified as applied after HTTP timeout.");
                    reloaded = true;
                } else {
                    _lastHotReloadOutcomeUnknown = true;
                    _core.AppendGuiLog("Hot config reload could not be verified after HTTP timeout; falling back.");
                    return (false, null);
                }
            } catch (Exception ex) {
                _core.AppendGuiLog($"Hot config reload fell back to restart: {Redact(ex.Message)}");
                return (false, null);
            }
            if (!reloaded || !IsSameRunningGeneration(gen)) return (false, null);
            if (!_core.IsRunningViaHelper) Try(() => Fu.WriteTextAtomic(_core.ConfigYamlPath, built.Yaml));
            _hooks.ResetLiveCaches?.Invoke(); _fallbackDirty = false;
            if (closeConns) await CA(TryAsync(() => _api.CloseAllConnectionsAsync(ct)));
            await CA(ApplyInitialPolicyGroupSelectionsAsync(prof, s, built, ct));
            if (_hooks.ApplyProfileContextAsync is { } applyCtx)
                await CA(applyCtx(prof, s, ct, prepared.CandidatePinOverride, prepared.UseExplicitPin));
            RuntimeState = CoreRuntimeState.Running;
            if (confirmApplied) await CA(ConfirmTicketAsync(ticket, completePendingRecovery, ct));
            committed = true;
            _hooks.AfterHotReloadApplied?.Invoke();
            _hooks.RaiseStateChanged?.Invoke(); return (true, ticket);
        } finally {
            if (!committed) {
                RuntimeState = IsCoreRunning ? prevRt : CoreRuntimeState.Stopped;
                _tracker.RestoreFromApplying(
                    prevConsistency == RuntimeConsistencyState.Applying ? RuntimeConsistencyState.Synced : prevConsistency);
            }
        }
    }

    public async Task<ConfigApplyTicket> ReloadOrRestartCandidateUnlockedAsync(
        PreparedKernelApply prepared, CancellationToken opCt, bool? preserveSysProxy = null, bool closeConns = false,
        bool allowHotReloadWithPreserve = false, long? reqSeq = null, bool completePendingRecovery = true,
        bool confirmApplied = true, ApplyAttemptRef? attemptRef = null) {
        if (preserveSysProxy == null || allowHotReloadWithPreserve) {
            var (reloaded, hotTicket) = await CA(TryHotReloadCandidateUnlockedAsync(
                prepared, opCt, closeConns, reqSeq, completePendingRecovery, confirmApplied, attemptRef));
            if (reloaded && hotTicket != null) return hotTicket;
        }
        var reloadUnknown = _lastHotReloadOutcomeUnknown;
        if (StartCoreTestHook == null && ((_forceCoreRunningForTest && !_core.IsRunning) || _core.ResolveBinaryPath(true) == null)) {
            if (reloadUnknown)
                throw new RuntimeApplyUnknownException("Hot config reload timed out and live kernel state could not be verified.");
            throw new InvalidOperationException("Hot config reload failed and core binary is unavailable for restart.");
        }
        var wasSys = preserveSysProxy ?? HasSystemProxy;
        RuntimeState = CoreRuntimeState.Restarting;
        await CA(StopUnlockedAsync(false, keepSysProxyForHandover: prepared.Settings.EnableTun && _systemProxyOn));
        opCt.ThrowIfCancellationRequested();
        try {
            return (await CA(StartCandidateUnlockedAsync(
                prepared, opCt, wasSys, reqSeq, completePendingRecovery, confirmApplied, attemptRef)))
                ?? _tracker.CreateTicket(prepared.InputSnapshot, prepared.Profile, CurrentCoreGeneration, reqSeq);
        } catch (Exception ex) when (reloadUnknown && IsCoreRunning) {
            throw new RuntimeApplyUnknownException(ex.Message, ex);
        }
    }

    public async Task StopUnlockedAsync(bool rememberStopped, bool keepSysProxyForHandover = false) {
        Interlocked.Increment(ref _stopCallCount);
        if (rememberStopped) (_coreIntended, _intendedSysProxy) = (false, false);
        if (RuntimeState is not (CoreRuntimeState.Restarting or CoreRuntimeState.Recovering))
            RuntimeState = CoreRuntimeState.Stopping;
        AdvanceCoreGeneration();
        await CA(TeardownStoppedUnlockedAsync(true, !rememberStopped && keepSysProxyForHandover));
        await CA(StopCoreBackendAsync());
        if (rememberStopped) _hooks.SetLastRunning?.Invoke(false);
        _tracker.ClearApplied();
        if (RuntimeState == CoreRuntimeState.Stopping) RuntimeState = CoreRuntimeState.Stopped;
        _tracker.RestoreFromApplying(RuntimeConsistencyState.Synced);
        _hooks.RaiseStateChanged?.Invoke();
    }
}
