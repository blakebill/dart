using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Smart;

namespace Dart.Core.Serialization;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true,
    NumberHandling = JsonNumberHandling.AllowReadingFromString, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(FlexibleInt32Converter), typeof(FlexibleNullableInt32Converter),
        typeof(FlexibleInt64Converter), typeof(FlexibleNullableInt64Converter),
        typeof(FlexibleBoolConverter), typeof(FlexibleNullableBoolConverter)],
    WriteIndented = true)]
[JsonSerializable(typeof(AppStoreIndex)), JsonSerializable(typeof(SubscriptionPayload)), JsonSerializable(typeof(string))]
[JsonSerializable(typeof(CustomRuleSetPayload)), JsonSerializable(typeof(ProfileHistoryEnvelope))]
[JsonSerializable(typeof(BackupDocument)), JsonSerializable(typeof(ActiveSessionInfo)), JsonSerializable(typeof(ClashProxyState))]
[JsonSerializable(typeof(PendingTransactionJournal))]
[JsonSerializable(typeof(ConnectionsResponse)), JsonSerializable(typeof(ClashProxiesResponse))]
[JsonSerializable(typeof(ClashDelayResponse)), JsonSerializable(typeof(ClashConfigsResponse))]
[JsonSerializable(typeof(ClashRulesResponse)), JsonSerializable(typeof(ClashVersionResponse))]
[JsonSerializable(typeof(FletchLogEnvelope)), JsonSerializable(typeof(FletchInfoResponse))]
[JsonSerializable(typeof(DnsRecordsSnapshot)), JsonSerializable(typeof(FletchGeodataInspectResult))]
[JsonSerializable(typeof(DialFeedbackResponse)), JsonSerializable(typeof(NetworkDiagResult))]
[JsonSerializable(typeof(GitHubReleaseDto)), JsonSerializable(typeof(IpifyResponseDto)), JsonSerializable(typeof(SmartStoreDocument))]
[JsonSerializable(typeof(UiSelfTestReport)), JsonSerializable(typeof(Dart.Core.Runtime.TunHelperStartRequest))]
[JsonSerializable(typeof(Dictionary<string, string>)), JsonSerializable(typeof(Dictionary<string, Dictionary<string, long>>))]
public partial class DartJsonContext : JsonSerializerContext {
    private static DartJsonContext? _compact;
    public static DartJsonContext Compact =>
        _compact ??= new(new JsonSerializerOptions(Default.Options) { WriteIndented = false, TypeInfoResolver = null });
}

internal static class FlexibleReadCore {
    private static ReadOnlySpan<byte> TrimAscii(ReadOnlySpan<byte> s) {
        int a = 0, b = s.Length - 1;
        while (a <= b && s[a] <= 0x20) a++; while (b >= a && s[b] <= 0x20) b--;
        return a <= b ? s[a..(b + 1)] : [];
    }
    public static long ClampDoubleToInt64(double d) => Math.Round(d) switch
        { >= 9223372036854775808.0 => long.MaxValue, <= -9223372036854775808.0 => long.MinValue, var r => (long)r };
    public static int? ReadInt32(ref Utf8JsonReader r) =>
        ReadInt64Core(ref r, true) is { } v ? (int)Math.Clamp(v, int.MinValue, int.MaxValue) : null;
    public static long? ReadInt64(ref Utf8JsonReader r) => ReadInt64Core(ref r, false);
    private static long? ReadInt64Core(ref Utf8JsonReader r, bool allowDuration) => r.TokenType switch {
        JsonTokenType.Null => null, JsonTokenType.True => 1L, JsonTokenType.False => 0L,
        JsonTokenType.Number => r.TryGetInt64(out var l) ? l
            : r.TryGetDouble(out var d) && double.IsFinite(d) ? ClampDoubleToInt64(d) : null,
        JsonTokenType.String => ReadInt64String(ref r, allowDuration), _ => SkipVal<long>(ref r)
    };
    private static long? ReadInt64String(ref Utf8JsonReader r, bool allowDuration) {
        if (!r.HasValueSequence && TrimAscii(r.ValueSpan) is var u) {
            if (u.IsEmpty) return null;
            if (Utf8Parser.TryParse(u, out long fl, out var c) && c == u.Length) return fl;
        }
        if (r.GetString()?.Trim() is not { Length: > 0 } s) return null;
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sl)) return sl;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && double.IsFinite(sd))
            return ClampDoubleToInt64(sd);
        return allowDuration ? PolicyGroupNormalizer.ParseDurationSeconds(s) : null;
    }
    public static bool? ReadBool(ref Utf8JsonReader r) => r.TokenType switch {
        JsonTokenType.Null => null, JsonTokenType.True => true, JsonTokenType.False => false,
        JsonTokenType.Number => r.TryGetInt64(out var l) ? l != 0 : r.TryGetDouble(out var d) ? d != 0 && !double.IsNaN(d) : null,
        JsonTokenType.String => ReadBoolString(ref r), _ => SkipVal<bool>(ref r)
    };
    private static bool? ReadBoolString(ref Utf8JsonReader r) {
        if (!r.HasValueSequence && TrimAscii(r.ValueSpan) is var u) {
            if (u.IsEmpty) return null;
            if (u.SequenceEqual("1"u8) || u.SequenceEqual("0"u8)) return u[0] == (byte)'1';
            if (Utf8Parser.TryParse(u, out bool fb, out var c) && c == u.Length) return fb;
        }
        var s = r.GetString()?.Trim();
        return string.IsNullOrEmpty(s) ? null : bool.TryParse(s, out var b) ? b : s == "1" ? true : s == "0" ? false : null;
    }

    public static string? ReadNumberAsString(ref Utf8JsonReader r) =>
        r.TryGetInt64(out var l) ? l.ToString(CultureInfo.InvariantCulture)
        : r.TryGetDouble(out var d) ? d.ToString(CultureInfo.InvariantCulture) : null;
    internal static T? SkipVal<T>(ref Utf8JsonReader r) where T : struct { r.Skip(); return null; }
    internal static void WriteOpt(Utf8JsonWriter w, int? v) { if (v.HasValue) w.WriteNumberValue(v.Value); else w.WriteNullValue(); }
    internal static void WriteOpt(Utf8JsonWriter w, long? v) { if (v.HasValue) w.WriteNumberValue(v.Value); else w.WriteNullValue(); }
    internal static void WriteOpt(Utf8JsonWriter w, bool? v) { if (v.HasValue) w.WriteBooleanValue(v.Value); else w.WriteNullValue(); }
    internal static void WriteOpt(Utf8JsonWriter w, string? v) { if (v == null) w.WriteNullValue(); else w.WriteStringValue(v); }
}

