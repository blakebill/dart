using System.Collections.Frozen;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dart.Core.Parsers;

public static partial class ProxyProviderValidator
{
    public const int MaxProxyProviders = 4096;

    [GeneratedRegex(@"^[a-zA-Z]:[\\/]")]
    private static partial Regex WindowsDriveRegex();

    public static string? CleanProviderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var trimmed = name.Trim();
        if (trimmed.Length is < 1 or > 256) return null;
        if (trimmed.IndexOfAny(['\r', '\n', ',', '\0']) >= 0) return null;
        if (trimmed is "__proto__" or "prototype" or "constructor") return null;
        return trimmed;
    }

    private static readonly FrozenSet<string> BlockedProviderExtensions = FrozenSet.ToFrozenSet(
        [".exe", ".dll", ".sys", ".bat", ".cmd", ".ps1", ".com", ".scr", ".msi"],
        StringComparer.OrdinalIgnoreCase);

    public static string? SafeProviderPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var s = rawPath.Trim();
        if (s.Length is < 1 or > 1024) return null;
        if (s.IndexOfAny(['\r', '\n', '\0', ':']) >= 0) return null;
        if (s.StartsWith('/') || s.StartsWith('\\') || WindowsDriveRegex().IsMatch(s))
            return null;

        var segments = s.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(segments.Length);
        foreach (var seg in segments)
        {
            if (seg == ".") continue;
            if (seg == "..") return null;
            cleanSegments.Add(seg);
        }

        if (cleanSegments.Count == 0) return null;
        var normalized = string.Join('/', cleanSegments);
        var leaf = cleanSegments[^1];
        if (string.Equals(leaf, "config.yaml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(leaf, "wintun.dll", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "config.yaml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "wintun.dll", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var ext = Path.GetExtension(leaf);
        if (!string.IsNullOrEmpty(ext) && BlockedProviderExtensions.Contains(ext))
            return null;

        return normalized;
    }

    public static Dictionary<string, Dictionary<string, JsonElement>> NormalizeProxyProviders(
        IReadOnlyDictionary<string, Dictionary<string, JsonElement>>? rawProviders)
    {
        var result = new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.Ordinal);
        if (rawProviders == null) return result;

        foreach (var (rawName, def) in rawProviders)
        {
            if (result.Count >= MaxProxyProviders) break;
            var name = CleanProviderName(rawName);
            if (name == null || def == null) continue;

            var type = GetStr(def, "type").ToLowerInvariant();
            if (type is not ("http" or "file" or "inline")) continue;

            var clone = new Dictionary<string, JsonElement>(def, StringComparer.Ordinal)
            {
                ["type"] = JsonSerializer.SerializeToElement(type, Serialization.DartJsonContext.Compact.String)
            };

            switch (type)
            {
                case "http":
                {
                    var url = GetStr(def, "url").Trim();
                    if (url.Length is < 1 or > 16384 ||
                        !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    {
                        continue;
                    }
                    clone["url"] = JsonSerializer.SerializeToElement(url, Serialization.DartJsonContext.Compact.String);
                    if (def.ContainsKey("path"))
                    {
                        var safe = SafeProviderPath(GetStr(def, "path"));
                        if (safe != null) clone["path"] = JsonSerializer.SerializeToElement(safe, Serialization.DartJsonContext.Compact.String);
                        else clone.Remove("path");
                    }
                    break;
                }
                case "file":
                {
                    var safe = SafeProviderPath(GetStr(def, "path"));
                    if (safe == null) continue;
                    clone["path"] = JsonSerializer.SerializeToElement(safe, Serialization.DartJsonContext.Compact.String);
                    clone.Remove("url");
                    break;
                }
                case "inline":
                {
                    if (!def.TryGetValue("payload", out var payloadEl) ||
                        payloadEl.ValueKind != JsonValueKind.Array ||
                        payloadEl.GetArrayLength() == 0)
                    {
                        continue;
                    }
                    clone.Remove("url");
                    clone.Remove("path");
                    break;
                }
            }

            result[name] = clone;
        }

        return result;
    }

    public static List<string> FindUnavailableProviderFiles(
        IReadOnlyDictionary<string, Dictionary<string, JsonElement>> providers,
        string mihomoWorkDir)
    {
        var missing = new List<string>();
        var rootFull = Path.GetFullPath(mihomoWorkDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        foreach (var (name, def) in providers)
        {
            if (!string.Equals(GetStr(def, "type"), "file", StringComparison.OrdinalIgnoreCase))
                continue;
            var rel = SafeProviderPath(GetStr(def, "path"));
            if (rel == null)
            {
                missing.Add(name);
                continue;
            }
            var resolved = Path.GetFullPath(Path.Combine(mihomoWorkDir, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!resolved.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) || !File.Exists(resolved))
                missing.Add(name);
        }

        return missing;
    }

    private static string GetStr(IReadOnlyDictionary<string, JsonElement> map, string key)
    {
        if (!map.TryGetValue(key, out var el)) return "";
        return el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : "";
    }
}
