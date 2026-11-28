using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;

namespace Dart.Core.Storage;

public sealed class ProfileHistoryStore
{
    public const int HistoryVersion = 1;
    public const long MaxTotalBytes = 64L * 1024 * 1024;
    public const long MaxAgeMs = 30L * 24 * 60 * 60 * 1000;
    public const long MaxSingleFileBytes = 40L * 1024 * 1024;
    public const int MaxUncompressedBytes = 96 * 1024 * 1024;

    private readonly Lock _gate = new();
    public string DirectoryPath { get; }

    public ProfileHistoryStore(string rootDirectory)
    {
        DirectoryPath = Path.Combine(rootDirectory, "profile-history");
        Directory.CreateDirectory(DirectoryPath);
        Prune();
    }

    private string EntryPath(string profileId)
    {
        var hash = FileUtils.Sha256Hex(profileId)[..32];
        return Path.Combine(DirectoryPath, $"{hash}.json.gz");
    }

    public bool Has(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;
        lock (_gate)
        {
            var path = EntryPath(profileId);
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            var ageMs = (DateTimeOffset.UtcNow - info.LastWriteTimeUtc).TotalMilliseconds;
            if (ageMs > MaxAgeMs || info.Length > MaxSingleFileBytes)
            {
                FileUtils.TryDelete(path);
                return false;
            }
            return true;
        }
    }

    public void Save(HydratedSubscription previousProfile)
    {
        if (string.IsNullOrWhiteSpace(previousProfile.Id)) return;
        lock (_gate)
        {
            var envelope = new ProfileHistoryEnvelope
            {
                Version = HistoryVersion,
                SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Profile = previousProfile
            };
            var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, DartJsonContext.Compact.ProfileHistoryEnvelope);
            if (jsonBytes.Length > MaxUncompressedBytes)
                return;

            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(jsonBytes, 0, jsonBytes.Length);
            }
            var compressed = ms.ToArray();
            if (compressed.Length > MaxSingleFileBytes)
                return;

            FileUtils.WriteBytesAtomic(EntryPath(previousProfile.Id), compressed);
            PruneLocked();
        }
    }

    public HydratedSubscription? Load(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        lock (_gate)
        {
            var path = EntryPath(profileId);
            if (!Has(profileId)) return null;
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                var buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    var total = 0;
                    int read;
                    while ((read = gz.Read(buffer, 0, 65536)) > 0)
                    {
                        total += read;
                        if (total > MaxUncompressedBytes)
                            throw new InvalidDataException("Profile history exceeds uncompressed safety limit.");
                        outMs.Write(buffer, 0, read);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                var env = JsonSerializer.Deserialize(
                    outMs.GetBuffer().AsSpan(0, (int)outMs.Length),
                    DartJsonContext.Compact.ProfileHistoryEnvelope);
                if (env?.Profile == null || env.Version != HistoryVersion)
                    return null;
                if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - env.SavedAt > MaxAgeMs)
                {
                    FileUtils.TryDelete(path);
                    return null;
                }
                return env.Profile;
            }
            catch
            {
                FileUtils.TryDelete(path);
                return null;
            }
        }
    }

    public void Remove(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return;
        lock (_gate) FileUtils.TryDelete(EntryPath(profileId));
    }

    public void Prune()
    {
        lock (_gate) PruneLocked();
    }

    private void PruneLocked()
    {
        if (!Directory.Exists(DirectoryPath)) return;
        var now = DateTimeOffset.UtcNow;
        var validFiles = new List<FileInfo>();

        foreach (var file in Directory.EnumerateFiles(DirectoryPath))
        {
            var info = new FileInfo(file);
            if (!info.Name.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase))
            {
                if ((now - info.LastWriteTimeUtc).TotalHours > 24)
                    FileUtils.TryDelete(file);
                continue;
            }
            if ((now - info.LastWriteTimeUtc).TotalMilliseconds > MaxAgeMs || info.Length > MaxSingleFileBytes)
            {
                FileUtils.TryDelete(file);
                continue;
            }
            validFiles.Add(info);
        }

        validFiles.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        long cumulative = 0;
        foreach (var info in validFiles)
        {
            cumulative += info.Length;
            if (cumulative > MaxTotalBytes)
                FileUtils.TryDelete(info.FullName);
        }
    }
}
