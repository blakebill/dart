using System.Collections.Concurrent;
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
    private static readonly ConcurrentDictionary<string, (long Length, long LastWriteTicks, bool Valid)> GeoValidCache = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedVersionEntry(string Fingerprint, string Version);

    private readonly AppStore _store;
    private readonly Lock _logLock = new();
    private readonly Lock _procLock = new();
    private readonly Lock _probeLock = new();
    private readonly LinkedList<LogEntry> _logs = new();
    private readonly ElevatedTunHelperClient _tunHelper = new();
    private long _logSeq;

    private Process? _process;
    private nint _jobHandle;
    private volatile bool _runningViaHelper;
    private Action<string>? _helperLineHandler;
    private Action<int>? _helperExitHandler;
    private string? _cachedBinaryPath;
    private string? _cachedBinaryCoreType;
    private long _cachedBinaryAt;
    private volatile CachedVersionEntry? _cachedVersion;
    private (string Key, Task<(bool KernelSmart, bool KernelSmartMode)> Task)? _inflightSmartProbe;

    public string RuntimeDirectory { get; }
    public string ActiveCoreType => AppConstants.NormalizeCoreType(_store.CurrentCoreType);
    public bool IsRunningViaHelper => _runningViaHelper;
    public string CoreDataDirectory => Path.Combine(RuntimeDirectory, "core");
    public string FletchDirectory => Path.Combine(RuntimeDirectory, "fletch");
    public string FletchVersionMarkerPath => Path.Combine(FletchDirectory, "fletch-version.txt");
    public string FletchGeoDataPath => Path.Combine(CoreDataDirectory, AppConstants.FletchGeoDataFileName);
    public bool IsFletchInstalled => ResolveBinaryPathForCore(AppConstants.CoreTypeFletch) != null;
    public string ConfigYamlPath => Path.Combine(CoreDataDirectory, "config.yaml");
    private string LegacyMihomoRuntimeDirectory => Path.Combine(RuntimeDirectory, "mihomo");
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

    [GeneratedRegex(@"Fletch\s+v?(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex FletchVersionRegex();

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
        Directory.CreateDirectory(CoreDataDirectory);
        Directory.CreateDirectory(FletchDirectory);

        BundledBinDirectory = bundledBinDirectory ?? ResolveDefaultBundledBinDir();
        ClashApiSecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        _jobHandle = Win32Native.CreateKillOnCloseJobObject();
        _tunHelper.LogLineReceived += raw => Volatile.Read(ref _helperLineHandler)?.Invoke(raw);
        _tunHelper.RemoteProcessExited += code => Volatile.Read(ref _helperExitHandler)?.Invoke(code);

        CleanupRetiredCoresOnce();
        MigrateLegacyLayoutOnce();
        CleanupStaleRuntimeFletchIfBundledNewer();
    }

    private void CleanupStaleRuntimeFletchIfBundledNewer()
    {
        try
        {
            var runtimeExe = Path.Combine(FletchDirectory, AppConstants.FletchBinaryName);
            var bundledExe = Path.Combine(BundledBinDirectory, "fletch", AppConstants.FletchBinaryName);
            var manifestPath = Path.Combine(BundledBinDirectory, "manifest.json");
            if (!File.Exists(runtimeExe) || !File.Exists(FletchVersionMarkerPath) ||
                !File.Exists(bundledExe) || !File.Exists(manifestPath))
            {
                return;
            }

            var runtimeVer = File.ReadAllText(FletchVersionMarkerPath).Trim();
            if (string.IsNullOrWhiteSpace(runtimeVer))
                return;

            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("components", out var comps) ||
                comps.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            string? bundledVer = null;
            foreach (var comp in comps.EnumerateArray())
            {
                if (comp.ValueKind != JsonValueKind.Object) continue;
                if (comp.TryGetProperty("name", out var nameEl) &&
                    string.Equals(nameEl.GetString(), "fletch", StringComparison.OrdinalIgnoreCase) &&
                    comp.TryGetProperty("version", out var verEl))
                {
                    bundledVer = AppConstants.NormalizeVersionString(verEl.GetString());
                    break;
                }
            }

            if (!string.IsNullOrWhiteSpace(bundledVer) &&
                UpdateService.CompareVersionTags(bundledVer, runtimeVer) > 0)
            {
                FileUtils.TryDelete(runtimeExe);
                FileUtils.TryDelete(FletchVersionMarkerPath);
            }
        }
        catch { }
    }

    private void CleanupLegacyExternalUiDirectory()
    {
        try
        {
            var legacyUi = Path.Combine(RuntimeDirectory, "ui");
            if (Directory.Exists(legacyUi))
                Directory.Delete(legacyUi, recursive: true);
        }
        catch { }
    }

    public bool IsRunning
    {
        get
        {
            if (_runningViaHelper)
                return _tunHelper.IsConnected && _tunHelper.RemoteCorePid.HasValue;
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
                return _tunHelper.RemoteCorePid;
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

    public Task SyncElevatedGeoDataAsync(CancellationToken ct = default) =>
        _runningViaHelper ? _tunHelper.SyncGeoDataAsync(CoreDataDirectory, ct) : Task.CompletedTask;

    public Task ShutdownHelperAsync() => _tunHelper.DisconnectGracefullyAsync();

    internal static ProcessStartInfo CreateCoreProcessStartInfo(
        string binPath,
        string configPath,
        string workDir,
        string safePaths,
        bool isFletch)
    {
        var psi = new ProcessStartInfo
        {
            FileName = binPath,
            WorkingDirectory = workDir,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        if (isFletch)
        {
            psi.RedirectStandardInput = true;
            psi.ArgumentList.Add("--config");
            psi.ArgumentList.Add(configPath);
            psi.ArgumentList.Add("--workdir");
            psi.ArgumentList.Add(workDir);
            psi.ArgumentList.Add("--log-format");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add("--graceful-stdin");
        }
        else
        {
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add(configPath);
            psi.ArgumentList.Add("-d");
            psi.ArgumentList.Add(workDir);
        }
        psi.Environment["SAFE_PATHS"] = safePaths;
        return psi;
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
            try
            {
                if (!proc.HasExited && proc.StartInfo.RedirectStandardInput)
                {
                    try { proc.StandardInput.WriteLine("QUIT"); proc.StandardInput.Flush(); } catch { }
                    try { proc.StandardInput.Close(); } catch { }
                    try { proc.WaitForExit(350); } catch { }
                }
                if (!proc.HasExited) proc.Kill();
            }
            catch { }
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
        var coreType = ActiveCoreType;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!bypassCache &&
            _cachedBinaryPath != null &&
            string.Equals(_cachedBinaryCoreType, coreType, StringComparison.Ordinal) &&
            now - _cachedBinaryAt < 5000 &&
            File.Exists(_cachedBinaryPath))
        {
            return _cachedBinaryPath;
        }

        var found = ResolveBinaryPathForCore(coreType);
        _cachedBinaryPath = found;
        _cachedBinaryCoreType = coreType;
        _cachedBinaryAt = now;
        return found;
    }

    public string? ResolveBinaryPathForCore(string coreType)
    {
        var normalized = AppConstants.NormalizeCoreType(coreType);
        if (normalized == AppConstants.CoreTypeFletch)
        {
            var candidates = new List<string>
            {
                Path.Combine(FletchDirectory, AppConstants.FletchBinaryName),
                Path.Combine(FletchDirectory, "bin", AppConstants.FletchBinaryName),
                Path.Combine(CoreDataDirectory, AppConstants.FletchBinaryName),
                Path.Combine(LegacyMihomoRuntimeDirectory, AppConstants.FletchBinaryName),
                Path.Combine(RuntimeDirectory, "bin", AppConstants.FletchBinaryName),
                Path.Combine(RuntimeDirectory, AppConstants.FletchBinaryName),
                Path.Combine(BundledBinDirectory, "fletch", AppConstants.FletchBinaryName),
                Path.Combine(BundledBinDirectory, "fletch", "bin", AppConstants.FletchBinaryName),
                Path.Combine(BundledBinDirectory, AppConstants.FletchBinaryName),
                Path.Combine(BundledBinDirectory, "bin", AppConstants.FletchBinaryName)
            };
            try
            {
                var devSibling = Path.GetFullPath(Path.Combine(
                    BundledBinDirectory, "..", "..", "Kernel", "fletch", "target", "release", AppConstants.FletchBinaryName));
                candidates.Add(devSibling);
            }
            catch { }
            return candidates.FirstOrDefault(File.Exists);
        }

        string[] mihomoCandidates =
        [
            Path.Combine(CoreDataDirectory, AppConstants.MihomoBinaryName),
            Path.Combine(CoreDataDirectory, "bin", AppConstants.MihomoBinaryName),
            Path.Combine(LegacyMihomoRuntimeDirectory, AppConstants.MihomoBinaryName),
            Path.Combine(LegacyMihomoRuntimeDirectory, "bin", AppConstants.MihomoBinaryName),
            Path.Combine(RuntimeDirectory, "bin", AppConstants.MihomoBinaryName),
            Path.Combine(RuntimeDirectory, AppConstants.MihomoBinaryName),
            Path.Combine(BundledBinDirectory, "mihomo", AppConstants.MihomoBinaryName),
            Path.Combine(BundledBinDirectory, "mihomo", "bin", AppConstants.MihomoBinaryName),
            Path.Combine(BundledBinDirectory, AppConstants.MihomoBinaryName),
            Path.Combine(BundledBinDirectory, "bin", AppConstants.MihomoBinaryName)
        ];

        return mihomoCandidates.FirstOrDefault(File.Exists);
    }

    public void InvalidateBinaryCache()
    {
        _cachedBinaryPath = null;
        _cachedBinaryCoreType = null;
        _cachedVersion = null;
    }

    public string? GetCachedVersion() => _cachedVersion?.Version;

    public (bool KernelSmart, bool KernelSmartMode) GetCachedKernelSmart()
    {
        var cached = _store.GetKernelSmartCache();
        if (cached != null && string.Equals(AppConstants.NormalizeCoreType(cached.CoreType), ActiveCoreType, StringComparison.Ordinal))
            return (cached.KernelSmart, cached.KernelSmartMode);
        return (false, false);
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
            var isFletch = ActiveCoreType == AppConstants.CoreTypeFletch;
            var (_, output) = await RunCoreCommandAsync(bin, [isFletch ? "--version" : "-v"], 5000, ct).ConfigureAwait(false);
            string? ver = null;
            if (isFletch)
            {
                var mf = FletchVersionRegex().Match(output);
                if (mf.Success) ver = mf.Groups[1].Value;
            }
            if (string.IsNullOrWhiteSpace(ver))
            {
                var m1 = VersionLineRegex().Match(output);
                if (m1.Success) ver = m1.Groups[1].Value;
                else
                {
                    var m2 = SemverFallbackRegex().Match(output);
                    if (m2.Success) ver = m2.Groups[1].Value;
                }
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
        var coreType = ActiveCoreType;
        var bin = ResolveBinaryPath();
        if (bin == null || !File.Exists(bin)) return (false, false);

        var info = new FileInfo(bin);
        var cacheKey = $"{coreType}:{bin}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        var cached = _store.GetKernelSmartCache();
        if (cached != null && cached.Schema == 1 && cached.Key == cacheKey)
            return (cached.KernelSmart, cached.KernelSmartMode);

        // Fletch natively implements `type: smart` and `mode: balanced|latency|stable` — no child --check probes required.
        if (coreType == AppConstants.CoreTypeFletch)
        {
            SaveSmartCache(cacheKey, coreType, _cachedVersion?.Version, true, true);
            return (true, true);
        }

        Task<(bool KernelSmart, bool KernelSmartMode)> probeTask;
        lock (_probeLock)
        {
            if (_inflightSmartProbe is { } inflight && inflight.Key == cacheKey && !inflight.Task.IsCompleted)
            {
                probeTask = inflight.Task;
            }
            else
            {
                probeTask = ExecuteMihomoSmartProbeAsync(bin, coreType, cacheKey);
                _inflightSmartProbe = (cacheKey, probeTask);
            }
        }
        return await probeTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<(bool KernelSmart, bool KernelSmartMode)> ExecuteMihomoSmartProbeAsync(string bin, string coreType, string cacheKey)
    {
        var ver = await GetCoreVersionAsync(CancellationToken.None).ConfigureAwait(false);
        var (okWithMode, _) = await CheckTempConfigAsync(bin, BuildSmartProbeYaml(includeMode: true), CancellationToken.None, coreType).ConfigureAwait(false);
        if (okWithMode)
        {
            SaveSmartCache(cacheKey, coreType, ver, true, true);
            return (true, true);
        }

        var (okWithoutMode, _) = await CheckTempConfigAsync(bin, BuildSmartProbeYaml(includeMode: false), CancellationToken.None, coreType).ConfigureAwait(false);
        if (okWithoutMode)
        {
            SaveSmartCache(cacheKey, coreType, ver, true, false);
            return (true, false);
        }

        var fallbackRev = ver != null ? DartForkRevRegex().Match(ver) : Match.Empty;
        if (fallbackRev.Success && int.TryParse(fallbackRev.Groups[1].Value, out var rev) && rev >= 4)
        {
            SaveSmartCache(cacheKey, coreType, ver, true, true);
            return (true, true);
        }

        SaveSmartCache(cacheKey, coreType, ver, false, false);
        return (false, false);
    }

    private void SaveSmartCache(string key, string coreType, string? ver, bool smart, bool mode)
    {
        _store.SetKernelSmartCache(new KernelSmartCapabilityCache
        {
            Schema = 1,
            Key = key,
            CoreType = coreType,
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

    private static bool IsValidGeoDataFileCached(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 1024) return false;
            var ticks = info.LastWriteTimeUtc.Ticks;
            if (GeoValidCache.TryGetValue(filePath, out var entry) &&
                entry.Length == info.Length && entry.LastWriteTicks == ticks)
            {
                return entry.Valid;
            }
            var valid = FileUtils.IsValidGeoDataFile(filePath);
            if (GeoValidCache.Count > 64) GeoValidCache.Clear();
            GeoValidCache[filePath] = (info.Length, ticks, valid);
            return valid;
        }
        catch
        {
            return false;
        }
    }

    private Dictionary<string, bool> EnsureAndValidateGeoDataMap()
    {
        Directory.CreateDirectory(CoreDataDirectory);
        var bundledDir = Path.Combine(BundledBinDirectory, "mihomo");
        var validity = new Dictionary<string, bool>(AllGeoFiles.Length, StringComparer.OrdinalIgnoreCase);

        foreach (var file in AllGeoFiles)
        {
            var dest = Path.Combine(CoreDataDirectory, file);
            var isValid = File.Exists(dest) && IsValidGeoDataFileCached(dest);
            if (File.Exists(dest) && !isValid)
                FileUtils.TryDelete(dest);

            if (!isValid)
            {
                string[] sources =
                [
                    Path.Combine(LegacyMihomoRuntimeDirectory, file),
                    Path.Combine(bundledDir, file),
                    Path.Combine(BundledBinDirectory, file),
                    Path.Combine(RuntimeDirectory, file)
                ];
                var validSrc = sources.FirstOrDefault(IsValidGeoDataFileCached);
                if (validSrc != null)
                {
                    try
                    {
                        File.Copy(validSrc, dest, overwrite: true);
                        GeoValidCache.TryRemove(dest, out _);
                        isValid = true;
                    }
                    catch { }
                }
            }
            validity[file] = isValid;
        }

        return validity;
    }

    public bool EnsureBundledFletchGeoData()
    {
        Directory.CreateDirectory(CoreDataDirectory);
        var dest = FletchGeoDataPath;
        long destBuildSec = 0;
        var destValid = File.Exists(dest) && FileUtils.TryReadFletchGeoHeader(dest, out _, out _, out destBuildSec);
        if (File.Exists(dest) && !destValid)
            FileUtils.TryDelete(dest);

        string[] sources =
        [
            Path.Combine(BundledBinDirectory, "fletch", AppConstants.FletchGeoDataFileName),
            Path.Combine(BundledBinDirectory, "mihomo", AppConstants.FletchGeoDataFileName),
            Path.Combine(BundledBinDirectory, AppConstants.FletchGeoDataFileName),
            Path.Combine(LegacyMihomoRuntimeDirectory, AppConstants.FletchGeoDataFileName),
            Path.Combine(RuntimeDirectory, AppConstants.FletchGeoDataFileName)
        ];

        string? validSrc = null;
        long srcBuildSec = 0;
        var fullDest = Path.GetFullPath(dest);
        foreach (var src in sources)
        {
            if (string.Equals(Path.GetFullPath(src), fullDest, StringComparison.OrdinalIgnoreCase))
                continue;
            if (File.Exists(src) && FileUtils.TryReadFletchGeoHeader(src, out _, out _, out var sBuild))
            {
                validSrc = src;
                srcBuildSec = sBuild;
                break;
            }
        }

        if (validSrc != null)
        {
            var shouldCopy = !destValid;
            if (!shouldCopy && srcBuildSec > destBuildSec && srcBuildSec > 0)
            {
                var bundledTimeUtc = DateTimeOffset.FromUnixTimeSeconds(srcBuildSec).UtcDateTime;
                var geoip = Path.Combine(CoreDataDirectory, "geoip.dat");
                var geosite = Path.Combine(CoreDataDirectory, "geosite.dat");
                var localDatNewer =
                    (FileUtils.IsValidGeoDataFile(geoip) && File.GetLastWriteTimeUtc(geoip) > bundledTimeUtc) ||
                    (FileUtils.IsValidGeoDataFile(geosite) && File.GetLastWriteTimeUtc(geosite) > bundledTimeUtc);
                shouldCopy = !localDatNewer;
            }

            if (shouldCopy)
            {
                try
                {
                    File.Copy(validSrc, dest, overwrite: true);
                    destValid = true;
                }
                catch
                {
                    // Destination may be memory-mapped by a running fletch.exe; keep existing valid file.
                }
            }
        }

        return destValid;
    }

    public bool HasMihomoRequiredGeoData()
    {
        var validity = EnsureAndValidateGeoDataMap();
        return RequiredGeoFiles.All(f => validity.GetValueOrDefault(f));
    }

    public bool EnsureAndCheckGeoData(string? coreType = null)
    {
        var effectiveCore = AppConstants.NormalizeCoreType(coreType ?? ActiveCoreType);
        if (effectiveCore == AppConstants.CoreTypeFletch && EnsureBundledFletchGeoData())
            return true;
        var validity = EnsureAndValidateGeoDataMap();
        var hasFgd = EnsureBundledFletchGeoData();
        if (effectiveCore == AppConstants.CoreTypeFletch)
            return hasFgd || RequiredGeoFiles.All(f => validity.GetValueOrDefault(f));
        return RequiredGeoFiles.All(f => validity.GetValueOrDefault(f));
    }

    public List<GeoDataFileInfo> GetGeoDataInventory()
    {
        var validity = EnsureAndValidateGeoDataMap();
        EnsureBundledFletchGeoData();
        var metaPath = Path.Combine(CoreDataDirectory, "geodata-meta.json");
        Dictionary<string, Dictionary<string, long>>? meta = null;
        try
        {
            if (File.Exists(metaPath))
                meta = JsonSerializer.Deserialize(File.ReadAllText(metaPath), DartJsonContext.Default.DictionaryStringDictionaryStringInt64);
        }
        catch { }

        var list = new List<GeoDataFileInfo>(AllGeoFiles.Length + 1);
        DateTime? latestDatWriteUtc = null;
        foreach (var name in AllGeoFiles)
        {
            var path = Path.Combine(CoreDataDirectory, name);
            if (!File.Exists(path))
            {
                list.Add(new GeoDataFileInfo { Name = name, Status = "missing" });
                continue;
            }
            var info = new FileInfo(path);
            var valid = validity.GetValueOrDefault(name);
            if (valid && (string.Equals(name, "geoip.dat", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(name, "geosite.dat", StringComparison.OrdinalIgnoreCase)))
            {
                if (latestDatWriteUtc == null || info.LastWriteTimeUtc > latestDatWriteUtc.Value)
                    latestDatWriteUtc = info.LastWriteTimeUtc;
            }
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

        var fgdPath = FletchGeoDataPath;
        if (IsFletchInstalled || File.Exists(fgdPath))
        {
            GeoDataFileInfo fgdEntry;
            if (!File.Exists(fgdPath))
            {
                fgdEntry = new GeoDataFileInfo { Name = AppConstants.FletchGeoDataFileName, Status = "missing" };
            }
            else
            {
                var info = new FileInfo(fgdPath);
                if (FileUtils.TryReadFletchGeoHeader(fgdPath, out var gsCount, out var giCount, out var buildUnixSec, out var hasAsn))
                {
                    var isStale = latestDatWriteUtc.HasValue &&
                                  latestDatWriteUtc.Value > info.LastWriteTimeUtc.AddSeconds(2);
                    var updatedMs = buildUnixSec > 0
                        ? buildUnixSec * 1000L
                        : new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    fgdEntry = new GeoDataFileInfo
                    {
                        Name = AppConstants.FletchGeoDataFileName,
                        Size = info.Length,
                        UpdatedAt = updatedMs,
                        Status = isStale ? "stale" : "compiled",
                        GeositeCategories = gsCount,
                        GeoipCategories = giCount,
                        HasAsn = hasAsn
                    };
                }
                else
                {
                    fgdEntry = new GeoDataFileInfo
                    {
                        Name = AppConstants.FletchGeoDataFileName,
                        Size = info.Length,
                        UpdatedAt = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                        Status = "corrupt"
                    };
                }
            }

            if (ActiveCoreType == AppConstants.CoreTypeFletch)
                list.Insert(0, fgdEntry);
            else
                list.Add(fgdEntry);
        }

        return list;
    }

    public bool HasValidDatGeoFiles(string? workdir = null)
    {
        var dir = string.IsNullOrWhiteSpace(workdir) ? CoreDataDirectory : workdir;
        var geoip = Path.Combine(dir, "geoip.dat");
        var geosite = Path.Combine(dir, "geosite.dat");
        return FileUtils.IsValidGeoDataFile(geoip) || FileUtils.IsValidGeoDataFile(geosite);
    }

    public bool IsFletchGeoDataStaleOrMissing(string? workdir = null)
    {
        var dir = string.IsNullOrWhiteSpace(workdir) ? CoreDataDirectory : workdir;
        var geoip = Path.Combine(dir, "geoip.dat");
        var geosite = Path.Combine(dir, "geosite.dat");
        var hasGeoip = FileUtils.IsValidGeoDataFile(geoip);
        var hasGeosite = FileUtils.IsValidGeoDataFile(geosite);
        if (!hasGeoip && !hasGeosite)
            return false;

        var fgdPath = Path.Combine(dir, AppConstants.FletchGeoDataFileName);
        if (!FileUtils.IsValidFletchGeoFile(fgdPath))
            return true;

        var fgdWrite = File.GetLastWriteTimeUtc(fgdPath);
        if (hasGeoip && File.GetLastWriteTimeUtc(geoip) > fgdWrite.AddSeconds(2))
            return true;
        if (hasGeosite && File.GetLastWriteTimeUtc(geosite) > fgdWrite.AddSeconds(2))
            return true;

        return false;
    }

    public async Task<FletchGeodataCompileResult> CompileFletchGeoDataOfflineAsync(
        string? workdir = null,
        string? outputPath = null,
        CancellationToken ct = default)
    {
        var bin = ResolveBinaryPathForCore(AppConstants.CoreTypeFletch);
        if (string.IsNullOrEmpty(bin) || !File.Exists(bin))
            throw new FileNotFoundException("Fletch core binary (fletch.exe) is not installed.");

        var dir = string.IsNullOrWhiteSpace(workdir) ? CoreDataDirectory : Path.GetFullPath(workdir);
        if (!HasValidDatGeoFiles(dir))
            throw new FileNotFoundException("Neither geoip.dat nor geosite.dat was found for .fgd compilation.");

        var args = new List<string> { "geodata", "compile", "-d", dir };
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            args.Add("-o");
            args.Add(Path.GetFullPath(outputPath));
        }

        var (code, stdOut, stdErr) = await RunProcessSeparatedAsync(bin, args, 60_000, ct).ConfigureAwait(false);
        if (code != 0)
        {
            var errDetail = string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(errDetail)
                    ? $"fletch geodata compile failed with exit code {code}."
                    : $"fletch geodata compile failed: {errDetail}");
        }

        var result = JsonSerializer.Deserialize(stdOut, DartJsonContext.Default.FletchGeodataCompileResult)
            ?? throw new InvalidDataException("fletch geodata compile returned empty JSON output.");
        AppendGuiLog($"Compiled {AppConstants.FletchGeoDataFileName}: {result.GeositeCategories} GeoSite / {result.GeoipCategories} GeoIP ({result.FileSize} B, {result.CompileMs} ms).");
        return result;
    }

    public async Task<FletchGeodataInspectResult> InspectFletchGeoDataAsync(
        string? fgdPath = null,
        CancellationToken ct = default)
    {
        var bin = ResolveBinaryPathForCore(AppConstants.CoreTypeFletch);
        if (string.IsNullOrEmpty(bin) || !File.Exists(bin))
            throw new FileNotFoundException("Fletch core binary (fletch.exe) is not installed.");

        var target = string.IsNullOrWhiteSpace(fgdPath) ? FletchGeoDataPath : Path.GetFullPath(fgdPath);
        if (!File.Exists(target))
            throw new FileNotFoundException($"Fletch GeoData file not found: {target}", target);

        var (code, stdOut, stdErr) = await RunProcessSeparatedAsync(bin, ["geodata", "inspect", target], 15_000, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(stdOut))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize(stdOut, DartJsonContext.Default.FletchGeodataInspectResult);
                if (parsed != null)
                    return parsed;
            }
            catch when (code != 0) { }
        }

        var errDetail = string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;
        throw new InvalidOperationException(
            string.IsNullOrWhiteSpace(errDetail)
                ? $"fletch geodata inspect failed with exit code {code}."
                : $"fletch geodata inspect failed: {errDetail}");
    }

    public async Task<FletchGeodataInspectResult> UnpackFletchGeoDataOfflineAsync(
        string zstPath,
        string? outputPath = null,
        CancellationToken ct = default)
    {
        var bin = ResolveBinaryPathForCore(AppConstants.CoreTypeFletch);
        if (string.IsNullOrEmpty(bin) || !File.Exists(bin))
            throw new FileNotFoundException("Fletch core binary (fletch.exe) is not installed.");

        var src = Path.GetFullPath(zstPath);
        if (!File.Exists(src))
            throw new FileNotFoundException($"Compressed Fletch GeoData file not found: {src}", src);

        var target = string.IsNullOrWhiteSpace(outputPath) ? FletchGeoDataPath : Path.GetFullPath(outputPath);
        var (code, stdOut, stdErr) = await RunProcessSeparatedAsync(
            bin,
            ["geodata", "unpack", src, "-o", target],
            60_000,
            ct).ConfigureAwait(false);
        if (code != 0)
        {
            var errDetail = string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(errDetail)
                    ? $"fletch geodata unpack failed with exit code {code}."
                    : $"fletch geodata unpack failed: {errDetail}");
        }

        var result = JsonSerializer.Deserialize(stdOut, DartJsonContext.Default.FletchGeodataInspectResult)
            ?? throw new InvalidDataException("fletch geodata unpack returned empty JSON output.");
        if (!result.Crc32Ok)
            throw new InvalidDataException("Unpacked fletch.fgd failed CRC32 integrity verification.");
        return result;
    }

    public async Task<(bool Ok, string Output)> ValidateConfigYamlAsync(string yamlContent, CancellationToken ct = default)
    {
        var coreType = ActiveCoreType;
        var bin = ResolveBinaryPath();
        if (bin == null || !File.Exists(bin))
            return (false, coreType == AppConstants.CoreTypeFletch
                ? "Fletch core binary is not installed."
                : "Mihomo core binary is not installed.");
        EnsureAndCheckGeoData();
        return await CheckTempConfigAsync(bin, yamlContent, ct, coreType).ConfigureAwait(false);
    }

    private async Task<(bool Ok, string Output)> CheckTempConfigAsync(string binPath, string yamlContent, CancellationToken ct, string? coreType = null)
    {
        var effectiveCore = AppConstants.NormalizeCoreType(coreType ?? ActiveCoreType);
        var tempFile = FileUtils.UniqueSibling(ConfigYamlPath, "check") + ".yaml";
        try
        {
            await File.WriteAllTextAsync(tempFile, yamlContent, new UTF8Encoding(false), ct).ConfigureAwait(false);
            if (effectiveCore == AppConstants.CoreTypeFletch)
            {
                var (code, output) = await RunCoreCommandAsync(
                    binPath,
                    ["--check", "--config", tempFile, "--workdir", CoreDataDirectory, "--log-format", "json"],
                    15_000,
                    ct).ConfigureAwait(false);
                var cleanMsg = ExtractFletchCheckMessage(output);
                return (code == 0, cleanMsg);
            }

            var (mCode, mOutput) = await RunCoreCommandAsync(binPath, ["-t", "-f", tempFile, "-d", CoreDataDirectory], 15_000, ct).ConfigureAwait(false);
            var ok = mCode == 0 && !ConfigErrorOutputRegex().IsMatch(mOutput);
            return (ok, mOutput);
        }
        finally
        {
            FileUtils.TryDelete(tempFile);
        }
    }

    private static string ExtractFletchCheckMessage(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return "";
        string? lastMsg = null;
        foreach (var line in rawOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryParseFletchLogEnvelope(line, out var env) && !string.IsNullOrWhiteSpace(env.Msg))
                lastMsg = env.Msg;
        }
        return lastMsg ?? rawOutput;
    }

    internal static bool TryParseFletchLogEnvelope(string rawLine, out FletchLogEnvelope envelope)
    {
        envelope = null!;
        var trimmed = rawLine.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{' || trimmed[^1] != '}')
            return false;
        try
        {
            var parsed = JsonSerializer.Deserialize(trimmed, DartJsonContext.Default.FletchLogEnvelope);
            if (parsed == null || string.IsNullOrEmpty(parsed.Msg))
                return false;
            envelope = parsed;
            return true;
        }
        catch
        {
            return false;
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

        var coreType = ActiveCoreType;
        var isFletch = coreType == AppConstants.CoreTypeFletch;
        var coreDisplay = isFletch ? "Fletch" : "Mihomo";
        var bin = ResolveBinaryPath(bypassCache: true)
            ?? throw new FileNotFoundException(isEn
                ? $"{coreDisplay} binary not found. Please check Core settings."
                : $"未找到 {coreDisplay} 内核文件，请前往「设置」检查运行内核。");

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

            if (isFletch && TryParseFletchLogEnvelope(clean, out var env))
            {
                var normLvl = (env.Level ?? "info").ToLowerInvariant() switch
                {
                    "error" or "fatal" => "error",
                    "warn" or "warning" => "warning",
                    "debug" or "trace" => "debug",
                    _ => "info"
                };
                var displayLine = string.IsNullOrWhiteSpace(env.Component)
                    ? env.Msg!
                    : $"[{env.Component}] {env.Msg}";
                var ts = env.Ts > 0
                    ? DateTimeOffset.FromUnixTimeMilliseconds(env.Ts).ToLocalTime()
                    : DateTimeOffset.Now;
                AppendStructuredLog(ts, normLvl, displayLine);

                if (normLvl is "warning" or "error")
                    Volatile.Write(ref lastDiagnosticLine, displayLine);

                if (string.Equals(env.Event, "fatal", StringComparison.OrdinalIgnoreCase))
                    Interlocked.CompareExchange(ref fatalStartupError, displayLine, null);
                else if (enableTun && string.Equals(env.Event, "tun_ready", StringComparison.OrdinalIgnoreCase))
                {
                    Volatile.Write(ref tunRetrying, 0);
                    Volatile.Write(ref tunLogReady, 1);
                }
                return;
            }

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

            await _tunHelper.StartCoreAsync(new TunHelperStartRequest
            {
                CoreType = coreType,
                BinPath = bin,
                ConfigYamlPath = ConfigYamlPath,
                CoreDataDirectory = CoreDataDirectory,
                RuntimeDirectory = RuntimeDirectory,
                EnableTun = enableTun
            }, ct).ConfigureAwait(false);

            _runningViaHelper = true;
        }
        else
        {
            var existingSafe = Environment.GetEnvironmentVariable("SAFE_PATHS");
            var safePaths = string.IsNullOrWhiteSpace(existingSafe)
                ? RuntimeDirectory
                : $"{existingSafe};{RuntimeDirectory}";
            var psi = CreateCoreProcessStartInfo(bin, ConfigYamlPath, CoreDataDirectory, safePaths, isFletch);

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
                    AppendLog($"[gui] {coreDisplay} process exited unexpectedly (code {code}).");
                    UnexpectedExit?.Invoke(code);
                }
            };

            if (!proc.Start())
            {
                proc.Dispose();
                throw new InvalidOperationException($"Failed to spawn {Path.GetFileName(bin)}.");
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
        }

        var sw = Stopwatch.StartNew();
        var maxWaitMs = enableTun ? 35_000 : 12_000;
        var lastMixedReady = false;
        var lastApiReady = false;
        var lastTunReady = !enableTun;
        var apiVerified = false;
        var pollDelayMs = 15;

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

                var portsReady = Win32Native.AreLoopbackTcpPortsListening(mixedPort, clashApiPort);
                if (portsReady)
                {
                    lastMixedReady = true;
                    lastApiReady = true;
                }
                else
                {
                    lastMixedReady = await IsPortOpenAsync(mixedPort, 80).ConfigureAwait(false);
                    lastApiReady = lastMixedReady && await IsPortOpenAsync(clashApiPort, 80).ConfigureAwait(false);
                    portsReady = lastMixedReady && lastApiReady;
                }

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
                            apiVerified = cfg != null;
                            if (cfg?.Tun?.Enable == true)
                                tunReady = true;
                        }
                        catch { }
                    }
                }
                lastTunReady = tunReady;

                if (portsReady && tunReady)
                {
                    if (!apiVerified)
                    {
                        try
                        {
                            var cfg = await apiClient.GetConfigsAsync(1500, ct).ConfigureAwait(false);
                            apiVerified = cfg != null;
                        }
                        catch
                        {
                            apiVerified = false;
                        }
                    }

                    if (apiVerified)
                    {
                        if (Interlocked.CompareExchange(ref startState, 1, 0) != 0)
                            throw new InvalidOperationException(Volatile.Read(ref fatalStartupError) ?? $"Core exited early (code {Volatile.Read(ref earlyExitCode)}).");
                        AppendLog(enableTun ? "[gui] Dart TUN is ready." : "[gui] Core is ready.");
                        return;
                    }
                }

                await Task.Delay(pollDelayMs, ct).ConfigureAwait(false);
                pollDelayMs = pollDelayMs < 120 ? Math.Min(120, pollDelayMs * 2) : 120;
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
            await _tunHelper.StopCoreAsync().ConfigureAwait(false);

        Process? proc;
        lock (_procLock)
        {
            proc = _process;
            _process = null;
        }
        if (proc != null)
        {
            await ElevatedTunHelperServer.TerminateCoreProcessGracefullyAsync(proc).ConfigureAwait(false);
        }
    }

    public void AppendGuiLog(string message) => AppendLog($"[gui] {message}");

    private void AppendLog(string line) =>
        AppendStructuredLog(DateTimeOffset.Now, DetectLogLevel(line), line);

    private void AppendStructuredLog(DateTimeOffset timestamp, string level, string line)
    {
        var bounded = line.Length <= 2048 ? line : line[..2048];
        var entry = new LogEntry
        {
            Sequence = Interlocked.Increment(ref _logSeq),
            Timestamp = timestamp,
            Level = level,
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

    private async Task<(int ExitCode, string Output)> RunCoreCommandAsync(
        string binPath,
        IReadOnlyList<string> args,
        int timeoutMs,
        CancellationToken ct)
    {
        var (exitCode, stdOut, stdErr) = await RunProcessSeparatedAsync(binPath, args, timeoutMs, ct).ConfigureAwait(false);
        var combined = $"{stdOut}\n{stdErr}".Trim();
        return (exitCode, combined);
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessSeparatedAsync(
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

        var existingSafe = Environment.GetEnvironmentVariable("SAFE_PATHS");
        psi.Environment["SAFE_PATHS"] = string.IsNullOrWhiteSpace(existingSafe)
            ? RuntimeDirectory
            : $"{existingSafe};{RuntimeDirectory}";

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start core process.");
        if (_jobHandle != 0)
        {
            try { Win32Native.AssignProcessToJobObject(_jobHandle, proc.Handle); } catch { }
        }
        try
        {
            var stdOutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stdErrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await Task.WhenAll(stdOutTask, stdErrTask, proc.WaitForExitAsync(cts.Token)).ConfigureAwait(false);

            return (proc.ExitCode, StripAnsi(stdOutTask.Result).Trim(), StripAnsi(stdErrTask.Result).Trim());
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }

    public static string StripAnsi(string s)
    {
        if (string.IsNullOrEmpty(s) || s.IndexOf('\x1b') < 0)
            return s;
        return AnsiRegex().Replace(s, "");
    }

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

    private void MigrateLegacyLayoutOnce()
    {
        var marker = Path.Combine(RuntimeDirectory, ".layout-migrated-v2");
        if (File.Exists(marker)) return;

        CleanupLegacyExternalUiDirectory();
        try
        {
            // Migrate legacy runtime\mihomo\* and runtime\* files into shared runtime\core\* seamlessly
            string[] legacyDirs = [LegacyMihomoRuntimeDirectory, RuntimeDirectory];
            foreach (var srcDir in legacyDirs)
            {
                if (!Directory.Exists(srcDir)) continue;

                var legacyBin = Path.Combine(srcDir, AppConstants.MihomoBinaryName);
                var targetBin = Path.Combine(CoreDataDirectory, AppConstants.MihomoBinaryName);
                if (File.Exists(legacyBin) && !File.Exists(targetBin))
                    File.Copy(legacyBin, targetBin);

                foreach (var gf in AllGeoFiles)
                {
                    var legacyGeo = Path.Combine(srcDir, gf);
                    var targetGeo = Path.Combine(CoreDataDirectory, gf);
                    if (!File.Exists(targetGeo) && FileUtils.IsValidGeoDataFile(legacyGeo))
                        File.Copy(legacyGeo, targetGeo);
                }

                var legacyFgd = Path.Combine(srcDir, AppConstants.FletchGeoDataFileName);
                if (!File.Exists(FletchGeoDataPath) && FileUtils.IsValidFletchGeoFile(legacyFgd))
                    File.Copy(legacyFgd, FletchGeoDataPath);

                foreach (var extra in new[] { "geodata-meta.json", "cache.db" })
                {
                    var legacyExtra = Path.Combine(srcDir, extra);
                    var targetExtra = Path.Combine(CoreDataDirectory, extra);
                    if (File.Exists(legacyExtra) && !File.Exists(targetExtra))
                        File.Copy(legacyExtra, targetExtra);
                }
            }
            File.WriteAllText(marker, "1\n");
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
