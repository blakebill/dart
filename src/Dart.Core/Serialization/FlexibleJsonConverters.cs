using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dart.Core.Models;
using Dart.Core.Parsers;

namespace Dart.Core.Serialization;

public sealed class FlexibleStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l))
                    return l.ToString(CultureInfo.InvariantCulture);
                if (reader.TryGetDouble(out var d))
                    return d.ToString(CultureInfo.InvariantCulture);
                return null;
            case JsonTokenType.True:
                return "true";
            case JsonTokenType.False:
                return "false";
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value == null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

public sealed class FlexibleSelectedNodeConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString();
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            string? nodeName = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var prop = reader.GetString() ?? "";
                reader.Read();
                if (prop.Equals("nodeName", StringComparison.OrdinalIgnoreCase) ||
                    prop.Equals("name", StringComparison.OrdinalIgnoreCase))
                {
                    if (reader.TokenType == JsonTokenType.String)
                        nodeName = reader.GetString();
                    else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                        reader.Skip();
                }
                else
                {
                    reader.Skip();
                }
            }
            return string.IsNullOrWhiteSpace(nodeName) ? null : nodeName;
        }
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value == null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

public sealed class FlexibleInt32Converter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (reader.TryGetInt32(out var i)) return i;
                if (reader.TryGetDouble(out var d) && double.IsFinite(d))
                    return (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue);
                return 0;
            case JsonTokenType.String:
                var s = reader.GetString();
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var si))
                    return si;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && double.IsFinite(sd))
                    return (int)Math.Clamp(Math.Round(sd), int.MinValue, int.MaxValue);
                if (PolicyGroupNormalizer.ParseDurationSeconds(s) is { } dur)
                    return dur;
                return 0;
            case JsonTokenType.True:
                return 1;
            case JsonTokenType.False or JsonTokenType.Null:
                return 0;
            default:
                reader.Skip();
                return 0;
        }
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}

public sealed class FlexibleNullableInt32Converter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.Number:
                if (reader.TryGetInt32(out var i)) return i;
                if (reader.TryGetDouble(out var d) && double.IsFinite(d))
                    return (int)Math.Clamp(Math.Round(d), int.MinValue, int.MaxValue);
                return null;
            case JsonTokenType.String:
                var s = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var si))
                    return si;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && double.IsFinite(sd))
                    return (int)Math.Clamp(Math.Round(sd), int.MinValue, int.MaxValue);
                return PolicyGroupNormalizer.ParseDurationSeconds(s);
            case JsonTokenType.True:
                return 1;
            case JsonTokenType.False:
                return 0;
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteNumberValue(value.Value);
        else writer.WriteNullValue();
    }
}

public sealed class FlexibleInt64Converter : JsonConverter<long>
{
    internal static long ClampDoubleToInt64(double d)
    {
        var rounded = Math.Round(d);
        if (rounded >= 9223372036854775808.0) return long.MaxValue;
        if (rounded <= -9223372036854775808.0) return long.MinValue;
        return (long)rounded;
    }

    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l;
                if (reader.TryGetDouble(out var d) && double.IsFinite(d))
                    return ClampDoubleToInt64(d);
                return 0L;
            case JsonTokenType.String:
                var s = reader.GetString();
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sl))
                    return sl;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && double.IsFinite(sd))
                    return ClampDoubleToInt64(sd);
                return 0L;
            case JsonTokenType.True:
                return 1L;
            case JsonTokenType.False or JsonTokenType.Null:
                return 0L;
            default:
                reader.Skip();
                return 0L;
        }
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value);
}

public sealed class FlexibleNullableInt64Converter : JsonConverter<long?>
{
    public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l;
                if (reader.TryGetDouble(out var d) && double.IsFinite(d))
                    return FlexibleInt64Converter.ClampDoubleToInt64(d);
                return null;
            case JsonTokenType.String:
                var s = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sl))
                    return sl;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var sd) && double.IsFinite(sd))
                    return FlexibleInt64Converter.ClampDoubleToInt64(sd);
                return null;
            case JsonTokenType.True:
                return 1L;
            case JsonTokenType.False:
                return 0L;
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteNumberValue(value.Value);
        else writer.WriteNullValue();
    }
}

public sealed class FlexibleBoolConverter : JsonConverter<bool>
{
    public override bool Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.True:
                return true;
            case JsonTokenType.False or JsonTokenType.Null:
                return false;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l != 0;
                if (reader.TryGetDouble(out var d)) return d != 0 && !double.IsNaN(d);
                return false;
            case JsonTokenType.String:
                var s = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return false;
                if (bool.TryParse(s, out var b)) return b;
                if (s == "1") return true;
                return false;
            default:
                reader.Skip();
                return false;
        }
    }

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) =>
        writer.WriteBooleanValue(value);
}

public sealed class FlexibleNullableBoolConverter : JsonConverter<bool?>
{
    public override bool? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;
            case JsonTokenType.True:
                return true;
            case JsonTokenType.False:
                return false;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out var l)) return l != 0;
                if (reader.TryGetDouble(out var d)) return d != 0 && !double.IsNaN(d);
                return null;
            case JsonTokenType.String:
                var s = reader.GetString()?.Trim();
                if (string.IsNullOrEmpty(s)) return null;
                if (bool.TryParse(s, out var b)) return b;
                if (s == "1") return true;
                if (s == "0") return false;
                return null;
            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, bool? value, JsonSerializerOptions options)
    {
        if (value.HasValue) writer.WriteBooleanValue(value.Value);
        else writer.WriteNullValue();
    }
}

