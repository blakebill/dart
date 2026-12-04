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

public sealed partial class UpdateService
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
            if (errors == SslPolicyErrors.None)
                return true;
            var pinned = LoopbackTestPinnedCertSha256;
            if (pinned != null && cert != null &&
                (sender is SslStream { TargetHostName: "127.0.0.1" or "localhost" or "::1" } ||
                 sender is HttpRequestMessage { RequestUri.IsLoopback: true }) &&
                string.Equals(cert.GetCertHashString(HashAlgorithmName.SHA256), pinned, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        };
        var client = new HttpClient(handler)
        {
            Timeout = timeout
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "dart");
        return client;
    }

    private readonly AppStore _store;
    private readonly CoreManager _coreManager;

    [GeneratedRegex(@"^v?(\d+)\.(\d+)\.(\d+)(?:-(.+))?$")]
    private static partial Regex SemverTagRegex();

    [GeneratedRegex(@"^dart\.(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex DartSuffixRegex();

    public UpdateService(AppStore store, CoreManager coreManager)
    {
        _store = store;
        _coreManager = coreManager;
    }

    public static int CompareVersionTags(string? leftRaw, string? rightRaw)
    {
        var l = ParseTag(leftRaw);
        var r = ParseTag(rightRaw);
        if (l == null || r == null)
            return StringComparer.OrdinalIgnoreCase.Compare(leftRaw ?? "", rightRaw ?? "");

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
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups[1].Value, out var major) ||
            !int.TryParse(m.Groups[2].Value, out var minor) ||
            !int.TryParse(m.Groups[3].Value, out var patch))
            return null;
        var suffix = m.Groups[4].Value;
        if (string.IsNullOrEmpty(suffix))
            return (major, minor, patch, 1, 0, "");

        var dm = DartSuffixRegex().Match(suffix);
        if (dm.Success && int.TryParse(dm.Groups[1].Value, out var dRev))
            return (major, minor, patch, 2, dRev, suffix);

        return (major, minor, patch, 0, 0, suffix);
    }

    public async Task<UpdateCheckInfo> CheckAppUpdateAsync(int proxyPort, CancellationToken ct = default)
    {
        var (tag, release) = await ResolveLatestReleaseAsync(AppConstants.GitHubRepo, proxyPort, ct).ConfigureAwait(false);
        var cleanLatest = tag.TrimStart('v');
        var hasUpdate = CompareVersionTags(cleanLatest, AppConstants.AppVersion) > 0;

        var velopackInstallerName = "Dart-win-Setup.exe";
        var legacyInstallerName = $"Dart.Setup.{cleanLatest}.exe";
        string? downloadUrl = null;
        string? sha256 = null;
        long? size = null;
        var matchedAssetName = velopackInstallerName;

        if (release?.Assets != null)
        {
            var exeAsset = release.Assets.FirstOrDefault(a => string.Equals(a.Name, velopackInstallerName, StringComparison.OrdinalIgnoreCase))
                ?? release.Assets.FirstOrDefault(a => string.Equals(a.Name, legacyInstallerName, StringComparison.OrdinalIgnoreCase));
            if (exeAsset != null)
            {
                matchedAssetName = exeAsset.Name ?? velopackInstallerName;
                downloadUrl = exeAsset.BrowserDownloadUrl;
                size = exeAsset.Size;
                sha256 = FileUtils.NormalizeSha256(exeAsset.Digest);
            }

            if (sha256 == null)
            {
                var sumsAsset = release.Assets.FirstOrDefault(a =>
                    string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase));
                if (sumsAsset?.BrowserDownloadUrl != null)
                {
                    var sumsText = await DownloadStringAsync(sumsAsset.BrowserDownloadUrl, proxyPort, ct).ConfigureAwait(false);
                    sha256 = ExtractChecksumFromSumsFile(sumsText, matchedAssetName)
                        ?? ExtractChecksumFromSumsFile(sumsText, legacyInstallerName);
                }
            }
        }
        else
        {
            downloadUrl = $"https://github.com/{AppConstants.GitHubRepo}/releases/download/v{cleanLatest}/{velopackInstallerName}";
            var sumsUrl = $"https://github.com/{AppConstants.GitHubRepo}/releases/download/v{cleanLatest}/SHA256SUMS.txt";
            try
            {
                var sumsText = await DownloadStringAsync(sumsUrl, proxyPort, ct).ConfigureAwait(false);
                sha256 = ExtractChecksumFromSumsFile(sumsText, velopackInstallerName);
                if (sha256 == null)
                {
                    sha256 = ExtractChecksumFromSumsFile(sumsText, legacyInstallerName);
                    if (sha256 != null)
                        downloadUrl = $"https://github.com/{AppConstants.GitHubRepo}/releases/download/v{cleanLatest}/{legacyInstallerName}";
                }
            }
            catch { }

            if (sha256 == null)
                downloadUrl = null;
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
        catch
        {
            FileUtils.TryDelete(partPath);
            throw;
        }
    }

    public async Task<UpdateCheckInfo> CheckFletchCoreUpdateAsync(
        string? currentVersion,
        int proxyPort,
        CancellationToken ct = default,
        string? overrideReleaseApiUrl = null)
    {
        string tag;
        GitHubReleaseDto? release;
        if (!string.IsNullOrWhiteSpace(overrideReleaseApiUrl))
        {
            var json = await DownloadStringAsync(overrideReleaseApiUrl, proxyPort, ct).ConfigureAwait(false);
            release = JsonSerializer.Deserialize(json, DartJsonContext.Default.GitHubReleaseDto)
                ?? throw new InvalidOperationException("Could not parse Fletch release metadata.");
            tag = release.TagName ?? throw new InvalidOperationException("Fletch release metadata has no tag_name.");
        }
        else
        {
            (tag, release) = await ResolveLatestReleaseAsync(AppConstants.FletchCoreRepo, proxyPort, ct).ConfigureAwait(false);
        }

        var cleanLatest = AppConstants.NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V');
        var cleanCurrent = AppConstants.NormalizeVersionString(currentVersion) ?? "";
        var hasUpdate = string.IsNullOrWhiteSpace(cleanCurrent) || CompareVersionTags(cleanLatest, cleanCurrent) > 0;

        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var canonical = $"fletch-windows-{arch}-v{cleanLatest}.zip";
        string? downloadUrl = null;
        string? sha256 = null;
        long? size = null;

        if (release?.Assets != null)
        {
            var asset = FindFletchReleaseAsset(release.Assets, arch, canonical);
            if (asset != null)
            {
                downloadUrl = asset.BrowserDownloadUrl;
                size = asset.Size;
                sha256 = await ResolveAssetSha256Async(release.Assets, asset, canonical, proxyPort, ct).ConfigureAwait(false);
            }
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

    /// <summary>
    /// Lightweight version-only check for the active core (Fletch or Mihomo) used by the silent
    /// Dashboard indicator. Returns <c>HasUpdate = false</c> when no installed version is known.
    /// </summary>
    public async Task<UpdateCheckInfo> CheckCoreVersionUpdateAsync(
        string coreType,
        string? coreSource,
        string? currentVersion,
        int proxyPort,
        CancellationToken ct = default,
        string? overrideReleaseApiUrl = null)
    {
        var cleanCurrent = AppConstants.NormalizeVersionString(currentVersion)
            ?? currentVersion?.Trim().TrimStart('v', 'V')
            ?? "";
        if (string.IsNullOrWhiteSpace(cleanCurrent))
            return new UpdateCheckInfo { HasUpdate = false, CurrentVersion = "" };

        var normCore = AppConstants.NormalizeCoreType(coreType);
        var repo = normCore == AppConstants.CoreTypeFletch
            ? AppConstants.FletchCoreRepo
            : (string.Equals(coreSource, "official", StringComparison.OrdinalIgnoreCase)
                ? AppConstants.OfficialMihomoRepo
                : AppConstants.CustomMihomoRepo);

        string tag;
        GitHubReleaseDto? release;
        if (!string.IsNullOrWhiteSpace(overrideReleaseApiUrl))
        {
            var json = await DownloadStringAsync(overrideReleaseApiUrl, proxyPort, ct).ConfigureAwait(false);
            release = JsonSerializer.Deserialize(json, DartJsonContext.Default.GitHubReleaseDto)
                ?? throw new InvalidOperationException("Could not parse core release metadata.");
            tag = release.TagName ?? throw new InvalidOperationException("Core release metadata has no tag_name.");
        }
        else
        {
            (tag, release) = await ResolveLatestReleaseAsync(repo, proxyPort, ct).ConfigureAwait(false);
        }

        var cleanLatest = AppConstants.NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V');
        var hasUpdate = !string.IsNullOrWhiteSpace(cleanLatest) && CompareVersionTags(cleanLatest, cleanCurrent) > 0;

        return new UpdateCheckInfo
        {
            HasUpdate = hasUpdate,
            CurrentVersion = cleanCurrent,
            LatestVersion = cleanLatest,
            ReleasePageUrl = release?.HtmlUrl ?? $"https://github.com/{repo}/releases/latest"
        };
    }

    private static async Task<string?> ResolveAssetSha256Async(
        List<GitHubAssetDto> assets,
        GitHubAssetDto asset,
        string fallbackFileName,
        int proxyPort,
        CancellationToken ct)
    {
        var sha = FileUtils.NormalizeSha256(asset.Digest);
        if (sha != null) return sha;
        var sumsAsset = assets.FirstOrDefault(static a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase));
        if (sumsAsset?.BrowserDownloadUrl == null) return null;
        try
        {
            var sumsText = await DownloadStringAsync(sumsAsset.BrowserDownloadUrl, proxyPort, ct).ConfigureAwait(false);
            return ExtractChecksumFromSumsFile(sumsText, asset.Name ?? fallbackFileName);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> DownloadFletchCoreAsync(
        int proxyPort,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        Func<Task>? beforeCommitAsync = null,
        string? overrideReleaseApiUrl = null)
    {
        GitHubReleaseDto? rel = !string.IsNullOrWhiteSpace(overrideReleaseApiUrl)
            ? JsonSerializer.Deserialize(await DownloadStringAsync(overrideReleaseApiUrl, proxyPort, ct).ConfigureAwait(false), DartJsonContext.Default.GitHubReleaseDto)
            : await FetchGitHubLatestReleaseAsync(AppConstants.FletchCoreRepo, proxyPort, ct).ConfigureAwait(false);

        if (rel?.TagName == null || rel.Assets == null)
            throw new InvalidOperationException($"Could not fetch release metadata from {AppConstants.FletchCoreRepo}.");

        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";
        var ver = AppConstants.NormalizeVersionString(rel.TagName) ?? rel.TagName.TrimStart('v', 'V');
        var canonical = $"fletch-windows-{arch}-v{ver}.zip";
        var asset = FindFletchReleaseAsset(rel.Assets, arch, canonical)
            ?? throw new InvalidOperationException($"No matching Windows {arch} Fletch asset found in {rel.TagName}.");
        var expectedHash = await ResolveAssetSha256Async(rel.Assets, asset, canonical, proxyPort, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Fletch asset {asset.Name} does not include a trusted SHA-256 digest.");

        await DownloadAndCommitCoreArchiveAsync(
            repo: AppConstants.FletchCoreRepo,
            tagName: rel.TagName,
            asset: asset,
            expectedHash: expectedHash,
            useMirrorFallback: string.IsNullOrWhiteSpace(overrideReleaseApiUrl),
            exeFileName: AppConstants.FletchBinaryName,
            exePrefix: "fletch",
            probeArg: "--version",
            expectedVersionToken: "Fletch",
            targetDir: _coreManager.FletchDirectory,
            versionMarkerPath: _coreManager.FletchVersionMarkerPath,
            versionString: ver,
            proxyPort: proxyPort,
            progress: progress,
            beforeCommitAsync: beforeCommitAsync,
            ct: ct).ConfigureAwait(false);
        return ver;
    }

    private static GitHubAssetDto? FindFletchReleaseAsset(List<GitHubAssetDto> assets, string arch, string canonical) =>
        assets
            .Where(a => a.Name != null && a.BrowserDownloadUrl != null &&
                        a.Name.Contains("fletch", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
                        a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => string.Equals(a.Name, canonical, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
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

        var asset = rel.Assets
            .Where(a => a.Name != null && a.BrowserDownloadUrl != null &&
                        a.Name.Contains("mihomo", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.Contains("windows", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.Contains(arch, StringComparison.OrdinalIgnoreCase) &&
                        a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => string.Equals(a.Name, canonical, StringComparison.OrdinalIgnoreCase) ? 0
                : a.Name!.Contains("compatible", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"No matching Windows {arch} Mihomo asset found in {rel.TagName}.");

        var expectedHash = FileUtils.NormalizeSha256(asset.Digest)
            ?? throw new InvalidOperationException($"Mihomo asset {asset.Name} does not include a SHA-256 digest.");

        await DownloadAndCommitCoreArchiveAsync(
            repo: repo,
            tagName: rel.TagName,
            asset: asset,
            expectedHash: expectedHash,
            useMirrorFallback: false,
            exeFileName: AppConstants.MihomoBinaryName,
            exePrefix: "mihomo",
            probeArg: "-v",
            expectedVersionToken: null,
            targetDir: _coreManager.CoreDataDirectory,
            versionMarkerPath: null,
            versionString: ver,
            proxyPort: proxyPort,
            progress: progress,
            beforeCommitAsync: beforeCommitAsync,
            ct: ct).ConfigureAwait(false);
        return ver;
    }

    private async Task DownloadAndCommitCoreArchiveAsync(
        string repo,
        string tagName,
        GitHubAssetDto asset,
        string expectedHash,
        bool useMirrorFallback,
        string exeFileName,
        string exePrefix,
        string probeArg,
        string? expectedVersionToken,
        string targetDir,
        string? versionMarkerPath,
        string versionString,
        int proxyPort,
        IProgress<double>? progress,
        Func<Task>? beforeCommitAsync,
        CancellationToken ct)
    {
        var stageDir = Path.Combine(_coreManager.RuntimeDirectory, $".{exePrefix}-{Environment.ProcessId}-{Guid.NewGuid():N}"[..24]);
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
                    {
                        throw new InvalidOperationException($"Downloaded {exeFileName} failed version self-check.");
                    }
                }
                catch
                {
                    try { if (!probe.HasExited) probe.Kill(entireProcessTree: true); } catch { }
                    throw;
                }
            }

            if (beforeCommitAsync != null)
                await beforeCommitAsync().ConfigureAwait(false);

            Directory.CreateDirectory(targetDir);
            FileUtils.ReplaceFile(extractedExe, Path.Combine(targetDir, exeFileName));
            if (versionMarkerPath != null)
                FileUtils.WriteTextAtomic(versionMarkerPath, versionString);
            _coreManager.InvalidateBinaryCache();
        }
        finally
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    public async Task UpdateGeoDataAsync(
        int proxyPort,
        IProgress<double>? progress,
        Func<Task>? beforeCommitAsync,
        CancellationToken ct = default,
        string? targetCoreType = null)
    {
        var effectiveCore = AppConstants.NormalizeCoreType(targetCoreType ?? _coreManager.ActiveCoreType);
        if (effectiveCore == AppConstants.CoreTypeFletch)
        {
            await UpdateFletchGeoDataAsync(proxyPort, progress, beforeCommitAsync, ct).ConfigureAwait(false);
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _store.SetGeoTimestamps(attemptedAt: now);

        var rel = await FetchGitHubLatestReleaseAsync(AppConstants.GeoDataRepo, proxyPort, ct).ConfigureAwait(false);
        if (rel?.TagName == null || rel.Assets == null)
            throw new InvalidOperationException("Failed to fetch MetaCubeX/meta-rules-dat release metadata.");

        var files = new (string LocalName, string RemoteAsset)[]
        {
            ("geoip.dat", "geoip.dat"),
            ("geosite.dat", "geosite.dat"),
            ("country.mmdb", "country.mmdb"),
            ("ASN.mmdb", "GeoLite2-ASN.mmdb")
        };

        var stageDir = Path.Combine(_coreManager.RuntimeDirectory, $".geo-{Environment.ProcessId}-{Guid.NewGuid():N}"[..22]);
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

                string[] urls =
                [
                    asset.BrowserDownloadUrl!,
                    $"https://cdn.jsdelivr.net/gh/{AppConstants.GeoDataRepo}@{rel.TagName}/{remoteName}",
                    $"https://fastly.jsdelivr.net/gh/{AppConstants.GeoDataRepo}@{rel.TagName}/{remoteName}"
                ];

                var stagedFile = Path.Combine(stageDir, localName);
                Exception? lastErr = null;
                var succeeded = false;

                foreach (var url in urls)
                {
                    try
                    {
                        var fileIndex = i;
                        var subProgress = progress == null
                            ? null
                            : new Progress<double>(p => progress.Report((fileIndex + p) / files.Length));
                        await DownloadFileAsync(url, stagedFile, proxyPort, subProgress, ct).ConfigureAwait(false);
                        if (!FileUtils.IsValidGeoDataFile(stagedFile))
                            throw new InvalidDataException($"{localName} failed binary structure check.");
                        await FileUtils.VerifyFileSha256Async(stagedFile, digest, localName, ct).ConfigureAwait(false);
                        succeeded = true;
                        break;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        lastErr = ex;
                        FileUtils.TryDelete(stagedFile);
                    }
                }

                if (!succeeded)
                    throw lastErr ?? new InvalidOperationException($"Failed to download {localName}.");
            }

            // Batch commit (stop live core if needed so Windows does not reject replacing open .mmdb/.dat files)
            if (beforeCommitAsync != null)
                await beforeCommitAsync().ConfigureAwait(false);

            var meta = LoadExistingGeoMeta();
            var updatedTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var (localName, _) in files)
            {
                FileUtils.ReplaceFile(
                    Path.Combine(stageDir, localName),
                    Path.Combine(_coreManager.CoreDataDirectory, localName));
                meta[localName] = new Dictionary<string, long> { ["updatedAt"] = updatedTs };
            }

            FileUtils.WriteTextAtomic(
                Path.Combine(_coreManager.CoreDataDirectory, "geodata-meta.json"),
                JsonSerializer.Serialize(meta, DartJsonContext.Compact.DictionaryStringDictionaryStringInt64));
            _store.SetGeoTimestamps(updatedAt: updatedTs, attemptedAt: updatedTs);
            progress?.Report(1.0);
        }
        finally
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    private async Task UpdateFletchGeoDataAsync(
        int proxyPort,
        IProgress<double>? progress,
        Func<Task>? beforeCommitAsync,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _store.SetGeoTimestamps(attemptedAt: now);

        var rel = await FetchGitHubLatestReleaseAsync(AppConstants.FletchGeoDataRepo, proxyPort, ct).ConfigureAwait(false);
        if (rel?.TagName == null || rel.Assets == null)
            throw new InvalidOperationException($"Failed to fetch {AppConstants.FletchGeoDataRepo} release metadata.");

        string? sumsText = null;
        var sumsAsset = rel.Assets.FirstOrDefault(a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a.Name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase));
        if (sumsAsset?.BrowserDownloadUrl != null)
        {
            try
            {
                sumsText = await DownloadStringAsync(sumsAsset.BrowserDownloadUrl, proxyPort, ct).ConfigureAwait(false);
            }
            catch { }
        }

        var zstAsset = rel.Assets.FirstOrDefault(a =>
                string.Equals(a.Name, AppConstants.FletchGeoDataArchiveName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"{AppConstants.FletchGeoDataRepo} release {rel.TagName} is missing {AppConstants.FletchGeoDataArchiveName}.");
        var zstDigest = FileUtils.NormalizeSha256(zstAsset.Digest)
            ?? (sumsText != null ? ExtractChecksumFromSumsFile(sumsText, AppConstants.FletchGeoDataArchiveName) : null)
            ?? throw new InvalidOperationException($"Release asset {AppConstants.FletchGeoDataArchiveName} has no trusted SHA-256 digest.");

        var stageDir = Path.Combine(_coreManager.RuntimeDirectory, $".fgeo-{Environment.ProcessId}-{Guid.NewGuid():N}"[..22]);
        Directory.CreateDirectory(stageDir);

        try
        {
            // Download & verify fletch.fgd.zst (unified Fletch rule database), then unpack via `fletch.exe geodata unpack`
            var stagedZst = Path.Combine(stageDir, AppConstants.FletchGeoDataArchiveName);
            await DownloadVerifiedReleaseAssetAsync(
                AppConstants.FletchGeoDataRepo,
                rel.TagName,
                zstAsset,
                zstDigest,
                stagedZst,
                proxyPort,
                progress == null ? null : new Progress<double>(p => progress.Report(p * 0.90)),
                ct).ConfigureAwait(false);

            var stagedFgd = Path.Combine(stageDir, AppConstants.FletchGeoDataFileName);
            await _coreManager.UnpackFletchGeoDataOfflineAsync(stagedZst, stagedFgd, ct).ConfigureAwait(false);
            if (!FileUtils.IsValidFletchGeoFile(stagedFgd))
                throw new InvalidDataException("Unpacked fletch.fgd failed binary header check.");
            progress?.Report(0.95);

            if (beforeCommitAsync != null)
                await beforeCommitAsync().ConfigureAwait(false);

            Directory.CreateDirectory(_coreManager.CoreDataDirectory);
            var liveFletch = _coreManager.IsRunning && _coreManager.ActiveCoreType == AppConstants.CoreTypeFletch;
            if (liveFletch)
            {
                // Stage alongside active mmap file so POST /fletch/geodata/reload can drop views & swap atomically.
                FileUtils.ReplaceFile(stagedFgd, Path.Combine(_coreManager.CoreDataDirectory, "fletch.fgd.stage"));
                // Defer timestamp/meta commit to DartController when running under a coordinated commit callback,
                // so a canceled reload does not mark stale files as updated.
                if (beforeCommitAsync == null)
                    CommitFletchGeoDataTimestamp();
            }
            else
            {
                FileUtils.ReplaceFile(stagedFgd, _coreManager.FletchGeoDataPath);
                CommitFletchGeoDataTimestamp();
            }
            progress?.Report(1.0);
        }
        finally
        {
            try { Directory.Delete(stageDir, recursive: true); } catch { }
        }
    }

    public void CommitFletchGeoDataTimestamp()
    {
        var meta = LoadExistingGeoMeta();
        var updatedTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        meta[AppConstants.FletchGeoDataFileName] = new Dictionary<string, long> { ["updatedAt"] = updatedTs };

        FileUtils.WriteTextAtomic(
            Path.Combine(_coreManager.CoreDataDirectory, "geodata-meta.json"),
            JsonSerializer.Serialize(meta, DartJsonContext.Compact.DictionaryStringDictionaryStringInt64));
        _store.SetGeoTimestamps(updatedAt: updatedTs, attemptedAt: updatedTs);
    }

    private async Task DownloadVerifiedReleaseAssetAsync(
        string repo,
        string tagName,
        GitHubAssetDto asset,
        string expectedSha256,
        string destinationPath,
        int proxyPort,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var remoteName = asset.Name!;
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
                await FileUtils.VerifyFileSha256Async(destinationPath, expectedSha256, remoteName, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                lastErr = ex;
                FileUtils.TryDelete(destinationPath);
            }
        }
        throw lastErr ?? new InvalidOperationException($"Failed to download {remoteName} from {repo}.");
    }

    private Dictionary<string, Dictionary<string, long>> LoadExistingGeoMeta()
    {
        try
        {
            var path = Path.Combine(_coreManager.CoreDataDirectory, "geodata-meta.json");
            if (File.Exists(path))
            {
                var parsed = JsonSerializer.Deserialize(
                    File.ReadAllText(path),
                    DartJsonContext.Default.DictionaryStringDictionaryStringInt64);
                if (parsed != null)
                    return new Dictionary<string, Dictionary<string, long>>(parsed, StringComparer.Ordinal);
            }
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
            !doc.RootElement.TryGetProperty("versions", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) results.Add(s);
            }
            else if (item.ValueKind == JsonValueKind.Object &&
                     item.TryGetProperty("version", out var vProp) &&
                     vProp.ValueKind == JsonValueKind.String)
            {
                var s = vProp.GetString();
                if (!string.IsNullOrWhiteSpace(s)) results.Add(s);
            }
        }
        return results;
    }

    private async Task<(string Tag, GitHubReleaseDto? Release)> ResolveLatestReleaseAsync(string repo, int proxyPort, CancellationToken ct)
    {
        try
        {
            var rel = await FetchGitHubLatestReleaseAsync(repo, proxyPort, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(rel?.TagName))
                return (rel.TagName, rel);
        }
        catch { }

        var jsdJson = await DownloadStringAsync($"https://data.jsdelivr.com/v1/packages/gh/{repo}", proxyPort, ct).ConfigureAwait(false);
        var best = ExtractJsDelivrVersions(jsdJson)
            .Where(v => ParseTag(v) != null)
            .OrderByDescending(v => v, Comparer<string>.Create(CompareVersionTags))
            .FirstOrDefault()
            ?? throw new InvalidOperationException($"Unable to resolve latest version for {repo}.");
        return (best, null);
    }

    private static async Task<GitHubReleaseDto?> FetchGitHubLatestReleaseAsync(string repo, int proxyPort, CancellationToken ct)
    {
        var json = await DownloadStringAsync($"https://api.github.com/repos/{repo}/releases/latest", proxyPort, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json, DartJsonContext.Default.GitHubReleaseDto);
    }

    private static string? ExtractChecksumFromSumsFile(string sumsContent, string fileName)
    {
        foreach (var rawLine in sumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                var fileToken = parts[^1].TrimStart('*');
                if (string.Equals(fileToken, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    var norm = FileUtils.NormalizeSha256(parts[0]);
                    if (norm != null) return norm;
                }
            }
        }
        return null;
    }

    private static bool ShouldUseLocalProxy(string url, int proxyPort)
    {
        if (proxyPort <= 0) return false;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback)
            return false;
        return true;
    }

    private static HttpClient RentOrCreateClient(int proxyPort, bool isDownload, out HttpClient? owned)
    {
        if (proxyPort <= 0)
        {
            owned = null;
            return isDownload ? DirectDownloadClient : DirectMetaClient;
        }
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
        {
            foreach (var (k, v) in headers)
                req.Headers.TryAddWithoutValidation(k, v);
        }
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

    public static Task<string> DownloadStringAsync(string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        ExecuteWithProxyFallbackAsync(url, proxyPort, p => DownloadStringCoreAsync(url, p, headers, ct), ct);

    public static Task<byte[]> DownloadBytesAsync(string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        ExecuteWithProxyFallbackAsync(url, proxyPort, p => DownloadBytesCoreAsync(url, p, headers, ct), ct);

    private static async Task<string> DownloadStringCoreAsync(string url, int proxyPort, IDictionary<string, string>? headers, CancellationToken ct)
    {
        var client = RentOrCreateClient(proxyPort, isDownload: false, out var owned);
        try
        {
            using var req = BuildDownloadRequest(url, headers, "application/vnd.github+json, */*");
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(TimeSpan.FromSeconds(25));
            try
            {
                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, totalCts.Token).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                return await resp.Content.ReadAsStringAsync(totalCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out downloading metadata from {url}.");
            }
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static async Task<byte[]> DownloadBytesCoreAsync(string url, int proxyPort, IDictionary<string, string>? headers, CancellationToken ct)
    {
        var client = RentOrCreateClient(proxyPort, isDownload: true, out var owned);
        try
        {
            using var req = BuildDownloadRequest(url, headers);
            using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            totalCts.CancelAfter(TimeSpan.FromMinutes(2));
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, totalCts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            return await resp.Content.ReadAsByteArrayAsync(totalCts.Token).ConfigureAwait(false);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    public static async Task DownloadFileAsync(
        string url,
        string destinationPath,
        int proxyPort,
        IProgress<double>? progress,
        CancellationToken ct,
        IDictionary<string, string>? headers = null)
    {
        await ExecuteWithProxyFallbackAsync(url, proxyPort, async p =>
        {
            await DownloadFileCoreAsync(url, destinationPath, p, progress, headers, ct).ConfigureAwait(false);
            return 0;
        }, ct).ConfigureAwait(false);
    }

    private static async Task DownloadFileCoreAsync(
        string url,
        string destinationPath,
        int proxyPort,
        IProgress<double>? progress,
        IDictionary<string, string>? headers,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var partPath = FileUtils.UniqueSibling(destinationPath, "part");

        try
        {
            var client = RentOrCreateClient(proxyPort, isDownload: true, out var owned);
            try
            {
                using var req = BuildDownloadRequest(url, headers);
                using var totalCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                totalCts.CancelAfter(TimeSpan.FromMinutes(5));

                try
                {
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, totalCts.Token).ConfigureAwait(false);
                    resp.EnsureSuccessStatusCode();
                    var totalBytes = resp.Content.Headers.ContentLength ?? -1L;

                    await using (var netStream = await resp.Content.ReadAsStreamAsync(totalCts.Token).ConfigureAwait(false))
                    await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        var buffer = ArrayPool<byte>.Shared.Rent(65536);
                        try
                        {
                            long received = 0;
                            while (true)
                            {
                                using var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
                                chunkCts.CancelAfter(TimeSpan.FromSeconds(30));
                                var read = await netStream.ReadAsync(buffer.AsMemory(0, 65536), chunkCts.Token).ConfigureAwait(false);
                                if (read <= 0) break;

                                received += read;
                                if (received > 512L * 1024 * 1024)
                                    throw new InvalidDataException("Download exceeds 512 MB safety limit.");
                                await fileStream.WriteAsync(buffer.AsMemory(0, read), totalCts.Token).ConfigureAwait(false);
                                if (totalBytes > 0)
                                    progress?.Report(Math.Clamp((double)received / totalBytes, 0, 1));
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"Timed out downloading file from {url}.");
                }
            }
            finally
            {
                owned?.Dispose();
            }

            FileUtils.ReplaceFile(partPath, destinationPath);
        }
        finally
        {
            FileUtils.TryDelete(partPath);
        }
    }
}
