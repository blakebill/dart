using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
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

    public static bool TryNormalizeSystemProxyBypassEntry(string? raw, out string canonical) {
        canonical = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var t = raw.Trim();
        if (t.Length is 0 or > 253 || t.IndexOfAny([';', ',']) >= 0
            || t.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return false;
        canonical = t;
        return true;
    }

    public static List<string> NormalizeSystemProxyBypass(IEnumerable<string>? raw) =>
        DistinctClean(raw, 512, static x => TryNormalizeSystemProxyBypassEntry(x, out var c) ? c : null);

    public static string BuildEffectiveSystemProxyBypass(bool useDefault, IEnumerable<string>? customEntries) {
        List<string> combined = [];
        HashSet<string> seen = new(SC.OrdinalIgnoreCase);
        if (useDefault) {
            foreach (var def in AppConstants.DefaultProxyBypass.Split(
                ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                if (seen.Add(def)) combined.Add(def);
            }
        }
        foreach (var entry in NormalizeSystemProxyBypass(customEntries)) {
            if (seen.Add(entry)) combined.Add(entry);
        }
        return string.Join(';', combined);
    }

    public static string BuildEffectiveSystemProxyBypass(AppSettings? settings) =>
        settings == null
            ? AppConstants.DefaultProxyBypass
            : BuildEffectiveSystemProxyBypass(settings.UseDefaultSystemProxyBypass, settings.SystemProxyBypass);
}

internal sealed class PooledBufferWriter<T> : IBufferWriter<T>, IDisposable where T : struct {
    internal const int MaxPooledElements = 4 * 1024 * 1024;
    private T[]? _buffer;
    private int _index;
    private bool _pooled;

    public PooledBufferWriter(int initialCapacity = 4096) {
        var cap = Math.Max(initialCapacity, 256);
        if (cap <= MaxPooledElements) {
            _buffer = ArrayPool<T>.Shared.Rent(cap);
            _pooled = true;
        } else {
            _buffer = new T[cap];
        }
    }

    private T[] Buf => _buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter<T>));
    internal T[]? UnsafeBufferForTest => _buffer;
    public int WrittenCount => _index;
    public int Capacity => _buffer?.Length ?? 0;
    public int FreeCapacity => (_buffer?.Length ?? 0) - _index;
    public ReadOnlySpan<T> WrittenSpan => Buf.AsSpan(0, _index);
    public ReadOnlyMemory<T> WrittenMemory => Buf.AsMemory(0, _index);

    public void ResetWrittenCount() => _index = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count) {
        var buf = Buf;
        if ((uint)count > (uint)(buf.Length - _index))
            throw new InvalidOperationException("Cannot advance past the end of the buffer.");
        _index += count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Memory<T> GetMemory(int sizeHint = 0) {
        CheckAndResizeBuffer(sizeHint);
        return _buffer!.AsMemory(_index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<T> GetSpan(int sizeHint = 0) {
        CheckAndResizeBuffer(sizeHint);
        return _buffer!.AsSpan(_index);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(ReadOnlySpan<T> value) {
        if (value.IsEmpty) return;
        value.CopyTo(GetSpan(value.Length));
        _index += value.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CheckAndResizeBuffer(int sizeHint) {
        var buf = Buf;
        ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
        if (sizeHint == 0) sizeHint = 1;
        if (sizeHint > buf.Length - _index) Grow(buf, sizeHint);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(T[] buf, int sizeHint) {
        var newSize = Math.Max((long)buf.Length * 2, (long)_index + sizeHint);
        if (newSize > Array.MaxLength) {
            var minNeeded = (long)_index + sizeHint;
            // Matches BCL ArrayBufferWriter<T> contract when capacity exceeds Array.MaxLength.
#pragma warning disable CA2201
            if (minNeeded > Array.MaxLength) throw new OutOfMemoryException();
#pragma warning restore CA2201
            newSize = Array.MaxLength;
        }
        var cap = (int)newSize;
        T[] next;
        bool nextPooled;
        if (cap <= MaxPooledElements) {
            next = ArrayPool<T>.Shared.Rent(cap);
            nextPooled = true;
        } else {
            next = new T[cap];
            nextPooled = false;
        }
        buf.AsSpan(0, _index).CopyTo(next);
        ReturnCurrent(buf, _index, _pooled);
        _buffer = next;
        _pooled = nextPooled;
    }

    private static void ReturnCurrent(T[] buf, int written, bool pooled) {
        if (!pooled) return;
        if (written > 0) buf.AsSpan(0, written).Clear();
        ArrayPool<T>.Shared.Return(buf);
    }

    public void Dispose() {
        var buf = _buffer;
        if (buf == null) return;
        var written = _index;
        var pooled = _pooled;
        _buffer = null;
        _index = 0;
        _pooled = false;
        ReturnCurrent(buf, written, pooled);
    }
}
