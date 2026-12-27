using Dart.Core.Converter;
using SC = System.StringComparer;

namespace Dart.Core.Models;

public sealed class SkippedNodeSample {
    public int Index { get; init; }
    public string Label { get; init; } = "";
    public string ReasonCode { get; init; } = "";
    public string Detail { get; init; } = "";

    public SkippedNodeSample Clone() => new() {
        Index = Index, Label = Label, ReasonCode = ReasonCode, Detail = Detail
    };
}

public sealed class NodeDropDiagnostics {
    public const int DefaultMaxSamples = 25;
    private const int MaxLabelLength = 96;
    private const StringComparison Ord = StringComparison.Ordinal;

    public string Source { get; set; } = "";
    public int SkippedCount { get; private set; }
    public Dictionary<string, int> ReasonCounts { get; } = new(SC.Ordinal);
    public List<SkippedNodeSample> Samples { get; } = [];
    public bool HasDrops => SkippedCount > 0;

    public void Record(int index, string? label, string reasonCode, string? detail = null, int maxSamples = DefaultMaxSamples) {
        var code = string.IsNullOrWhiteSpace(reasonCode) ? "invalid-entry" : reasonCode.Trim();
        SkippedCount++;
        ReasonCounts[code] = ReasonCounts.GetValueOrDefault(code) + 1;
        var cap = Math.Max(0, maxSamples);
        if (Samples.Count < cap) {
            Samples.Add(new SkippedNodeSample {
                Index = index,
                Label = SanitizeLabel(label, index),
                ReasonCode = code,
                Detail = detail?.Trim() ?? ""
            });
        }
    }

    public NodeDropDiagnostics Clone(string? sourceOverride = null) {
        var copy = new NodeDropDiagnostics {
            Source = string.IsNullOrWhiteSpace(sourceOverride) ? Source : sourceOverride,
            SkippedCount = SkippedCount
        };
        foreach (var (k, v) in ReasonCounts) copy.ReasonCounts[k] = v;
        foreach (var s in Samples) copy.Samples.Add(s.Clone());
        return copy;
    }

    public static NodeDropDiagnostics FromBuiltCoreConfig(BuiltCoreConfig built, string source = "activation") {
        if (built.DropDiagnostics is { HasDrops: true } existing) return existing.Clone(source);
        var diag = new NodeDropDiagnostics { Source = source };
        if (built.DroppedNodes <= 0 && built.IncompatibleNodes <= 0) return diag;
        if (built.IncompatibleReasons.Count > 0) {
            foreach (var r in built.IncompatibleReasons)
                diag.ReasonCounts[r] = diag.ReasonCounts.GetValueOrDefault(r) + 1;
        } else {
            diag.ReasonCounts["unemittable-node"] = Math.Max(built.DroppedNodes, built.IncompatibleNodes);
        }
        diag.SkippedCount = Math.Max(built.DroppedNodes, built.IncompatibleNodes);
        return diag;
    }

    public static string FormatReasonLabel(string? reasonCode, bool isEn) {
        if (string.IsNullOrWhiteSpace(reasonCode)) return isEn ? "invalid entry" : "无效条目";
        var r = reasonCode.Trim();
        if (r.StartsWith("unsupported-scheme:", Ord)) {
            var scheme = r[19..];
            return isEn ? $"unsupported scheme ({scheme}://)" : $"暂不支持的协议 ({scheme}://)";
        }
        return r switch {
            "invalid-base64" => isEn ? "malformed Base64" : "Base64 编码无效",
            "invalid-json" => isEn ? "malformed JSON" : "JSON 格式无效",
            "missing-reality-pbk" => isEn ? "missing Reality public key (pbk)" : "缺少 Reality 公钥 (pbk)",
            "missing-halo-password" => isEn ? "missing Halo password" : "缺少 Halo 密码",
            "invalid-port" => isEn ? "invalid port" : "端口无效",
            "missing-server" => isEn ? "missing server" : "缺少服务器地址",
            "missing-type" => isEn ? "missing proxy type" : "缺少协议类型",
            "invalid-uri" => isEn ? "malformed URI" : "链接格式无效",
            "invalid-shadowsocks" => isEn ? "malformed Shadowsocks link" : "Shadowsocks 链接格式无效",
            "invalid-entry" => isEn ? "invalid proxy entry" : "无效节点条目",
            "unemittable-node" => isEn ? "incomplete node configuration" : "节点配置不完整",
            _ => CoreConfigBuilder.FormatCompatibilityReason(r, isEn)
        };
    }

    public string FormatReasonSummary(bool isEn, int maxReasons = 3) {
        if (ReasonCounts.Count == 0) return isEn ? "invalid or unsupported entries" : "存在无效或暂不支持的条目";
        var ordered = ReasonCounts
            .OrderByDescending(static kv => kv.Value)
            .ThenBy(static kv => kv.Key, SC.Ordinal)
            .ToList();
        var take = Math.Min(Math.Max(1, maxReasons), ordered.Count);
        var parts = new List<string>(take + 1);
        for (var i = 0; i < take; i++) {
            var (code, count) = ordered[i];
            var label = FormatReasonLabel(code, isEn);
            parts.Add(count > 1 ? $"{label} ×{count}" : label);
        }
        if (ordered.Count > take) parts.Add(isEn ? $"+{ordered.Count - take} more" : $"另有 {ordered.Count - take} 类");
        return string.Join(isEn ? ", " : "、", parts);
    }

    private static string SanitizeLabel(string? raw, int index) {
        if (string.IsNullOrWhiteSpace(raw)) return $"#{index}";
        var s = raw.Trim().Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= MaxLabelLength ? s : string.Concat(s.AsSpan(0, MaxLabelLength - 1), "…");
    }
}

public sealed class CustomNodeImportResult {
    public List<CustomNodeRecord> Imported { get; init; } = [];
    public NodeDropDiagnostics Diagnostics { get; init; } = new() { Source = "custom-import" };
}

public sealed class ProfileActivationResult {
    public string ProfileId { get; init; } = "";
    public int GeneratedNodes { get; init; }
    public int DroppedNodes { get; init; }
    public int IncompatibleNodes { get; init; }
    public IReadOnlyList<string> IncompatibleReasons { get; init; } = [];
    public NodeDropDiagnostics? DropDiagnostics { get; init; }
    public bool HasDrops => DroppedNodes > 0 || IncompatibleNodes > 0 || DropDiagnostics is { HasDrops: true };

    public static ProfileActivationResult FromBuilt(string profileId, BuiltCoreConfig built) => new() {
        ProfileId = profileId,
        GeneratedNodes = built.GeneratedNodes,
        DroppedNodes = built.DroppedNodes,
        IncompatibleNodes = built.IncompatibleNodes,
        IncompatibleReasons = built.IncompatibleReasons,
        DropDiagnostics = built.DroppedNodes > 0 || built.IncompatibleNodes > 0
            ? NodeDropDiagnostics.FromBuiltCoreConfig(built, "activation") : null
    };
}
