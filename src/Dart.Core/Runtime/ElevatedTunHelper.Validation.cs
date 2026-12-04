using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Dart.Core.Runtime;

public static partial class ElevatedTunHelperServer
{
    public static bool ValidateStartRequest(TunHelperStartRequest? req, out string error) =>
        ValidateStartRequest(req, pinnedCorePath: null, out error);

    internal static string ResolveEffectiveCoreBinaryPath(TunHelperStartRequest req, string? pinnedCorePath)
    {
        if (string.IsNullOrWhiteSpace(pinnedCorePath))
            return req.BinPath;

        var pinnedFull = Path.GetFullPath(pinnedCorePath);
        if (!IsPermittedCoreBinaryName(Path.GetFileName(pinnedFull)))
            return pinnedFull;

        var dir = Path.GetDirectoryName(pinnedFull) ?? "";
        var expectedName = AppConstants.NormalizeCoreType(req.CoreType) == AppConstants.CoreTypeFletch
            ? AppConstants.FletchBinaryName
            : AppConstants.MihomoBinaryName;
        return Path.Combine(dir, expectedName);
    }

    public static bool ValidateStartRequest(TunHelperStartRequest? req, string? pinnedCorePath, out string error)
    {
        error = "";
        if (req == null ||
            string.IsNullOrWhiteSpace(req.ConfigYamlPath) ||
            string.IsNullOrWhiteSpace(req.CoreDataDirectory) ||
            string.IsNullOrWhiteSpace(req.RuntimeDirectory) ||
            (string.IsNullOrWhiteSpace(pinnedCorePath) && string.IsNullOrWhiteSpace(req.BinPath)))
        {
            error = "Invalid start parameters.";
            return false;
        }

        try
        {
            var effectiveBin = ResolveEffectiveCoreBinaryPath(req, pinnedCorePath);
            if (!Path.IsPathFullyQualified(effectiveBin) ||
                !Path.IsPathFullyQualified(req.ConfigYamlPath) ||
                !Path.IsPathFullyQualified(req.CoreDataDirectory) ||
                !Path.IsPathFullyQualified(req.RuntimeDirectory))
            {
                error = "Paths must be fully qualified.";
                return false;
            }

            var binFull = Path.GetFullPath(effectiveBin);
            var cfgFull = Path.GetFullPath(req.ConfigYamlPath);
            var coreDirFull = Path.GetFullPath(req.CoreDataDirectory).TrimEnd('\\');
            var runtimeDirFull = Path.GetFullPath(req.RuntimeDirectory).TrimEnd('\\');

            if (!IsPermittedCoreBinaryName(Path.GetFileName(binFull)))
            {
                error = "Only mihomo.exe or fletch.exe is permitted.";
                return false;
            }
            if (!File.Exists(binFull))
            {
                error = "Core binary not found.";
                return false;
            }
            if (HasReparsePointInPath(binFull))
            {
                error = "Core binary path cannot contain symlinks or junction points.";
                return false;
            }
            if (!cfgFull.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || !File.Exists(cfgFull))
            {
                error = "Core config.yaml not found.";
                return false;
            }
            if (!Directory.Exists(coreDirFull) || !Directory.Exists(runtimeDirFull))
            {
                error = "Runtime directory not found.";
                return false;
            }
            if (HasReparsePointInPath(cfgFull) || HasReparsePointInPath(coreDirFull) || HasReparsePointInPath(runtimeDirFull))
            {
                error = "Runtime paths cannot contain symlinks or junction points.";
                return false;
            }

            // Config file must live directly inside CoreDataDirectory
            var cfgParent = Path.GetDirectoryName(cfgFull)?.TrimEnd('\\') ?? "";
            if (!string.Equals(cfgParent, coreDirFull, StringComparison.OrdinalIgnoreCase))
            {
                error = "Config file must reside inside CoreDataDirectory.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(pinnedCorePath))
            {
                // LocalSystem DartTunService strictly pins execution to the admin-protected core binary
                // (fletch.exe or mihomo.exe) and never executes any client-supplied binary path.
                var pinnedCanonical = Path.GetFullPath(ResolveEffectiveCoreBinaryPath(req, pinnedCorePath));
                if (!string.Equals(binFull, pinnedCanonical, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Core binary must match the protected service binary.";
                    return false;
                }
            }
            else
            {
                // Standalone test helper mode: binary must reside inside CoreDataDirectory, RuntimeDirectory, or app dir
                var appDir = (Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "").TrimEnd('\\');
                var binAllowed =
                    IsUnderDirectory(binFull, coreDirFull) ||
                    IsUnderDirectory(binFull, runtimeDirFull) ||
                    (!string.IsNullOrEmpty(appDir) && IsUnderDirectory(binFull, appDir));

                if (!binAllowed)
                {
                    error = "Core binary path is outside permitted directories.";
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static readonly HashSet<string> ProhibitedServiceConfigKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "external-ui",
        "external-ui-url",
        "external-ui-name",
        "external-doh-server"
    };

    public static bool ValidateSafeServiceConfigYaml(
        string? yamlContent,
        out List<string> localProviderFiles,
        out string error)
    {
        localProviderFiles = [];
        error = "";
        if (string.IsNullOrWhiteSpace(yamlContent) || yamlContent.Length > 64 * 1024 * 1024)
        {
            error = "Core config.yaml is empty or exceeds size limit.";
            return false;
        }

        try
        {
            using var reader = new StringReader(yamlContent);
            var parser = new MergingParser(new Parser(reader));
            var stream = new YamlStream();
            stream.Load(parser);
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root)
            {
                error = "Core config.yaml must be a valid YAML mapping.";
                return false;
            }

            foreach (var kv in root.Children)
            {
                if (kv.Key is not YamlScalarNode keyScalar || string.IsNullOrWhiteSpace(keyScalar.Value))
                    continue;
                var key = keyScalar.Value.Trim();
                if (ProhibitedServiceConfigKeys.Contains(key))
                {
                    error = $"Prohibited config key '{key}' is not allowed in TUN service mode.";
                    return false;
                }

                if ((string.Equals(key, "rule-providers", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(key, "proxy-providers", StringComparison.OrdinalIgnoreCase)) &&
                    kv.Value is YamlMappingNode providersMap)
                {
                    foreach (var pKv in providersMap.Children)
                    {
                        if (pKv.Value is not YamlMappingNode defMap)
                            continue;

                        string? rawPath = null;
                        string? rawType = null;
                        foreach (var field in defMap.Children)
                        {
                            if (field.Key is not YamlScalarNode fk || field.Value is not YamlScalarNode fv)
                                continue;
                            if (string.Equals(fk.Value, "path", StringComparison.OrdinalIgnoreCase))
                                rawPath = fv.Value;
                            else if (string.Equals(fk.Value, "type", StringComparison.OrdinalIgnoreCase))
                                rawType = fv.Value;
                        }

                        if (!string.IsNullOrWhiteSpace(rawPath))
                        {
                            var safePath = ProxyProviderValidator.SafeProviderPath(rawPath);
                            if (safePath == null)
                            {
                                error = "Unsafe provider path in config.yaml.";
                                return false;
                            }
                            if (string.Equals(rawType?.Trim(), "file", StringComparison.OrdinalIgnoreCase) &&
                                !localProviderFiles.Contains(safePath, StringComparer.OrdinalIgnoreCase))
                            {
                                localProviderFiles.Add(safePath);
                            }
                        }
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid config.yaml: {ex.Message}";
            return false;
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, long LastWriteTicks, byte[] Hash)> FileSha256Cache =
        new(StringComparer.OrdinalIgnoreCase);

    internal static bool HasReparsePointInPath(string fullPath) =>
        FileUtils.HasReparsePointInPath(fullPath, Path.GetPathRoot(Path.GetFullPath(fullPath)));

    private static bool IsUnderDirectory(string filePath, string dirPath)
    {
        var prefix = dirPath.EndsWith('\\') ? dirPath : dirPath + "\\";
        return filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static byte[] GetCachedFileSha256(string fullPath, FileInfo info)
    {
        var ticks = info.LastWriteTimeUtc.Ticks;
        if (FileSha256Cache.TryGetValue(fullPath, out var cached) &&
            cached.Length == info.Length && cached.LastWriteTicks == ticks)
        {
            return cached.Hash;
        }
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
            var fullA = Path.GetFullPath(pathA);
            var fullB = Path.GetFullPath(pathB);
            var infoA = new FileInfo(fullA);
            var infoB = new FileInfo(fullB);
            if (!infoA.Exists || !infoB.Exists || infoA.Length != infoB.Length)
                return false;
            return GetCachedFileSha256(fullA, infoA).AsSpan().SequenceEqual(GetCachedFileSha256(fullB, infoB));
        }
        catch
        {
            return false;
        }
    }
}
