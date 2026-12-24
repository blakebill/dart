using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Storage;
using Microsoft.Win32;
using static System.IO.Path;
using static Dart.Core.Models.Rt;

namespace Dart.Core.SystemIntegration;

public static class CliEnvironmentService {
    private const string EnvSubKey = "Environment";

    public static string ResolveDefaultStableBinDirectory() =>
        Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dart", "bin");

    public static string ResolveStableCliExePath(string? overrideBinDir = null) =>
        Combine(overrideBinDir ?? ResolveDefaultStableBinDirectory(), ControlConstants.CliBinaryName);

    public static string? ResolveSourceCliExePath(string? baseDir = null) {
        var root = Blank(baseDir) ? AppContext.BaseDirectory : baseDir.Trim();
        var direct = Combine(root, ControlConstants.CliBinaryName);
        if (File.Exists(direct) && !FileUtils.HasReparsePointInPath(direct)) return GetFullPath(direct);
        var isArm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var (priArch, secArch) = isArm ? ("ARM64", "x64") : ("x64", "ARM64");
        var (priRid, secRid) = isArm ? ("win-arm64", "win-x64") : ("win-x64", "win-arm64");
        var dir = new DirectoryInfo(root);
        for (var i = 0; i < 10 && dir != null; i++, dir = dir.Parent) {
            if (!File.Exists(Combine(dir.FullName, "Dart.sln"))) continue;
            var cliBin = Combine(dir.FullName, "src", "Dart.Cli", "bin");
            string[] devCands = [
                Combine(cliBin, priArch, "Release", "net11.0", priRid, ControlConstants.CliBinaryName),
                Combine(cliBin, priArch, "Release", "net11.0", ControlConstants.CliBinaryName),
                Combine(cliBin, "Release", "net11.0", priRid, ControlConstants.CliBinaryName),
                Combine(cliBin, "Release", "net11.0", ControlConstants.CliBinaryName),
                Combine(cliBin, priArch, "Debug", "net11.0", priRid, ControlConstants.CliBinaryName),
                Combine(cliBin, priArch, "Debug", "net11.0", ControlConstants.CliBinaryName),
                Combine(cliBin, "Debug", "net11.0", priRid, ControlConstants.CliBinaryName),
                Combine(cliBin, "Debug", "net11.0", ControlConstants.CliBinaryName),
                Combine(cliBin, secArch, "Release", "net11.0", secRid, ControlConstants.CliBinaryName),
                Combine(cliBin, secArch, "Release", "net11.0", ControlConstants.CliBinaryName),
                Combine(cliBin, secArch, "Debug", "net11.0", secRid, ControlConstants.CliBinaryName),
                Combine(cliBin, secArch, "Debug", "net11.0", ControlConstants.CliBinaryName),
                Combine(dir.FullName, "publish", "cli", ControlConstants.CliBinaryName),
            ];
            foreach (var c in devCands)
                if (File.Exists(c) && !FileUtils.HasReparsePointInPath(c)) return GetFullPath(c);
            break;
        }
        return null;
    }

    public static bool TryPromotePendingCliBinary(string? targetBinDir = null) {
        var binDir = targetBinDir ?? ResolveDefaultStableBinDirectory();
        var dst = ResolveStableCliExePath(binDir);
        var pending = dst + ".new";
        if (!File.Exists(pending) || FileUtils.HasReparsePointInPath(binDir) || FileUtils.HasReparsePointInPath(pending))
            return false;
        return Try(() => { File.Move(pending, dst, overwrite: true); return true; }, false);
    }

