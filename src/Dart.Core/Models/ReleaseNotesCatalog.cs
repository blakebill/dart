using Dart.Core.Runtime;

namespace Dart.Core.Models;

public sealed record ReleaseNoteSection(
    string Glyph,
    string HeadingZh,
    string HeadingEn,
    IReadOnlyList<string> ItemsZh,
    IReadOnlyList<string> ItemsEn);

public sealed record ReleaseNotesEntry(
    string Version,
    string TitleZh,
    string TitleEn,
    string SubtitleZh,
    string SubtitleEn,
    IReadOnlyList<ReleaseNoteSection> Sections);

/// <summary>
/// Built-in bilingual release notes shown once on the first launch after upgrading to a new version.
/// </summary>
public static class ReleaseNotesCatalog
{
    public const string PendingUpdateMarkerFileName = ".pending-whats-new";

    private static readonly Dictionary<string, ReleaseNotesEntry> Entries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1.2.0"] = new ReleaseNotesEntry(
            Version: "1.2.0",
            TitleZh: "Dart Network Control v1.2.0 更新说明",
            TitleEn: "What's New in Dart Network Control v1.2.0",
            SubtitleZh: "全面迈向 .NET 10 NativeAOT 原生架构，带来更轻快的响应体验与更稳健的并发切换控制。",
            SubtitleEn: "Now built with .NET 10 NativeAOT native compilation for faster startup, lower memory footprint, and rock-solid concurrent state transitions.",
            Sections:
            [
                new ReleaseNoteSection(
                    Glyph: "\uE945",
                    HeadingZh: "原生 NativeAOT 架构与性能",
                    HeadingEn: "NativeAOT Architecture & Performance",
                    ItemsZh:
                    [
                        "正式启用 .NET 10 NativeAOT 原生发布，全部源码实现编译期源生成（零运行时反射、零运行时封送），分发体积更小、冷启动更轻快。",
                        "重构实时流量流与万行级分流规则、订阅链接解析路径，采用 UTF-8 流式零分配读取与 Span 切片，大幅降低后台常驻时的内存抖动与 GC 压力。"
                    ],
                    ItemsEn:
                    [
                        "Enabled .NET 10 NativeAOT native publishing by default with full compile-time source generation (zero runtime reflection and zero runtime marshalling) for a smaller footprint and faster startup.",
                        "Rebuilt live traffic streaming and large rule/subscription parsing paths using zero-allocation UTF-8 reading and Span slicing to reduce background memory churn."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE968",
                    HeadingZh: "并发协调与界面稳定性",
                    HeadingEn: "Concurrency & UI Stability",
                    ItemsZh:
                    [
                        "引入多车道并发操作协调器（OperationCoordinator），连续快速切换节点、模式、订阅、开关 TUN 或批量测速时可毫秒级优雅取消旧操作，避免状态错乱与误报错。",
                        "修复从托盘恢复窗口后标题栏右上角关闭按钮偶发保持红色悬停高亮的问题，以及 NativeAOT 下分流规则与连接列表切页异常。"
                    ],
                    ItemsEn:
                    [
                        "Introduced a lane-isolated OperationCoordinator so rapid clicks across node switching, mode toggles, profile switches, TUN changes, and batch latency tests cancel superseded work cleanly without race conditions.",
                        "Fixed the title bar Close button occasionally staying highlighted red after restoring from the system tray, and hardened virtualized list binding for NativeAOT."
                    ])
            ]),
        ["1.1.0"] = new ReleaseNotesEntry(
            Version: "1.1.0",
            TitleZh: "Dart Network Control v1.1.0 更新说明",
            TitleEn: "What's New in Dart Network Control v1.1.0",
            SubtitleZh: "本次更新重点提升了代理连接的顺畅度与断网自恢复能力，并全面优化了界面交互流畅度。",
            SubtitleEn: "This release brings smoother proxy connections, automatic network recovery, and a more responsive interface.",
            Sections:
            [
                new ReleaseNoteSection(
                    Glyph: "\uE968",
                    HeadingZh: "网络连接与稳定性",
                    HeadingEn: "Networking & Stability",
                    ItemsZh:
                    [
                        "优化默认 IPv6 与 TUN 双栈网络配置，有效减少网页图片、视频及部分页面元素偶发加载卡顿的问题。",
                        "「设置 → 网络与端口」新增「屏蔽代理 QUIC (UDP 443)」与「TUN 严格路由」开关，助力浏览器快速回退至更稳定的连接，并更好兼容 WSL2、Docker 与企业 VPN。",
                        "提升订阅规则与 DNS 兼容性：完整保留订阅自带的私有直连 DNS、Hosts 映射与分流规则，不再强行改写原有分流策略。",
                        "新增睡眠唤醒与网络切换自动恢复：电脑从休眠或现代待机唤醒、切换 Wi-Fi 或有线网络后，自动清理失效连接并刷新 DNS 缓存，无需手动重启内核。",
                        "优化自动测速选路（♻️ Auto）与长连接保活机制，显著降低节点频繁切换带来的断流与波动。"
                    ],
                    ItemsEn:
                    [
                        "Refined default IPv6 handling and TUN dual-stack support to reduce stalled images, media, and web page elements.",
                        "Added \"Block Proxied QUIC (UDP 443)\" and \"TUN Strict Route\" toggles in Settings -> Network & Ports for smoother browser fallback and better coexistence with WSL2, Docker, and corporate VPNs.",
                        "Improved subscription compatibility by preserving profile-provided private DNS, Hosts mappings, and routing rules without unintended overrides.",
                        "Added automatic recovery after system wake (including Modern Standby) and network switches, clearing stale connections and refreshing DNS cache without restarting the core.",
                        "Enhanced automatic node selection (♻️ Auto) with smarter stability thresholds and TCP keep-alive to prevent unnecessary node switching."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE945",
                    HeadingZh: "界面流畅度与内核兼容",
                    HeadingEn: "Interface Smoothness & Compatibility",
                    ItemsZh:
                    [
                        "优化左侧导航栏悬停响应与实时流量刷新表现，解决滑动切换标签时偶发不跟手的问题，交互更加顺滑。",
                        "重构「运行日志」页面渲染机制并启用页面缓存，即使累计大量日志也能瞬间切换，滚动浏览更轻快。",
                        "统一「设置」页顶部选项卡与按钮视觉比例，界面排版更协调。",
                        "全面适配新版 Mihomo 内核规范，自动兼容旧版订阅的指纹配置，为 REALITY 等新协议节点提供更稳健的默认支持。"
                    ],
                    ItemsEn:
                    [
                        "Improved left sidebar hover responsiveness and live throughput updates, eliminating intermittent cursor lag when gliding across navigation tabs.",
                        "Redesigned the Logs view with windowed rendering and page caching for instant tab switching and smoother scrolling under heavy log output.",
                        "Unified tab and button proportions across the Settings page for cleaner visual consistency.",
                        "Updated for the latest Mihomo core standards with automatic compatibility for legacy profile fingerprints and reliable defaults for REALITY nodes."
                    ])
            ])
    };

