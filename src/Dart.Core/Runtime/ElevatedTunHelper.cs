using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Dart.Core.Converter;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using static System.IO.Path;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Models.Rt;
using static Dart.Core.SystemIntegration.Win32Native;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using Sid = System.Security.Principal.SecurityIdentifier;
using Srv = Dart.Core.Runtime.ElevatedTunHelperServer;
using Wks = System.Security.Principal.WellKnownSidType;

namespace Dart.Core.Runtime;

public sealed class TunElevationCanceledException(string message) : OperationCanceledException(message);

public static partial class ElevatedTunHelperServer {
    public const string ServiceName = "DartTunService";
    public const string ServiceDisplayName = "Dart TUN Helper Service";
    public const string HelperBinaryName = "DartTunHelper.exe";
    public const string ServiceSwitchArg = "--tun-service";
    public const string InstallServiceSwitchArg = "--install-tun-service";
    public const string UninstallServiceSwitchArg = "--uninstall-tun-service";
    public const string SwitchArg = "--tun-helper";

    private sealed class ManagedCoreSlot : IAsyncDisposable {
        public readonly nint Job = Win32Native.CreateKillOnCloseJobObject();
        public readonly Lock Gate = new();
        private Process? _p;
        private List<Win32Native.MIB_IPFORWARD_ROW2> _bypassRoutes = [];

        public Process? Get() {
            lock (Gate) return _p;
        }

        public void Set(Process? p) {
            lock (Gate) _p = p;
        }

        public void SetBypassRoutes(List<Win32Native.MIB_IPFORWARD_ROW2> routes) {
            List<Win32Native.MIB_IPFORWARD_ROW2> old;
            lock (Gate) (old, _bypassRoutes) = (_bypassRoutes, routes);
            TunAdapterService.RemoveBypassRoutes(old);
        }

        public async Task StopAsync() {
            Process? p;
            List<Win32Native.MIB_IPFORWARD_ROW2> routes;
            lock (Gate) (p, _p, routes, _bypassRoutes) = (_p, null, _bypassRoutes, []);
            TunAdapterService.RemoveBypassRoutes(routes);
            await CA(TerminateCoreProcessGracefullyAsync(p));
            if (p != null) TunAdapterService.FlushDnsAndNotifyBrowsers(false);
        }

        public async ValueTask DisposeAsync() {
            await CA(StopAsync());
            if (Job != 0) Win32Native.CloseHandle(Job);
        }
    }

    private static readonly ConcurrentDictionary<string, (long L, long T, byte[] H)> FileSha256Cache = new(ScIc);
    private static readonly string[] AllowedGeoDataSyncFiles = [FletchGeoDataFileName, "fletch.fgd.stage"];

    private static string _serviceOwnerSid = "";
    private static CancellationTokenSource? _serviceStopCts;
    private static nint _serviceStatusHandle;

    public static string ProtectedServiceDirectory =>
        Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DartTunService");
    public static string ProtectedServiceWorkDirectory => Combine(ProtectedServiceDirectory, "workdir");
    public static string ProtectedServiceExePath => Combine(ProtectedServiceDirectory, HelperBinaryName);
    public static string ProtectedServiceFletchPath => Combine(ProtectedServiceDirectory, FletchBinaryName);

    public static string? ResolveSourceHelperExecutablePath(string? currentProcessPath = null, bool searchWorkspaceFallback = true) {
        var rawProc = HasText(currentProcessPath) ? currentProcessPath : Environment.ProcessPath;
        var procExe = HasText(rawProc) ? Try(() => Full(rawProc.Trim().Trim('"')), "") : "";
        if (HasText(procExe) && EqIc(GetFileName(procExe), HelperBinaryName) && File.Exists(procExe) && !Reparse(procExe))
            return procExe;
        var baseDir = HasText(procExe) ? (GetDirectoryName(procExe) ?? AppContext.BaseDirectory) : AppContext.BaseDirectory;
        var sibling = Combine(baseDir, HelperBinaryName);
        if (File.Exists(sibling) && !Reparse(sibling)) return Full(sibling);
        if (searchWorkspaceFallback) {
            var isArm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            var (priArch, secArch) = isArm ? ("ARM64", "x64") : ("x64", "ARM64");
            var (priRid, secRid) = isArm ? ("win-arm64", "win-x64") : ("win-x64", "win-arm64");
            const string tfm = "net11.0-windows10.0.19041.0";
            var dir = new DirectoryInfo(baseDir);
            for (var i = 0; i < 10 && dir != null; i++, dir = dir.Parent) {
                if (!File.Exists(Combine(dir.FullName, "Dart.sln"))) continue;
                var helperBin = Combine(dir.FullName, "src", "Dart.TunHelper", "bin");
                string[] devCands = [
                    Combine(helperBin, priArch, "Release", tfm, priRid, HelperBinaryName),
                    Combine(helperBin, priArch, "Release", tfm, HelperBinaryName),
                    Combine(helperBin, "Release", tfm, priRid, HelperBinaryName),
                    Combine(helperBin, "Release", tfm, HelperBinaryName),
                    Combine(helperBin, priArch, "Debug", tfm, priRid, HelperBinaryName),
                    Combine(helperBin, priArch, "Debug", tfm, HelperBinaryName),
                    Combine(helperBin, "Debug", tfm, priRid, HelperBinaryName),
                    Combine(helperBin, "Debug", tfm, HelperBinaryName),
                    Combine(helperBin, secArch, "Release", tfm, secRid, HelperBinaryName),
                    Combine(helperBin, secArch, "Release", tfm, HelperBinaryName),
                    Combine(helperBin, secArch, "Debug", tfm, secRid, HelperBinaryName),
                    Combine(helperBin, secArch, "Debug", tfm, HelperBinaryName),
                    Combine(dir.FullName, "publish", "aot", HelperBinaryName),
                    Combine(dir.FullName, "publish", "tun-helper", HelperBinaryName),
                ];
                foreach (var c in devCands)
                    if (File.Exists(c) && !Reparse(c)) return Full(c);
                break;
            }
        }
        return HasText(procExe) && EqIc(GetFileName(procExe), "Dart.exe") && File.Exists(procExe) && !Reparse(procExe)
            ? procExe
            : null;
    }

    public static bool IsPermittedCoreBinaryName(string? fileName) => EqIc(fileName, FletchBinaryName);

    public static bool IsHelperInvocation(string[] args) =>
        HasArg(args, ServiceSwitchArg)
        || HasArg(args, InstallServiceSwitchArg)
        || HasArg(args, UninstallServiceSwitchArg)
        || HasArg(args, SwitchArg);

    public static string BuildServicePipeName(string ownerSid) =>
        "DartTunService_" + Fu.Sha256Hex(ownerSid.Trim().ToUpperInvariant())[..16];

    public static string BuildServiceBinaryCommand(string exePath, string ownerSid) =>
        $"\"{Full(exePath.Trim().Trim('"'))}\" {ServiceSwitchArg} --owner-sid \"{new Sid(ownerSid.Trim()).Value}\"";

