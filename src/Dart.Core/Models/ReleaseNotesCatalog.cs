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
        ["2.3.3"] = new ReleaseNotesEntry(
            Version: "2.3.3",
            TitleZh: "Dart Network Control v2.3.3 更新说明",
            TitleEn: "What's New in Dart Network Control v2.3.3",
            SubtitleZh: "「配置订阅」升级为更顺手的「节点管理」，软件与 Fletch 专属内核全面瘦身提速：高速下载与传文件更快、全天后台仅占几兆内存，满速下载时打游戏开语音依然稳当不卡顿。",
            SubtitleEn: "Profiles is now Node Management, paired with a lighter, faster app and Fletch Core — faster downloads and file uploads, just a few megabytes of background memory, and rock-solid gaming and voice calls even during heavy downloads.",
            Sections:
            [
                new ReleaseNoteSection(
                    Glyph: "\uE945",
                    HeadingZh: "桌面端更轻快、切换更顺滑",
                    HeadingEn: "Lighter App & Smoother Navigation",
                    ItemsZh:
                    [
                        "打开软件更快、挂在后台更省内存：双击图标即可迅速亮起主界面，开机自动启动或最小化到右下角托盘时会自动释放闲置内存，全天挂着也轻巧无感。",
                        "切节点、改规则即点即用：优化日常切换流程，更换节点、调整分流规则或策略组时直接生效，省去反复重启等待。",
                        "页面过渡自然、列表刷新不闪烁：切换左侧页面与顶部标签时带来顺滑的滑动过渡（设置图标与启动按钮也加入了灵动反馈），实时连接、DNS 记录与节点测速在刷新数字时稳定不跳动，安装包也更精简。"
                    ],
                    ItemsEn:
                    [
                        "Quicker launch & lighter background footprint: the main window opens right away, and minimizing to the system tray or starting silently with Windows automatically frees idle memory.",
                        "Instant node & rule switching: everyday node, routing rule, and policy changes take effect immediately with far fewer waits.",
                        "Smooth page transitions & steady live lists: switching sidebar pages and top tabs now glides naturally (with subtle motion on the Settings icon and power button), while live Connections, DNS, and Node lists update numbers smoothly without visual flicker."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE950",
                    HeadingZh: "Fletch 专属内核更快更省资源（v0.14.0）",
                    HeadingEn: "Faster, Lighter Fletch Core (v0.14.0)",
                    ItemsZh:
                    [
                        "下载与传文件全面提速，内存只占几兆：优化部分协议参数，多任务同时下载速度翻倍，上传大文件与发视频提速约一半；内核平时待机仅占约 2 MB 内存，就算跑满宽带也只占约 5–11 MB。",
                        "规则再多、开的软件再满也秒连不卡：对 Fletch 专属内核进行了大幅瘦身精简，升级了网址与本地软件的快速识别机制；就算导入几万条分流规则、电脑同时开着十几个软件，打开网页和联网依然瞬间响应。",
                        "开着虚拟网卡（TUN）边下载边打游戏依然稳：加快了 TUN 模式下的网页连接响应，并为实时流量加上智能保护——就算后台正在满速下载大文件或遇到慢速连接，打游戏、开语音会议依然不卡麦、不掉线，内存也不会越积越多。",
                        "改设置免重复下载、遇小状况不断网：修改设置或切换分流方案时，没变过的订阅和规则库会直接复用，不用每次重新联网下载；万一切换途中遇到端口被占用等小状况，也会自动退回原来的可用连接，不会突然断网。"
                    ],
                    ItemsEn:
                    [
                        "Faster downloads & uploads in just a few MB of RAM: tuned protocol parameters to double multi-task download speeds and speed up large uploads by ~50%, while Fletch Core uses only ~2 MB idle and ~5–11 MB at full speed.",
                        "Instant connections even with huge rule lists: a slimmer Fletch Core and faster app-and-website lookup mean pages and apps connect right away, even with tens of thousands of routing rules and dozens of programs open.",
                        "Smooth gaming & voice calls in TUN mode during heavy downloads: faster TUN domain responses and smart memory protection keep online games and voice calls steady without lag or memory growth, even while downloading large files in the background.",
                        "Hassle-free setting changes without dropped connections: changing settings or routing rules reuses unchanged subscriptions locally instead of re-downloading them, and automatically falls back to your working connection if a port conflict or hiccup occurs mid-switch."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE968",
                    HeadingZh: "节点管理升级与实用小改进",
                    HeadingEn: "Easier Node Management & Handy Touches",
                    ItemsZh:
                    [
                        "「配置订阅」升级为「节点管理」，自建与订阅都能用：现在分设「本地节点」与「远程订阅」两块，除了导入订阅链接，还能直接填表添加自己的节点（支持 SOCKS5、HTTP/HTTPS、SS、VLESS、VMess、Trojan、Hysteria2、AnyTLS、TUIC）或批量粘贴分享链接，可单独使用也能和订阅搭配使用。",
                        "多任务同时联网更稳当：修复了大量网页与软件同时联网时偶发短暂卡顿的小问题，并优化了异常请求的断开方式，减少浏览器或软件偶发弹出连接报错。",
                        "查网址走哪条线秒出结果、新内核贴心提醒：在「实用工具 → 路由检查」里输入网址就能立刻看到它会走直连还是哪个代理节点；当内核有新版本时，首页状态卡会安静显示「新版本」小标签，点一下就能去升级。"
                    ],
                    ItemsEn:
                    [
                        "Profiles upgraded to Node Management for both custom & subscription nodes: now organized into Local Nodes and Remote Subscriptions — add your own nodes via a simple form (SOCKS5, HTTP/HTTPS, SS, VLESS, VMess, Trojan, Hysteria2, AnyTLS, TUIC) or paste share links in bulk, standalone or alongside subscriptions.",
                        "Steadier connections under heavy multitasking: fixed a rare brief hiccup when many apps or browser tabs connect at once, and smoothed out how unsupported requests close so apps see fewer connection errors.",
                        "Instant Route Inspector & gentle update reminder: type any website into Tools -> Route Inspector to see right away whether it goes direct or through a proxy, and look for a quiet \"New Version\" badge on the Home core card whenever a core update is ready."
                    ])
            ]),
        ["2.3.2"] = new ReleaseNotesEntry(
            Version: "2.3.2",
            TitleZh: "Dart Network Control v2.3.2 更新说明",
            TitleEn: "What's New in Dart Network Control v2.3.2",
            SubtitleZh: "重点解决看视频与刷多图网页时偶发卡图、转圈的问题，让长连接自愈与虚拟网卡（TUN）切换更干脆。",
            SubtitleEn: "Eliminates intermittent stalled thumbnails and image loads while streaming video, with faster long-connection recovery and instant TUN fallback.",
            Sections:
            [
                new ReleaseNoteSection(
                    Glyph: "\uE950",
                    HeadingZh: "看视频与刷大图不再偶发卡住（Fletch v0.13.0）",
                    HeadingEn: "Smooth Video & Image Loading (Fletch v0.13.0)",
                    ItemsZh:
                    [
                        "视频与网页图片互不抢道：优化底层多路连接调度，遇到高流量视频或后台长连接繁忙时会自动开辟新通道，彻底解决看了一会儿视频后网页缩略图、头像刷不出来的问题。",
                        "旧连接失活自动换新：新增后台空闲通道巡检与超时快速换线机制，一旦发现复用通道没反应便立即切到新连接；智能优选（🧠 Smart）也会按真实响应速度打分，不再死守卡顿节点。"
                    ],
                    ItemsEn:
                    [
                        "No more video-vs-thumbnail head-of-line stalls: upgraded session pooling to open fresh channels whenever existing ones are busy, preventing video streams or background connections from blocking thumbnails and avatars.",
                        "Automatic dead-session recovery: added background idle liveness sweeps and fast first-byte timeout eviction so unresponsive channels switch immediately, while Smart routing scores nodes by real response times."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE968",
                    HeadingZh: "虚拟网卡（TUN）秒级回退与长连接保活",
                    HeadingEn: "Instant TUN Fallback & Connection Keep-Alive",
                    ItemsZh:
                    [
                        "屏蔽 QUIC 时网页瞬间切回常规连接：开启「屏蔽代理 QUIC」后，TUN 模式会直接给浏览器发明确的拒绝回应，浏览器无需傻等超时就能瞬间切回稳定的常规连接，打开网页更干脆。",
                        "底层心跳保活与规则库加固：真正启用系统网卡级 TCP 保活机制，减少路由器或运营商半路掐断空闲连接；同时加大 TUN 高速收发缓冲，并在打包更新时完整保留四合一规则库中的运营商（ASN）分流数据。"
                    ],
                    ItemsEn:
                    [
                        "Instant browser fallback when blocking QUIC: TUN now sends an explicit rejection response on blocked UDP 443 traffic so browsers fall back to reliable TCP connections in milliseconds instead of waiting for timeouts.",
                        "OS-level TCP keep-alive & intact 4-in-1 rule data: enabled native socket keep-alive probes to reduce mid-path idle drops, expanded TUN high-load send buffers, and ensured ASN routing data stays intact across updates."
                    ])
            ]),
        ["2.3.1"] = new ReleaseNotesEntry(
            Version: "2.3.1",
            TitleZh: "Dart Network Control v2.3.1 更新说明",
            TitleEn: "What's New in Dart Network Control v2.3.1",
            SubtitleZh: "大幅加快首次打开网页的域名解析速度，精简安装包体积，并全面加固 Windows 11 新版系统下的运行稳定性。",
            SubtitleEn: "Dramatically faster initial DNS resolution for snappier web browsing, a slimmer installer footprint, and hardened Windows 11 stability.",
            Sections:
            [
                new ReleaseNoteSection(
                    Glyph: "\uE945",
                    HeadingZh: "域名解析竞速提速，打开网页不干等（Fletch v0.12.0）",
                    HeadingEn: "Faster Racing DNS Lookups (Fletch v0.12.0)",
                    ItemsZh:
                    [
                        "多路 DNS 自动赛跑择优：同时配置多个解析服务器时会自动并发比快，遇到响应慢或临时抽风的地址自动降权绕开，不再因为单个上游卡顿导致打开新网站干等好几秒。",
                        "加密解析复用与节点无感续期：复用加密 DNS 连接、合并同一域名的重复查询，并在后台提前静默刷新即将过期的节点域名；海外加密 DNS 也会自动走代理通道，国内外解析各行其道。"
                    ],
                    ItemsEn:
                    [
                        "Concurrent DNS racing with automatic failover: multiple configured DNS servers now race concurrently while slow or failing endpoints are automatically deprioritized, eliminating multi-second stalls on new sites.",
                        "Encrypted DNS reuse & seamless node renewal: reuses encrypted DoH connections, deduplicates concurrent queries for the same domain, refreshes expiring node hostnames silently in the background, and routes remote encrypted DNS through the proxy automatically."
                    ]),
                new ReleaseNoteSection(
                    Glyph: "\uE968",
                    HeadingZh: "策略组更干净、系统兼容更稳固",
                    HeadingEn: "Cleaner Policy Groups & Hardened Stability",
                    ItemsZh:
                    [
                        "精准还原策略组与剔除提示假节点：完整保留订阅里原有的「直连 / 拦截」策略选择，并自动过滤「剩余流量 / 套餐到期」这类提示信息节点，避免它们混进自动测速和智能优选列表。",
                        "Win11 稳定加固与安装包瘦身：TUN 模式默认锁定纯用户态协议栈，规避新版 Windows 11 与第三方网络驱动冲突引发的蓝屏风险；加固后台 TUN 服务目录安全隔离，并将安装包精简为默认仅内置 Fletch 专属内核（Mihomo 仍支持在软件内一键按需下载）。"
                    ],
                    ItemsEn:
                    [
                        "Cleaner policy groups without info pseudo-nodes: preserves subscription direct/reject policy choices accurately and filters out quota/expiration notice entries from latency tests and Smart routing.",
                        "Windows 11 hardening & slimmer installer: keeps TUN on the pure userspace stack by default to avoid Windows 11 third-party driver conflicts, strengthens background TUN service isolation, and bundles Fletch Core by default (with Mihomo available on demand in one click)."
                    ])
            ]),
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
    /// Returns recent release notes from the same major version that are strictly older than
    /// <paramref name="currentVersion"/>, ordered newest-first (e.g. v2.3.0 when viewing v2.3.3).
    /// </summary>
    public static IReadOnlyList<ReleaseNotesEntry> GetRecentEntries(string? currentVersion, int maxCount = 5)
    {
        if (maxCount <= 0)
            return [];
        var normalized = AppConstants.NormalizeVersionString(currentVersion);
        if (string.IsNullOrEmpty(normalized) || !TryParseMajor(normalized, out var currentMajor))
            return [];

        return Entries.Values
            .Where(e => TryParseMajor(e.Version, out var major) &&
                        major == currentMajor &&
                        UpdateService.CompareVersionTags(normalized, e.Version) > 0)
            .OrderByDescending(e => e.Version, Comparer<string>.Create(UpdateService.CompareVersionTags))
            .Take(maxCount)
            .ToList();
    }

    private static bool TryParseMajor(string? ver, out int major)
    {
        major = 0;
        if (string.IsNullOrWhiteSpace(ver))
            return false;
        var span = ver.AsSpan().Trim().TrimStart(['v', 'V']);
        var dot = span.IndexOf('.');
        var head = dot > 0 ? span[..dot] : span;
        return int.TryParse(head, out major);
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