    public static (bool Ok, string TargetPath, bool StagedPending, string? Error) SyncCliBinaryToStablePath(
        string? sourceExePath = null, string? targetBinDir = null) {
        var binDir = targetBinDir ?? ResolveDefaultStableBinDirectory();
        var dst = ResolveStableCliExePath(binDir);
        TryPromotePendingCliBinary(binDir);
        var src = HasText(sourceExePath) ? sourceExePath : ResolveSourceCliExePath();
        if (Blank(src) || !File.Exists(src))
            return (File.Exists(dst), dst, false, File.Exists(dst) ? null : "Bundled dartctl.exe was not found.");
        if (FileUtils.HasReparsePointInPath(src))
            return (false, dst, false, "Source dartctl.exe cannot reside behind a symlink or reparse point.");
        try {
            Directory.CreateDirectory(binDir);
            if (FileUtils.HasReparsePointInPath(binDir) || (File.Exists(dst) && FileUtils.HasReparsePointInPath(dst)))
                return (false, dst, false, "Target CLI bin directory contains a symlink or reparse point.");
            var srcFull = GetFullPath(src);
            var dstFull = GetFullPath(dst);
            if (EqIc(srcFull, dstFull)) return (true, dstFull, false, null);
            if (File.Exists(dstFull)) {
                var (sLen, dLen) = (new FileInfo(srcFull).Length, new FileInfo(dstFull).Length);
                if (sLen == dLen && EqIc(FileUtils.Sha256File(srcFull), FileUtils.Sha256File(dstFull))) {
                    FileUtils.TryDelete(dstFull + ".new");
                    return (true, dstFull, false, null);
                }
            }
            var tmp = FileUtils.UniqueSibling(dstFull);
            try {
                File.Copy(srcFull, tmp, overwrite: true);
                try {
                    File.Move(tmp, dstFull, overwrite: true);
                    FileUtils.TryDelete(dstFull + ".new");
                    return (true, dstFull, false, null);
                } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                    var pending = dstFull + ".new";
                    Try(() => File.Move(tmp, pending, overwrite: true));
                    return (File.Exists(dstFull), dstFull, true, null);
                }
            } finally {
                FileUtils.TryDelete(tmp);
            }
        } catch (Exception ex) {
            return (File.Exists(dst), dst, false, ex.Message);
        }
    }

    private static string NormPathSeg(string s) => s.Trim().Trim('"').Trim().TrimEnd('\\');

    public static bool IsDirectoryInPathString(string? rawPathValue, string targetDir) {
        if (Blank(rawPathValue) || Blank(targetDir)) return false;
        var normTarget = NormPathSeg(targetDir);
        if (normTarget.Length == 0) return false;
        foreach (var part in rawPathValue.Split(';', StringSplitOptions.RemoveEmptyEntries))
            if (EqIc(NormPathSeg(part), normTarget)) return true;
        return false;
    }

    public static string UpdatePathString(string? rawPathValue, string targetDir, bool enable, out bool changed) {
        changed = false;
        var normTarget = NormPathSeg(targetDir);
        if (normTarget.Length == 0) return rawPathValue ?? "";
        var parts = string.IsNullOrEmpty(rawPathValue)
            ? [] : rawPathValue.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(static p => p.Trim()).Where(HasText).ToList();
        var existsIdx = parts.FindIndex(p => EqIc(NormPathSeg(p), normTarget));
        if (enable) {
            if (existsIdx >= 0) return rawPathValue ?? "";
            parts.Add(normTarget);
            changed = true;
            return string.Join(';', parts);
        }
        if (existsIdx < 0) return rawPathValue ?? "";
        parts.RemoveAll(p => EqIc(NormPathSeg(p), normTarget));
        changed = true;
        return string.Join(';', parts);
    }

    public static bool IsInUserPath(string? targetBinDir = null) => Try(() => {
        using var env = Registry.CurrentUser.OpenSubKey(EnvSubKey, false);
        var raw = env?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        return IsDirectoryInPathString(raw, targetBinDir ?? ResolveDefaultStableBinDirectory());
    }, false);

    public static bool SetUserPathEnabled(bool enable, string? targetBinDir = null) {
        var dir = targetBinDir ?? ResolveDefaultStableBinDirectory();
        using var env = Registry.CurrentUser.CreateSubKey(EnvSubKey, writable: true)
            ?? throw new InvalidOperationException("Unable to open HKCU\\Environment registry key.");
        var raw = env.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var next = UpdatePathString(raw, dir, enable, out var changed);
        if (!changed) return true;
        var kind = next.Contains('%')
            ? RegistryValueKind.ExpandString
            : Try(() => env.GetValueKind("Path") is RegistryValueKind.String or RegistryValueKind.ExpandString
                ? env.GetValueKind("Path") : RegistryValueKind.ExpandString, RegistryValueKind.ExpandString);
        env.SetValue("Path", next, kind);
        _ = Task.Run(Win32Native.BroadcastEnvironmentSettingChange);
        return true;
    }

    private static string ResolveEffectiveCliCommandPath(string? cliExePath) =>
        HasText(cliExePath) ? cliExePath.Trim()
            : ResolveStableCliExePath() is var stable && File.Exists(stable) ? stable
            : ResolveSourceCliExePath() ?? stable;

    private static string FormatTomlString(string value) {
        if (value.Contains('\\') && !value.Contains('\'') && !value.Any(static c => c < 0x20 || c == 0x7F))
            return $"'{value}'";
        var sb = new StringBuilder(value.Length + 8);
        sb.Append('"');
        foreach (var ch in value) {
            switch (ch) {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(ch); break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static string BuildMcpClientConfigJson(string? cliExePath = null, string? customDataDir = null) {
        var cmd = ResolveEffectiveCliCommandPath(cliExePath);
        using var ms = new MemoryStream(512);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true })) {
            w.WriteStartObject();
            w.WriteStartObject("mcpServers");
            w.WriteStartObject("dart-network");
            w.WriteString("command", cmd);
            w.WriteStartArray("args");
            w.WriteStringValue("mcp");
            if (HasText(customDataDir)) {
                w.WriteStringValue("--data-dir");
                w.WriteStringValue(GetFullPath(customDataDir));
            }
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string BuildCodexMcpConfigToml(string? cliExePath = null, string? customDataDir = null) {
        var cmd = ResolveEffectiveCliCommandPath(cliExePath);
        var args = HasText(customDataDir)
            ? $"[\"mcp\", \"--data-dir\", {FormatTomlString(GetFullPath(customDataDir))}]"
            : "[\"mcp\"]";
        return $"[mcp_servers.dart_network]\ncommand = {FormatTomlString(cmd)}\nargs = {args}";
    }

    public static string BuildCodexMcpAddCommand(string? cliExePath = null, string? customDataDir = null) {
        var cmd = ResolveEffectiveCliCommandPath(cliExePath);
        var tail = HasText(customDataDir)
            ? $" --data-dir \"{Path.TrimEndingDirectorySeparator(GetFullPath(customDataDir))}\"" : "";
        return $"codex mcp add dart_network -- \"{cmd}\" mcp{tail}";
    }

    public static void CleanupOnUninstall(Action<string>? log = null) {
        var dir = ResolveDefaultStableBinDirectory();
        Try(() => {
            if (IsInUserPath(dir)) {
                SetUserPathEnabled(false, dir);
                log?.Invoke($"Removed {dir} from HKCU\\Environment\\Path.");
            }
        });
        Try(() => {
            if (!Directory.Exists(dir) || FileUtils.HasReparsePointInPath(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "dartctl.exe*")) FileUtils.TryDelete(f);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir, false);
        });
    }
}