    public static string BuildServiceDaclSddl(string ownerSid) =>
        $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;CCLCRPWPRC;;;{new Sid(ownerSid.Trim()).Value})";

    public static bool ValidateStartRequest(TunHelperStartRequest? req, out string error) =>
        ValidateStartRequest(req, null, out error);

    internal static bool HasReparsePointInPath(string fullPath) =>
        Fu.HasReparsePointInPath(fullPath, GetPathRoot(Full(fullPath)));

    private static bool Reparse(string p) => HasReparsePointInPath(p);
    private static int LastErr() => Marshal.GetLastWin32Error();
    private static Win32Exception Win32Err(string msg, int? err = null) => new(err ?? LastErr(), msg);
    private static string Full(string p) => GetFullPath(p);
    private static string FullTrim(string p) => GetFullPath(p).TrimEnd('\\');
    private static bool IsUnderDir(string f, string d) => Fu.IsPathUnderDirectory(f, d);
    private static bool HasArg(string[] args, string flag) => args.Any(a => a.Equals(flag, IC));

    private static bool Fail(out string error, string msg) {
        error = msg;
        return false;
    }

    private static string ReadArg(string[] args, string flag) =>
        Array.FindIndex(args, a => a.Equals(flag, IC)) is >= 0 and var i && i + 1 < args.Length
            ? args[i + 1].Trim()
            : "";

    public static int Run(string[] args) {
        if (HasArg(args, InstallServiceSwitchArg)) {
            if (ReadArg(args, "--owner-sid") is not { Length: > 0 } sid) return 2;
            try {
                InstallAndStartService(sid, ReadArg(args, "--core-bin"), ReadArg(args, "--runtime-dir"));
                return 0;
            } catch (Exception ex) {
                if (ReadArg(args, "--error-file") is { Length: > 0 } ef && !Reparse(ef)) {
                    Try(() => {
                        using var fs = new FileStream(ef, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        using var sw = new StreamWriter(fs, Utf8NoBom);
                        sw.Write(ex.Message);
                    });
                }
                return 1;
            }
        }
        if (HasArg(args, UninstallServiceSwitchArg)) {
            return Try(() => {
                UninstallService();
                return 0;
            }, 1);
        }
        if (HasArg(args, ServiceSwitchArg))
            return ReadArg(args, "--owner-sid") is { Length: > 0 } s ? RunAsWindowsService(s) : 2;
        return RunStandaloneHelper(args);
    }

    internal static string ResolveEffectiveCoreBinaryPath(TunHelperStartRequest req, string? pinnedCorePath) =>
        Blank(pinnedCorePath)
            ? req.BinPath
            : Full(pinnedCorePath) is var f && IsPermittedCoreBinaryName(GetFileName(f))
                ? Combine(GetDirectoryName(f) ?? "", FletchBinaryName)
                : f;

    internal static bool IsLocalDrivePath(string? path) =>
        HasText(path)
        && path.Trim() is var p
        && !p.StartsWith(@"\\", Ord)
        && !p.StartsWith("//", Ord)
        && p.Length >= 3
        && char.IsAsciiLetter(p[0])
        && p[1] == ':'
        && p[2] is '\\' or '/'
        && IsPathFullyQualified(p);

    private static bool IsSameOrUnderDir(string path, string dir) {
        if (Blank(path) || Blank(dir)) return false;
        var p = FullTrim(path);
        var d = FullTrim(dir);
        return EqIc(p, d) || IsUnderDir(p, d);
    }

    internal static bool IsRestrictedClientDataPath(string? path) {
        if (Blank(path)) return true;
        try {
            var full = FullTrim(path);
            ReadOnlySpan<string> restrictedRoots = [
                ProtectedServiceDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ];
            foreach (var root in restrictedRoots) {
                if (HasText(root) && IsSameOrUnderDir(full, root))
                    return true;
            }
            return false;
        } catch {
            return true;
        }
    }

    private static T RunWithImpersonation<T>(Action<Action>? runAsClient, Func<T> action) {
        if (runAsClient == null) return action();
        T result = default!;
        runAsClient(() => { result = action(); });
        return result;
    }

    private static void RunAsImpersonatedPipeClient(NamedPipeServerStream server, Action action) {
        server.RunAsClient(() => {
            if (OperatingSystem.IsWindows()) {
                using var id = WindowsIdentity.GetCurrent(ifImpersonating: true);
                if (id == null || id.ImpersonationLevel < TokenImpersonationLevel.Impersonation)
                    throw new UnauthorizedAccessException("Named pipe client does not grant impersonation privileges.");
            }
            action();
        });
    }

    public static bool ValidateStartRequest(TunHelperStartRequest? req, string? pinnedCorePath, out string error) =>
        ValidateStartRequest(req, pinnedCorePath, null, out error);

    internal static bool ValidateStartRequest(
        TunHelperStartRequest? req, string? pinnedCorePath, Action<Action>? runAsClient, out string error) {
        error = "";
        if (req == null
            || Blank(req.ConfigYamlPath)
            || Blank(req.CoreDataDirectory)
            || Blank(req.RuntimeDirectory)
            || (Blank(pinnedCorePath) && Blank(req.BinPath)))
            return Fail(out error, "Invalid start parameters.");
        try {
            var effBin = ResolveEffectiveCoreBinaryPath(req, pinnedCorePath);
            ReadOnlySpan<string> requiredPaths = [effBin, req.ConfigYamlPath, req.CoreDataDirectory, req.RuntimeDirectory];
            foreach (var p in requiredPaths) {
                if (!IsLocalDrivePath(p)) return Fail(out error, "Paths must be fully qualified local drive paths.");
            }
            var bin = Full(effBin);
            var cfg = Full(req.ConfigYamlPath);
            var coreDir = FullTrim(req.CoreDataDirectory);
            var rtDir = FullTrim(req.RuntimeDirectory);
            var appDir = (GetDirectoryName(Environment.ProcessPath ?? "") ?? "").TrimEnd('\\');
            if (!IsPermittedCoreBinaryName(GetFileName(bin)))
                return Fail(out error, "Only fletch.exe is permitted.");
            if (IsRestrictedClientDataPath(coreDir) || IsRestrictedClientDataPath(cfg))
                return Fail(out error, "Client data paths cannot reside inside protected service or system directories.");
            if (!cfg.EndsWith(".yaml", IC))
                return Fail(out error, "Core config.yaml not found.");
            if (!EqIc(GetDirectoryName(cfg)?.TrimEnd('\\') ?? "", coreDir))
                return Fail(out error, "Config file must reside inside CoreDataDirectory.");
            if (!HasText(pinnedCorePath) && !IsUnderDir(bin, coreDir) && !IsUnderDir(bin, rtDir)
                && !(appDir.Length > 0 && IsUnderDir(bin, appDir)))
                return Fail(out error, "Core binary path is outside permitted directories.");
            var pinned = HasText(pinnedCorePath);
            string? CheckCoreBin() =>
                !File.Exists(bin) ? "Core binary not found."
                : Reparse(bin) ? "Core binary path cannot contain symlinks or junction points."
                : null;
            if (pinned && CheckCoreBin() is { } binErr) return Fail(out error, binErr);
            var msg = RunWithImpersonation(runAsClient, () =>
                (!pinned ? CheckCoreBin() : null)
                ?? (!File.Exists(cfg) ? "Core config.yaml not found."
                    : !Directory.Exists(coreDir) || !Directory.Exists(rtDir) ? "Runtime directory not found."
                    : Reparse(cfg) || Reparse(coreDir) || Reparse(rtDir)
                        ? "Runtime paths cannot contain symlinks or junction points."
                    : null));
            req.BypassCidrs = ModelNormalizers.NormalizeTunBypassCidrs(req.BypassCidrs);
            return msg == null || Fail(out error, msg);
        } catch (Exception ex) {
            return Fail(out error, ex.Message);
        }
    }

    public static bool ValidateSafeServiceConfigYaml(string? yamlContent, out List<string> localProviderFiles, out string error) {
        (localProviderFiles, error) = ([], "");
        if (Blank(yamlContent) || yamlContent.Length > 64 * 1024 * 1024)
            return Fail(out error, "Core config.yaml is empty or exceeds size limit.");
        try {
            using var reader = new StringReader(yamlContent);
            var p = new Parser(reader);
            bool Next(bool req = true) {
                while (p.MoveNext()) {
                    if (p.Current is Comment) continue;
                    if (p.Current is AnchorAlias || (p.Current is NodeEvent ne && !ne.Anchor.IsEmpty))
                        throw new YamlException("YAML anchors and aliases are not permitted in service config.yaml.");
                    return true;
                }
                return req ? throw new YamlException("Unexpected end of YAML stream.") : false;
            }
            bool Is<T>() => Next(false) && p.Current is T;
            void Skip() {
                if (p.Current is MappingStart or SequenceStart) {
                    var depth = 1;
                    while (depth > 0) {
                        Next();
                        if (p.Current is MappingStart or SequenceStart) depth++;
                        else if (p.Current is MappingEnd or SequenceEnd) depth--;
                    }
                }
                Next();
            }
            if (!Is<StreamStart>() || !Is<DocumentStart>() || !Is<MappingStart>())
                return Fail(out error, "Core config.yaml must be a valid YAML mapping.");
            string? externalController = null;
            string? controllerSecret = null;
            Next();
            while (p.Current is not MappingEnd) {
                if (p.Current is not Scalar ks) {
                    Skip();
                    Skip();
                    continue;
                }
                if (ks.Style == ScalarStyle.Plain && ks.Value == "<<")
                    return Fail(out error, "YAML merge keys are not permitted in service config.yaml.");
                var key = ks.Value.Trim();
                Next();
                if (key.Length > 0 && CoreConfigBuilder.ProhibitedMainConfigKeys.Contains(key))
                    return Fail(out error, $"Prohibited config key '{key}' is not allowed in TUN service mode.");
                if (EqIc(key, "external-controller")) {
                    externalController = (p.Current as Scalar)?.Value?.Trim();
                    Skip();
                    if (HasText(externalController) && !CoreConfigBuilder.IsLoopbackControllerAddress(externalController))
                        return Fail(out error, "external-controller must bind to a loopback address in TUN service mode.");
                } else if (EqIc(key, "secret")) {
                    controllerSecret = (p.Current as Scalar)?.Value?.Trim();
                    Skip();
                } else if ((EqIc(key, "rule-providers") || EqIc(key, "proxy-providers")) && p.Current is MappingStart) {
                    Next();
                    while (p.Current is not MappingEnd) {
                        Skip();
                        if (p.Current is not MappingStart) {
                            Skip();
                            continue;
                        }
                        string? rawPath = null;
                        string? rawType = null;
                        Next();
                        while (p.Current is not MappingEnd) {
                            var fk = (p.Current as Scalar)?.Value;
                            Skip();
                            var fv = (p.Current as Scalar)?.Value;
                            Skip();
                            if (fk != null && fv != null) {
                                if (EqIc(fk, "path")) rawPath = fv;
                                else if (EqIc(fk, "type")) rawType = fv;
                            }
                        }
                        Next();
                        if (Blank(rawPath)) continue;
                        if (ProxyProviderValidator.SafeProviderPath(rawPath) is not { } safe)
                            return Fail(out error, "Unsafe provider path in config.yaml.");
                        if (EqIc(rawType?.Trim(), "file") && !localProviderFiles.Contains(safe, ScIc))
                            localProviderFiles.Add(safe);
                    }
                    Next();
                } else {
                    Skip();
                }
            }
            if (HasText(externalController) && Blank(controllerSecret))
                return Fail(out error, "Non-empty controller secret is required when external-controller is enabled in TUN service mode.");
            if (!Is<DocumentEnd>()) return Fail(out error, "Invalid config.yaml structure.");
            return Is<StreamEnd>() || Fail(out error, "Multiple YAML documents are not permitted in config.yaml.");
        } catch (Exception ex) {
            return Fail(out error, $"Invalid config.yaml: {ex.Message}");
        }
    }

    private static byte[] GetCachedFileSha256(string fullPath, FileInfo info) {
        var ticks = info.LastWriteTimeUtc.Ticks;
        if (FileSha256Cache.TryGetValue(fullPath, out var c) && c.L == info.Length && c.T == ticks) return c.H;
        using var fs = File.OpenRead(fullPath);
        var hash = SHA256.HashData(fs);
        if (FileSha256Cache.Count > 32) FileSha256Cache.Clear();
        FileSha256Cache[fullPath] = (info.Length, ticks, hash);
        return hash;
    }

    private static bool FilesHaveSameSha256(string a, string b) => Try(() => {
        var fa = Full(a);
        var fb = Full(b);
        var ia = new FileInfo(fa);
        var ib = new FileInfo(fb);
        return ia.Exists
            && ib.Exists
            && ia.Length == ib.Length
            && GetCachedFileSha256(fa, ia).AsSpan().SequenceEqual(GetCachedFileSha256(fb, ib));
    });

    private static bool TryOpenSvc(uint scmAcc, uint svcAcc, out ScHandle scm, out ScHandle svc, out int err) {
        err = 0;
        scm = new(OpenSCManagerW(null, null, scmAcc));
        svc = default;
        if (scm.Ok && (svc = new(OpenServiceW(scm.V, ServiceName, svcAcc))).Ok) return true;
        err = LastErr();
        scm.Dispose();
        scm = default;
        return false;
    }

    private static bool WaitUntil(int ms, int step, Func<int?> probe, out int lastErr) {
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < ms; Thread.Sleep(step)) {
            if (probe() is int res) {
                lastErr = res;
                return res == 0;
            }
        }
        lastErr = 1460;
        return false;
    }

    private static bool WaitForServiceState(nint svc, uint target, int ms, out int lastErr) => WaitUntil(ms, 100, () =>
        !QueryServiceStatus(svc, out var st) ? LastErr()
        : st.dwCurrentState == target ? 0
        : target == ST_RUNNING && st.dwCurrentState == ST_STOPPED
            ? (int)(st.dwWin32ExitCode != 0 ? st.dwWin32ExitCode : 1067)
            : null, out lastErr);

    private static void WaitForServiceDeleted(nint scm, int ms) => WaitUntil(ms, 120, () => {
        using var h = new ScHandle(OpenServiceW(scm, ServiceName, SVC_QST));
        return !h.Ok && LastErr() == ERR_NO_SVC ? 0 : (int?)null;
    }, out _);

    private static bool StartAndWaitRunning(nint svc, int timeoutMs, out int err, bool retryStopping = false) {
        if (retryStopping && QueryServiceStatus(svc, out var st)) {
            if (st.dwCurrentState == ST_RUNNING) {
                err = 0;
                return true;
            }
            if (st.dwCurrentState == ST_STOP_P) WaitForServiceState(svc, ST_STOPPED, 6_000, out _);
        }
        if (!StartServiceW(svc, 0, 0) && (err = LastErr()) != ERR_RUNNING) return false;
        if (retryStopping
            && QueryServiceStatus(svc, out var s2)
            && s2.dwCurrentState == ST_STOP_P
            && WaitForServiceState(svc, ST_STOPPED, 6_000, out _)
            && !StartServiceW(svc, 0, 0)
            && (err = LastErr()) != ERR_RUNNING)
            return false;
        return WaitForServiceState(svc, ST_RUNNING, timeoutMs, out err);
    }

    internal static bool CanStartInstalledServiceWithoutElevation(string? currentCoreBin = null) => Try(() => {
        var exe = ResolveSourceHelperExecutablePath();
        var sid = Win32Native.TryGetCurrentUserSid();
        return HasText(exe) && HasText(sid) && IsServiceInstalledAndMatching(exe, currentCoreBin, sid, out _);
    });

    internal static bool IsServiceInstalledAndMatching(
        string exePath, string? currentCoreBin, string ownerSid, out uint currentState) {
        currentState = 0;
        static bool Ok(string dst, string? src = null) =>
            File.Exists(dst) && !Reparse(dst) && (src == null || FilesHaveSameSha256(src, dst));
        if (!Ok(ProtectedServiceExePath, exePath)
            || !Ok(ProtectedServiceFletchPath)
            || (HasText(currentCoreBin) && File.Exists(currentCoreBin)
                && (!IsPermittedCoreBinaryName(GetFileName(currentCoreBin))
                    || !FilesHaveSameSha256(currentCoreBin, ProtectedServiceFletchPath)))
            || !TryOpenSvc(SC_MGR_CONN, 0x1 | SVC_QST, out var scm, out var svc, out _))
            return false;
        using var _1 = scm;
        using var _2 = svc;
        if (QueryServiceStatus(svc.V, out var st)) currentState = st.dwCurrentState;
        return TryQueryServiceConfig(svc.V, out var binPath, out var acct)
            && (acct.Trim() is "" || EqIc(acct.Trim(), "LocalSystem") || EqIc(acct.Trim(), @"NT AUTHORITY\LocalSystem"))
            && EqIc(binPath.Trim(), BuildServiceBinaryCommand(ProtectedServiceExePath, ownerSid));
    }

    internal static bool TryStartInstalledServiceWithoutElevation(out int win32Error) {
        if (!TryOpenSvc(SC_MGR_CONN, SVC_QST | SVC_START, out var scm, out var svc, out win32Error)) return false;
        using var _1 = scm;
        using var _2 = svc;
        return StartAndWaitRunning(svc.V, 12_000, out win32Error, true);
    }

    public static void InstallAndStartService(string ownerSid, string? coreBinPath = null, string? runtimeDir = null) {
        var sid = new Sid(ownerSid.Trim()).Value;
        var exe = ResolveSourceHelperExecutablePath();
        if (Blank(exe) || !File.Exists(exe))
            throw new InvalidOperationException("Cannot locate DartTunHelper.exe to install Dart TUN service.");
        var fletch = ResolveCoreForServiceInstall(exe, coreBinPath, runtimeDir)
            ?? (HasText(Environment.ProcessPath) ? ResolveCoreForServiceInstall(Environment.ProcessPath, coreBinPath, runtimeDir) : null)
            ?? throw new FileNotFoundException("Cannot locate fletch.exe to stage into protected Dart TUN service directory.");
        using var scm = new ScHandle(OpenSCManagerW(null, null, 0xF003F));
        if (!scm.Ok) throw Win32Err("Failed to open Service Control Manager.");
        RemoveExistingService(scm.V);
        Thread.Sleep(250);
        TunAdapterService.CleanupBrokenDartTunAdaptersAsync().GetAwaiter().GetResult();
        StageProtectedServiceBinaries(exe, fletch);
        using var svc = new ScHandle(CreateServiceW(
            scm.V, ServiceName, ServiceDisplayName, 0xF01FF, SVC_OWN, 0x3, 0x1,
            BuildServiceBinaryCommand(ProtectedServiceExePath, sid), null, 0, null, null, null));
        if (!svc.Ok) throw Win32Err("Failed to create DartTunService.");
        Win32Exception DelFail(string m) {
            var e = LastErr();
            DeleteService(svc.V);
            return Win32Err(m, e);
        }
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(BuildServiceDaclSddl(sid), 1, out var sdPtr, out _))
            throw DelFail("Failed to build DartTunService security descriptor.");
        try {
            if (!SetServiceObjectSecurity(svc.V, 0x4, sdPtr))
                throw DelFail("Failed to apply DartTunService DACL.");
        } finally {
            LocalFree(sdPtr);
        }
        if (!StartAndWaitRunning(svc.V, 15_000, out var err))
            throw Win32Err("Failed to start DartTunService.", err);
    }

    internal static string? ResolveCoreForServiceInstall(string dartExePath, string? preferredCorePath, string? runtimeDir = null) {
        if (HasText(preferredCorePath)
            && Full(preferredCorePath.Trim().Trim('"')) is var pf
            && EqIc(GetFileName(pf), FletchBinaryName)
            && File.Exists(pf)
            && !Reparse(pf))
            return pf;
        var appDir = GetDirectoryName(dartExePath) ?? "";
        var rt = HasText(runtimeDir) ? Full(runtimeDir.Trim().Trim('"')) : null;
        string?[] cands = [
            rt != null ? Combine(rt, "fletch", FletchBinaryName) : null,
            rt != null ? Combine(rt, "fletch", "bin", FletchBinaryName) : null,
            rt != null ? Combine(rt, "core", FletchBinaryName) : null,
            rt != null ? Combine(rt, FletchBinaryName) : null,
            Combine(appDir, "bin", "fletch", FletchBinaryName),
            Combine(appDir, "bin", FletchBinaryName),
            Combine(appDir, "resources", "bin", "fletch", FletchBinaryName),
            ProtectedServiceFletchPath,
        ];
        return cands.FirstOrDefault(static c => c != null && File.Exists(c) && !Reparse(c));
    }

    private static readonly HashSet<string> AllowedExactStagedServiceFiles = new(ScIc) {
        "DartTunHelper.exe", "DartTunHelper.dll", "DartTunHelper.deps.json", "DartTunHelper.runtimeconfig.json",
        "Dart.exe", "Dart.dll", "Dart.Core.dll", "Dart.deps.json", "Dart.runtimeconfig.json",
        "WinRT.Runtime.dll", "CoreMessagingXP.dll", "dcompi.dll", "dwmcorei.dll", "marshal.dll", "MRM.dll",
        "PushNotificationsLongRunningTask.ProxyStub.dll", "Velopack.dll", "NuGet.Versioning.dll",
        "YamlDotNet.dll", "Net.Codecrete.QrCodeGenerator.dll", "ZXing.Net.dll",
        "System.Security.AccessControl.dll", "System.Security.Principal.Windows.dll",
        "Microsoft.Win32.Registry.dll",
    };

    internal static bool ShouldCopyCompanionRuntimeFiles(string srcHelperExe) {
        if (Blank(srcHelperExe)) return false;
        var full = Full(srcHelperExe);
        var dir = GetDirectoryName(full);
        var stem = GetFileNameWithoutExtension(full);
        return HasText(dir) && HasText(stem) && File.Exists(Combine(dir, stem + ".runtimeconfig.json"));
    }

    internal static bool IsAllowedStagedServiceFile(string? fileName) {
        if (Blank(fileName)) return false;
        var n = GetFileName(fileName.Trim());
        if (!Eq(n, fileName.Trim())) return false;
        if (AllowedExactStagedServiceFiles.Contains(n)) return true;
        if (!n.EndsWith(".dll", IC)) return false;
        return n.StartsWith("Microsoft.WindowsAppRuntime", IC)
            || n.StartsWith("Microsoft.UI.", IC)
            || n.StartsWith("Microsoft.Windows.", IC)
            || n.StartsWith("Microsoft.Graphics.", IC)
            || n.StartsWith("Microsoft.DirectManipulation", IC)
            || n.StartsWith("Microsoft.InputStateManager", IC)
            || n.StartsWith("Microsoft.Internal.", IC)
            || n.StartsWith("vcruntime140", IC)
            || n.StartsWith("msvcp140", IC)
            || n.StartsWith("concrt140", IC)
            || n.StartsWith("ucrtbase", IC);
    }

    internal static async Task<(string? Text, string? Error)> ReadValidatedRegularFileTextAsync(
        string path, long maxBytes, CancellationToken ct, Action<Action>? runAsClient = null) {
        var (opened, sfh, len, openErr) = RunWithImpersonation(runAsClient, () => {
            var ok = Win32Native.TryOpenRegularFileNoReparse(path, out var h, out _, out var l, out _, out var err);
            return (ok, h, l, err);
        });
        if (!opened || sfh == null)
            return (null, openErr);
        using (sfh) {
            if (len <= 0 || len > maxBytes) return (null, "Core config.yaml is empty or exceeds size limit.");
            using var fs = new FileStream(sfh, FileAccess.Read, 4096, isAsync: false);
            using var sr = new StreamReader(fs, Utf8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
            var text = await CA(sr.ReadToEndAsync(ct));
            return (text, null);
        }
    }

    internal static bool CopyRegularFileNoReparseAtomic(
        string src, string dst, bool preserveMtime = false, bool skipIfSameSizeAndMtime = false,
        long maxBytes = 256L * 1024 * 1024, Action<Action>? runAsClient = null) {
        if (Reparse(dst)) return false;
        var (opened, sfh, len, mtimeUtc) = RunWithImpersonation(runAsClient, () => {
            var ok = Win32Native.TryOpenRegularFileNoReparse(src, out var h, out _, out var l, out var mt, out _);
            return (ok, h, l, mt);
        });
        if (!opened || sfh == null)
            return false;
        using (sfh) {
            if (len < 0 || len > maxBytes) return false;
            if (skipIfSameSizeAndMtime && File.Exists(dst)
                && new FileInfo(dst) is var di
                && di.Length == len
                && Math.Abs((di.LastWriteTimeUtc - mtimeUtc).TotalSeconds) < 1.0)
                return true;
            var tmp = Fu.UniqueSibling(dst, "sync");
            try {
                using (var srcStream = new FileStream(sfh, FileAccess.Read, 65536, isAsync: false))
                using (var dstStream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536)) {
                    srcStream.CopyTo(dstStream, 65536);
                    dstStream.Flush(true);
                }
                if (preserveMtime) File.SetLastWriteTimeUtc(tmp, mtimeUtc);
                Fu.ReplaceFile(tmp, dst);
                return true;
            } finally {
                Fu.TryDelete(tmp);
            }
        }
    }

    private static void EnsureSafeDir(string dir, string label) {
        if (Directory.Exists(dir) && Reparse(dir))
            throw new InvalidOperationException($"{label} cannot be a symlink or junction.");
        Directory.CreateDirectory(dir);
    }

    private static void ApplyProtectedDirectoryAcl(string dir) =>
        new DirectoryInfo(dir).SetAccessControl(BuildProtectedDirectorySecurity());

    private static void ApplyProtectedWorkDirectoryAcl(string dir) =>
        new DirectoryInfo(dir).SetAccessControl(BuildProtectedWorkDirectorySecurity());

    private static void StageProtectedServiceBinaries(string srcHelperExe, string srcFletchExe) {
        var srcDir = GetDirectoryName(Full(srcHelperExe)) ?? throw new InvalidOperationException("Cannot resolve Dart TUN helper directory.");
        if (!Fu.IsValidPeExecutable(srcFletchExe, 512 * 1024))
            throw new InvalidOperationException("Source fletch.exe failed PE integrity validation.");
        var expectedFletchSha = Fu.Sha256File(srcFletchExe);
        var dst = ProtectedServiceDirectory;
        EnsureSafeDir(dst, "Protected service directory");
        ApplyProtectedDirectoryAcl(dst);
        var fullDst = FullTrim(dst);
        var fullFletch = Full(ProtectedServiceFletchPath);
        var keepFletch = EqIc(Full(srcFletchExe), fullFletch);
        if (!EqIc(FullTrim(srcDir), fullDst)) {
            foreach (var f in Directory.EnumerateFiles(dst)) {
                if (!keepFletch || !EqIc(Full(f), fullFletch)) Try(() => File.Delete(f));
            }
            if (ShouldCopyCompanionRuntimeFiles(srcHelperExe)) {
                var srcExeName = GetFileName(srcHelperExe);
                foreach (var f in Directory.EnumerateFiles(srcDir)) {
                    var name = GetFileName(f);
                    if (!IsAllowedStagedServiceFile(name) || EqIc(name, srcExeName) || EqIc(name, "Dart.exe") || EqIc(name, HelperBinaryName)) continue;
                    CopyRegularFileNoReparseAtomic(f, Combine(dst, name));
                }
            }
            if (!CopyRegularFileNoReparseAtomic(srcHelperExe, ProtectedServiceExePath))
                throw new InvalidOperationException($"Failed to stage {HelperBinaryName} safely into protected service directory.");
        }
        if (!keepFletch && File.Exists(srcFletchExe)) {
            if (!CopyRegularFileNoReparseAtomic(srcFletchExe, ProtectedServiceFletchPath))
                throw new InvalidOperationException("Failed to stage fletch.exe safely into protected service directory.");
            if (!EqIc(Fu.Sha256File(ProtectedServiceFletchPath), expectedFletchSha))
                throw new InvalidOperationException("Staged fletch.exe SHA-256 verification mismatch.");
        }
        var workDir = ProtectedServiceWorkDirectory;
        EnsureSafeDir(workDir, "Protected service workdir");
        ReadOnlySpan<string> retiredGeoFiles = ["geoip.dat", "geosite.dat", "country.mmdb", "ASN.mmdb", "ASN.mmdb.stage"];
        foreach (var ret in retiredGeoFiles) Fu.TryDelete(Combine(workDir, ret));
        ApplyProtectedDirectoryAcl(fullDst);
        ApplyProtectedWorkDirectoryAcl(workDir);
    }

    internal static DirectorySecurity BuildProtectedDirectorySecurity() =>
        BuildDirectorySecurity(allowUsersReadExecute: true);

    // workdir contains config.yaml (controller secret + proxy credentials) and runtime cache;
    // deny BuiltinUsers read access by granting ONLY LocalSystem and Administrators.
    internal static DirectorySecurity BuildProtectedWorkDirectorySecurity() =>
        BuildDirectorySecurity(allowUsersReadExecute: false);

    private static DirectorySecurity BuildDirectorySecurity(bool allowUsersReadExecute) {
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(true, false);
        const InheritanceFlags inh = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        void Allow(Wks sid, FileSystemRights rights) =>
            sec.AddAccessRule(new(new Sid(sid, null), rights, inh, PropagationFlags.None, AccessControlType.Allow));
        Allow(Wks.LocalSystemSid, FileSystemRights.FullControl);
        Allow(Wks.BuiltinAdministratorsSid, FileSystemRights.FullControl);
        if (allowUsersReadExecute) Allow(Wks.BuiltinUsersSid, FileSystemRights.ReadAndExecute);
        return sec;
    }

    public static bool IsServiceInstalledOrStaged() {
        if (Directory.Exists(ProtectedServiceDirectory)) return true;
        if (!TryOpenSvc(SC_MGR_CONN, SVC_QST, out var scm, out var svc, out _)) return false;
        svc.Dispose();
        scm.Dispose();
        return true;
    }

    public static void UninstallService() {
        using (var scm = new ScHandle(OpenSCManagerW(null, null, SC_MGR_CONN))) {
            if (scm.Ok) RemoveExistingService(scm.V);
        }
        Try(static () => {
            if (Directory.Exists(ProtectedServiceDirectory) && !Reparse(ProtectedServiceDirectory))
                Directory.Delete(ProtectedServiceDirectory, true);
        });
    }

    private static void RemoveExistingService(nint scm) {
        using (var ex = new ScHandle(OpenServiceW(scm, ServiceName, SVC_QST | SVC_STOP | DELETE))) {
            if (!ex.Ok) {
                var err = LastErr();
                if (err == ERR_NO_SVC) return;
                if (err == ERR_MARK_DEL) {
                    WaitForServiceDeleted(scm, 8000);
                    return;
                }
                throw Win32Err("Failed to open existing DartTunService.", err);
            }
            if (QueryServiceStatus(ex.V, out var st) && st.dwCurrentState != ST_STOPPED) {
                if (!ControlService(ex.V, 0x1, out _) && LastErr() != ERR_NOT_ACT) Thread.Sleep(200);
                WaitForServiceState(ex.V, ST_STOPPED, 10_000, out _);
            }
            if (!DeleteService(ex.V) && LastErr() is var de && de != ERR_MARK_DEL && de != ERR_NO_SVC)
                throw Win32Err("Failed to delete existing DartTunService.", de);
        }
        WaitForServiceDeleted(scm, 8000);
    }

    private static unsafe bool TryQueryServiceConfig(nint svc, out string binPath, out string acct) {
        binPath = "";
        acct = "";
        QueryServiceConfigW(svc, 0, 0, out var needed);
        if (needed == 0 || LastErr() != ERR_INSUFF) return false;
        var buf = Marshal.AllocHGlobal((int)needed);
        try {
            if (!QueryServiceConfigW(svc, buf, needed, out _)) return false;
            var cfg = Unsafe.ReadUnaligned<QUERY_SERVICE_CONFIGW>((void*)buf);
            static string Uni(nint p) => p != 0 ? Marshal.PtrToStringUni(p) ?? "" : "";
            binPath = Uni(cfg.lpBinaryPathName);
            acct = Uni(cfg.lpServiceStartName);
            return true;
        } finally {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static unsafe int RunAsWindowsService(string ownerSid) {
        try {
            _serviceOwnerSid = new Sid(ownerSid.Trim()).Value;
        } catch {
            return 2;
        }
        var namePtr = Marshal.StringToHGlobalUni(ServiceName);
        try {
            SERVICE_TABLE_ENTRYW* tbl = stackalloc SERVICE_TABLE_ENTRYW[2];
            tbl[0] = new() {
                lpServiceName = namePtr,
                lpServiceProc = (nint)(delegate* unmanaged[Stdcall]<uint, nint, void>)&ServiceMainNative,
            };
            tbl[1] = default;
            return StartServiceCtrlDispatcherW((nint)tbl) ? 0 : LastErr();
        } finally {
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private static void ReportServiceStatus(uint state, uint exit = 0, uint cp = 0, uint hint = 0) {
        var h = Volatile.Read(ref _serviceStatusHandle);
        if (h == 0) return;
        var st = new SERVICE_STATUS {
            dwServiceType = SVC_OWN,
            dwCurrentState = state,
            dwControlsAccepted = state == ST_RUNNING ? 0x5u : 0u,
            dwWin32ExitCode = exit,
            dwCheckPoint = cp,
            dwWaitHint = hint,
        };
        SetServiceStatus(h, ref st);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void ServiceMainNative(uint _, nint __) => ServiceMain();

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ServiceHandlerExNative(uint ctrl, uint _, nint __, nint ___) {
        if (ctrl is not (0x1 or 0x5)) return ctrl == 0x4 ? 0u : 120u;
        ReportServiceStatus(ST_STOP_P, 0, 1, 5000);
        Try(static () => Volatile.Read(ref _serviceStopCts)?.Cancel());
        return 0;
    }

    private static unsafe void ServiceMain() {
        using var stopCts = new CancellationTokenSource();
        Volatile.Write(ref _serviceStopCts, stopCts);
        var h = RegisterServiceCtrlHandlerExW(ServiceName, &ServiceHandlerExNative, 0);
        if (h == 0) {
            Volatile.Write(ref _serviceStopCts, null);
            return;
        }
        Volatile.Write(ref _serviceStatusHandle, h);
        ReportServiceStatus(ST_START_P, 0, 1, 5000);
        uint exit = 0;
        var rep = false;
        Action onBound = () => {
            if (!rep && (rep = true)) ReportServiceStatus(ST_RUNNING);
        };
        try {
            RunServicePipeLoopAsync(_serviceOwnerSid, stopCts.Token, onBound).GetAwaiter().GetResult();
        } catch {
            exit = 1;
        } finally {
            ReportServiceStatus(ST_STOPPED, exit);
            Volatile.Write(ref _serviceStopCts, null);
            Volatile.Write(ref _serviceStatusHandle, 0);
        }
    }

    private static async Task<(bool Quit, bool Auth)> RunPipeSessionAsync(
        string pipeName, string? ownerSid, int connectSec, int watchPid, string? authTok, string? verifySid,
        ManagedCoreSlot slot, string? pinnedCore, CancellationToken stopCt, Action? onBound = null) {
        using var srv = CreateRestrictedPipeServer(pipeName, ownerSid);
        onBound?.Invoke();
        using var sessCts = CancellationTokenSource.CreateLinkedTokenSource(stopCt);
        void Watch(int p) {
            if (p <= 0) return;
            _ = Task.Run(async () => {
                try {
                    using var pr = Process.GetProcessById(p);
                    await pr.WaitForExitAsync(sessCts.Token);
                } catch {
                } finally {
                    Try(sessCts.Cancel);
                }
            });
        }
        if (watchPid > 0) Watch(watchPid);
        using (var c = TimeoutCts(connectSec * 1000, sessCts.Token))
            await CA(srv.WaitForConnectionAsync(c.Token));
        if (watchPid <= 0) {
            var pid = 0u;
            Try(() => Win32Native.GetNamedPipeClientProcessId(srv.SafePipeHandle, out pid));
            Watch((int)pid);
        }
        var res = await CA(ServeConnectedClientAsync(
            srv, authTok, verifySid, slot.Job, slot.Gate,
            slot.Get, slot.Set, slot.StopAsync, sessCts.Token, pinnedCore,
            cidrs => slot.SetBypassRoutes(TunAdapterService.ApplyBypassRoutes(cidrs))));
        Try(sessCts.Cancel);
        await CA(slot.StopAsync());
        Try(() => { if (srv.IsConnected) srv.Disconnect(); });
        return res;
    }

    private static async Task RunServicePipeLoopAsync(string ownerSid, CancellationToken stopCt, Action? onBound = null) {
        var pipeName = BuildServicePipeName(ownerSid);
        await using var slot = new ManagedCoreSlot();
        var servedAny = false;
        var bindFailures = 0;
        while (!stopCt.IsCancellationRequested) {
            try {
                var (quit, auth) = await CA(RunPipeSessionAsync(
                    pipeName, ownerSid, servedAny ? 4 : 20, 0, null, ownerSid, slot,
                    ProtectedServiceFletchPath, stopCt, onBound));
                bindFailures = 0;
                onBound = null;
                if (auth) servedAny = true;
                if (quit) break;
            } catch (OperationCanceledException) {
                break;
            } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) {
                if (++bindFailures >= 12) break;
                await CA(TryAsync(() => Task.Delay(Math.Min(2000, 250 * bindFailures), stopCt)));
            }
        }
        ReportServiceStatus(ST_STOP_P, 0, 1, 5000);
    }

    private static int RunStandaloneHelper(string[] args) {
        _ = int.TryParse(ReadArg(args, "--parent-pid"), out var pid);
        var pipe = ReadArg(args, "--pipe");
        var authFile = ReadArg(args, "--auth-file");
        var sid = ReadArg(args, "--user-sid");
        if (pid <= 0 || Blank(pipe) || Blank(authFile)) return 2;
        string tok;
        try {
            tok = File.ReadAllText(authFile, Utf8).Trim();
        } catch {
            return 3;
        } finally {
            Fu.TryDelete(authFile);
        }
        if (tok.Length < 32) return 4;
        return Try(() => Task.Run(async () => {
            await using var slot = new ManagedCoreSlot();
            await RunPipeSessionAsync(pipe, sid, 20, pid, tok, null, slot, null, default);
            return 0;
        }).GetAwaiter().GetResult(), 1);
    }

    internal static PipeSecurity BuildRestrictedPipeSecurity(string? ownerSidStr) =>
        Win32Native.BuildOwnerRestrictedPipeSecurity(ownerSidStr);

    private static NamedPipeServerStream CreateRestrictedPipeServer(string pipeName, string? ownerSidStr) =>
        NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 8192, 65536, BuildRestrictedPipeSecurity(ownerSidStr));

    internal static void SyncGeoDataFiles(string srcDir, string dstDir, Action<Action>? runAsClient = null) {
        if (Blank(srcDir) || IsRestrictedClientDataPath(srcDir)) return;
        if (!RunWithImpersonation(runAsClient, () => Directory.Exists(srcDir) && !Reparse(srcDir))) return;
        Directory.CreateDirectory(dstDir);
        foreach (var fn in AllowedGeoDataSyncFiles) {
            var src = Combine(srcDir, fn);
            var dst = Combine(dstDir, fn);
            if (Reparse(dst)) continue;
            if (!RunWithImpersonation(runAsClient, () => File.Exists(src))) continue;
            Try(() => CopyRegularFileNoReparseAtomic(
                src, dst, preserveMtime: true, skipIfSameSizeAndMtime: true, runAsClient: runAsClient));
        }
    }

    internal static void SyncProtectedWorkDirectory(
        string pinnedCorePath, TunHelperStartRequest req, string yamlContent, IReadOnlyList<string> localProviderFiles,
        out string execWorkDir, out string execConfigPath, Action<Action>? runAsClient = null) {
        var pinnedDir = GetDirectoryName(Full(pinnedCorePath))
            ?? throw new InvalidOperationException("Cannot resolve service dir.");
        execWorkDir = Combine(pinnedDir, "workdir");
        EnsureSafeDir(execWorkDir, "Protected service workdir");
        if (EqIc(FullTrim(pinnedDir), FullTrim(ProtectedServiceDirectory))) ApplyProtectedWorkDirectoryAcl(execWorkDir);
        execConfigPath = Combine(execWorkDir, "config.yaml");
        Fu.WriteTextAtomic(execConfigPath, yamlContent);
        SyncGeoDataFiles(req.CoreDataDirectory, execWorkDir, runAsClient);
        var srcRoot = FullTrim(req.CoreDataDirectory) + "\\";
        var dstRoot = FullTrim(execWorkDir) + "\\";
        foreach (var rel in localProviderFiles) {
            var safe = rel.Replace('/', DirectorySeparatorChar);
            var sp = Full(Combine(req.CoreDataDirectory, safe));
            var dp = Full(Combine(execWorkDir, safe));
            if (!sp.StartsWith(srcRoot, IC) || !dp.StartsWith(dstRoot, IC) || Reparse(dp))
                continue;
            if (!RunWithImpersonation(runAsClient, () => File.Exists(sp)))
                continue;
            if (GetDirectoryName(dp) is { Length: > 0 } p) {
                if (Directory.Exists(p) && Reparse(p)) continue;
                Directory.CreateDirectory(p);
            }
            CopyRegularFileNoReparseAtomic(
                sp, dp, preserveMtime: false, skipIfSameSizeAndMtime: false, maxBytes: 64L * 1024 * 1024, runAsClient: runAsClient);
        }
    }

    internal static async Task<(bool ExplicitQuit, bool Authorized)> ServeConnectedClientAsync(
        NamedPipeServerStream server, string? expectedAuthToken, string? verifyOwnerSid, nint jobHandle, Lock procGate,
        Func<Process?> getActiveCore, Action<Process?> setActiveCore, Func<Task> stopCoreAsync, CancellationToken ct,
        string? pinnedCorePath = null, Action<IReadOnlyList<string>>? applyBypassRoutes = null) {
        var writeGate = new SemaphoreSlim(1, 1);
        var closed = false;
        using var reader = new StreamReader(server, Utf8NoBom, false, 4096, true);
        using var writer = new StreamWriter(server, Utf8NoBom, 4096, true) { AutoFlush = true };

        async Task Send(string line) {
            if (Volatile.Read(ref closed)) return;
            try {
                await CA(writeGate.WaitAsync(ct));
            } catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException) {
                return;
            }
            try {
                if (!Volatile.Read(ref closed) && server.IsConnected)
                    await CA(writer.WriteLineAsync(line.AsMemory(), ct));
            } catch {
            } finally {
                Try(() => writeGate.Release());
            }
        }

        void ForwardLog(string? raw) {
            if (string.IsNullOrEmpty(raw) || Volatile.Read(ref closed)) return;
            var b64 = Convert.ToBase64String(Utf8.GetBytes(raw));
            var locked = false;
            try {
                writeGate.Wait(ct);
                locked = true;
                if (!Volatile.Read(ref closed) && server.IsConnected) {
                    writer.Write("LOG ");
                    writer.WriteLine(b64);
                }
            } catch {
            } finally {
                if (locked) Try(() => writeGate.Release());
            }
        }

        static string ErrLine(Exception ex) => "ERR " + ex.Message.Replace('\r', ' ').Replace('\n', ' ');

        Action<Action> runAsClient = action => RunAsImpersonatedPipeClient(server, action);

        try {
            if (!string.IsNullOrEmpty(expectedAuthToken)) {
                var authLine = await CA(reader.ReadLineAsync(ct));
                var authB = authLine?.StartsWith("AUTH ", Ord) == true ? Utf8.GetBytes(authLine[5..].Trim()) : [];
                if (authB.Length == 0 || !CryptographicOperations.FixedTimeEquals(authB, Utf8.GetBytes(expectedAuthToken))) {
                    await CA(Send("ERR Unauthorized"));
                    return (false, false);
                }
                await CA(Send("OK"));
            }
            var peerOk = string.IsNullOrEmpty(verifyOwnerSid);
            var quit = false;
            while (!ct.IsCancellationRequested && server.IsConnected) {
                if (await CA(TryAsync(async () => await CA(reader.ReadLineAsync(ct)))) is not { } cmd) break;
                if (!peerOk) {
                    peerOk = Win32Native.VerifyNamedPipeClientOwnerOrAdmin(server, verifyOwnerSid);
                    if (!peerOk) {
                        await CA(Send("ERR Unauthorized"));
                        return (false, false);
                    }
                }
                if (cmd == "PING") {
                    await CA(Send("PONG"));
                } else if (cmd == "STOP") {
                    await CA(stopCoreAsync());
                    await CA(Send("STOPPED"));
                    TrimServiceWorkingSet();
                } else if (cmd == "QUIT") {
                    quit = true;
                    await CA(stopCoreAsync());
                    await CA(Send("BYE"));
                    break;
                } else if (cmd.StartsWith("SYNC_GEODATA ", Ord)) {
                    try {
                        var dir = Utf8.GetString(Convert.FromBase64String(cmd[13..].Trim())).Trim();
                        if (!IsLocalDrivePath(dir)
                            || IsRestrictedClientDataPath(dir)
                            || !RunWithImpersonation(runAsClient, () => Directory.Exists(dir) && !Reparse(dir))) {
                            await CA(Send("ERR Invalid GeoData source directory."));
                            continue;
                        }
                        if (HasText(pinnedCorePath)
                            && Combine(GetDirectoryName(Full(pinnedCorePath))!, "workdir") is var wd
                            && !Reparse(wd))
                            SyncGeoDataFiles(dir, wd, runAsClient);
                        await CA(Send("OK"));
                    } catch (Exception ex) {
                        await CA(Send(ErrLine(ex)));
                    }
                } else if (cmd.StartsWith("SYNC_CONFIG ", Ord)) {
                    try {
                        var (req, yaml, localFiles, err) = await CA(
                            LoadValidatedConfigFromBase64Async(cmd[12..].Trim(), pinnedCorePath, runAsClient, ct));
                        if (err != null) {
                            await CA(Send("ERR " + err));
                            continue;
                        }
                        ResolveAndSyncExecutionPaths(req!, pinnedCorePath, yaml!, localFiles!, runAsClient, out _, out _);
                        await CA(Send("OK"));
                    } catch (Exception ex) {
                        await CA(Send(ErrLine(ex)));
                    }
                } else if (cmd.StartsWith("RELOAD ", Ord)) {
                    try {
                        if (await CA(TryReloadCoreAsync(
                            cmd[7..].Trim(), pinnedCorePath, procGate, getActiveCore, applyBypassRoutes, runAsClient, ct)) is { } err)
                            await CA(Send("ERR " + err));
                        else
                            await CA(Send("OK"));
                    } catch (Exception ex) {
                        await CA(Send(ErrLine(ex)));
                    }
                } else if (cmd.StartsWith("START ", Ord)) {
                    try {
                        if (await CA(TryStartCoreAsync(
                            cmd[6..].Trim(), pinnedCorePath, jobHandle, procGate,
                            getActiveCore, setActiveCore, stopCoreAsync, Send, ForwardLog, applyBypassRoutes, runAsClient, ct)) is { } err)
                            await CA(Send("ERR " + err));
                    } catch (Exception ex) {
                        await CA(Send(ErrLine(ex)));
                    }
                }
            }
            return (quit, peerOk);
        } finally {
            Volatile.Write(ref closed, true);
            await CA(TryAsync(stopCoreAsync));
            Try(writeGate.Dispose);
        }
    }

    private static async Task<(TunHelperStartRequest? Req, string? Yaml, List<string>? LocalFiles, string? Error)>
        LoadValidatedConfigFromBase64Async(
            string b64, string? pinnedCorePath, Action<Action>? runAsClient, CancellationToken ct) {
        var req = JsonSerializer.Deserialize(Convert.FromBase64String(b64), Jc.Default.TunHelperStartRequest);
        if (!ValidateStartRequest(req, pinnedCorePath, runAsClient, out var err) || req == null)
            return (null, null, null, err);
        var (yaml, readErr) = await CA(ReadValidatedRegularFileTextAsync(req.ConfigYamlPath, 64L * 1024 * 1024, ct, runAsClient));
        if (readErr != null || yaml == null) return (null, null, null, readErr ?? "Core config.yaml not found or invalid.");
        return ValidateSafeServiceConfigYaml(yaml, out var localFiles, out var cfgErr)
            ? (req, yaml, localFiles, null)
            : (null, null, null, cfgErr);
    }

    private static void ResolveAndSyncExecutionPaths(
        TunHelperStartRequest req, string? pinnedCorePath, string yaml, IReadOnlyList<string> localFiles,
        Action<Action>? runAsClient, out string workDir, out string cfgPath) {
        if (HasText(pinnedCorePath))
            SyncProtectedWorkDirectory(pinnedCorePath, req, yaml, localFiles, out workDir, out cfgPath, runAsClient);
        else
            (workDir, cfgPath) = (Full(req.CoreDataDirectory), Full(req.ConfigYamlPath));
    }

    private static async Task<string?> TryReloadCoreAsync(
        string b64, string? pinnedCorePath, Lock procGate, Func<Process?> getCore,
        Action<IReadOnlyList<string>>? applyBypassRoutes, Action<Action>? runAsClient, CancellationToken ct) {
        var (req, yaml, localFiles, cfgErr) = await CA(LoadValidatedConfigFromBase64Async(b64, pinnedCorePath, runAsClient, ct));
        if (cfgErr != null || req == null) return cfgErr ?? "Invalid reload request.";
        ResolveAndSyncExecutionPaths(req, pinnedCorePath, yaml!, localFiles!, runAsClient, out _, out _);
        Process? proc;
        lock (procGate) proc = getCore();
        if (proc == null || proc.HasExited || !proc.StartInfo.RedirectStandardInput)
            return "Core process is not running.";
        await CA(proc.StandardInput.WriteLineAsync("RELOAD".AsMemory(), ct));
        await CA(proc.StandardInput.FlushAsync(ct));
        if (req.EnableTun) Try(() => applyBypassRoutes?.Invoke(req.BypassCidrs));
        return null;
    }

    private static async Task<string?> TryStartCoreAsync(
        string b64, string? pinnedCorePath, nint jobHandle, Lock procGate, Func<Process?> getCore, Action<Process?> setCore,
        Func<Task> stopCoreAsync, Func<string, Task> sendLine, Action<string?> forwardLog,
        Action<IReadOnlyList<string>>? applyBypassRoutes, Action<Action>? runAsClient, CancellationToken ct) {
        var (req, yaml, localFiles, cfgErr) = await CA(LoadValidatedConfigFromBase64Async(b64, pinnedCorePath, runAsClient, ct));
        if (cfgErr != null || req == null) return cfgErr ?? "Invalid start parameters.";
        await CA(stopCoreAsync());
        ResolveAndSyncExecutionPaths(req, pinnedCorePath, yaml!, localFiles!, runAsClient, out var workDir, out var cfgPath);
        var startedSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proc = CoreManager.SpawnCoreProcess(
            ResolveEffectiveCoreBinaryPath(req, pinnedCorePath), cfgPath, workDir, workDir,
            jobHandle, forwardLog, (p, code) => {
                var cur = false;
                lock (procGate) {
                    if (ReferenceEquals(getCore(), p)) {
                        setCore(null);
                        cur = true;
                    }
                }
                if (!cur) return;
                Try(p.Dispose);
                _ = Task.Run(async () => {
                    try { await startedSent.Task; } catch { }
                    await sendLine($"EXITED {code}");
                });
            }, disableHttpReload: HasText(pinnedCorePath));
        if (proc == null) return "Failed to spawn core process.";
        var immExit = false;
        var immCode = 0;
        var pid = 0;
        lock (procGate) {
            if (proc.HasExited) {
                immExit = true;
                Try(() => immCode = proc.ExitCode);
            } else {
                pid = proc.Id;
                setCore(proc);
            }
        }
        if (immExit) {
            Try(proc.Dispose);
            return $"Core exited immediately (code {immCode}).";
        }
        if (req.EnableTun && req.BypassCidrs.Count > 0) Try(() => applyBypassRoutes?.Invoke(req.BypassCidrs));
        await CA(sendLine($"STARTED {pid}"));
        startedSent.TrySetResult();
        TrimServiceWorkingSet();
        return null;
    }

    private static void TrimServiceWorkingSet() => _ = Task.Run(() => Try(static () => {
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        Win32Native.SetProcessWorkingSetSize(Win32Native.GetCurrentProcess(), -1, -1);
    }));

    internal static async Task TerminateCoreProcessGracefullyAsync(Process? proc) {
        if (proc == null) return;
        async Task Wait(int ms) {
            using var c = TimeoutCts(ms);
            await CA(TryAsync(() => proc.WaitForExitAsync(c.Token)));
        }
        try {
            if (!proc.HasExited && proc.StartInfo.RedirectStandardInput) {
                await CA(TryAsync(async () => {
                    await CA(proc.StandardInput.WriteLineAsync("QUIT"));
                    await CA(proc.StandardInput.FlushAsync());
                }));
                Try(proc.StandardInput.Close);
                await CA(Wait(2000));
            }
            if (!proc.HasExited) {
                proc.Kill();
                await CA(Wait(4000));
            }
        } catch {
        } finally {
            Try(proc.Dispose);
        }
    }
}
