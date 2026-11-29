using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;

namespace Dart.Core.Runtime;

public sealed partial class CoreManager : IDisposable
{
    private static readonly string[] RequiredGeoFiles = ["geoip.dat", "geosite.dat", "country.mmdb"];
    private static readonly string[] AllGeoFiles = ["geoip.dat", "geosite.dat", "country.mmdb", "ASN.mmdb"];

    private sealed record CachedVersionEntry(string Fingerprint, string Version);

    private readonly AppStore _store;
    private readonly Lock _logLock = new();
    private readonly Lock _procLock = new();
    private readonly LinkedList<LogEntry> _logs = new();
    private readonly ElevatedTunHelperClient _tunHelper = new();
    private long _logSeq;

    private Process? _process;
    private nint _jobHandle;
    private volatile bool _runningViaHelper;
    private Action<string>? _helperLineHandler;
    private Action<int>? _helperExitHandler;
    private bool _tunWasActive;
    private string? _cachedBinaryPath;
    private long _cachedBinaryAt;
    private volatile CachedVersionEntry? _cachedVersion;

    public string RuntimeDirectory { get; }
    public string MihomoDirectory => Path.Combine(RuntimeDirectory, "mihomo");
    public string ExternalUiDirectory => Path.Combine(RuntimeDirectory, "ui", "zashboard");
    public string ConfigYamlPath => Path.Combine(MihomoDirectory, "config.yaml");
    public string BundledBinDirectory { get; }
    public string ClashApiSecret { get; }

