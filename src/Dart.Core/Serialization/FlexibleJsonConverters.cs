using System.Buffers.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dart.Core.Models;
using Dart.Core.Parsers;

namespace Dart.Core.Serialization;

internal static class FlexibleReadCore
{
    private static ReadOnlySpan<byte> TrimAsciiWhitespace(ReadOnlySpan<byte> span)
    {
        var start = 0;
        var end = span.Length - 1;
        while (start <= end && span[start] <= 0x20) start++;
        while (end >= start && span[end] <= 0x20) end--;
        return start <= end ? span[start..(end + 1)] : [];
    }

    public static long ClampDoubleToInt64(double d)
    {
        var rounded = Math.Round(d);
        if (rounded >= 9223372036854775808.0) return long.MaxValue;
        if (rounded <= -9223372036854775808.0) return long.MinValue;
        return (long)rounded;
    }

    public static string? ReadStringOrSkipValue(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        reader.Skip();
        return null;
    }

    public static void WriteNullableString(Utf8JsonWriter writer, string? value)
    {
        if (value == null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }

    public static int? ReadInt32(ref Utf8JsonReader reader)
    {
        var val = ReadInt64Core(ref reader, allowDuration: true);
        return val.HasValue ? (int)Math.Clamp(val.Value, int.MinValue, int.MaxValue) : null;
    }

    public static long? ReadInt64(ref Utf8JsonReader reader) => ReadInt64Core(ref reader, allowDuration: false);

    private static long? ReadInt64Core(ref Utf8JsonReader reader, bool allowDuration)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null: return null;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l;
                return reader.TryGetDouble(out var d) && double.IsFinite(d) ? ClampDoubleToInt64(d) : null;
            case JsonTokenType.String:
                if (!reader.HasValueSequence)
                {
                    var utf8 = TrimAsciiWhitespace(reader.ValueSpan);
                    if (utf8.IsEmpty) return null;
                    if (Utf8Parser.TryParse(utf8, out long fastL, out var consumed) && consumed == utf8.Length) return fastL;
                }
                var s = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sl)) return sl;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && double.IsFinite(sd)) return ClampDoubleToInt64(sd);
                return allowDuration ? PolicyGroupNormalizer.ParseDurationSeconds(s) : null;
            case JsonTokenType.True: return 1L;
            case JsonTokenType.False: return 0L;
            default:
                reader.Skip();
                return null;
        }
    }

    public static bool? ReadBool(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null: return null;
            case JsonTokenType.True: return true;
            case JsonTokenType.False: return false;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l != 0;
                return reader.TryGetDouble(out var d) ? d != 0 && !double.IsNaN(d) : null;
            case JsonTokenType.String:
                if (!reader.HasValueSequence)
                {
                    var utf8 = TrimAsciiWhitespace(reader.ValueSpan);
                    if (utf8.IsEmpty) return null;
                    if (utf8.SequenceEqual("1"u8)) return true;
                    if (utf8.SequenceEqual("0"u8)) return false;
                    if (Utf8Parser.TryParse(utf8, out bool fastB, out var consumed) && consumed == utf8.Length) return fastB;
                }
                var s = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                if (bool.TryParse(s, out var b)) return b;
                return s == "1" ? true : s == "0" ? false : null;
            default:
                reader.Skip();
                return null;
        }
    }
}

public sealed class FlexibleStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null: return null;
            case JsonTokenType.String: return reader.GetString();
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l.ToString(CultureInfo.InvariantCulture);
                return reader.TryGetDouble(out var d) ? d.ToString(CultureInfo.InvariantCulture) : null;
            case JsonTokenType.True: return "true";
            case JsonTokenType.False: return "false";
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        FlexibleReadCore.WriteNullableString(writer, value);
}

public sealed class FlexibleSelectedNodeConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return null; }

        string? nodeName = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var prop = reader.GetString() ?? "";
            reader.Read();
            if (prop.Equals("nodeName", StringComparison.OrdinalIgnoreCase) || prop.Equals("name", StringComparison.OrdinalIgnoreCase))
                nodeName = FlexibleReadCore.ReadStringOrSkipValue(ref reader) ?? nodeName;
            else
                reader.Skip();
        }
        return string.IsNullOrWhiteSpace(nodeName) ? null : nodeName;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options) =>
        FlexibleReadCore.WriteNullableString(writer, value);
}

public sealed class FlexibleInt32Converter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt32(ref reader) ?? 0;
    public override void Write(Utf8JsonWriter w, int v, JsonSerializerOptions o) => w.WriteNumberValue(v);
}

public sealed class FlexibleNullableInt32Converter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt32(ref reader);
    public override void Write(Utf8JsonWriter w, int? v, JsonSerializerOptions o) { if (v.HasValue) w.WriteNumberValue(v.Value); else w.WriteNullValue(); }
}

public sealed class FlexibleInt64Converter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt64(ref reader) ?? 0L;
    public override void Write(Utf8JsonWriter w, long v, JsonSerializerOptions o) => w.WriteNumberValue(v);
}

public sealed class FlexibleNullableInt64Converter : JsonConverter<long?>
{
    public override long? Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadInt64(ref reader);
    public override void Write(Utf8JsonWriter w, long? v, JsonSerializerOptions o) { if (v.HasValue) w.WriteNumberValue(v.Value); else w.WriteNullValue(); }
}

public sealed class FlexibleBoolConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadBool(ref reader) ?? false;
    public override void Write(Utf8JsonWriter w, bool v, JsonSerializerOptions o) => w.WriteBooleanValue(v);
}

public sealed class FlexibleNullableBoolConverter : JsonConverter<bool?>
{
    public override bool? Read(ref Utf8JsonReader reader, Type t, JsonSerializerOptions o) => FlexibleReadCore.ReadBool(ref reader);
    public override void Write(Utf8JsonWriter w, bool? v, JsonSerializerOptions o) { if (v.HasValue) w.WriteBooleanValue(v.Value); else w.WriteNullValue(); }
}

