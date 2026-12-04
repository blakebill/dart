using System.Collections.Concurrent;
using System.Security.Cryptography;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Storage;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Dart.Core.Runtime;

public static partial class ElevatedTunHelperServer
{
    private static bool Fail(out string error, string msg) { error = msg; return false; }

    public static bool ValidateStartRequest(TunHelperStartRequest? req, out string error) =>
        ValidateStartRequest(req, pinnedCorePath: null, out error);

    internal static string ResolveEffectiveCoreBinaryPath(TunHelperStartRequest req, string? pinnedCorePath)
    {
        if (string.IsNullOrWhiteSpace(pinnedCorePath)) return req.BinPath;

        var pinnedFull = Path.GetFullPath(pinnedCorePath);
        if (!IsPermittedCoreBinaryName(Path.GetFileName(pinnedFull))) return pinnedFull;

        var expectedName = AppConstants.NormalizeCoreType(req.CoreType) == AppConstants.CoreTypeFletch
            ? AppConstants.FletchBinaryName
            : AppConstants.MihomoBinaryName;
        return Path.Combine(Path.GetDirectoryName(pinnedFull) ?? "", expectedName);
    }

    public static bool ValidateStartRequest(TunHelperStartRequest? req, string? pinnedCorePath, out string error)
    {
        error = "";
        if (req == null ||
            string.IsNullOrWhiteSpace(req.ConfigYamlPath) ||
            string.IsNullOrWhiteSpace(req.CoreDataDirectory) ||
            string.IsNullOrWhiteSpace(req.RuntimeDirectory) ||
            (string.IsNullOrWhiteSpace(pinnedCorePath) && string.IsNullOrWhiteSpace(req.BinPath)))
            return Fail(out error, "Invalid start parameters.");

        try
        {
            var effectiveBin = ResolveEffectiveCoreBinaryPath(req, pinnedCorePath);
            if (!Path.IsPathFullyQualified(effectiveBin) || !Path.IsPathFullyQualified(req.ConfigYamlPath) ||
                !Path.IsPathFullyQualified(req.CoreDataDirectory) || !Path.IsPathFullyQualified(req.RuntimeDirectory))
                return Fail(out error, "Paths must be fully qualified.");

            var binFull = Path.GetFullPath(effectiveBin);
            var cfgFull = Path.GetFullPath(req.ConfigYamlPath);
            var coreDirFull = Path.GetFullPath(req.CoreDataDirectory).TrimEnd('\\');
            var runtimeDirFull = Path.GetFullPath(req.RuntimeDirectory).TrimEnd('\\');

            if (!IsPermittedCoreBinaryName(Path.GetFileName(binFull))) return Fail(out error, "Only mihomo.exe or fletch.exe is permitted.");
            if (!File.Exists(binFull)) return Fail(out error, "Core binary not found.");
            if (HasReparsePointInPath(binFull)) return Fail(out error, "Core binary path cannot contain symlinks or junction points.");
            if (!cfgFull.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || !File.Exists(cfgFull)) return Fail(out error, "Core config.yaml not found.");
            if (!Directory.Exists(coreDirFull) || !Directory.Exists(runtimeDirFull)) return Fail(out error, "Runtime directory not found.");
            if (HasReparsePointInPath(cfgFull) || HasReparsePointInPath(coreDirFull) || HasReparsePointInPath(runtimeDirFull))
                return Fail(out error, "Runtime paths cannot contain symlinks or junction points.");

            var cfgParent = Path.GetDirectoryName(cfgFull)?.TrimEnd('\\') ?? "";
            if (!string.Equals(cfgParent, coreDirFull, StringComparison.OrdinalIgnoreCase))
                return Fail(out error, "Config file must reside inside CoreDataDirectory.");

            if (!string.IsNullOrWhiteSpace(pinnedCorePath))
            {
                var pinnedCanonical = Path.GetFullPath(ResolveEffectiveCoreBinaryPath(req, pinnedCorePath));
                if (!string.Equals(binFull, pinnedCanonical, StringComparison.OrdinalIgnoreCase))
                    return Fail(out error, "Core binary must match the protected service binary.");
            }
            else
            {
                var appDir = (Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "").TrimEnd('\\');
                var binAllowed = IsUnderDirectory(binFull, coreDirFull) || IsUnderDirectory(binFull, runtimeDirFull) ||
                    (!string.IsNullOrEmpty(appDir) && IsUnderDirectory(binFull, appDir));
                if (!binAllowed) return Fail(out error, "Core binary path is outside permitted directories.");
            }

            return true;
        }
        catch (Exception ex) { return Fail(out error, ex.Message); }
    }

