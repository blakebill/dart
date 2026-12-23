using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SC = System.StringComparer;

namespace Dart.Core.Models;

public sealed class FlexibleStringConverter : JsonConverter<string?> {
    public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType switch {
        JsonTokenType.Null => null,
        JsonTokenType.String => r.GetString(),
        JsonTokenType.Number => ReadNumberAsString(ref r),
        JsonTokenType.True => "true",
        JsonTokenType.False => "false",
        _ => Skip(ref r)
    };

    private static string? Skip(ref Utf8JsonReader r) {
        r.Skip();
        return null;
    }

    internal static string? ReadNumberAsString(ref Utf8JsonReader r) =>
        r.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture)
        : r.TryGetDouble(out var d) ? d.ToString(CultureInfo.InvariantCulture) : null;

    public override void Write(Utf8JsonWriter w, string? v, JsonSerializerOptions o) {
        if (v == null) w.WriteNullValue();
        else w.WriteStringValue(v);
    }
}

public sealed class StringListLenientConverter : JsonConverter<List<string>> {
    public override List<string> Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) {
        List<string> list = [];
        if (r.TokenType != JsonTokenType.StartArray) {
            r.Skip();
            return list;
        }
        while (r.Read() && r.TokenType != JsonTokenType.EndArray) {
            if (r.TokenType == JsonTokenType.String && r.GetString() is { } s && !string.IsNullOrWhiteSpace(s)) list.Add(s);
            else if (r.TokenType == JsonTokenType.Number && FlexibleStringConverter.ReadNumberAsString(ref r) is { } n) list.Add(n);
            else if (r.TokenType is not (JsonTokenType.String or JsonTokenType.Number)) r.Skip();
        }
        return list;
    }

    public override void Write(Utf8JsonWriter w, List<string> v, JsonSerializerOptions o) {
        w.WriteStartArray();
        foreach (var item in v) w.WriteStringValue(item);
        w.WriteEndArray();
    }
}

public static partial class ModelNormalizers {
    private const StringComparison Ci = StringComparison.OrdinalIgnoreCase;

    [GeneratedRegex(@"^S-1-15-2-[0-9-]+$", RegexOptions.IgnoreCase)]
    public static partial Regex ValidAppContainerSidRegex();

    public static bool TryNormalizeTunBypassCidr(string? raw, out string canonical) {
        canonical = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        int sl = s.IndexOf('/');
        var ipPart = (sl >= 0 ? s[..sl] : s).Trim().Trim('[', ']');
        if (ipPart.Length == 0 || (!ipPart.Contains('.') && !ipPart.Contains(':'))) return false;
        if (!IPAddress.TryParse(ipPart, out var ip)) return false;
        var v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        int max = v6 ? 128 : 32, pre = max;
        if (sl >= 0 && !int.TryParse(s[(sl + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out pre))
            return false;
        if (pre < 2 || pre > max) return false;
        Span<byte> bytes = stackalloc byte[v6 ? 16 : 4];
        if (!ip.TryWriteBytes(bytes, out _)) return false;
        int fb = pre / 8, rb = pre % 8;
        if (fb < bytes.Length) {
            if (rb > 0) bytes[fb] &= (byte)(0xFF << (8 - rb));
            for (var i = fb + (rb > 0 ? 1 : 0); i < bytes.Length; i++)
                bytes[i] = 0;
        }
        canonical = $"{new IPAddress(bytes)}/{pre}";
        return true;
    }

    private static List<string> DistinctClean(IEnumerable<string>? raw, int cap, Func<string, string?> norm) {
        if (raw == null) return [];
        List<string> list = [];
        HashSet<string> seen = new(SC.OrdinalIgnoreCase);
        foreach (var item in raw) {
            if (list.Count >= cap) break;
            if (!string.IsNullOrWhiteSpace(item) && norm(item) is { Length: > 0 } c && seen.Add(c)) list.Add(c);
        }
        return list;
    }

    public static List<string> NormalizeTunBypassCidrs(IEnumerable<string>? raw) =>
        DistinctClean(raw, 256, static x => TryNormalizeTunBypassCidr(x, out var c) ? c : null);

    public static List<string> NormalizeTunBypassProcesses(IEnumerable<string>? raw) =>
        DistinctClean(raw, 256, static x => x.Trim().Trim('"', '\'').Trim() is { Length: > 0 and <= 260 } t
            && t.IndexOfAny(['\r', '\n', ',']) < 0 && !t.Any(char.IsControl) ? t : null);

    public static List<string> NormalizeTunBypassDomains(IEnumerable<string>? raw) => DistinctClean(raw, 512, static x => {
        var t = x.Trim();
        if (t.StartsWith("http://", Ci)) t = t[7..];
        else if (t.StartsWith("https://", Ci)) t = t[8..];
        if (t.IndexOf('/') is >= 0 and var sl) t = t[..sl];
        t = t.Trim().TrimEnd('.').ToLowerInvariant();
        return t.Length is > 0 and <= 253 && t.IndexOfAny([' ', '\t', '\r', '\n', ',', ':']) < 0 && !t.Any(char.IsControl) ? t : null;
    });
}