public sealed class StringListLenientConverter : JsonConverter<List<string>>
{
    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<string>();
        if (reader.TokenType != JsonTokenType.StartArray) { reader.Skip(); return list; }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                if (reader.GetString() is { } s && !string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
            else if (reader.TokenType == JsonTokenType.Number)
            {
                if (reader.TryGetInt64(out var l)) list.Add(l.ToString(CultureInfo.InvariantCulture));
                else if (reader.TryGetDouble(out var d)) list.Add(d.ToString(CultureInfo.InvariantCulture));
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                ConvertLegacyRuleObject(doc.RootElement, list, depth: 0);
            }
            else reader.Skip();
        }
        return list;
    }

    private static void ConvertLegacyRuleObject(JsonElement obj, List<string> output, int depth)
    {
        if (depth > 6 || obj.ValueKind != JsonValueKind.Object) return;
        static string? StrProp(JsonElement e, string name) =>
            e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()?.Trim() : null;

        if (string.Equals(StrProp(obj, "logical"), "AND", StringComparison.OrdinalIgnoreCase) &&
            obj.TryGetProperty("parts", out var partsEl) && partsEl.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var p in partsEl.EnumerateArray())
                if (p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                    parts.Add($"({p.GetString()!.Trim()})");
            var target = StrProp(obj, "target") ?? AppConstants.ProxyGroup;
            if (parts.Count > 0 && !string.IsNullOrEmpty(target))
                output.Add($"AND,({string.Join(',', parts)}),{target}");
            return;
        }

        var action = StrProp(obj, "action")?.ToLowerInvariant();
        if (action is "sniff" or "hijack-dns") return;

        var rawOut = StrProp(obj, "outbound") ?? "";
        var lowerOut = rawOut.ToLowerInvariant();
        var mappedTarget = action == "reject" || lowerOut is "block" or "reject" ? "REJECT"
            : lowerOut == "direct" ? "DIRECT"
            : (!string.IsNullOrEmpty(rawOut) && rawOut.IndexOfAny(['\r', '\n', ',']) < 0 ? rawOut : AppConstants.ProxyGroup);

        void EmitField(string propName, string clashType)
        {
            if (!obj.TryGetProperty(propName, out var el)) return;
            if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    var v = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : item.ValueKind == JsonValueKind.Number ? item.GetRawText() : null;
                    if (!string.IsNullOrEmpty(v)) output.Add($"{clashType},{v},{mappedTarget}");
                }
            }
            else
            {
                var v = el.ValueKind == JsonValueKind.String ? el.GetString()?.Trim() : el.ValueKind == JsonValueKind.Number ? el.GetRawText() : null;
                if (!string.IsNullOrEmpty(v)) output.Add($"{clashType},{v},{mappedTarget}");
            }
        }

        EmitField("domain", "DOMAIN");
        EmitField("domain_suffix", "DOMAIN-SUFFIX");
        EmitField("domain_keyword", "DOMAIN-KEYWORD");
        EmitField("ip_cidr", "IP-CIDR");
        EmitField("process_name", "PROCESS-NAME");
        EmitField("port", "DST-PORT");
        EmitField("rule_set", "RULE-SET");

        if (obj.TryGetProperty("ip_is_private", out var privEl) && privEl.ValueKind == JsonValueKind.True)
        {
            foreach (var cidr in new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8" }) output.Add($"IP-CIDR,{cidr},{mappedTarget}");
            foreach (var cidr6 in new[] { "fc00::/7", "fe80::/10", "::1/128" }) output.Add($"IP-CIDR6,{cidr6},{mappedTarget}");
        }

        if (string.Equals(StrProp(obj, "type"), "logical", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(StrProp(obj, "mode"), "or", StringComparison.OrdinalIgnoreCase) &&
            obj.TryGetProperty("rules", out var rulesEl) && rulesEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in rulesEl.EnumerateArray())
            {
                if (child.ValueKind != JsonValueKind.Object) continue;
                var beforeCount = output.Count;
                ConvertLegacyRuleObject(child, output, depth + 1);
                for (var i = beforeCount; i < output.Count; i++)
                {
                    var lastComma = output[i].LastIndexOf(',');
                    if (lastComma > 0) output[i] = output[i][..(lastComma + 1)] + mappedTarget;
                }
            }
        }
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value) writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

public sealed class ManagedNodeOverrideConverter : JsonConverter<ManagedNodeOverride?>
{
    public override ManagedNodeOverride? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString() is { } s && !string.IsNullOrWhiteSpace(s) ? new ManagedNodeOverride { Name = s, Group = AppConstants.SmartGroup } : null;
        if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); return null; }

        var result = new ManagedNodeOverride();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var prop = reader.GetString() ?? "";
            reader.Read();
            switch (prop.ToLowerInvariant())
            {
                case "name": result.Name = FlexibleReadCore.ReadStringOrSkipValue(ref reader) ?? ""; break;
                case "group": result.Group = FlexibleReadCore.ReadStringOrSkipValue(ref reader) ?? AppConstants.SmartGroup; break;
                case "profileid": result.ProfileId = FlexibleReadCore.ReadStringOrSkipValue(ref reader) ?? ""; break;
                default: reader.Skip(); break;
            }
        }
        return string.IsNullOrWhiteSpace(result.Name) ? null : result;
    }

    public override void Write(Utf8JsonWriter writer, ManagedNodeOverride? value, JsonSerializerOptions options)
    {
        if (value == null) { writer.WriteNullValue(); return; }
        writer.WriteStartObject();
        writer.WriteString("name", value.Name);
        writer.WriteString("group", value.Group);
        writer.WriteString("profileId", value.ProfileId);
        writer.WriteEndObject();
    }
}