public sealed class StringListLenientConverter : JsonConverter<List<string>>
{
    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var list = new List<string>();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return list;
        }

        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String)
            {
                var s = reader.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s);
            }
            else if (reader.TokenType == JsonTokenType.Number)
            {
                if (reader.TryGetInt64(out var l))
                    list.Add(l.ToString(CultureInfo.InvariantCulture));
                else if (reader.TryGetDouble(out var d))
                    list.Add(d.ToString(CultureInfo.InvariantCulture));
            }
            else if (reader.TokenType == JsonTokenType.StartObject)
            {
                using var doc = JsonDocument.ParseValue(ref reader);
                ConvertLegacyRuleObject(doc.RootElement, list, depth: 0);
            }
            else
            {
                reader.Skip();
            }
        }
        return list;
    }

    private static void ConvertLegacyRuleObject(JsonElement obj, List<string> output, int depth)
    {
        if (depth > 6 || obj.ValueKind != JsonValueKind.Object) return;

        // 1. Legacy logical AND descriptor: { logical: "AND", parts: [...], target: "..." }
        if (obj.TryGetProperty("logical", out var logEl) &&
            logEl.ValueKind == JsonValueKind.String &&
            string.Equals(logEl.GetString(), "AND", StringComparison.OrdinalIgnoreCase) &&
            obj.TryGetProperty("parts", out var partsEl) &&
            partsEl.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var p in partsEl.EnumerateArray())
            {
                if (p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                    parts.Add($"({p.GetString()!.Trim()})");
            }
            var target = obj.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString()?.Trim()
                : AppConstants.ProxyGroup;
            if (parts.Count > 0 && !string.IsNullOrEmpty(target))
                output.Add($"AND,({string.Join(',', parts)}),{target}");
            return;
        }

        // 2. Legacy sing-box route object: { domain, domain_suffix, ip_cidr, process_name, outbound, action }
        var action = obj.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String
            ? actEl.GetString()?.Trim().ToLowerInvariant()
            : null;
        if (action is "sniff" or "hijack-dns") return;

        var rawOut = obj.TryGetProperty("outbound", out var outEl) && outEl.ValueKind == JsonValueKind.String
            ? outEl.GetString()?.Trim() ?? ""
            : "";
        var lowerOut = rawOut.ToLowerInvariant();
        var mappedTarget = action == "reject" || lowerOut is "block" or "reject"
            ? "REJECT"
            : lowerOut == "direct"
                ? "DIRECT"
                : (!string.IsNullOrEmpty(rawOut) && rawOut.IndexOfAny(['\r', '\n', ',']) < 0 ? rawOut : AppConstants.ProxyGroup);

        void EmitField(string propName, string clashType)
        {
            if (!obj.TryGetProperty(propName, out var el)) return;
            if (el.ValueKind == JsonValueKind.String)
            {
                var v = el.GetString()?.Trim();
                if (!string.IsNullOrEmpty(v)) output.Add($"{clashType},{v},{mappedTarget}");
            }
            else if (el.ValueKind == JsonValueKind.Number)
            {
                output.Add($"{clashType},{el.GetRawText()},{mappedTarget}");
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    var v = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim()
                        : item.ValueKind == JsonValueKind.Number ? item.GetRawText()
                        : null;
                    if (!string.IsNullOrEmpty(v)) output.Add($"{clashType},{v},{mappedTarget}");
                }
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
            foreach (var cidr in new[] { "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.0/8" })
                output.Add($"IP-CIDR,{cidr},{mappedTarget}");
            foreach (var cidr6 in new[] { "fc00::/7", "fe80::/10", "::1/128" })
                output.Add($"IP-CIDR6,{cidr6},{mappedTarget}");
        }

        if (obj.TryGetProperty("type", out var typEl) && typEl.ValueKind == JsonValueKind.String &&
            string.Equals(typEl.GetString(), "logical", StringComparison.OrdinalIgnoreCase) &&
            obj.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String &&
            string.Equals(modeEl.GetString(), "or", StringComparison.OrdinalIgnoreCase) &&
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
                    if (lastComma > 0)
                        output[i] = output[i][..(lastComma + 1)] + mappedTarget;
                }
            }
        }
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
            writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

public sealed class ManagedNodeOverrideConverter : JsonConverter<ManagedNodeOverride?>
{
    public override ManagedNodeOverride? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType == JsonTokenType.String)
        {
            var legacyName = reader.GetString();
            return string.IsNullOrWhiteSpace(legacyName)
                ? null
                : new ManagedNodeOverride { Name = legacyName, Group = AppConstants.SmartGroup };
        }
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        var result = new ManagedNodeOverride();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            var prop = reader.GetString() ?? "";
            reader.Read();
            switch (prop.ToLowerInvariant())
            {
                case "name":
                    result.Name = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? "" : "";
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                    break;
                case "group":
                    result.Group = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? AppConstants.SmartGroup : AppConstants.SmartGroup;
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                    break;
                case "profileid":
                    result.ProfileId = reader.TokenType == JsonTokenType.String ? reader.GetString() ?? "" : "";
                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
                    break;
                default:
                    reader.Skip();
                    break;
            }
        }
        return string.IsNullOrWhiteSpace(result.Name) ? null : result;
    }

    public override void Write(Utf8JsonWriter writer, ManagedNodeOverride? value, JsonSerializerOptions options)
    {
        if (value == null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartObject();
        writer.WriteString("name", value.Name);
        writer.WriteString("group", value.Group);
        writer.WriteString("profileId", value.ProfileId);
        writer.WriteEndObject();
    }
}
