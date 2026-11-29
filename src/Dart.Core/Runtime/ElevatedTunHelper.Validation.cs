using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.Win32.SafeHandles;

namespace Dart.Core.Runtime;

public static partial class ElevatedTunHelperServer
{
    public static bool ValidateStartRequest(TunHelperStartRequest? req, out string error) =>
        ValidateStartRequest(req, pinnedMihomoPath: null, out error);

    public static bool ValidateStartRequest(TunHelperStartRequest? req, string? pinnedMihomoPath, out string error)
    {
        error = "";
        if (req == null ||
            string.IsNullOrWhiteSpace(req.ConfigYamlPath) ||
            string.IsNullOrWhiteSpace(req.MihomoDirectory) ||
            string.IsNullOrWhiteSpace(req.RuntimeDirectory) ||
            (string.IsNullOrWhiteSpace(pinnedMihomoPath) && string.IsNullOrWhiteSpace(req.BinPath)))
        {
            error = "Invalid start parameters.";
            return false;
        }

        try
        {
            var effectiveBin = string.IsNullOrWhiteSpace(pinnedMihomoPath) ? req.BinPath : pinnedMihomoPath;
            if (!Path.IsPathFullyQualified(effectiveBin) ||
                !Path.IsPathFullyQualified(req.ConfigYamlPath) ||
                !Path.IsPathFullyQualified(req.MihomoDirectory) ||
                !Path.IsPathFullyQualified(req.RuntimeDirectory))
            {
                error = "Paths must be fully qualified.";
                return false;
            }

            var binFull = Path.GetFullPath(effectiveBin);
            var cfgFull = Path.GetFullPath(req.ConfigYamlPath);
            var mihomoDirFull = Path.GetFullPath(req.MihomoDirectory).TrimEnd('\\');
            var runtimeDirFull = Path.GetFullPath(req.RuntimeDirectory).TrimEnd('\\');

            if (!string.Equals(Path.GetFileName(binFull), "mihomo.exe", StringComparison.OrdinalIgnoreCase))
            {
                error = "Only mihomo.exe is permitted.";
                return false;
            }
            if (!File.Exists(binFull))
            {
                error = "Mihomo binary not found.";
                return false;
            }
            if (HasReparsePointInPath(binFull))
            {
                error = "Mihomo binary path cannot contain symlinks or junction points.";
                return false;
            }
            if (!cfgFull.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || !File.Exists(cfgFull))
            {
                error = "Mihomo config.yaml not found.";
                return false;
            }
            if (!Directory.Exists(mihomoDirFull) || !Directory.Exists(runtimeDirFull))
            {
                error = "Runtime directory not found.";
                return false;
            }
            if (HasReparsePointInPath(cfgFull) || HasReparsePointInPath(mihomoDirFull) || HasReparsePointInPath(runtimeDirFull))
            {
                error = "Runtime paths cannot contain symlinks or junction points.";
                return false;
            }

            // Config file must live directly inside MihomoDirectory
            var cfgParent = Path.GetDirectoryName(cfgFull)?.TrimEnd('\\') ?? "";
            if (!string.Equals(cfgParent, mihomoDirFull, StringComparison.OrdinalIgnoreCase))
            {
                error = "Config file must reside inside MihomoDirectory.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(pinnedMihomoPath))
            {
                // LocalSystem DartTunService strictly pins execution to the admin-protected mihomo.exe
                // and never executes any client-supplied binary path.
                var pinnedCanonical = Path.GetFullPath(pinnedMihomoPath);
                if (!string.Equals(binFull, pinnedCanonical, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Mihomo binary must match the protected service binary.";
                    return false;
                }
            }
            else
            {
                // Standalone test helper mode: binary must reside inside MihomoDirectory, RuntimeDirectory, or app dir
                var appDir = (Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? "").TrimEnd('\\');
                var binAllowed =
                    IsUnderDirectory(binFull, mihomoDirFull) ||
                    IsUnderDirectory(binFull, runtimeDirFull) ||
                    (!string.IsNullOrEmpty(appDir) && IsUnderDirectory(binFull, appDir));

                if (!binAllowed)
                {
                    error = "Mihomo binary path is outside permitted directories.";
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
