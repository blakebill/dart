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
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;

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

    internal static bool HasReparsePointInPath(string fullPath)
    {
        try
        {
            var cur = Path.GetFullPath(fullPath).TrimEnd('\\');
            var root = Path.GetPathRoot(cur)?.TrimEnd('\\') ?? "";
            while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, root, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(cur) || Directory.Exists(cur))
                {
                    var attrs = File.GetAttributes(cur);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                    break;
                cur = parent.TrimEnd('\\');
            }
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static bool IsUnderDirectory(string filePath, string dirPath)
    {
        var prefix = dirPath.EndsWith('\\') ? dirPath : dirPath + "\\";
        return filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool FilesHaveSameSha256(string pathA, string pathB)
    {
        try
        {
            var infoA = new FileInfo(pathA);
            var infoB = new FileInfo(pathB);
            if (!infoA.Exists || !infoB.Exists || infoA.Length != infoB.Length)
                return false;
            using var fsA = File.OpenRead(pathA);
            using var fsB = File.OpenRead(pathB);
            Span<byte> hashA = stackalloc byte[32];
            Span<byte> hashB = stackalloc byte[32];
            SHA256.HashData(fsA, hashA);
            SHA256.HashData(fsB, hashB);
            return hashA.SequenceEqual(hashB);
        }
        catch
        {
            return false;
        }
    }
}