    private static readonly HashSet<string> ProhibitedServiceConfigKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "external-ui",
        "external-ui-url",
        "external-ui-name",
        "external-doh-server"
    };

    public static bool ValidateSafeServiceConfigYaml(string? yamlContent, out List<string> localProviderFiles, out string error)
    {
        localProviderFiles = [];
        error = "";
        if (string.IsNullOrWhiteSpace(yamlContent) || yamlContent.Length > 64 * 1024 * 1024)
            return Fail(out error, "Core config.yaml is empty or exceeds size limit.");

        try
        {
            using var reader = new StringReader(yamlContent);
            var stream = new YamlStream();
            stream.Load(new MergingParser(new Parser(reader)));
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
                return Fail(out error, "Core config.yaml must be a valid YAML mapping.");

            foreach (var kv in root.Children)
            {
                if (kv.Key is not YamlScalarNode keyScalar || string.IsNullOrWhiteSpace(keyScalar.Value)) continue;
                var key = keyScalar.Value.Trim();
                if (ProhibitedServiceConfigKeys.Contains(key))
                    return Fail(out error, $"Prohibited config key '{key}' is not allowed in TUN service mode.");

                if ((!string.Equals(key, "rule-providers", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(key, "proxy-providers", StringComparison.OrdinalIgnoreCase)) ||
                    kv.Value is not YamlMappingNode providersMap)
                    continue;

                foreach (var pKv in providersMap.Children)
                {
                    if (pKv.Value is not YamlMappingNode defMap) continue;
                    string? rawPath = null, rawType = null;
                    foreach (var field in defMap.Children)
                    {
                        if (field.Key is not YamlScalarNode fk || field.Value is not YamlScalarNode fv) continue;
                        if (string.Equals(fk.Value, "path", StringComparison.OrdinalIgnoreCase)) rawPath = fv.Value;
                        else if (string.Equals(fk.Value, "type", StringComparison.OrdinalIgnoreCase)) rawType = fv.Value;
                    }
                    if (string.IsNullOrWhiteSpace(rawPath)) continue;

                    var safePath = ProxyProviderValidator.SafeProviderPath(rawPath);
                    if (safePath == null) return Fail(out error, "Unsafe provider path in config.yaml.");
                    if (string.Equals(rawType?.Trim(), "file", StringComparison.OrdinalIgnoreCase) &&
                        !localProviderFiles.Contains(safePath, StringComparer.OrdinalIgnoreCase))
                        localProviderFiles.Add(safePath);
                }
            }
            return true;
        }
        catch (Exception ex) { return Fail(out error, $"Invalid config.yaml: {ex.Message}"); }
    }

    private static readonly ConcurrentDictionary<string, (long Length, long LastWriteTicks, byte[] Hash)> FileSha256Cache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static bool HasReparsePointInPath(string fullPath) =>
        FileUtils.HasReparsePointInPath(fullPath, Path.GetPathRoot(Path.GetFullPath(fullPath)));

    private static bool IsUnderDirectory(string filePath, string dirPath) =>
        filePath.StartsWith(dirPath.EndsWith('\\') ? dirPath : dirPath + "\\", StringComparison.OrdinalIgnoreCase);

    private static byte[] GetCachedFileSha256(string fullPath, FileInfo info)
    {
        var ticks = info.LastWriteTimeUtc.Ticks;
        if (FileSha256Cache.TryGetValue(fullPath, out var cached) && cached.Length == info.Length && cached.LastWriteTicks == ticks)
            return cached.Hash;
        using var fs = File.OpenRead(fullPath);
        var hash = SHA256.HashData(fs);
        if (FileSha256Cache.Count > 32) FileSha256Cache.Clear();
        FileSha256Cache[fullPath] = (info.Length, ticks, hash);
        return hash;
    }

    private static bool FilesHaveSameSha256(string pathA, string pathB)
    {
        try
        {
            var (fullA, fullB) = (Path.GetFullPath(pathA), Path.GetFullPath(pathB));
            var (infoA, infoB) = (new FileInfo(fullA), new FileInfo(fullB));
            return infoA.Exists && infoB.Exists && infoA.Length == infoB.Length &&
                GetCachedFileSha256(fullA, infoA).AsSpan().SequenceEqual(GetCachedFileSha256(fullB, infoB));
        }
        catch { return false; }
    }
}
