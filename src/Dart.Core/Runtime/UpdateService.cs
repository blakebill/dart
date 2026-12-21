using System.Buffers;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dart.Core.Models;
using Dart.Core.Storage;
using Fu = Dart.Core.Storage.FileUtils;
using Jc = Dart.Core.Serialization.DartJsonContext;
using static System.IO.Path;
using static Dart.Core.Models.AppConstants;
using static Dart.Core.Runtime.Rt;

namespace Dart.Core.Runtime;

public sealed partial class UpdateService(AppStore store, CoreManager coreManager) {
    internal static string? LoopbackTestPinnedCertSha256 { get; set; }
    private static readonly HttpClient DirectMeta = CreateClient(0, false), DirectDl = CreateClient(0, true);
    private static readonly Lock ProxyLock = new(); private static (int Port, HttpClient Meta, HttpClient Dl)? _proxyClients;
    internal static string GetFletchArch(Architecture arch) => arch == Architecture.Arm64 ? "arm64" : "amd64";
    internal static (string Primary, string? Legacy) GetAppInstallerAssetNames(Architecture arch, string cleanVersion) =>
        arch == Architecture.Arm64 ? ("Dart-win-arm64-Setup.exe", null) : ("Dart-win-Setup.exe", $"Dart.Setup.{cleanVersion}.exe");
    private static string FletchArch => GetFletchArch(RuntimeInformation.OSArchitecture);
    [GeneratedRegex(@"^v?(\d+)\.(\d+)\.(\d+)(?:-(.+))?$")] private static partial Regex SemverTagRegex();
    [GeneratedRegex(@"^dart\.(\d+)$", RegexOptions.IgnoreCase)] private static partial Regex DartSuffixRegex();
    internal static HttpClient GetHttpClient(int proxyPort, bool isDownload) {
        if (proxyPort <= 0) return isDownload ? DirectDl : DirectMeta;
        lock (ProxyLock) {
            if (_proxyClients is not { } cur || cur.Port != proxyPort)
                _proxyClients = cur = (proxyPort, CreateClient(proxyPort, false), CreateClient(proxyPort, true));
            return isDownload ? cur.Dl : cur.Meta;
        }
    }
    private static HttpClient CreateClient(int port, bool dl) {
        var h = new SocketsHttpHandler {
            AutomaticDecompression = dl ? DecompressionMethods.None : DecompressionMethods.All, UseProxy = port > 0,
            Proxy = port > 0 ? new WebProxy($"http://127.0.0.1:{port}") : null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromSeconds(dl ? 15 : 12)
        };
        if (port <= 0) h.SslOptions.RemoteCertificateValidationCallback = static (s, cert, _, err) => err == SslPolicyErrors.None
            || (LoopbackTestPinnedCertSha256 is { } pin && cert != null
                && (s is SslStream { TargetHostName: "127.0.0.1" or "localhost" or "::1" }
                    || s is HttpRequestMessage { RequestUri.IsLoopback: true })
                && EqIc(cert.GetCertHashString(HashAlgorithmName.SHA256), pin));
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(dl ? 300 : 20) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "dart"); return c;
    }
    public static int CompareVersionTags(string? leftRaw, string? rightRaw) {
        var (l, r) = (ParseTag(leftRaw), ParseTag(rightRaw));
        if (l == null || r == null) return ScIc.Compare(leftRaw ?? "", rightRaw ?? "");
        return (l.Value.Maj, l.Value.Min, l.Value.Pat, l.Value.Rank, l.Value.Rev)
            .CompareTo((r.Value.Maj, r.Value.Min, r.Value.Pat, r.Value.Rank, r.Value.Rev)) is not 0 and var c
            ? c : ScIc.Compare(l.Value.Suf, r.Value.Suf);
    }
    private static (int Maj, int Min, int Pat, int Rank, int Rev, string Suf)? ParseTag(string? raw) {
        if (Blank(raw) || SemverTagRegex().Match(raw.Trim()) is not { Success: true } m
            || !int.TryParse(m.Groups[1].Value, out var a) || !int.TryParse(m.Groups[2].Value, out var b)
            || !int.TryParse(m.Groups[3].Value, out var c)) return null;
        var suf = m.Groups[4].Value;
        return suf.Length == 0 ? (a, b, c, 1, 0, "")
            : DartSuffixRegex().Match(suf) is { Success: true } dm && int.TryParse(dm.Groups[1].Value, out var rev)
                ? (a, b, c, 2, rev, suf) : (a, b, c, 0, 0, suf);
    }
    private static UpdateCheckInfo MakeInfo(bool hasUp, string cur, string latest, string? url, string? sha, long? sz,
        string? html, string repo) => new() { HasUpdate = hasUp, CurrentVersion = cur, LatestVersion = latest,
        DownloadUrl = url, Sha256 = sha, AssetSize = sz, ReleasePageUrl = html ?? $"https://github.com/{repo}/releases/latest" };
    public async Task<UpdateCheckInfo> CheckAppUpdateAsync(int proxyPort, CancellationToken ct = default) {
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(GitHubRepo, proxyPort, ct));
        var clean = tag.TrimStart('v'); var (vName, legName) = GetAppInstallerAssetNames(RuntimeInformation.OSArchitecture, clean);
        string? url = null, sha = null; long? size = null;
        if (rel?.Assets != null) {
            var exe = rel.Assets.FirstOrDefault(a => EqIc(a.Name, vName))
                ?? (legName != null ? rel.Assets.FirstOrDefault(a => EqIc(a.Name, legName)) : null);
            if (exe != null) (url, size) = (exe.BrowserDownloadUrl, exe.Size);
            sha = await CA(ResolveShaAsync(rel.Assets, exe, exe?.Name ?? vName, proxyPort, ct, legName));
        } else await CA(TryAsync(async () => {
            var bUrl = $"https://github.com/{GitHubRepo}/releases/download/v{clean}";
            var sums = await CA(DownloadStringAsync($"{bUrl}/SHA256SUMS.txt", proxyPort, ct));
            foreach (var nm in (ReadOnlySpan<string>)[vName, legName ?? ""])
                if (nm.Length > 0 && ExtractChecksum(sums, nm) is { } s) { (sha, url) = (s, $"{bUrl}/{nm}"); break; }
        }));
        return MakeInfo(CompareVersionTags(clean, AppVersion) > 0, AppVersion, clean, url, sha, size, rel?.HtmlUrl, GitHubRepo);
    }
    public async Task<string> DownloadVerifiedAppInstallerAsync(UpdateCheckInfo info, int proxyPort,
        IProgress<double>? progress = null, CancellationToken ct = default) {
        if (string.IsNullOrEmpty(info.DownloadUrl) || string.IsNullOrEmpty(info.LatestVersion) || string.IsNullOrEmpty(info.Sha256))
            throw new InvalidOperationException(string.IsNullOrEmpty(info.DownloadUrl) || string.IsNullOrEmpty(info.LatestVersion)
                ? "No installer download URL available." : "Release installer has no trusted SHA-256 digest.");
        var archSfx = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? ".arm64" : "";
        var dest = Combine(GetTempPath(), $"Dart.Setup.{info.LatestVersion}{archSfx}.exe"); var part = Fu.UniqueSibling(dest, "part");
        try {
            await CA(DownloadFileAsync(info.DownloadUrl, part, proxyPort, progress, ct));
            if (info.AssetSize is > 0 && new FileInfo(part).Length != info.AssetSize.Value)
                throw new InvalidDataException("Downloaded installer size does not match release metadata.");
            if (!Fu.IsValidPeExecutable(part)) throw new InvalidDataException("Downloaded installer failed PE executable validation.");
            await CA(Fu.VerifyFileSha256Async(part, info.Sha256, GetFileName(dest), ct)); Fu.ReplaceFile(part, dest); return dest;
        } catch { Fu.TryDelete(part); throw; }
    }
    public async Task<UpdateCheckInfo> CheckFletchCoreUpdateAsync(string? currentVersion, int proxyPort,
        CancellationToken ct = default, string? overrideReleaseApiUrl = null) {
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(FletchCoreRepo, proxyPort, ct, overrideReleaseApiUrl));
        var (latest, cur) = (NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V'), NormalizeVersionString(currentVersion) ?? "");
        var (arch, canonical) = (FletchArch, $"fletch-windows-{FletchArch}-v{latest}.zip");
        var a = rel?.Assets != null ? FindFletchZip(rel.Assets, arch, canonical) : null;
        var sha = a != null ? await CA(ResolveShaAsync(rel!.Assets!, a, canonical, proxyPort, ct)) : null;
        return MakeInfo(Blank(cur) || CompareVersionTags(latest, cur) > 0,
            cur, latest, a?.BrowserDownloadUrl, sha, a?.Size, rel?.HtmlUrl, FletchCoreRepo);
    }
    internal Func<Func<Task>?, CancellationToken, Task>? UpdateGeoDataTestHook { get; set; }
    internal Func<Func<Task>?, CancellationToken, Task<string>>? DownloadFletchCoreTestHook { get; set; }

    public async Task<string> DownloadFletchCoreAsync(int proxyPort, IProgress<double>? progress = null,
        CancellationToken ct = default, Func<Task>? beforeCommitAsync = null, string? overrideReleaseApiUrl = null) {
        if (DownloadFletchCoreTestHook is { } testHook) return await CA(testHook(beforeCommitAsync, ct));
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(FletchCoreRepo, proxyPort, ct, overrideReleaseApiUrl));
        var (arch, ver) = (FletchArch, NormalizeVersionString(tag) ?? tag.TrimStart('v', 'V'));
        var canonical = $"fletch-windows-{arch}-v{ver}.zip";
        var (asset, hash) = await CA(RequireAssetAsync(FletchCoreRepo, tag, rel, a => FindFletchZip(a, arch, canonical),
            tag[0] is 'v' or 'V' ? [tag] : [$"v{ver}", tag], canonical, proxyPort, ct));
        return await CA(WithStageDirAsync(".fletch", async dir => {
            var zip = Combine(dir, asset.Name!);
            await CA(DownloadVerifiedAsync(asset.BrowserDownloadUrl!, hash, zip, asset.Name!, proxyPort, progress, ct));
            ZipFile.ExtractToDirectory(zip, dir, true);
            var exe = Directory.EnumerateFiles(dir, "*.exe", SearchOption.AllDirectories)
                .OrderBy(static p => EqIc(GetFileName(p), FletchBinaryName) ? 0 : 1)
                .FirstOrDefault(static p => GetFileName(p).StartsWith("fletch", IC))
                ?? throw new FileNotFoundException($"{FletchBinaryName} was not found inside the downloaded archive.");
            if (!Fu.IsValidPeExecutable(exe, 512 * 1024))
                throw new InvalidDataException($"Extracted {FletchBinaryName} is not a valid Windows executable.");
            var (code, vOut, _) = await CA(CoreManager.RunCapturedProcessAsync(exe, ["--version"], 5000, ct));
            if (code != 0 || Blank(vOut) || !vOut.Contains("Fletch", IC))
                throw new InvalidOperationException($"Downloaded {FletchBinaryName} failed version self-check.");
            if (beforeCommitAsync != null) await CA(beforeCommitAsync());
            Directory.CreateDirectory(coreManager.FletchDirectory);
            var targetBin = Combine(coreManager.FletchDirectory, FletchBinaryName);
            var backedUp = false;
            if (File.Exists(targetBin) && Fu.IsValidPeExecutable(targetBin, 512 * 1024)) {
                CopyFileAtomic(targetBin, coreManager.FletchPreviousBinaryPath);
                if (File.Exists(coreManager.FletchVersionMarkerPath))
                    Try(() => CopyFileAtomic(coreManager.FletchVersionMarkerPath, coreManager.FletchPreviousVersionMarkerPath));
                else Fu.TryDelete(coreManager.FletchPreviousVersionMarkerPath);
                backedUp = true;
            }
            try {
                Fu.ReplaceFile(exe, targetBin);
                Fu.WriteTextAtomic(coreManager.FletchVersionMarkerPath, ver); coreManager.InvalidateBinaryCache(); return ver;
            } catch {
                if (backedUp && File.Exists(coreManager.FletchPreviousBinaryPath)) Try(() => {
                    Fu.ReplaceFile(coreManager.FletchPreviousBinaryPath, targetBin);
                    if (File.Exists(coreManager.FletchPreviousVersionMarkerPath))
                        Fu.ReplaceFile(coreManager.FletchPreviousVersionMarkerPath, coreManager.FletchVersionMarkerPath);
                    coreManager.InvalidateBinaryCache();
                });
                throw;
            }
        }));
    }
    public bool BackupCurrentGeoDataForRollback() {
        var cur = coreManager.FletchGeoDataPath;
        if (!File.Exists(cur) || !Fu.IsValidFletchGeoFile(cur)) return false;
        Directory.CreateDirectory(coreManager.CoreDataDirectory);
        CopyFileAtomic(cur, coreManager.FletchPreviousGeoDataPath);
        return true;
    }
    public async Task UpdateGeoDataAsync(
        int proxyPort, IProgress<double>? progress, Func<Task>? beforeCommitAsync, CancellationToken ct = default) {
        if (UpdateGeoDataTestHook is { } testHook) { await CA(testHook(beforeCommitAsync, ct)); return; }
        store.SetGeoTimestamps(attemptedAt: NowMs());
        var (tag, rel) = await CA(ResolveLatestReleaseAsync(FletchGeoDataRepo, proxyPort, ct));
        var (zst, digest) = await CA(RequireAssetAsync(FletchGeoDataRepo, tag, rel,
            static a => a.FirstOrDefault(static x => Eq(x.Name, FletchGeoDataArchiveName)),
            tag[0] is 'v' or 'V' ? [tag, tag.TrimStart('v', 'V')] : [tag, $"v{tag}"], FletchGeoDataArchiveName, proxyPort, ct));
        await CA(WithStageDirAsync(".fgeo", async dir => {
            var (stagedZst, stagedFgd) = (Combine(dir, FletchGeoDataArchiveName), Combine(dir, FletchGeoDataFileName));
            await CA(DownloadVerifiedAsync(zst.BrowserDownloadUrl!, digest, stagedZst, FletchGeoDataArchiveName, proxyPort,
                progress == null ? null : new Progress<double>(p => progress.Report(p * 0.90)), ct));
            await CA(coreManager.UnpackFletchGeoDataOfflineAsync(stagedZst, stagedFgd, ct));
            if (!Fu.IsValidFletchGeoFile(stagedFgd)) throw new InvalidDataException("Unpacked fletch.fgd failed binary header check.");
            progress?.Report(0.95); if (beforeCommitAsync != null) await CA(beforeCommitAsync());
            Directory.CreateDirectory(coreManager.CoreDataDirectory);
            if (coreManager.IsRunning) Fu.ReplaceFile(stagedFgd, Combine(coreManager.CoreDataDirectory, "fletch.fgd.stage"));
            else {
                var backedUp = BackupCurrentGeoDataForRollback();
                try { Fu.ReplaceFile(stagedFgd, coreManager.FletchGeoDataPath); }
                catch {
                    if (backedUp && File.Exists(coreManager.FletchPreviousGeoDataPath))
                        Try(() => Fu.ReplaceFile(coreManager.FletchPreviousGeoDataPath, coreManager.FletchGeoDataPath));
                    throw;
                }
            }
            if (!coreManager.IsRunning || beforeCommitAsync == null) CommitFletchGeoDataTimestamp();
            progress?.Report(1.0); return 0;
        }));
    }
    private static void CopyFileAtomic(string sourcePath, string targetPath) {
        var tmp = Fu.UniqueSibling(targetPath, "bak");
        try { File.Copy(sourcePath, tmp, true); Fu.ReplaceFile(tmp, targetPath); }
        finally { Fu.TryDelete(tmp); }
    }
    public void CommitFletchGeoDataTimestamp() { var ts = NowMs(); store.SetGeoTimestamps(updatedAt: ts, attemptedAt: ts); }
    private async Task<T> WithStageDirAsync<T>(string prefix, Func<string, Task<T>> action) {
        var dir = Combine(coreManager.RuntimeDirectory, $"{prefix}-{Environment.ProcessId}-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(dir); try { return await CA(action(dir)); } finally { Try(() => Directory.Delete(dir, true)); }
    }
    private static async Task<(GitHubAssetDto Asset, string Sha256)> RequireAssetAsync(string repo, string tag, GitHubReleaseDto? rel,
        Func<List<GitHubAssetDto>, GitHubAssetDto?> find, string[] tagCands, string canonical, int proxyPort, CancellationToken ct) {
        if (rel?.Assets != null) {
            var asset = find(rel.Assets) ?? throw new InvalidOperationException($"{repo} release {tag} is missing {canonical}.");
            var sha = await CA(ResolveShaAsync(rel.Assets, asset, canonical, proxyPort, ct))
                ?? throw new InvalidOperationException($"Release asset {asset.Name} has no trusted SHA-256 digest.");
            return (asset, sha);
        }
        Exception? lastErr = null;
        foreach (var cand in tagCands) {
            var bUrl = $"https://github.com/{repo}/releases/download/{cand}";
            foreach (var f in (ReadOnlySpan<string>)["SHA256SUMS.txt", "SHA256SUMS"]) try {
                if (ExtractChecksum(await CA(DownloadStringAsync($"{bUrl}/{f}", proxyPort, ct)), canonical) is { } sha)
                    return (new() { Name = canonical, BrowserDownloadUrl = $"{bUrl}/{canonical}" }, sha);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch (Exception ex) { lastErr = ex; }
        }
        throw lastErr ?? new InvalidOperationException($"Release asset {canonical} in {repo} has no trusted SHA-256 digest.");
    }
    private static async Task<string?> ResolveShaAsync(List<GitHubAssetDto> list, GitHubAssetDto? asset, string fbName,
        int proxyPort, CancellationToken ct, string? alt = null) => Fu.NormalizeSha256(asset?.Digest)
        ?? (list.FirstOrDefault(static a => EqIc(a.Name, "SHA256SUMS.txt") || EqIc(a.Name, "SHA256SUMS"))?.BrowserDownloadUrl is { } u
            ? await CA(TryAsync(async () => {
                var txt = await CA(DownloadStringAsync(u, proxyPort, ct));
                return ExtractChecksum(txt, asset?.Name ?? fbName) ?? (alt != null ? ExtractChecksum(txt, alt) : null);
            })) : null);
    private static GitHubAssetDto? FindFletchZip(List<GitHubAssetDto> assets, string arch, string canonical) =>
        assets.Where(a => a.Name != null && a.BrowserDownloadUrl != null && a.Name.Contains("fletch", IC)
            && a.Name.Contains("windows", IC) && a.Name.Contains(arch, IC) && a.Name.EndsWith(".zip", IC))
            .OrderBy(a => EqIc(a.Name, canonical) ? 0 : 1).FirstOrDefault();
    private static async Task DownloadVerifiedAsync(string url, string sha, string dest, string label, int port, IProgress<double>? p,
        CancellationToken ct) {
        try { await CA(DownloadFileAsync(url, dest, port, p, ct)); await CA(Fu.VerifyFileSha256Async(dest, sha, label, ct)); }
        catch { Fu.TryDelete(dest); throw; }
    }
    public static List<string> ExtractJsDelivrVersions(string json) {
        if (Blank(json)) return []; using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("versions", out var arr)
            && arr.ValueKind == JsonValueKind.Array ? [.. arr.EnumerateArray().Select(static it =>
                it.ValueKind == JsonValueKind.String ? it.GetString() : it.ValueKind == JsonValueKind.Object
                    && it.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null)
                .Where(static s => HasText(s)).Select(static s => s!)] : [];
    }
    private static async Task<(string Tag, GitHubReleaseDto? Release)> ResolveLatestReleaseAsync(
        string repo, int proxyPort, CancellationToken ct, string? overrideUrl = null) {
        async Task<GitHubReleaseDto?> GetRel(string u) =>
            JsonSerializer.Deserialize(await CA(DownloadStringAsync(u, proxyPort, ct)), Jc.Default.GitHubReleaseDto);
        if (HasText(overrideUrl)) return await CA(GetRel(overrideUrl)) is { } r
            ? (r.TagName ?? throw new InvalidOperationException("Release metadata has no tag_name."), r)
            : throw new InvalidOperationException("Could not parse release metadata.");
        if (await CA(TryAsync(() => GetRel($"https://api.github.com/repos/{repo}/releases/latest"))) is { TagName.Length: > 0 } rel2)
            return (rel2.TagName, rel2);
        var jsd = await CA(DownloadStringAsync($"https://data.jsdelivr.com/v1/packages/gh/{repo}", proxyPort, ct));
        return (ExtractJsDelivrVersions(jsd).Where(static v => ParseTag(v) != null)
            .OrderByDescending(static v => v, Comparer<string>.Create(CompareVersionTags)).FirstOrDefault()
            ?? throw new InvalidOperationException($"Unable to resolve latest version for {repo}."), null);
    }
    private static string? ExtractChecksum(string sums, string fileName) => sums
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(static l => l.Trim().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        .Where(p => p.Length >= 2 && EqIc(p[^1].TrimStart('*'), fileName))
        .Select(static p => Fu.NormalizeSha256(p[0])).FirstOrDefault(static h => h != null);
    public static async Task<T> ExecuteWithProxyFallbackAsync<T>(
        string url, int proxyPort, Func<int, Task<T>> action, CancellationToken ct) {
        if (proxyPort > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.IsLoopback))
            try { return await CA(action(proxyPort)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { }
        return await CA(action(0));
    }
    private static Task<T> FetchAsync<T>(string url, int proxyPort, bool isDl, int timeoutSec, IDictionary<string, string>? hdrs,
        string? defAccept, string? timeoutLbl, Func<HttpResponseMessage, CancellationToken, Task<T>> handle, CancellationToken ct) =>
        ExecuteWithProxyFallbackAsync(url, proxyPort, async port => {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (hdrs != null) foreach (var (k, v) in hdrs) req.Headers.TryAddWithoutValidation(k, v);
            if (defAccept != null && hdrs?.ContainsKey("Accept") != true) req.Headers.TryAddWithoutValidation("Accept", defAccept);
            using var cts = TimeoutCts(timeoutSec * 1000, ct);
            try {
                using var resp = await CA(GetHttpClient(port, isDl).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token));
                resp.EnsureSuccessStatusCode(); return await CA(handle(resp, cts.Token));
            } catch (OperationCanceledException) when (timeoutLbl != null && !ct.IsCancellationRequested)
                { throw new TimeoutException($"Timed out downloading {timeoutLbl} from {url}."); }
        }, ct);
    public static Task<string> DownloadStringAsync(string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        FetchAsync(url, proxyPort, false, 25, headers, "application/vnd.github+json, */*", "metadata",
            static (r, t) => r.Content.ReadAsStringAsync(t), ct);
    public static Task<byte[]> DownloadBytesAsync(string url, int proxyPort, CancellationToken ct, IDictionary<string, string>? headers = null) =>
        FetchAsync(url, proxyPort, true, 120, headers, null, null, static (r, t) => r.Content.ReadAsByteArrayAsync(t), ct);
    public static Task DownloadFileAsync(string url, string destinationPath, int proxyPort, IProgress<double>? progress,
        CancellationToken ct, IDictionary<string, string>? headers = null) =>
        FetchAsync(url, proxyPort, true, 300, headers, null, "file", async (resp, tok) => {
            if (GetDirectoryName(destinationPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            var (part, total) = (Fu.UniqueSibling(destinationPath, "part"), resp.Content.Headers.ContentLength ?? -1L);
            var buf = ArrayPool<byte>.Shared.Rent(65536);
            try {
                await using (var net = await CA(resp.Content.ReadAsStreamAsync(tok)))
                await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    for (long rec = 0; ;) {
                        using var cc = TimeoutCts(30_000, tok);
                        var read = await CA(net.ReadAsync(buf.AsMemory(0, 65536), cc.Token)); if (read <= 0) break;
                        if ((rec += read) > 512L * 1024 * 1024) throw new InvalidDataException("Download exceeds 512 MB limit.");
                        await CA(fs.WriteAsync(buf.AsMemory(0, read), tok));
                        if (total > 0) progress?.Report(Math.Clamp((double)rec / total, 0, 1));
                    }
                Fu.ReplaceFile(part, destinationPath); return 0;
            } finally { ArrayPool<byte>.Shared.Return(buf); Fu.TryDelete(part); }
        }, ct);
}
