using System.Buffers;
using System.Collections.Frozen;
using System.Text.Json;
using Dart.Core.Models;
using Dart.Core.Serialization;

namespace Dart.Core.Parsers;

public static class ProxyProviderValidator {
    public const int MaxProxyProviders = 4096;
    private const StringComparison Ci = StringComparison.OrdinalIgnoreCase;
    private static readonly FrozenSet<string> BlockedExts =
        ".exe .dll .sys .bat .cmd .ps1 .com .scr .msi".Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly FrozenSet<string> ReservedDos = (
        "CON PRN AUX NUL COM1 COM2 COM3 COM4 COM5 COM6 COM7 COM8 COM9 " +
        "LPT1 LPT2 LPT3 LPT4 LPT5 LPT6 LPT7 LPT8 LPT9").Split(' ').ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly SearchValues<char> InvalidSegChars = SearchValues.Create(
        [.. Path.GetInvalidFileNameChars(), .. Enumerable.Range(0, 0x20).Select(static i => (char)i)]);

    public static string? CleanProviderName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim() is { Length: >= 1 and <= 256 } s &&
        s.IndexOfAny(['\r', '\n', ',', '\0']) < 0 && s is not ("__proto__" or "prototype" or "constructor") ? s : null;

    public static string? SafeProviderPath(string? rawPath) {
        if (string.IsNullOrWhiteSpace(rawPath) || rawPath.Trim() is not { Length: >= 1 and <= 1024 } s ||
            s.IndexOfAny(['\r', '\n', '\0', ':']) >= 0 || s[0] is '/' or '\\') return null;
        List<string> clean = [];
        foreach (var seg in s.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (seg == ".") continue;
            if (seg == ".." || seg[0] == ' ' || seg[^1] is ' ' or '.' || seg.AsSpan().ContainsAny(InvalidSegChars) ||
                ReservedDos.Contains(seg.IndexOf('.') is >= 0 and var dot ? seg[..dot] : seg)) return null;
            clean.Add(seg);
        }
        if (clean.Count == 0) return null;
        var leaf = clean[^1];
        return leaf.Equals("config.yaml", Ci) || leaf.Equals("wintun.dll", Ci) ||
            leaf.Equals(AppConstants.FletchGeoDataFileName, Ci) ||
            (Path.GetExtension(leaf) is { Length: > 0 } ext && BlockedExts.Contains(ext)) ? null : string.Join('/', clean);
    }

    public static Dictionary<string, Dictionary<string, JsonElement>> NormalizeProxyProviders(
        IReadOnlyDictionary<string, Dictionary<string, JsonElement>>? rawProviders) {
        var result = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        if (rawProviders == null) return result;
        foreach (var (rawName, def) in rawProviders) {
            if (result.Count >= MaxProxyProviders) break;
            if (CleanProviderName(rawName) is not { } name || def == null) continue;
            var type = GetStr(def, "type").ToLowerInvariant();
            if (type is not ("http" or "file" or "inline")) continue;
            var clone = new Dictionary<string, JsonElement>(def, StringComparer.Ordinal) { ["type"] = ToJsonStr(type) };
            if (type == "http") {
                var url = GetStr(def, "url").Trim();
                if (url.Length is < 1 or > 16384 || !Uri.TryCreate(url, UriKind.Absolute, out var u) ||
                    (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps)) continue;
                clone["url"] = ToJsonStr(url);
                if (def.ContainsKey("path"))
                    if (SafeProviderPath(GetStr(def, "path")) is { } sp) clone["path"] = ToJsonStr(sp); else clone.Remove("path");
            }
            else if (type == "file" && SafeProviderPath(GetStr(def, "path")) is { } fp)
            { clone["path"] = ToJsonStr(fp); clone.Remove("url"); }
            else if (type == "inline" && def.TryGetValue("payload", out var pl) &&
                     pl.ValueKind == JsonValueKind.Array && pl.GetArrayLength() > 0) { clone.Remove("url"); clone.Remove("path"); }
            else continue;
            result[name] = clone;
        }
        return result;
    }

    public static List<string> FindUnavailableProviderFiles(
        IReadOnlyDictionary<string, Dictionary<string, JsonElement>> providers, string coreWorkDir) {
        var root = Path.GetFullPath(coreWorkDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return providers.Where(kv => GetStr(kv.Value, "type").Equals("file", Ci) &&
            (SafeProviderPath(GetStr(kv.Value, "path")) is not { } rel ||
             Path.GetFullPath(Path.Combine(coreWorkDir, rel.Replace('/', Path.DirectorySeparatorChar))) is not { } res ||
             !res.StartsWith(root, Ci) || !File.Exists(res))).Select(static kv => kv.Key).ToList();
    }
    private static JsonElement ToJsonStr(string v) => JsonSerializer.SerializeToElement(v, DartJsonContext.Compact.String);
    private static string GetStr(IReadOnlyDictionary<string, JsonElement> m, string k) =>
        m.TryGetValue(k, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
}
