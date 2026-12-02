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
        ["2.3.0"] = new ReleaseNotesEntry(
            Version: "2.3.0",
            TitleZh: "Dart Network Control v2.3.0 更新说明",
            TitleEn: "What's New in Dart Network Control v2.3.0",
            SubtitleZh: "内存占用大幅降低（后台待机最低仅约 2 MB），全面升级传输性能，并正式带来全新的 Fletch 专属内核。",
            SubtitleEn: "Dramatically lower memory usage (as low as ~2 MB idle in the background), faster throughput, and the debut of Fletch Core.",
            Sections:
            [
                new ReleaseNoteSection(
                    Glyph: "\uE945",
                    HeadingZh: "超低内存占用与性能飞跃",
                    HeadingEn: "Ultra-Low Memory & Faster Performance",
                    ItemsZh:
                    [
                        "后台待机内存最低仅约 2 MB：最小化到系统托盘后会自动释放界面缓存并深度休眠，全天挂在后台几乎不占电脑资源。",
                        "启动更迅速、连续切换更跟手：全面采用原生编译技术并优化操作响应，快速连续切换节点、代理模式或开关虚拟网卡（TUN）时顺滑不卡顿。",
                        "高速下载与大流量传输大幅提速：升级虚拟网卡（TUN）底层收发引擎，跑满高带宽网络更轻松，在 Windows 11 新版系统下长时间运行更稳健，后台 TUN 服务内存也进一步精简。"
                    ],
                    ItemsEn:
                    [
                        "Idle background memory as low as ~2 MB: minimizing to the system tray automatically releases UI caches into deep sleep so Dart stays practically invisible to system resources.",
                        "Snappier startup and instant switching: natively compiled from the ground up so rapid node switches, mode changes, and TUN toggles feel effortless without lag.",
                        "Major TUN speed boost: a redesigned packet engine delivers much higher upload and download speeds on fast connections, rock-solid Windows 11 stability, and a leaner TUN background service."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE950",
                    HeadingZh: "认识全新的 Fletch 专属内核",
                    HeadingEn: "Meet the New Fletch Core",
                    ItemsZh:
                    [
                        "专为轻量与高速打造：本版默认搭载全新的 Fletch 专属内核，兼顾更低的内存占用、毫秒级启动与海量分流规则极速匹配；同时仍支持按需一键下载切换 Mihomo 内核，原有订阅直接通用。",
                        "内核可单独在线升级：无需等待软件大版本更新，在「设置 → 内核与关于」中即可单独检查并一键热更新 Fletch 内核，几秒内自动重启恢复连接。",
                        "分流数据无感热更新：将网站、IP、国家地区与运营商数据整合为单一高速规则库，在线更新规则数据时直接生效，不会打断正在观看的视频或下载任务。"
                    ],
                    ItemsEn:
                    [
                        "Built for speed and efficiency: Fletch Core is now the default engine, combining low memory usage, near-instant startup, and fast rule matching — while Mihomo Core remains one click away using the same profiles.",
                        "Independent one-click core updates: update Fletch Core anytime in Settings -> Core & About without waiting for a full app release, restarting seamlessly in seconds.",
                        "Zero-interruption rule updates: domain, IP, country, and carrier routing data now live in a single fast index that updates live without dropping active streams or downloads."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE968",
                    HeadingZh: "更聪明的联网体验与直观监控",
                    HeadingEn: "Smarter Networking & Clearer Insights",
                    ItemsZh:
                    [
                        "订阅专属 DNS 精准隔离：自动识别订阅提供的私有 DNS 并仅用于解析节点服务器地址，日常浏览网页依然使用干净快速的分流解析，节点连通率与日常网速两不误。",
                        "新增「DNS 记录」与多维「实时连接」统计：一眼看清域名解析结果与缓存命中情况，并支持按节点、网站、分流规则或应用程序查看流量排行。",
                        "网卡加速与日志详略随心调：「设置 → 网络与端口」新增大包加速（MTU 9000）实时切换；「运行日志」支持 6 档详细程度一键切换，平时安静省资源，排障时细节一目了然。"
                    ],
                    ItemsEn:
                    [
                        "Smarter profile DNS isolation: profile-supplied private DNS is now used strictly to resolve proxy node addresses, keeping your everyday web browsing fast and clean.",
                        "New DNS Records & richer Connection stats: inspect live domain lookups at a glance and break down traffic usage by node, website, rule, or app.",
                        "Live network & log controls: toggle Jumbo MTU (9000) on the fly in Settings -> Network & Ports, and switch between 6 log detail levels live without restarting."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE7F4",
                    HeadingZh: "更精致的桌面细节",
                    HeadingEn: "Refined Desktop Experience",
                    ItemsZh:
                    [
                        "完美适配 Windows 分屏与多屏缩放：修复使用系统分屏贴靠后窗口边缘留缝或出现空白区域的问题，跨不同缩放比例屏幕移动更自然，全局选项卡字号也更协调统一。",
                        "软件在线升级更省心：当免安装增量通道受网络影响时自动切换为完整安装包升级；你也可以随时在「设置 → 内核与关于」点击「更新日志」重看本页内容。"
                    ],
                    ItemsEn:
                    [
                        "Seamless Windows split-screen & multi-monitor scaling: fixed edge gaps and blank areas when using Windows Snap, with cleaner tab typography across every page.",
                        "More reliable app updates: automatically falls back to the full installer when delta feeds are unreachable, and you can revisit What's New anytime in Settings -> Core & About."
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
