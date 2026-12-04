using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Dart.Core.Storage;

public static class FileUtils
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string UniqueSibling(string filePath, string suffix = "tmp")
    {
        var rand = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        return $"{filePath}.{suffix}-{Environment.ProcessId}-{rand}";
    }

    public static void ReplaceFile(string sourcePath, string targetPath)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var delayMs = 30;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, targetPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(delayMs);
                delayMs *= 2;
            }
        }
    }

    public static void WriteTextAtomic(string targetPath, string content) =>
        WriteStreamAtomic(targetPath, fs =>
        {
            using var sw = new StreamWriter(fs, Utf8NoBom, bufferSize: 16384, leaveOpen: true);
            sw.Write(content);
            sw.Flush();
        });

    public static void WriteStreamAtomic(string targetPath, Action<Stream> writeAction)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = UniqueSibling(targetPath);
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                writeAction(fs);
                fs.Flush(flushToDisk: true);
            }
            ReplaceFile(temp, targetPath);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public static void WriteBytesAtomic(string targetPath, ReadOnlySpan<byte> data)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var temp = UniqueSibling(targetPath);
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            ReplaceFile(temp, targetPath);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    public static bool HasReparsePointInPath(string path, string? stopAtRoot = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var current = Path.GetFullPath(path).TrimEnd('\\');
            var stop = string.IsNullOrWhiteSpace(stopAtRoot) ? null : Path.GetFullPath(stopAtRoot).TrimEnd('\\');
            while (!string.IsNullOrEmpty(current))
            {
                if (File.Exists(current) || Directory.Exists(current))
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
                if (stop != null && string.Equals(current, stop, StringComparison.OrdinalIgnoreCase))
                    break;
                var parent = Path.GetDirectoryName(current)?.TrimEnd('\\');
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;
                current = parent;
            }
        }
        catch
        {
            return true;
        }
        return false;
    }

    public static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore best-effort cleanup errors
        }
    }

    public static string Sha256Hex(string input)
    {
        var bytes = Utf8NoBom.GetBytes(input);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static async Task<string> Sha256FileAsync(string filePath, CancellationToken ct = default)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    public static string Sha256File(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    public static string? NormalizeSha256(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            s = s[7..].Trim();
        if (s.Length != 64) return null;
        foreach (var c in s)
        {
            if (!Uri.IsHexDigit(c)) return null;
        }
        return s.ToLowerInvariant();
    }

    public static async Task VerifyFileSha256Async(string filePath, string expectedHex, string label, CancellationToken ct = default)
    {
        var expected = NormalizeSha256(expectedHex)
            ?? throw new InvalidOperationException($"Missing valid SHA-256 digest for {label}.");
        var actual = await Sha256FileAsync(filePath, ct).ConfigureAwait(false);
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SHA-256 mismatch for {label}: expected {expected}, got {actual}.");
    }

    public static bool IsValidPeExecutable(string filePath, long minBytes = 1024 * 1024)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < minBytes) return false;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> header = stackalloc byte[64];
            if (fs.ReadAtLeast(header, 64, throwOnEndOfStream: false) < 64) return false;
            if (header[0] != (byte)'M' || header[1] != (byte)'Z') return false;
            var peOffset = BinaryPrimitives.ReadInt32LittleEndian(header[0x3C..0x40]);
            if (peOffset < 64 || peOffset > info.Length - 4) return false;
            fs.Position = peOffset;
            Span<byte> sig = stackalloc byte[4];
            if (fs.ReadAtLeast(sig, 4, throwOnEndOfStream: false) < 4) return false;
            return sig[0] == (byte)'P' && sig[1] == (byte)'E' && sig[2] == 0 && sig[3] == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidGeoDataFile(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 1024) return false;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var headLen = (int)Math.Min(info.Length, 4096);
            var head = ArrayPool<byte>.Shared.Rent(headLen);
            try
            {
                if (fs.ReadAtLeast(head.AsSpan(0, headLen), headLen, throwOnEndOfStream: false) < headLen) return false;

                if (headLen >= 3 && head[0] == (byte)'S' && head[1] == (byte)'R' && head[2] == (byte)'S')
                    return false;
                if ((head[0] == 0x1F && head[1] == 0x8B) || (head[0] == 0x50 && head[1] == 0x4B))
                    return false;

                var prefix = Encoding.UTF8.GetString(head, 0, Math.Min(headLen, 256)).TrimStart().ToLowerInvariant();
                if (prefix.StartsWith("<!doctype", StringComparison.Ordinal) ||
                    prefix.StartsWith("<html", StringComparison.Ordinal) ||
                    prefix.StartsWith('{') ||
                    prefix.StartsWith('[') ||
                    prefix.StartsWith("not found", StringComparison.Ordinal) ||
                    prefix.StartsWith("invalid", StringComparison.Ordinal))
                {
                    return false;
                }

                var first = head[0];
                var allSame = true;
                for (var i = 1; i < headLen; i++)
                {
                    if (head[i] != first) { allSame = false; break; }
                }
                if (allSame) return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(head);
            }

            var name = Path.GetFileName(filePath);
            if (name.EndsWith(".mmdb", StringComparison.OrdinalIgnoreCase))
            {
                var tailLen = (int)Math.Min(info.Length, 65536);
                fs.Position = info.Length - tailLen;
                var tail = ArrayPool<byte>.Shared.Rent(tailLen);
                try
                {
                    var read = fs.ReadAtLeast(tail.AsSpan(0, tailLen), tailLen, throwOnEndOfStream: false);
                    var marker = "MaxMind.com"u8;
                    return tail.AsSpan(0, read).IndexOf(marker) >= 0;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(tail);
                }
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool TryReadFletchGeoHeader(
        string filePath,
        out int geositeCount,
        out int geoipCount,
        out long buildUnixSec) =>
        TryReadFletchGeoHeader(filePath, out geositeCount, out geoipCount, out buildUnixSec, out _);

    public static bool TryReadFletchGeoHeader(
        string filePath,
        out int geositeCount,
        out int geoipCount,
        out long buildUnixSec,
        out bool hasAsn)
    {
        geositeCount = 0;
        geoipCount = 0;
        buildUnixSec = 0;
        hasAsn = false;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length < 64)
                return false;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[64];
            if (fs.ReadAtLeast(header, 64, throwOnEndOfStream: false) < 64)
                return false;

            // Magic: "FGD\x01" or "FGD\x02"
            if (header[0] != (byte)'F' || header[1] != (byte)'G' || header[2] != (byte)'D' ||
                (header[3] != 0x01 && header[3] != 0x02))
                return false;

            var flags = BinaryPrimitives.ReadUInt32LittleEndian(header[4..8]);
            var gsCount = BinaryPrimitives.ReadUInt32LittleEndian(header[8..12]);
            var giCount = BinaryPrimitives.ReadUInt32LittleEndian(header[12..16]);
            var gsDirOff = BinaryPrimitives.ReadUInt64LittleEndian(header[16..24]);
            var giDirOff = BinaryPrimitives.ReadUInt64LittleEndian(header[24..32]);
            var declaredSize = BinaryPrimitives.ReadUInt64LittleEndian(header[32..40]);
            var buildTs = BinaryPrimitives.ReadUInt64LittleEndian(header[40..48]);
            var asnOff = BinaryPrimitives.ReadUInt64LittleEndian(header[52..60]);
            var asnLen = BinaryPrimitives.ReadUInt32LittleEndian(header[60..64]);

            if (declaredSize != (ulong)info.Length)
                return false;
            if (gsDirOff + (ulong)gsCount * 32UL > declaredSize || giDirOff + (ulong)giCount * 32UL > declaredSize)
                return false;

            geositeCount = (int)Math.Min(gsCount, int.MaxValue);
            geoipCount = (int)Math.Min(giCount, int.MaxValue);
            buildUnixSec = (long)Math.Min(buildTs, (ulong)long.MaxValue);
            hasAsn = header[3] >= 0x02 &&
                     (flags & 1U) != 0 &&
                     asnOff >= 64UL &&
                     asnLen >= 32U &&
                     asnOff + asnLen <= declaredSize;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidFletchGeoFile(string filePath) =>
        TryReadFletchGeoHeader(filePath, out _, out _, out _);

    public static string ResolveAppDataDirectory(string? customDir = null)
    {
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            Directory.CreateDirectory(customDir);
            return Path.GetFullPath(customDir);
        }

        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var target = Path.Combine(roaming, "Dart");
        try
        {
            if (Directory.Exists(roaming))
            {
                var strandedTemp = Path.Combine(roaming, "dart.case-migrate");
                if (Directory.Exists(strandedTemp) && !Directory.Exists(target))
                {
                    Directory.Move(strandedTemp, target);
                }
                else
                {
                    foreach (var entry in Directory.EnumerateDirectories(roaming))
                    {
                        var leaf = Path.GetFileName(entry);
                        if (string.Equals(leaf, "dart", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(leaf, "Dart", StringComparison.Ordinal))
                        {
                            var temp = entry + ".case-migrate";
                            Directory.Move(entry, temp);
                            Directory.Move(temp, target);
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore case-normalization errors
        }

        Directory.CreateDirectory(target);
        return target;
    }
}