    public static bool TryGetForVersion(string? version, out ReleaseNotesEntry? entry)
    {
        var normalized = AppConstants.NormalizeVersionString(version);
        if (normalized != null && Entries.TryGetValue(normalized, out var found))
        {
            entry = found;
            return true;
        }
        entry = null;
        return false;
    }

    /// <summary>
    /// Decides whether the post-update What's New dialog should be displayed for <paramref name="currentVersion"/>.
    /// Returns true on upgrades (including upgrades from v1.0.0 where <paramref name="lastSeenVersion"/> was absent)
    /// or when Velopack's OnAfterUpdate hook left a pending marker, and false on fresh first-ever installs or repeat launches.
    /// </summary>
    public static bool ShouldShowWhatsNew(
        string? currentVersion,
        string? lastSeenVersion,
        bool hadExistingConfig,
        bool hasPendingUpdateMarker)
    {
        var current = AppConstants.NormalizeVersionString(currentVersion);
        if (string.IsNullOrEmpty(current) || !Entries.ContainsKey(current))
            return false;

        var seen = AppConstants.NormalizeVersionString(lastSeenVersion);
        if (hasPendingUpdateMarker)
            return seen == null || UpdateService.CompareVersionTags(current, seen) > 0;

        if (!hadExistingConfig)
            return false;

        if (string.IsNullOrEmpty(seen))
            return true;

        return UpdateService.CompareVersionTags(current, seen) > 0;
    }
}