    public event Action<LogEntry>? LogAdded;
    public event Action<int>? UnexpectedExit;

    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]")]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"(?:\blevel=error\b|\btest failed\b|configuration file .* test failed)", RegexOptions.IgnoreCase)]
    private static partial Regex ConfigErrorOutputRegex();

    [GeneratedRegex(@"(?:Start Mixed\(http\+socks\) server|External controller listen) error:", RegexOptions.IgnoreCase)]
    private static partial Regex FatalPortListenRegex();

    [GeneratedRegex(@"(?:Start TUN listening error:|configure tun interface:|failed to create tun)", RegexOptions.IgnoreCase)]
    private static partial Regex FatalTunListenRegex();

    [GeneratedRegex(@"\[TUN\]\s+Tun adapter listening at:", RegexOptions.IgnoreCase)]
    private static partial Regex TunListeningRegex();

    [GeneratedRegex(@"version\s+v?(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionLineRegex();

    [GeneratedRegex(@"\bv?(\d+\.\d+\.\d+(?:[-.\w]*)?)")]
    private static partial Regex SemverFallbackRegex();

    [GeneratedRegex(@"-dart\.(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex DartForkRevRegex();

    public CoreManager(AppStore store, string? bundledBinDirectory = null)
    {
        _store = store;
        RuntimeDirectory = Path.Combine(store.RootDirectory, "runtime");
        Directory.CreateDirectory(MihomoDirectory);
        Directory.CreateDirectory(Path.Combine(RuntimeDirectory, "ui"));

        BundledBinDirectory = bundledBinDirectory ?? ResolveDefaultBundledBinDir();
        ClashApiSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _jobHandle = CreateKillOnCloseJobObject();
        _tunHelper.LogLineReceived += raw => Volatile.Read(ref _helperLineHandler)?.Invoke(raw);
        _tunHelper.RemoteProcessExited += code => Volatile.Read(ref _helperExitHandler)?.Invoke(code);

        CleanupRetiredCoresOnce();
        MigrateLegacyLayout();
    }

    public bool IsRunning
    {
        get
        {
            if (_runningViaHelper)
                return _tunHelper.IsConnected && _tunHelper.RemoteMihomoPid.HasValue;
            lock (_procLock)
            {
                if (_process == null) return false;
                try { return !_process.HasExited; }
                catch { return false; }
            }
        }
    }

    public int? ProcessId
    {
        get
        {
            if (_runningViaHelper)
                return _tunHelper.RemoteMihomoPid;
            lock (_procLock)
            {
                if (_process == null) return null;
                try { return _process.HasExited ? null : _process.Id; }
                catch { return null; }
            }
        }
    }

    public bool CanStartTunWithoutElevation() =>
        ElevatedTunHelperServer.CanStartInstalledServiceWithoutElevation(ResolveBinaryPath());

    public Task EnsureElevatedTunHelperAsync(string lang, CancellationToken ct = default) =>
        _tunHelper.EnsureConnectedAsync(RuntimeDirectory, ResolveBinaryPath(bypassCache: true), lang, ct);

    public Task ShutdownHelperAsync() => _tunHelper.DisconnectGracefullyAsync();

    private static nint CreateKillOnCloseJobObject()
    {
        try
        {
            var job = Win32Native.CreateJobObjectW(0, null);
            if (job == 0) return 0;
            var info = new Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new Win32Native.JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = Win32Native.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                }
            };
            if (!Win32Native.SetInformationJobObject(
                    job,
                    Win32Native.JobObjectExtendedLimitInformation,
                    ref info,
                    (uint)Marshal.SizeOf<Win32Native.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
            {
                Win32Native.CloseHandle(job);
                return 0;
            }
            return job;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Best-effort synchronous process kill for crash/WM_ENDSESSION paths without async waits.
    /// </summary>
    public void EmergencyKillSync()
    {
        _runningViaHelper = false;
        Volatile.Write(ref _helperExitHandler, null);
        Volatile.Write(ref _helperLineHandler, null);
        _tunHelper.ShutdownSync();

        Process? proc;
        lock (_procLock)
        {
            proc = _process;
            _process = null;
        }
        if (proc != null)
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            try { proc.Dispose(); } catch { }
        }
    }

    private static string ResolveDefaultBundledBinDir()
    {
        var baseDir = AppContext.BaseDirectory;
        var direct = new[]
        {
            Path.Combine(baseDir, "bin"),
            Path.Combine(baseDir, "resources", "bin")
        };
        foreach (var d in direct)
        {
            if (Directory.Exists(d)) return d;
        }

        // Walk up parent directories during local IDE debugging inside the Dart repository
        var cur = new DirectoryInfo(baseDir);
        for (var depth = 0; depth < 9 && cur != null; depth++, cur = cur.Parent)
        {
            if (!File.Exists(Path.Combine(cur.FullName, "Dart.sln")))
                continue;
            var candidate = Path.Combine(cur.FullName, "bin");
            if (Directory.Exists(candidate))
                return candidate;
        }

        return direct[0];
    }

    public string? ResolveBinaryPath(bool bypassCache = false)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!bypassCache && _cachedBinaryPath != null && now - _cachedBinaryAt < 5000 && File.Exists(_cachedBinaryPath))
            return _cachedBinaryPath;

        string[] candidates =
        [
            Path.Combine(MihomoDirectory, "mihomo.exe"),
            Path.Combine(MihomoDirectory, "bin", "mihomo.exe"),
            Path.Combine(RuntimeDirectory, "bin", "mihomo.exe"),
            Path.Combine(RuntimeDirectory, "mihomo.exe"),
            Path.Combine(BundledBinDirectory, "mihomo", "mihomo.exe"),
            Path.Combine(BundledBinDirectory, "mihomo", "bin", "mihomo.exe"),
            Path.Combine(BundledBinDirectory, "mihomo.exe"),
            Path.Combine(BundledBinDirectory, "bin", "mihomo.exe")
        ];

        var found = candidates.FirstOrDefault(File.Exists);
        _cachedBinaryPath = found;
        _cachedBinaryAt = now;
        return found;
    }

    public void InvalidateBinaryCache()
    {
        _cachedBinaryPath = null;
        _cachedVersion = null;
    }

    public string? GetCachedVersion() => _cachedVersion?.Version;

    public (bool KernelSmart, bool KernelSmartMode) GetCachedKernelSmart()
    {
        var cached = _store.GetKernelSmartCache();
        return cached != null ? (cached.KernelSmart, cached.KernelSmartMode) : (false, false);
    }

    public async Task<string?> GetCoreVersionAsync(CancellationToken ct = default)
    {
        var bin = ResolveBinaryPath();
        if (bin == null || !File.Exists(bin)) return null;

        var info = new FileInfo(bin);
        var fp = $"{bin}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        var cached = _cachedVersion;
        if (cached != null && cached.Fingerprint == fp)
            return cached.Version;

        try
        {
            var (_, output) = await RunMihomoCommandAsync(bin, ["-v"], 5000, ct).ConfigureAwait(false);
            string? ver = null;
            var m1 = VersionLineRegex().Match(output);
            if (m1.Success) ver = m1.Groups[1].Value;
            else
            {
                var m2 = SemverFallbackRegex().Match(output);
                if (m2.Success) ver = m2.Groups[1].Value;
            }
            if (!string.IsNullOrWhiteSpace(ver))
                _cachedVersion = new CachedVersionEntry(fp, ver);
            return ver;
        }
        catch
        {
            // Never cache transient failure/timeout permanently
            return null;
        }
    }

    public async Task<(bool KernelSmart, bool KernelSmartMode)> ProbeKernelSmartCapabilityAsync(CancellationToken ct = default)
    {
        var bin = ResolveBinaryPath();
        if (bin == null || !File.Exists(bin)) return (false, false);

        var info = new FileInfo(bin);
        var cacheKey = $"mihomo:{bin}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        var cached = _store.GetKernelSmartCache();
        if (cached != null && cached.Schema == 1 && cached.Key == cacheKey)
            return (cached.KernelSmart, cached.KernelSmartMode);

        var ver = await GetCoreVersionAsync(ct).ConfigureAwait(false);
        var (okWithMode, _) = await CheckTempConfigAsync(bin, BuildSmartProbeYaml(includeMode: true), ct).ConfigureAwait(false);
        if (okWithMode)
        {
            SaveSmartCache(cacheKey, ver, true, true);
            return (true, true);
        }

        var (okWithoutMode, _) = await CheckTempConfigAsync(bin, BuildSmartProbeYaml(includeMode: false), ct).ConfigureAwait(false);
        if (okWithoutMode)
        {
            SaveSmartCache(cacheKey, ver, true, false);
            return (true, false);
        }

        var fallbackRev = ver != null ? DartForkRevRegex().Match(ver) : Match.Empty;
        if (fallbackRev.Success && int.TryParse(fallbackRev.Groups[1].Value, out var rev) && rev >= 4)
        {
            SaveSmartCache(cacheKey, ver, true, true);
            return (true, true);
        }

        SaveSmartCache(cacheKey, ver, false, false);
        return (false, false);
    }

    private void SaveSmartCache(string key, string? ver, bool smart, bool mode)
    {
        _store.SetKernelSmartCache(new KernelSmartCapabilityCache
        {
            Schema = 1,
            Key = key,
            CoreType = "mihomo",
            Version = ver,
            KernelSmart = smart,
            KernelSmartMode = mode
        });
    }

    private static string BuildSmartProbeYaml(bool includeMode) =>
        $"""
        mixed-port: 7890
        allow-lan: false
        mode: rule
        log-level: silent
        proxies: []
        proxy-groups:
          - name: Dart Smart Capability Probe
            type: smart
            proxies:
              - DIRECT
            url: {AppConstants.DefaultTestUrl}
            {(includeMode ? "mode: balanced" : "")}
        rules:
          - MATCH,Dart Smart Capability Probe
        """;

    private Dictionary<string, bool> EnsureAndValidateGeoDataMap()
    {
        Directory.CreateDirectory(MihomoDirectory);
        var bundledDir = Path.Combine(BundledBinDirectory, "mihomo");
        var validity = new Dictionary<string, bool>(AllGeoFiles.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var file in AllGeoFiles)
        {
            var dest = Path.Combine(MihomoDirectory, file);
            var isValid = File.Exists(dest) && FileUtils.IsValidMihomoGeoFile(dest);
            if (File.Exists(dest) && !isValid)
                FileUtils.TryDelete(dest);

            if (!isValid)
            {
                string[] sources =
                [
                    Path.Combine(bundledDir, file),
                    Path.Combine(BundledBinDirectory, file),
                    Path.Combine(RuntimeDirectory, file)
                ];
                var validSrc = sources.FirstOrDefault(FileUtils.IsValidMihomoGeoFile);
                if (validSrc != null)
                {
                    try
                    {
                        File.Copy(validSrc, dest, overwrite: true);
                        isValid = true;
                    }
                    catch { }
                }
            }
            validity[file] = isValid;
        }

        return validity;
    }

    public bool EnsureAndCheckGeoData()
    {
        var validity = EnsureAndValidateGeoDataMap();
        return RequiredGeoFiles.All(f => validity.GetValueOrDefault(f));
    }

    public List<GeoDataFileInfo> GetGeoDataInventory()
    {
        var validity = EnsureAndValidateGeoDataMap();
        var metaPath = Path.Combine(MihomoDirectory, "geodata-meta.json");
        Dictionary<string, Dictionary<string, long>>? meta = null;
        try
        {
            if (File.Exists(metaPath))
                meta = JsonSerializer.Deserialize(File.ReadAllText(metaPath), DartJsonContext.Default.DictionaryStringDictionaryStringInt64);
        }
        catch { }

        var list = new List<GeoDataFileInfo>(AllGeoFiles.Length);
        foreach (var name in AllGeoFiles)
        {
            var path = Path.Combine(MihomoDirectory, name);
            if (!File.Exists(path))
            {
                list.Add(new GeoDataFileInfo { Name = name, Status = "missing" });
                continue;
            }
            var info = new FileInfo(path);
            var valid = validity.GetValueOrDefault(name);
            long? updated = null;
            if (meta != null && meta.TryGetValue(name, out var entry) && entry.TryGetValue("updatedAt", out var ts))
                updated = ts;
            else
                updated = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();

            list.Add(new GeoDataFileInfo
            {
                Name = name,
                Size = info.Length,
                UpdatedAt = updated,
                Status = valid ? (meta != null && meta.ContainsKey(name) ? "updated" : "bundled") : "corrupt"
            });
        }
        return list;
    }

    public async Task<(bool Ok, string Output)> ValidateConfigYamlAsync(string yamlContent, CancellationToken ct = default)
    {
        var bin = ResolveBinaryPath();
        if (bin == null || !File.Exists(bin))
            return (false, "Mihomo core binary is not installed.");
        EnsureAndCheckGeoData();
        return await CheckTempConfigAsync(bin, yamlContent, ct).ConfigureAwait(false);
    }

    private async Task<(bool Ok, string Output)> CheckTempConfigAsync(string binPath, string yamlContent, CancellationToken ct)
    {
        var tempFile = FileUtils.UniqueSibling(ConfigYamlPath, "check") + ".yaml";
        try
        {
            await File.WriteAllTextAsync(tempFile, yamlContent, new UTF8Encoding(false), ct).ConfigureAwait(false);
            var (code, output) = await RunMihomoCommandAsync(binPath, ["-t", "-f", tempFile, "-d", MihomoDirectory], 15_000, ct).ConfigureAwait(false);
            var ok = code == 0 && !ConfigErrorOutputRegex().IsMatch(output);
            return (ok, output);
        }
        finally
        {
            FileUtils.TryDelete(tempFile);
        }
    }

    public async Task StartAsync(
        string yamlContent,
        int mixedPort,
        int clashApiPort,
        bool enableTun,
        ClashApiClient apiClient,
        CancellationToken ct = default)
    {
        var lang = _store.GetSettings().Language;
        var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
        // Always launch TUN-enabled mihomo via the LocalSystem DartTunService so Wintun driver
        // initialization runs under NT AUTHORITY\SYSTEM (avoids Win11 user-Admin 0xC00002F0 failures,
        // requires no GUI restart, and needs zero UAC prompts after one-time installation).
        var useElevatedHelper = enableTun;

        // Authorize/connect the Dart TUN service BEFORE stopping any currently running core
        // so canceling UAC never disrupts an existing connection.
        if (useElevatedHelper)
            await _tunHelper.EnsureConnectedAsync(RuntimeDirectory, ResolveBinaryPath(bypassCache: true), lang, ct).ConfigureAwait(false);

        await StopAsync().ConfigureAwait(false);

        var bin = ResolveBinaryPath(bypassCache: true)
            ?? throw new FileNotFoundException(isEn
                ? "Mihomo binary not found. Please download the core in Settings."
                : "未找到内核文件，请前往「设置」下载运行内核。");

        if (await IsPortOpenAsync(mixedPort).ConfigureAwait(false))
            throw new InvalidOperationException(isEn
                ? $"Mixed proxy port {mixedPort} is already in use by another process."
                : $"混合代理端口 {mixedPort} 已被其他程序占用。");
        if (await IsPortOpenAsync(clashApiPort).ConfigureAwait(false))
            throw new InvalidOperationException(isEn
                ? $"Clash API port {clashApiPort} is already in use by another process."
                : $"控制接口端口 {clashApiPort} 已被其他程序占用。");

        FileUtils.WriteTextAtomic(ConfigYamlPath, yamlContent);

        string? fatalStartupError = null;
        string? lastDiagnosticLine = null;
        var tunLogReady = 0;
        var tunRetrying = 0;
        // Atomic startup state machine: 0 = Starting, 1 = Running, 2 = EarlyExited
        var startState = 0;
        var earlyExitCode = 0;

        void HandleLine(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return;
            var clean = StripAnsi(raw);
            AppendLog(clean);

            var lvl = DetectLogLevel(clean);
            if (lvl is "warning" or "error")
                Volatile.Write(ref lastDiagnosticLine, clean);

            if (clean.Contains("Start Tun interface timeout", StringComparison.OrdinalIgnoreCase))
                Volatile.Write(ref tunRetrying, 1);

            if (FatalPortListenRegex().IsMatch(clean) ||
                (enableTun && FatalTunListenRegex().IsMatch(clean)) ||
                clean.Contains("level=fatal", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.CompareExchange(ref fatalStartupError, clean, null);
            }
            if (enableTun && TunListeningRegex().IsMatch(clean))
            {
                Volatile.Write(ref tunRetrying, 0);
                Volatile.Write(ref tunLogReady, 1);
            }
        }

        if (useElevatedHelper)
        {
            Volatile.Write(ref _helperLineHandler, HandleLine);
            Volatile.Write(ref _helperExitHandler, code =>
            {
                if (Interlocked.CompareExchange(ref startState, 2, 0) == 0)
                {
                    Volatile.Write(ref earlyExitCode, code);
                    return;
                }
                if (_runningViaHelper)
                {
                    _runningViaHelper = false;
                    AppendLog($"[gui] Elevated core process exited unexpectedly (code {code}).");
                    UnexpectedExit?.Invoke(code);
                }
            });

            await _tunHelper.StartMihomoAsync(new TunHelperStartRequest
            {
                BinPath = bin,
                ConfigYamlPath = ConfigYamlPath,
                MihomoDirectory = MihomoDirectory,
                RuntimeDirectory = RuntimeDirectory,
                EnableTun = enableTun
            }, ct).ConfigureAwait(false);

            _runningViaHelper = true;
            _tunWasActive = enableTun;
        }
        else
        {
            var psi = new ProcessStartInfo
            {
                FileName = bin,
                WorkingDirectory = MihomoDirectory,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(ConfigYamlPath);
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(MihomoDirectory);

            var uiRoot = Path.Combine(RuntimeDirectory, "ui");
            var existingSafe = Environment.GetEnvironmentVariable("SAFE_PATHS");
            psi.Environment["SAFE_PATHS"] = string.IsNullOrWhiteSpace(existingSafe)
                ? $"{RuntimeDirectory};{uiRoot}"
                : $"{existingSafe};{RuntimeDirectory};{uiRoot}";

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
            proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
            proc.Exited += (_, _) =>
            {
                var code = 0;
                try { code = proc.ExitCode; } catch { }

                if (Interlocked.CompareExchange(ref startState, 2, 0) == 0)
                {
                    Volatile.Write(ref earlyExitCode, code);
                    return;
                }

                var wasActive = false;
                lock (_procLock)
                {
                    if (ReferenceEquals(_process, proc))
                    {
                        _process = null;
                        wasActive = true;
                    }
                }
                if (wasActive)
                {
                    try { proc.Dispose(); } catch { }
                    AppendLog($"[gui] Mihomo process exited unexpectedly (code {code}).");
                    UnexpectedExit?.Invoke(code);
                }
            };

            if (!proc.Start())
            {
                proc.Dispose();
                throw new InvalidOperationException("Failed to spawn mihomo.exe.");
            }

            if (_jobHandle != 0)
            {
                try { Win32Native.AssignProcessToJobObject(_jobHandle, proc.Handle); } catch { }
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            lock (_procLock)
            {
                _process = proc;
            }
            _runningViaHelper = false;
            _tunWasActive = enableTun;
        }

        var sw = Stopwatch.StartNew();
        var maxWaitMs = enableTun ? 35_000 : 12_000;
        var lastMixedReady = false;
        var lastApiReady = false;
        var lastTunReady = !enableTun;

        try
        {
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                ct.ThrowIfCancellationRequested();
                var fatal = Volatile.Read(ref fatalStartupError);
                if (fatal != null)
                    throw new InvalidOperationException(fatal);
                if (Volatile.Read(ref startState) == 2)
                {
                    if (Volatile.Read(ref fatalStartupError) == null)
                        await Task.Delay(150, ct).ConfigureAwait(false);
                    throw new InvalidOperationException(Volatile.Read(ref fatalStartupError) ?? $"Core exited early (code {Volatile.Read(ref earlyExitCode)}).");
                }

                lastMixedReady = await IsPortOpenAsync(mixedPort).ConfigureAwait(false);
                lastApiReady = await IsPortOpenAsync(clashApiPort).ConfigureAwait(false);
                var portsReady = lastMixedReady && lastApiReady;
                var tunReady = !enableTun || Volatile.Read(ref tunLogReady) != 0;

                if (!tunReady && portsReady)
                {
                    if (TunAdapterService.HasActiveTunInterface())
                    {
                        tunReady = true;
                    }
                    else if (Volatile.Read(ref tunRetrying) == 0)
                    {
                        try
                        {
                            var cfg = await apiClient.GetConfigsAsync(1500, ct).ConfigureAwait(false);
                            if (cfg?.Tun?.Enable == true)
                                tunReady = true;
                        }
                        catch { }
                    }
                }
                lastTunReady = tunReady;

                if (sw.ElapsedMilliseconds >= 500 && portsReady && tunReady)
                {
                    if (Interlocked.CompareExchange(ref startState, 1, 0) != 0)
                        throw new InvalidOperationException(Volatile.Read(ref fatalStartupError) ?? $"Core exited early (code {Volatile.Read(ref earlyExitCode)}).");
                    AppendLog(enableTun ? "[gui] Dart TUN is ready." : "[gui] Core is ready.");
                    return;
                }

                await Task.Delay(120, ct).ConfigureAwait(false);
            }

            var diag = Volatile.Read(ref lastDiagnosticLine);
            var suffix = string.IsNullOrWhiteSpace(diag) ? "" : $" ({diag})";
            if (enableTun)
            {
                var detail = !lastMixedReady || !lastApiReady
                    ? (isEn ? "local proxy/API ports did not open" : "本地代理或控制端口未就绪")
                    : (isEn ? "Dart TUN adapter did not become ready" : "Dart TUN 虚拟网卡未就绪");
                throw new TimeoutException(isEn
                    ? $"Timed out waiting for Dart TUN ({detail}){suffix}"
                    : $"等待 Dart TUN 就绪超时（{detail}）{suffix}");
            }
            throw new TimeoutException(isEn
                ? $"Timed out waiting for local proxy ports to become ready.{suffix}"
                : $"等待本地代理端口就绪超时。{suffix}");
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task StopAsync()
    {
        Volatile.Write(ref _helperExitHandler, null);
        Volatile.Write(ref _helperLineHandler, null);

        var wasHelper = _runningViaHelper;
        _runningViaHelper = false;
        if (wasHelper)
            await _tunHelper.StopMihomoAsync().ConfigureAwait(false);

        Process? proc;
        lock (_procLock)
        {
            proc = _process;
            _process = null;
        }
        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill();
                    using var cts = new CancellationTokenSource(4000);
                    try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                }
            }
            catch { }
            finally
            {
                try { proc.Dispose(); } catch { }
            }
        }

        if (_tunWasActive)
        {
            _tunWasActive = false;
        }
    }

    public void AppendGuiLog(string message) => AppendLog($"[gui] {message}");

    private void AppendLog(string line)
    {
        var bounded = line.Length <= 2048 ? line : line[..2048];
        var entry = new LogEntry
        {
            Sequence = Interlocked.Increment(ref _logSeq),
            Timestamp = DateTimeOffset.Now,
            Level = DetectLogLevel(bounded),
            Line = bounded
        };

        lock (_logLock)
        {
            _logs.AddLast(entry);
            while (_logs.Count > 400)
                _logs.RemoveFirst();
        }
        LogAdded?.Invoke(entry);
    }

    public List<LogEntry> GetRecentLogs()
    {
        lock (_logLock) return [.. _logs];
    }

    public void ClearLogs()
    {
        lock (_logLock) _logs.Clear();
    }

    internal static string DetectLogLevel(string line)
    {
        if (line.Contains("level=error", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("level=fatal", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("panic:", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("exited unexpectedly", StringComparison.OrdinalIgnoreCase) ||
            line.Contains(" error", StringComparison.OrdinalIgnoreCase))
            return "error";
        if (line.Contains("level=warn", StringComparison.OrdinalIgnoreCase) ||
            line.Contains(" warning", StringComparison.OrdinalIgnoreCase))
            return "warning";
        if (line.Contains("level=debug", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("level=trace", StringComparison.OrdinalIgnoreCase))
            return "debug";
        return "info";
    }

    public static async Task<bool> IsPortOpenAsync(int port, int timeoutMs = 250)
    {
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync("127.0.0.1", port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<(int ExitCode, string Output)> RunMihomoCommandAsync(
        string binPath,
        IReadOnlyList<string> args,
        int timeoutMs,
        CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);

        var psi = new ProcessStartInfo
        {
            FileName = binPath,
            WorkingDirectory = Path.GetDirectoryName(binPath) ?? "",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var uiRoot = Path.Combine(RuntimeDirectory, "ui");
        var existingSafe = Environment.GetEnvironmentVariable("SAFE_PATHS");
        psi.Environment["SAFE_PATHS"] = string.IsNullOrWhiteSpace(existingSafe)
            ? $"{RuntimeDirectory};{uiRoot}"
            : $"{existingSafe};{RuntimeDirectory};{uiRoot}";

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start mihomo process.");
        try
        {
            var stdOutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stdErrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await Task.WhenAll(stdOutTask, stdErrTask, proc.WaitForExitAsync(cts.Token)).ConfigureAwait(false);

            var combined = StripAnsi($"{stdOutTask.Result}\n{stdErrTask.Result}".Trim());
            return (proc.ExitCode, combined);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(); } catch { }
            throw;
        }
    }

    public static string StripAnsi(string s) => AnsiRegex().Replace(s, "");

    private void CleanupRetiredCoresOnce()
    {
        var marker = Path.Combine(RuntimeDirectory, ".retired-core-cleanup-v1");
        if (File.Exists(marker)) return;

        try
        {
            foreach (var oldDir in new[] { "singbox", "sing-box" })
            {
                var p = Path.Combine(RuntimeDirectory, oldDir);
                if (Directory.Exists(p) && (new DirectoryInfo(p).Attributes & FileAttributes.ReparsePoint) == 0)
                    Directory.Delete(p, recursive: true);
            }
            FileUtils.TryDelete(Path.Combine(RuntimeDirectory, "sing-box.exe"));
            FileUtils.TryDelete(Path.Combine(RuntimeDirectory, "config.json"));
            File.WriteAllText(marker, "1\n");
        }
        catch { }
    }

    private void MigrateLegacyLayout()
    {
        try
        {
            var legacyBin = Path.Combine(RuntimeDirectory, "mihomo.exe");
            var targetBin = Path.Combine(MihomoDirectory, "mihomo.exe");
            if (File.Exists(legacyBin) && !File.Exists(targetBin))
                File.Copy(legacyBin, targetBin);

            foreach (var gf in AllGeoFiles)
            {
                var legacyGeo = Path.Combine(RuntimeDirectory, gf);
                var targetGeo = Path.Combine(MihomoDirectory, gf);
                if (!File.Exists(targetGeo) && FileUtils.IsValidMihomoGeoFile(legacyGeo))
                    File.Copy(legacyGeo, targetGeo);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _tunHelper.Dispose();
        var job = Interlocked.Exchange(ref _jobHandle, 0);
        if (job != 0)
            Win32Native.CloseHandle(job);
    }
}