public sealed class FlexibleStringConverter : JsonConverter<string?> {
    public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => r.TokenType switch {
        JsonTokenType.Null => null, JsonTokenType.String => r.GetString(),
        JsonTokenType.Number => FlexibleReadCore.ReadNumberAsString(ref r),
        JsonTokenType.True => "true", JsonTokenType.False => "false", _ => Skip(ref r)
    };
    private static string? Skip(ref Utf8JsonReader r) { r.Skip(); return null; }
    public override void Write(Utf8JsonWriter w, string? v, JsonSerializerOptions o) => FlexibleReadCore.WriteOpt(w, v);
}

public sealed class FlexibleInt32Converter : JsonConverter<int> {
    public override int Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt32(ref r) ?? 0;
    public override void Write(Utf8JsonWriter w, int v, JsonSerializerOptions o) => w.WriteNumberValue(v); }
public sealed class FlexibleNullableInt32Converter : JsonConverter<int?> {
    public override int? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt32(ref r);
    public override void Write(Utf8JsonWriter w, int? v, JsonSerializerOptions o) => FlexibleReadCore.WriteOpt(w, v); }
public sealed class FlexibleInt64Converter : JsonConverter<long> {
    public override long Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt64(ref r) ?? 0L;
    public override void Write(Utf8JsonWriter w, long v, JsonSerializerOptions o) => w.WriteNumberValue(v); }
public sealed class FlexibleNullableInt64Converter : JsonConverter<long?> {
    public override long? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt64(ref r);
    public override void Write(Utf8JsonWriter w, long? v, JsonSerializerOptions o) => FlexibleReadCore.WriteOpt(w, v); }
public sealed class FlexibleBoolConverter : JsonConverter<bool> {
    public override bool Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadBool(ref r) ?? false;
    public override void Write(Utf8JsonWriter w, bool v, JsonSerializerOptions o) => w.WriteBooleanValue(v); }
public sealed class FlexibleNullableBoolConverter : JsonConverter<bool?> {
    public override bool? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadBool(ref r);
    public override void Write(Utf8JsonWriter w, bool? v, JsonSerializerOptions o) => FlexibleReadCore.WriteOpt(w, v); }

public sealed class StringListLenientConverter : JsonConverter<List<string>> {
    public override List<string> Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) {
        List<string> list = [];
        if (r.TokenType != JsonTokenType.StartArray) { r.Skip(); return list; }
        while (r.Read() && r.TokenType != JsonTokenType.EndArray) {
            if (r.TokenType == JsonTokenType.String && r.GetString() is { } s && !string.IsNullOrWhiteSpace(s)) list.Add(s);
            else if (r.TokenType == JsonTokenType.Number && FlexibleReadCore.ReadNumberAsString(ref r) is { } n) list.Add(n);
            else if (r.TokenType is not (JsonTokenType.String or JsonTokenType.Number)) r.Skip();
        }
        return list;
    }
    public override void Write(Utf8JsonWriter w, List<string> v, JsonSerializerOptions o)
        { w.WriteStartArray(); foreach (var item in v) w.WriteStringValue(item); w.WriteEndArray(); }
}
