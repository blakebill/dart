using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Serialization;
using Dart.Core.Storage;

namespace Dart.Core.Runtime;

public sealed partial class UpdateService(AppStore store, CoreManager coreManager)
{
    internal static string? LoopbackTestPinnedCertSha256 { get; set; }

    private static readonly HttpClient DirectMetaClient = CreateDirectClient(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(12), DecompressionMethods.All);
    private static readonly HttpClient DirectDownloadClient = CreateDirectClient(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(15), DecompressionMethods.None);

    private static HttpClient CreateDirectClient(TimeSpan timeout, TimeSpan connectTimeout, DecompressionMethods decompression)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = decompression,
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = connectTimeout
        };
        handler.SslOptions.RemoteCertificateValidationCallback = static (sender, cert, _, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            var pinned = LoopbackTestPinnedCertSha256;
            return pinned != null && cert != null &&
                (sender is SslStream { TargetHostName: "127.0.0.1" or "localhost" or "::1" } ||
                 sender is HttpRequestMessage { RequestUri.IsLoopback: true }) &&
                string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), pinned, StringComparison.OrdinalIgnoreCase);
        };
        var client = new HttpClient(handler) { Timeout = timeout };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "dart");
        return client;
    }

    [GeneratedRegex(@"^v?(\d+)\.(\d+)\.(\d+)(?:-(.+))?$")]
    private static partial Regex SemverTagRegex();

    [GeneratedRegex(@"^dart\.(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex DartSuffixRegex();

    public static int CompareVersionTags(string? leftRaw, string? rightRaw)
    {
        var (l, r) = (ParseTag(leftRaw), ParseTag(rightRaw));
        if (l == null || r == null) return StringComparer.OrdinalIgnoreCase.Compare(leftRaw ?? "", rightRaw ?? "");

        if (l.Value.Major != r.Value.Major) return l.Value.Major.CompareTo(r.Value.Major);
        if (l.Value.Minor != r.Value.Minor) return l.Value.Minor.CompareTo(r.Value.Minor);
        if (l.Value.Patch != r.Value.Patch) return l.Value.Patch.CompareTo(r.Value.Patch);
        // Rank: -dart.N (2) > clean release (1) > prerelease alpha/beta/rc (0)
        if (l.Value.Rank != r.Value.Rank) return l.Value.Rank.CompareTo(r.Value.Rank);
        if (l.Value.DartRev != r.Value.DartRev) return l.Value.DartRev.CompareTo(r.Value.DartRev);
        return StringComparer.OrdinalIgnoreCase.Compare(l.Value.Suffix, r.Value.Suffix);
    }

    private static (int Major, int Minor, int Patch, int Rank, int DartRev, string Suffix)? ParseTag(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = SemverTagRegex().Match(raw.Trim());
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var major) ||
            !int.TryParse(m.Groups[2].Value, out var minor) || !int.TryParse(m.Groups[3].Value, out var patch))
            return null;

        var suffix = m.Groups[4].Value;
        if (string.IsNullOrEmpty(suffix)) return (major, minor, patch, 1, 0, "");
        var dm = DartSuffixRegex().Match(suffix);
        return dm.Success && int.TryParse(dm.Groups[1].Value, out var dRev)
            ? (major, minor, patch, 2, dRev, suffix)
            : (major, minor, patch, 0, 0, suffix);
    }

    public async Task<UpdateCheckInfo> CheckAppUpdateAsync(int proxyPort, CancellationToken ct = default)
    {
        var (tag, release) = await ResolveLatestReleaseAsync(AppConstants.GitHubRepo, proxyPort, ct).ConfigureAwait(false);
        var cleanLatest = tag.TrimStart('v');
        var hasUpdate = CompareVersionTags(cleanLatest, AppConstants.AppVersion) > 0;

        const string velopackInstallerName = "Dart-win-Setup.exe";
        var legacyInstallerName = $"Dart.Setup.{cleanLatest}.exe";
        string? downloadUrl = null, sha256 = null;
        long? size = null;

        if (release?.Assets != null)
        {
            var exeAsset = release.Assets.FirstOrDefault(a => string.Equals(a.Name, velopackInstallerName, StringComparison.OrdinalIgnoreCase))
                ?? release.Assets.FirstOrDefault(a => string.Equals(a.Name, legacyInstallerName, StringComparison.OrdinalIgnoreCase));
            var matchedName = exeAsset?.Name ?? velopackInstallerName;
            if (exeAsset != null) (downloadUrl, size) = (exeAsset.BrowserDownloadUrl, exeAsset.Size);
            sha256 = await ResolveAssetSha256Async(release.Assets, exeAsset, matchedName, proxyPort, ct, legacyInstallerName).ConfigureAwait(false);
        }
        else
        {
            downloadUrl = $"https://github.com/{AppConstants.GitHubRepo}/releases/download/v{cleanLatest}/{velopackInstallerName}";
            var sumsUrl = $"https://github.com/{AppConstants.GitHubRepo}/releases/download/v{cleanLatest}/SHA256SUMS.txt";
            try
            {
                var sumsText = await DownloadStringAsync(sumsUrl, proxyPort, ct).ConfigureAwait(false);
                sha256 = ExtractChecksumFromSumsFile(sumsText, velopackInstallerName);
                if (sha256 == null && ExtractChecksumFromSumsFile(sumsText, legacyInstallerName) is { } legacySha)
                {
                    sha256 = legacySha;
                    downloadUrl = $"https://github.com/{AppConstants.GitHubRepo}/releases/download/v{cleanLatest}/{legacyInstallerName}";
                }
            }
            catch { }
            if (sha256 == null) downloadUrl = null;
        }

        return new UpdateCheckInfo
        {
            HasUpdate = hasUpdate,
            CurrentVersion = AppConstants.AppVersion,
            LatestVersion = cleanLatest,
            DownloadUrl = downloadUrl,
            Sha256 = sha256,
            AssetSize = size,
            ReleasePageUrl = release?.HtmlUrl ?? $"https://github.com/{AppConstants.GitHubRepo}/releases/latest"
        };
    }

    public async Task<string> DownloadVerifiedAppInstallerAsync(
        UpdateCheckInfo info,
        int proxyPort,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(info.DownloadUrl) || string.IsNullOrEmpty(info.LatestVersion))
            throw new InvalidOperationException("No installer download URL available.");
        if (string.IsNullOrEmpty(info.Sha256))
            throw new InvalidOperationException("Release installer has no trusted SHA-256 digest.");

        var dest = Path.Combine(Path.GetTempPath(), $"Dart.Setup.{info.LatestVersion}.exe");
        var partPath = FileUtils.UniqueSibling(dest, "part");
        try
        {
            await DownloadFileAsync(info.DownloadUrl, partPath, proxyPort, progress, ct).ConfigureAwait(false);
            if (info.AssetSize is > 0 && new FileInfo(partPath).Length != info.AssetSize.Value)
                throw new InvalidDataException("Downloaded installer size does not match release metadata.");
            if (!FileUtils.IsValidPeExecutable(partPath))
                throw new InvalidDataException("Downloaded installer failed PE executable validation.");
            await FileUtils.VerifyFileSha256Async(partPath, info.Sha256, Path.GetFileName(dest), ct).ConfigureAwait(false);
            FileUtils.ReplaceFile(partPath, dest);
            return dest;
        }
        catch { FileUtils.TryDelete(partPath); throw; }
    }

    public async Task<UpdateCheckInfo> CheckFletchCoreUpdateAsync(
        string? currentVersion,
        int proxyPort,
        CancellationToken ct = default,
        string? overrideReleaseApiUrl = null)
    {
        var (tag, release) = await ResolveLatestReleaseAsync(AppConstants.FletchCoreRepo, proxyPort, ct, overrideReleaseApiUrl).ConfigureAwait(false);
        var cleanLatest = AppConstants.NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V');
        var cleanCurrent = AppConstants.NormalizeVersionString(currentVersion) ?? "";
        var hasUpdate = string.IsNullOrWhiteSpace(cleanCurrent) || CompareVersionTags(cleanLatest, cleanCurrent) > 0;

        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var canonical = $"fletch-windows-{arch}-v{cleanLatest}.zip";
        string? downloadUrl = null, sha256 = null;
        long? size = null;

        if (release?.Assets != null && FindWindowsZipAsset(release.Assets, "fletch", arch, canonical) is { } asset)
        {
            (downloadUrl, size) = (asset.BrowserDownloadUrl, asset.Size);
            sha256 = await ResolveAssetSha256Async(release.Assets, asset, canonical, proxyPort, ct).ConfigureAwait(false);
        }

        return new UpdateCheckInfo
        {
            HasUpdate = hasUpdate,
            CurrentVersion = cleanCurrent,
            LatestVersion = cleanLatest,
            DownloadUrl = downloadUrl,
            Sha256 = sha256,
            AssetSize = size,
            ReleasePageUrl = release?.HtmlUrl ?? $"https://github.com/{AppConstants.FletchCoreRepo}/releases/latest"
        };
    }

    public async Task<UpdateCheckInfo> CheckCoreVersionUpdateAsync(
        string coreType,
        string? coreSource,
        string? currentVersion,
        int proxyPort,
        CancellationToken ct = default,
        string? overrideReleaseApiUrl = null)
    {
        var cleanCurrent = AppConstants.NormalizeVersionString(currentVersion) ?? currentVersion?.Trim().TrimStart('v', 'V') ?? "";
        if (string.IsNullOrWhiteSpace(cleanCurrent))
            return new UpdateCheckInfo { HasUpdate = false, CurrentVersion = "" };

        var repo = AppConstants.NormalizeCoreType(coreType) == AppConstants.CoreTypeFletch
            ? AppConstants.FletchCoreRepo
            : string.Equals(coreSource, "official", StringComparison.OrdinalIgnoreCase)
                ? AppConstants.OfficialMihomoRepo
                : AppConstants.CustomMihomoRepo;

        var (tag, release) = await ResolveLatestReleaseAsync(repo, proxyPort, ct, overrideReleaseApiUrl).ConfigureAwait(false);
        var cleanLatest = AppConstants.NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V');
        return new UpdateCheckInfo
        {
            HasUpdate = !string.IsNullOrWhiteSpace(cleanLatest) && CompareVersionTags(cleanLatest, cleanCurrent) > 0,
            CurrentVersion = cleanCurrent,
            LatestVersion = cleanLatest,
            ReleasePageUrl = release?.HtmlUrl ?? $"https://github.com/{repo}/releases/latest"
        };
    }

    private static async Task<string?> ResolveAssetSha256Async(
        List<GitHubAssetDto> assets,
        GitHubAssetDto? asset,
        string fallbackFileName,
        int proxyPort,
        CancellationToken ct,
        string? alternateFileName = null)
    {
        if (FileUtils.NormalizeSha256(asset?.Digest) is { } sha) return sha;
        var sumsAsset = assets.FirstOrDefault(static a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase));
        if (sumsAsset?.BrowserDownloadUrl == null) return null;
        try
        {
            var sumsText = await DownloadStringAsync(sumsAsset.BrowserDownloadUrl, proxyPort, ct).ConfigureAwait(false);
            return ExtractChecksumFromSumsFile(sumsText, asset?.Name ?? fallbackFileName)
                ?? (alternateFileName != null ? ExtractChecksumFromSumsFile(sumsText, alternateFileName) : null);
        }
        catch { return null; }
    }

    public async Task<string> DownloadFletchCoreAsync(
        int proxyPort,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        Func<Task>? beforeCommitAsync = null,
        string? overrideReleaseApiUrl = null)
    {
        var rel = !string.IsNullOrWhiteSpace(overrideReleaseApiUrl)
            ? JsonSerializer.Deserialize(await DownloadStringAsync(overrideReleaseApiUrl, proxyPort, ct).ConfigureAwait(false), DartJsonContext.Default.GitHubReleaseDto)
            : await FetchGitHubLatestReleaseAsync(AppConstants.FletchCoreRepo, proxyPort, ct).ConfigureAwait(false);

        if (rel?.TagName == null || rel.Assets == null)
            throw new InvalidOperationException($"Could not fetch release metadata from {AppConstants.FletchCoreRepo}.");

        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var ver = AppConstants.NormalizeVersionString(rel.TagName) ?? rel.TagName.TrimStart('v', 'V');
        var canonical = $"fletch-windows-{arch}-v{ver}.zip";
        var asset = FindWindowsZipAsset(rel.Assets, "fletch", arch, canonical)
            ?? throw new InvalidOperationException($"No matching Windows {arch} Fletch asset found in {rel.TagName}.");
        var expectedHash = await ResolveAssetSha256Async(rel.Assets, asset, canonical, proxyPort, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Fletch asset {asset.Name} does not include a trusted SHA-256 digest.");

        await DownloadAndCommitCoreArchiveAsync(
            AppConstants.FletchCoreRepo, rel.TagName, asset, expectedHash,
            useMirrorFallback: string.IsNullOrWhiteSpace(overrideReleaseApiUrl),
            AppConstants.FletchBinaryName, "fletch", "--version", "Fletch",
            coreManager.FletchDirectory, coreManager.FletchVersionMarkerPath, ver,
            proxyPort, progress, beforeCommitAsync, ct).ConfigureAwait(false);
        return ver;
    }

    private static GitHubAssetDto? FindWindowsZipAsset(List<GitHubAssetDto> assets, string prefix, string arch, string canonical, bool deprioritizeCompatible = false) =>
        assets
            .Where(a => a.Name != null && a.BrowserDownloadUrl != null &&
                a.Name.Contains(prefix, StringComparison.OrdinalIgnoreCase) &&
                a.Name.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
                a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => string.Equals(a.Name, canonical, StringComparison.OrdinalIgnoreCase) ? 0
                : deprioritizeCompatible && a.Name!.Contains("compatible", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
            .FirstOrDefault();

    public async Task<string> DownloadMihomoCoreAsync(
        string source,
        int proxyPort,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        Func<Task>? beforeCommitAsync = null)
    {
        var repo = string.Equals(source, "official", StringComparison.OrdinalIgnoreCase)
            ? AppConstants.OfficialMihomoRepo
            : AppConstants.CustomMihomoRepo;

        var rel = await FetchGitHubLatestReleaseAsync(repo, proxyPort, ct).ConfigureAwait(false);
        if (rel?.TagName == null || rel.Assets == null)
            throw new InvalidOperationException($"Could not fetch release metadata from {repo}.");

        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var ver = rel.TagName.TrimStart('v');
        var canonical = $"mihomo-windows-{arch}-v{ver}.zip";
        var asset = FindWindowsZipAsset(rel.Assets, "mihomo", arch, canonical, deprioritizeCompatible: true)
            ?? throw new InvalidOperationException($"No matching Windows {arch} Mihomo asset found in {rel.TagName}.");
        var expectedHash = FileUtils.NormalizeSha256(asset.Digest)
            ?? throw new InvalidOperationException($"Mihomo asset {asset.Name} does not include a SHA-256 digest.");

        await DownloadAndCommitCoreArchiveAsync(
            repo, rel.TagName, asset, expectedHash, useMirrorFallback: false,
            AppConstants.MihomoBinaryName, "mihomo", "-v", null,
            coreManager.CoreDataDirectory, null, ver,
            proxyPort, progress, beforeCommitAsync, ct).ConfigureAwait(false);
        return ver;
    }

    private async Task DownloadAndCommitCoreArchiveAsync(
        string repo, string tagName, GitHubAssetDto asset, string expectedHash, bool useMirrorFallback,
        string exeFileName, string exePrefix, string probeArg, string? expectedVersionToken,
        string targetDir, string? versionMarkerPath, string versionString,
        int proxyPort, IProgress<double>? progress, Func<Task>? beforeCommitAsync, CancellationToken ct)
    {
        var stageDir = Path.Combine(coreManager.RuntimeDirectory, $".{exePrefix}-{Environment.ProcessId}-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(stageDir);
        var zipPath = Path.Combine(stageDir, asset.Name!);

        try
        {
            if (useMirrorFallback)
            {
                await DownloadVerifiedReleaseAssetAsync(repo, tagName, asset, expectedHash, zipPath, proxyPort, progress, ct).ConfigureAwait(false);
            }
            else
            {
                await DownloadFileAsync(asset.BrowserDownloadUrl!, zipPath, proxyPort, progress, ct).ConfigureAwait(false);
                await FileUtils.VerifyFileSha256Async(zipPath, expectedHash, asset.Name!, ct).ConfigureAwait(false);
            }

            ZipFile.ExtractToDirectory(zipPath, stageDir, overwriteFiles: true);
            var extractedExe = Directory.EnumerateFiles(stageDir, "*.exe", SearchOption.AllDirectories)
                .OrderBy(p => string.Equals(Path.GetFileName(p), exeFileName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .FirstOrDefault(p => Path.GetFileName(p).StartsWith(exePrefix, StringComparison.OrdinalIgnoreCase))
                ?? throw new FileNotFoundException($"{exeFileName} was not found inside the downloaded archive.");

            if (!FileUtils.IsValidPeExecutable(extractedExe, minBytes: 512 * 1024))
                throw new InvalidDataException($"Extracted {exeFileName} is not a valid Windows executable.");

            using (var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                probeCts.CancelAfter(5000);
                var psi = new ProcessStartInfo(extractedExe, probeArg)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var probe = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to verify {exeFileName} {probeArg}.");
                try
                {
                    var vOut = await probe.StandardOutput.ReadToEndAsync(probeCts.Token).ConfigureAwait(false);
                    await probe.WaitForExitAsync(probeCts.Token).ConfigureAwait(false);
                    if (probe.ExitCode != 0 || string.IsNullOrWhiteSpace(vOut) ||
                        (expectedVersionToken != null && !vOut.Contains(expectedVersionToken, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"Downloaded {exeFileName} failed version self-check.");
                }
                catch
                {
                    try { if (!probe.HasExited) probe.Kill(entireProcessTree: true); } catch { }
                    throw;
                }
            }

            if (beforeCommitAsync != null) await beforeCommitAsync().ConfigureAwait(false);

            Directory.CreateDirectory(targetDir);
            FileUtils.ReplaceFile(extractedExe, Path.Combine(targetDir, exeFileName));
            if (versionMarkerPath != null) FileUtils.WriteTextAtomic(versionMarkerPath, versionString);
            coreManager.InvalidateBinaryCache();
        }
        finally { try { Directory.Delete(stageDir, recursive: true); } catch { } }
    }

    public async Task UpdateGeoDataAsync(
        int proxyPort,
        IProgress<double>? progress,
        Func<Task>? beforeCommitAsync,
        CancellationToken ct = default,
        string? targetCoreType = null)
    {
        if (AppConstants.NormalizeCoreType(targetCoreType ?? coreManager.ActiveCoreType) == AppConstants.CoreTypeFletch)
        {
            await UpdateFletchGeoDataAsync(proxyPort, progress, beforeCommitAsync, ct).ConfigureAwait(false);
            return;
        }

        store.SetGeoTimestamps(attemptedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var rel = await FetchGitHubLatestReleaseAsync(AppConstants.GeoDataRepo, proxyPort, ct).ConfigureAwait(false);
        if (rel?.TagName == null || rel.Assets == null)
            throw new InvalidOperationException("Failed to fetch MetaCubeX/meta-rules-dat release metadata.");

        (string LocalName, string RemoteAsset)[] files =
        [
            ("geoip.dat", "geoip.dat"),
            ("geosite.dat", "geosite.dat"),
            ("country.mmdb", "country.mmdb"),
            ("ASN.mmdb", "GeoLite2-ASN.mmdb")
        ];

        var stageDir = Path.Combine(coreManager.RuntimeDirectory, $".geo-{Environment.ProcessId}-{Guid.NewGuid():N}"[..22]);
        Directory.CreateDirectory(stageDir);

        try
        {
            for (var i = 0; i < files.Length; i++)
            {
                var (localName, remoteName) = files[i];
                var asset = rel.Assets.FirstOrDefault(a => string.Equals(a.Name, remoteName, StringComparison.Ordinal))
                    ?? throw new InvalidOperationException($"GeoData release is missing {remoteName}.");
                var digest = FileUtils.NormalizeSha256(asset.Digest)
                    ?? throw new InvalidOperationException($"GeoData asset {remoteName} has no SHA-256 digest.");

                var fileIndex = i;
                var subProgress = progress == null ? null : new Progress<double>(p => progress.Report((fileIndex + p) / files.Length));
                await DownloadVerifiedReleaseAssetAsync(
                    AppConstants.GeoDataRepo, rel.TagName, asset, digest, Path.Combine(stageDir, localName),
                    proxyPort, subProgress, ct, displayName: localName,
                    validateBeforeVerify: path => { if (!FileUtils.IsValidGeoDataFile(path)) throw new InvalidDataException($"{localName} failed binary structure check."); })
                    .ConfigureAwait(false);
            }

            if (beforeCommitAsync != null) await beforeCommitAsync().ConfigureAwait(false);
            foreach (var (localName, _) in files)
                FileUtils.ReplaceFile(Path.Combine(stageDir, localName), Path.Combine(coreManager.CoreDataDirectory, localName));
            CommitGeoMetaTimestamps(files.Select(static f => f.LocalName));
            progress?.Report(1.0);
        }
        finally { try { Directory.Delete(stageDir, recursive: true); } catch { } }
    }

    private async Task UpdateFletchGeoDataAsync(int proxyPort, IProgress<double>? progress, Func<Task>? beforeCommitAsync, CancellationToken ct)
    {
        store.SetGeoTimestamps(attemptedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var rel = await FetchGitHubLatestReleaseAsync(AppConstants.FletchGeoDataRepo, proxyPort, ct).ConfigureAwait(false);
        if (rel?.TagName == null || rel.Assets == null)
            throw new InvalidOperationException($"Failed to fetch {AppConstants.FletchGeoDataRepo} release metadata.");

        var zstAsset = rel.Assets.FirstOrDefault(a => string.Equals(a.Name, AppConstants.FletchGeoDataArchiveName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"{AppConstants.FletchGeoDataRepo} release {rel.TagName} is missing {AppConstants.FletchGeoDataArchiveName}.");
        var zstDigest = await ResolveAssetSha256Async(rel.Assets, zstAsset, AppConstants.FletchGeoDataArchiveName, proxyPort, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Release asset {AppConstants.FletchGeoDataArchiveName} has no trusted SHA-256 digest.");

        var stageDir = Path.Combine(coreManager.RuntimeDirectory, $".fgeo-{Environment.ProcessId}-{Guid.NewGuid():N}"[..22]);
        Directory.CreateDirectory(stageDir);

        try
        {
            var stagedZst = Path.Combine(stageDir, AppConstants.FletchGeoDataArchiveName);
            await DownloadVerifiedReleaseAssetAsync(
                AppConstants.FletchGeoDataRepo, rel.TagName, zstAsset, zstDigest, stagedZst, proxyPort,
                progress == null ? null : new Progress<double>(p => progress.Report(p * 0.90)), ct).ConfigureAwait(false);

            var stagedFgd = Path.Combine(stageDir, AppConstants.FletchGeoDataFileName);
            await coreManager.UnpackFletchGeoDataOfflineAsync(stagedZst, stagedFgd, ct).ConfigureAwait(false);
            if (!FileUtils.IsValidFletchGeoFile(stagedFgd))
                throw new InvalidDataException("Unpacked fletch.fgd failed binary header check.");
            progress?.Report(0.95);

            if (beforeCommitAsync != null) await beforeCommitAsync().ConfigureAwait(false);

            Directory.CreateDirectory(coreManager.CoreDataDirectory);
            if (coreManager.IsRunning && coreManager.ActiveCoreType == AppConstants.CoreTypeFletch)
            {
                FileUtils.ReplaceFile(stagedFgd, Path.Combine(coreManager.CoreDataDirectory, "fletch.fgd.stage"));
                if (beforeCommitAsync == null) CommitFletchGeoDataTimestamp();
            }
            else
            {
                FileUtils.ReplaceFile(stagedFgd, coreManager.FletchGeoDataPath);
                CommitFletchGeoDataTimestamp();
            }
            progress?.Report(1.0);
        }
        finally { try { Directory.Delete(stageDir, recursive: true); } catch { } }
    }

    private void CommitGeoMetaTimestamps(IEnumerable<string> fileNames)
    {
        var meta = LoadExistingGeoMeta();
        var updatedTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var name in fileNames)
            meta[name] = new Dictionary<string, long> { ["updatedAt"] = updatedTs };

        FileUtils.WriteTextAtomic(
            Path.Combine(coreManager.CoreDataDirectory, "geodata-meta.json"),
            JsonSerializer.Serialize(meta, DartJsonContext.Compact.DictionaryStringDictionaryStringInt64));
        store.SetGeoTimestamps(updatedAt: updatedTs, attemptedAt: updatedTs);
    }

    public void CommitFletchGeoDataTimestamp() => CommitGeoMetaTimestamps([AppConstants.FletchGeoDataFileName]);

    private async Task DownloadVerifiedReleaseAssetAsync(
        string repo, string tagName, GitHubAssetDto asset, string expectedSha256, string destinationPath,
        int proxyPort, IProgress<double>? progress, CancellationToken ct,
        string? displayName = null, Action<string>? validateBeforeVerify = null)
    {
        var remoteName = asset.Name!;
        var label = displayName ?? remoteName;
        string[] urls =
        [
            asset.BrowserDownloadUrl!,
            $"https://cdn.jsdelivr.net/gh/{repo}@{tagName}/{remoteName}",
            $"https://fastly.jsdelivr.net/gh/{repo}@{tagName}/{remoteName}"
        ];

        Exception? lastErr = null;
        foreach (var url in urls)
        {
            try
            {
                await DownloadFileAsync(url, destinationPath, proxyPort, progress, ct).ConfigureAwait(false);
                validateBeforeVerify?.Invoke(destinationPath);
                await FileUtils.VerifyFileSha256Async(destinationPath, expectedSha256, label, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lastErr = ex;
                FileUtils.TryDelete(destinationPath);
            }
        }
        throw lastErr ?? new InvalidOperationException($"Failed to download {label} from {repo}.");
    }

    private Dictionary<string, Dictionary<string, long>> LoadExistingGeoMeta()
    {
        try
        {
            var path = Path.Combine(coreManager.CoreDataDirectory, "geodata-meta.json");
            if (File.Exists(path) &&
                JsonSerializer.Deserialize(File.ReadAllText(path), DartJsonContext.Default.DictionaryStringDictionaryStringInt64) is { } parsed)
                return new Dictionary<string, Dictionary<string, long>>(parsed, StringComparer.Ordinal);
        }
        catch { }
        return new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
    }

    public static List<string> ExtractJsDelivrVersions(string json)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(json)) return results;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("versions", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return results;

        foreach (var item in arr.EnumerateArray())
        {
            var s = item.ValueKind == JsonValueKind.String ? item.GetString()
                : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("version", out var vProp) && vProp.ValueKind == JsonValueKind.String
                    ? vProp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(s)) results.Add(s);
        }
        return results;
    }

    private async Task<(string Tag, GitHubReleaseDto? Release)> ResolveLatestReleaseAsync(
        string repo, int proxyPort, CancellationToken ct, string? overrideReleaseApiUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideReleaseApiUrl))
        {
            var json = await DownloadStringAsync(overrideReleaseApiUrl, proxyPort, ct).ConfigureAwait(false);
            var rel = JsonSerializer.Deserialize(json, DartJsonContext.Default.GitHubReleaseDto)
                ?? throw new InvalidOperationException("Could not parse release metadata.");
            var tag = rel.TagName ?? throw new InvalidOperationException("Release metadata has no tag_name.");
            return (tag, rel);
        }

        try
        {
            var rel = await FetchGitHubLatestReleaseAsync(repo, proxyPort, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(rel?.TagName)) return (rel.TagName, rel);
        }
        catch { }

        var jsdJson = await DownloadStringAsync($"https://data.jsdelivr.com/v1/packages/gh/{repo}", proxyPort, ct).ConfigureAwait(false);
        var best = ExtractJsDelivrVersions(jsdJson)
            .Where(static v => ParseTag(v) != null)
            .OrderByDescending(static v => v, Comparer<string>.Create(CompareVersionTags))
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"Unable to resolve latest version for {repo}.");
        return (best, null);
    }

    private static async Task<GitHubReleaseDto?> FetchGitHubLatestReleaseAsync(string repo, int proxyPort, CancellationToken ct) =>
        JsonSerializer.Deserialize(
            await DownloadStringAsync($"https://api.github.com/repos/{repo}/releases/latest", proxyPort, ct).ConfigureAwait(false),
            DartJsonContext.Default.GitHubReleaseDto);

    private static string? ExtractChecksumFromSumsFile(string sumsContent, string fileName)
    {
        foreach (var rawLine in sumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = rawLine.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && string.Equals(parts[^1].TrimStart('*'), fileName, StringComparison.OrdinalIgnoreCase) &&
                FileUtils.NormalizeSha256(parts[0]) is { } norm)
                return norm;
        }
        return null;
    }

    private static bool ShouldUseLocalProxy(string url, int proxyPort) =>
        proxyPort > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback);

    private static HttpClient RentOrCreateClient(int proxyPort, bool isDownload, out HttpClient? owned)
    {
        if (proxyPort <= 0) { owned = null; return isDownload ? DirectDownloadClient : DirectMetaClient; }
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = isDownload ? DecompressionMethods.None : DecompressionMethods.All,
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{proxyPort}"),
            ConnectTimeout = TimeSpan.FromSeconds(isDownload ? 15 : 12)
        };
        owned = new HttpClient(handler, disposeHandler: true) { Timeout = isDownload ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(20) };
        owned.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "dart");
        return owned;
    }

    private static HttpRequestMessage BuildDownloadRequest(string url, IDictionary<string, string>? headers, string? defaultAccept = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (headers != null)
            foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        if (defaultAccept != null && (headers == null || !headers.ContainsKey("Accept")))
            req.Headers.TryAddWithoutValidation("Accept", defaultAccept);
        return req;
    }

    public static async Task<T> ExecuteWithProxyFallbackAsync<T>(string url, int proxyPort, Func<int, Task<T>> action, CancellationToken ct)
    {
        if (ShouldUseLocalProxy(url, proxyPort))
        {
            try { return await action(proxyPort).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return await action(0).ConfigureAwait(false);
    }

    private static async Task<T> SendAndReadCoreAsync<T>(
        string url, int proxyPort, bool isDownload, TimeSpan timeout, IDictionary<string, string>? headers,
        string? defaultAccept, string? timeoutLabel, Func<HttpResponseMessage, CancellationToken, Task<T>> handleResp, CancellationToken ct)
    {
        var client = RentOrCreateClient(proxyPort, isDownload, out var owned);
        try
        {
            using var req = BuildDownloadRequest(url, headers, defaultAccept);
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(timeout);
            try
            {
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, totalCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await handleResp(resp, totalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutLabel != null && !ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out downloading {timeoutLabel} from {url}.");
            }
        }
        finally { owned?.Dispose(); }
    }

    public static Task<string> DownloadStringAsync(string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        ExecuteWithProxyFallbackAsync(url, proxyPort, p => SendAndReadCoreAsync(
            url, p, isDownload: false, TimeSpan.FromSeconds(25), headers, "application/vnd.github+json, */*", "metadata",
            static (r, t) => r.Content.ReadAsStringAsync(t), ct), ct);

    public static Task<byte[]> DownloadBytesAsync(string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        ExecuteWithProxyFallbackAsync(url, proxyPort, p => SendAndReadCoreAsync(
            url, p, isDownload: true, TimeSpan.FromMinutes(2), headers, null, null,
            static (r, t) => r.Content.ReadAsByteArrayAsync(t), ct), ct);

    public static async Task DownloadFileAsync(
        string url, string destinationPath, int proxyPort, IProgress<double>? progress, CancellationToken ct, IDictionary<string, string>? headers = null)
    {
        await ExecuteWithProxyFallbackAsync(url, proxyPort, async p =>
        {
            await DownloadFileCoreAsync(url, destinationPath, p, progress, headers, ct).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    private static async Task DownloadFileCoreAsync(
        string url, string destinationPath, int proxyPort, IProgress<double>? progress, IDictionary<string, string>? headers, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var partPath = FileUtils.UniqueSibling(destinationPath, "part");

        try
        {
            await SendAndReadCoreAsync(
                url, proxyPort, isDownload: true, TimeSpan.FromMinutes(5), headers, null, "file",
                async (resp, totalToken) =>
                {
                    var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
                    await using var netStream = await resp.Content.ReadAsStreamAsync(totalToken).ConfigureAwait(false);
                    await using var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
                    var buffer = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        long received = 0;
                        while (true)
                        {
                            using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(totalToken);
                            chunkCts.CancelAfter(TimeSpan.FromSeconds(30));
                            var read = await netStream.ReadAsync(buffer.AsMemory(0, 65536), chunkCts.Token).ConfigureAwait(false);
                            if (read <= 0) break;

                            received += read;
                            if (received > 512L * 1024 * 1024)
                                throw new InvalidDataException("Download exceeds 512 MB safety limit.");
                            await fileStream.WriteAsync(buffer.AsMemory(0, read), totalToken).ConfigureAwait(false);
                            if (totalBytes > 0) progress?.Report(Math.Clamp((double)received / totalBytes, 0, 1));
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                    return 0;
                }, ct).ConfigureAwait(false);

            FileUtils.ReplaceFile(partPath, destinationPath);
        }
        finally { FileUtils.TryDelete(partPath); }
    }
}
