namespace Dart.Core.Models;

public sealed record ReleaseNoteSection(
    string Glyph, string HeadingZh, string HeadingEn, IReadOnlyList<string> ItemsZh, IReadOnlyList<string> ItemsEn);
public sealed record ReleaseNotesEntry(
    string Version, string TitleZh, string TitleEn, string SubtitleZh, string SubtitleEn, IReadOnlyList<ReleaseNoteSection> Sections);

public static class ReleaseNotesCatalog {
    public const string PendingUpdateMarkerFileName = ".pending-whats-new";

    private static ReleaseNoteSection Sec(string g, string zhH, string enH, params (string Zh, string En)[] items) =>
        new(g, zhH, enH, items.Select(static i => i.Zh).ToArray(), items.Select(static i => i.En).ToArray());

    private static ReleaseNotesEntry Entry(string v, string subZh, string subEn, params ReleaseNoteSection[] sections) =>
        new(v, $"Dart Network Control v{v} 更新说明", $"What's New in Dart Network Control v{v}", subZh, subEn, sections);

    private static readonly Dictionary<string, ReleaseNotesEntry> Entries = new ReleaseNotesEntry[] {
        Entry("3.5.0",
            "打字搜索与切换策略组更跟手，大订阅加载、更新与查分流更快，网络检测和导出日志不再卡窗口，挂托盘休眠更省内存。",
            "Smoother typing in search and instant policy-group toggles, faster large-profile loading and updates, " +
            "non-blocking network checks and log exports, and cleaner memory release in tray sleep.",
            Sec("\uE721", "搜索不卡输入，切换策略组不闪跳", "Smooth Search Typing & Flicker-Free Policy Groups",
                ("边打字边搜几万条规则也不卡：在节点、分流规则、实时连接和运行日志里连续输入关键词时不再一顿一顿，" +
                 "筛选放到后台自动完成，清空搜索也能立刻恢复列表。",
                 "No typing lag across tens of thousands of rules: typing continuously in Nodes, Rules, Connections, " +
                 "or Logs now filters smoothly in the background and restores the full list right away when cleared."),
                ("切换策略组原地刷新不闪烁：展开策略组、修改出站节点或切换「强制代理 / 直连 / 阻断」时直接就地更新卡片，" +
                 "不再整页重新加载或跳动。",
                 "In-place policy group updates without page jumps: expanding a group, picking an outbound node, " +
                 "or toggling Proxy / Direct / Reject updates the card right in place without rebuilding the page.")),
            Sec("\uE945", "大订阅加载更新更快，挂后台更轻巧", "Faster Large Profiles & Lighter Tray Sleep",
                ("大配置查分流与刷新订阅更省时：大幅加快含大量节点与自定义 DNS 规则的订阅加载及域名去向查询；" +
                 "更新订阅时自动记住上次成功的拉取方式一步直连，保存历史备份也不耽误其他操作。",
                 "Quicker DNS routing checks & one-step subscription updates: profiles with many nodes and custom DNS " +
                 "rules load and answer route lookups much faster, while subscription refreshes remember the working " +
                 "request format so updates connect on the first try."),
                ("退到托盘休眠释放内存更干净：最小化隐藏到右下角托盘进入休眠后，旧配置的缓存会随内存回收一并清空，" +
                 "长时间挂机依旧保持低内存占用。",
                 "Cleaner memory release in tray sleep: minimizing Dart to the system tray lets old profile caches " +
                 "clear out completely during sleep, keeping memory usage low all day.")),
            Sec("\uE9D9", "网络诊断与导出日志不卡界面，更新校验更安心", "Responsive Diagnostics & Stricter Update Checks",
                ("网络检测和导出诊断包更快、随时可停：点「检测代理网络状态」或导出脱敏日志与诊断包时多项检查同时进行，" +
                 "自动抹掉密码和订阅链接的过程在后台完成不再卡住窗口，中途关闭或取消也能立刻停下。",
                 "Faster, non-blocking network checks & exports: running network diagnostics or exporting redacted " +
                 "logs and diagnostic bundles runs checks in parallel in the background without freezing the window, " +
                 "and stops promptly if you cancel."),
                ("安装包命名更统一，内核来源校验更严格：下载页面的安装版与便携版统一按「Dart-Setup / Dart-Portable」清晰归类，一眼找对版本；构建与校验也强制核对官方发布签名，日常升级更安心。",
                 "Unified package names & stricter official core checks: installers and portable archives now follow a clean Dart-Setup / Dart-Portable naming layout so the right download is easy to spot, while build and update flows enforce official provenance verification."))),
        Entry("3.4.0",
            "新增二维码扫码导入与生成、全局及单配置覆写、编辑器彩色高亮与一键排版，托盘就能快选节点，超多节点秒开不卡顿。",
            "Import or share via QR codes, customize profiles with overrides, edit YAML with color highlighting " +
            "and one-click formatting, switch nodes from the tray, and open huge profiles smoothly.",
            Sec("\uED14", "二维码导入分享与配置覆写", "QR Code Import, Sharing & Profile Overrides",
                ("扫码导入与生成二维码：添加节点或订阅时可以直接识别屏幕上的二维码或选择本地图片，" +
                 "也能把现有节点一键生成二维码方便手机扫码。",
                 "Scan screen or image QR codes & share nodes: import nodes or subscriptions directly by scanning a QR code " +
                 "on your screen or from an image file, and generate QR codes for your nodes to scan on mobile."),
                ("全局与单独配置覆写：不用改动原订阅文件，就能给所有订阅或某一个订阅单独追加自己的节点、" +
                 "策略组、分流规则与 DNS 设置，订阅自动更新也不会把你的改动冲掉。",
                 "Global & per-profile overrides: add your own nodes, groups, rules, or DNS settings across all profiles " +
                 "or to a single profile without touching the original file, keeping your customizations intact on updates.")),
            Sec("\uE943", "配置编辑器升级与托盘快捷操作", "Upgraded Config Editor & Quicker Tray Controls",
                ("配置编辑器彩色高亮与一键排版：内置编辑器支持语法颜色区分、实时标出写错的位置并一键跳转，" +
                 "还能一键整齐排版（按 Ctrl+Z 随时撤销）。",
                 "Color-highlighted editor with one-click formatting: the built-in YAML editor highlights syntax in color, " +
                 "pinpoints errors as you type with quick jump-to-line, and tidies indentation in one click (Ctrl+Z to undo)."),
                ("右下角托盘更好用，导航更清爽：右键托盘图标就能直接切换节点和策略组、一键复制终端代理命令；" +
                 "左侧菜单精简合并，运行日志也支持一键导出自动抹掉密码的日志文件。",
                 "Handier tray menu & cleaner navigation: switch nodes or policy groups and copy terminal proxy commands " +
                 "right from the tray icon, browse a tidier sidebar, and export logs with passwords automatically removed.")),
            Sec("\uE945", "大订阅秒开不卡，记住最大化与贴边窗口", "Snappy Large Profiles & Accurate Window Memory",
                ("几百个节点、几万条规则一样流畅：大幅加快大订阅的切换、搜索、连接数统计和后台自动更新速度，" +
                 "右键托盘和打开网络设置也不再卡手。",
                 "Smooth even with hundreds of nodes and tens of thousands of rules: switching large profiles, searching rules, " +
                 "refreshing connection counts, and opening the tray menu or network settings now respond right away."),
                ("窗口最大化与分屏位置记得准：修复最大化或贴靠屏幕边缘关闭软件后，下次打开又缩回最小窗口的问题，" +
                 "高分屏缩放下窗口大小也保持稳定。",
                 "Remembers maximized and snapped windows properly: reopening Dart after closing it maximized or snapped " +
                 "to a screen edge now restores your layout instead of shrinking back to the minimum width."))),
        Entry("3.3.0",
            "支持命令行与 AI 助手帮忙查网络，流量图样式更新，挂后台更省内存，窗口缩放更顺手。",
            "Check your network via command line or AI assistants, view a refreshed traffic chart, " +
            "use less memory in the background, and resize more smoothly.",
            Sec("\uE756", "支持命令行与 AI 助手查网络", "Command Line & AI Assistant Support",
                ("让 AI 助手帮你查状态、排故障：在「诊断工具」里一键复制配置，就能把 Claude、Cursor、Codex、" +
                 "VS Code、Antigravity 等 AI 助手连上 Dart，直接问它当前网络通不通、某个网址走了哪个节点，" +
                 "也可以在命令行里输入 dartctl 快速查看。",
                 "Let AI assistants check your network: copy the setup from Toolbox in one click to connect Claude, " +
                 "Cursor, Codex, VS Code, or Antigravity so you can ask whether your proxy is working or which " +
                 "node a website uses, or check directly from the command line with dartctl."),
                ("默认只看不改，不泄露隐私：默认只允许查询状态，不会读取或暴露你的节点密码和订阅链接；" +
                 "如果想让它帮你切节点、加规则，也可以随时手动打开控制开关。",
                 "Read-only and private by default: external tools can only view status by default and cannot see " +
                 "your node passwords or subscription links; you can enable node switching and rule changes anytime.")),
            Sec("\uE9D2", "流量图优化，缩放窗口更顺手", "Improved Traffic Chart & Smoother Window",
                ("带方格的流量图更好看懂：首页流量图换成方格背景，数字刻度不再频繁乱跳，" +
                 "还会标出最近一分钟的最高速度，下载和上传两条线一眼就能分清。",
                 "Easy-to-read grid traffic chart: the Home traffic chart now uses a clean grid background with " +
                 "steady speed scales, a 60-second peak line, and clearly distinct download and upload lines."),
                ("窗口更轻巧、拉窄也不挡字：优化了默认窗口大小，往下拉高窗口时会先把底部的快捷按钮完整露出来；" +
                 "左右拉窄窗口时文字会自动收起不再被切半，弹窗里点复制也会直接在当前弹窗里提示。",
                 "Better window fit without clipped text: pulling the window taller reveals the bottom buttons " +
                 "completely first, narrowing no longer cuts off labels or badges, and copy notices show up right " +
                 "inside the open dialog.")),
            Sec("\uE945", "开机挂后台更省内存，安装包选择更清晰", "Lower Background Memory & Clearer Installers",
                ("开机直接挂托盘一样省内存：修复开机静默启动到右下角托盘时内存没有及时收紧的问题，" +
                 "现在一启动进后台就会自动降到低内存占用。",
                 "Low memory right from tray startup: starting minimized in the system tray at login now trims " +
                 "memory automatically right away."),
                ("安装包名称更清楚，新增不带内核的轻量版：下载页面统一标明电脑架构（x64 / arm64），" +
                 "并新增不打包内核的小体积安装包（打开软件后按需下载内核），老版本在线更新也能直接平滑升级。",
                 "Clearer installer names & lightweight no-core option: installers now clearly label x64 and arm64 " +
                 "and include a smaller no-core option (which downloads the core on demand), with smooth updates " +
                 "from older versions."))),
        Entry("3.2.3",
            "智能选路直接显示 0–100 分质量评分，新增主配置文件编辑器，修复服务器与远程桌面长时间挂机点不动窗口的问题，挂后台更省内存。",
            "Adds clear 0–100 Smart node quality scores and a Main Config editor, fixes window freezes after long " +
            "Remote Desktop or server runs, and uses less memory in the background.",
            Sec("\uE945", "智能选路评分更直观，主配置随手可改", "Clearer Smart Scores & Built-In Main Config Editor",
                ("节点好不好用一眼看懂：智能选路改由内核直接实时调度，并把原本晦涩的状态词换成直观的 0–100 分与" +
                 "「极佳 / 良好 / 一般 / 较差 / 离线」标签，悬停还能查看延迟、抖动和切换原因。",
                 "Easy-to-read 0–100 node scores: Smart routing now runs directly in the core and replaces cryptic " +
                 "status tags with clear 0–100 scores (Excellent / Good / Fair / Poor / Offline) plus hover details."),
                ("新增主配置文件编辑：在「节点管理」「设置」和「诊断工具」里都能直接打开并修改全局主配置" +
                 "（端口、运行模式、自定义 DNS、前后置规则等），自带中英文注释说明，保存自动检查语法并与界面开关同步。",
                 "Built-in Main Config editor: open and edit global settings (ports, mode, custom DNS, extra rules) " +
                 "from Node Management, Settings, or Toolbox, with bilingual comments, syntax checks, and UI sync.")),
            Sec("\uE9D9", "长期挂机不卡死，后台更省内存更安全", "Steadier Long Runs, Lower RAM & Safer Privacy",
                ("修复服务器与远程桌面长期挂机点不动：解决在 Windows Server 或远程桌面反复断开重连、长时间挂机后" +
                 "可能出现的窗口点击没反应问题，几天不关机也能顺畅操作。",
                 "No more frozen clicks on servers or Remote Desktop: fixes an issue where the window could stop " +
                 "responding to clicks after multi-day runs or repeated Remote Desktop reconnects."),
                ("后台内存回落更干脆：生成和解析大配置用完的缓存会自动清零归还，不再长期占着不放；" +
                 "未启动内核时也停止多余的页面轮询，挂着更轻快。",
                 "Cleaner background memory use: large config buffers are cleared and released after use instead of " +
                 "staying pinned per thread, and idle pages stop polling while the core is off."),
                ("TUN 服务与日志脱敏更安心：进一步收紧后台 TUN 服务的系统权限防止其他程序越权读取，" +
                 "导出诊断包时也会更彻底地自动抹掉节点密码与密钥。",
                 "Safer TUN service & diagnostic exports: tightens background TUN service permissions and scrubs " +
                 "node passwords and keys more thoroughly when exporting diagnostic bundles."))),
        Entry("3.2.2",
            "修复覆盖安装升级偶发提示“请先关闭程序”以及恢复备份后重新启用已停用订阅的问题，进一步提升长期运行稳定性。",
            "Fixes installer upgrades falsely prompting to close the app and backup restores re-enabling disabled " +
            "subscriptions, with steadier long-running reliability.",
            Sec("\uE9D9", "覆盖升级与备份恢复体验修复", "Smoother Installer Upgrades & Backup Restore",
                ("覆盖安装不再误报程序未关闭：修复退出软件或从应用内打开目录后，安装目录仍被工作目录占用导致升级安装包提示“请先关闭程序”的问题，直接覆盖升级一步到位。",
                 "No false close-app prompt during upgrades: unpins working-directory handles from the install folder " +
                 "so in-place installer updates finish cleanly right after Dart exits."),
                ("恢复备份完整保留「停用订阅」状态：在停用远程订阅、纯用本地节点时导出备份，恢复或重启后不再自动重新启用第一个订阅，同时完整兼容旧版备份导入。",
                 "Backup restore preserves disabled subscriptions: backups exported in pure local-node mode stay " +
                 "disabled across restore and restarts while remaining compatible with older backups."),
                ("后台长驻与切换更稳健：收敛精简底层配置与恢复协调逻辑，长时间挂托盘与多场景切换更省心。",
                 "Steadier all-day tray operation: streamlined internal runtime and recovery coordination for cleaner " +
                 "profile switches and long-running stability."))),
        Entry("3.2.1",
            "修复切换到本地节点仍走订阅出口与系统代理启动误报的问题，支持一键停用远程订阅，并统一规范 HALO 节点展示与表单联动。",
            "Fixes local-node traffic leaking to subscription exits and false startup proxy warnings, adds one-click " +
            "subscription disable, and standardizes HALO labels and form linkage.",
            Sec("\uE9D9", "本地节点出口、系统代理与 HALO 改进", "Local-Node Routing, System Proxy & HALO Polish",
                ("切到本地节点不再串走订阅出口：自动识别各类自定义名称的订阅主出口与兜底策略组；" +
                 "在节点列表选中本地节点时，所有非直连/非拦截流量统一走该本地节点；远程订阅卡片和顶栏菜单也支持一键停用，纯用本地节点运行。",
                 "No egress leak when switching to local nodes: automatically detects brand-named subscription main groups, " +
                 "routes all non-Direct/Reject proxy traffic through your selected local node, and lets you disable " +
                 "active subscriptions in one click."),
                ("消除系统代理启动误报：修复开启「系统代理」启动时，控制台误弹「上次异常退出残留的系统代理未能自动恢复」黄色提示的问题，" +
                 "点「重新检查」也不会再误关正在使用的系统代理。",
                 "No false proxy warning on startup: starting in System Proxy mode no longer shows a false leftover-proxy banner, " +
                 "and clicking Check Again preserves your active Windows proxy."),
                ("HALO 节点展示与表单更整齐：本地节点卡片、地址行与代理列表统一采用 AUTO / QUIC / H2 / TCP / CDN / " +
                 "SPLICE / UDP-STREAM / UDP-QUIC 标签，添加与编辑表单按传输模式自动联动防误配，并兼容 ?network= 分享链接写法。",
                 "Unified HALO labels & form linkage: standardizes AUTO / QUIC / H2 / TCP / CDN / SPLICE / " +
                 "UDP-STREAM / UDP-QUIC tags across node cards, address lines, and proxy lists, prevents conflicting " +
                 "form selections, and accepts ?network= links."),
                ("应用内更新中断自动恢复：更新内核或规则库时就算中途意外打断，重开也会自动回退到可用版本，不影响正常联网。",
                 "Safe recovery for interrupted updates: automatically falls back to a working core or rule index " +
                 "if an in-app update is interrupted mid-flight."))),
        Entry("3.2.0",
            "修改设置有没有真正生效一眼看清，电脑断电或程序意外关闭后也能自动恢复上网设置，改规则与日常切换更省心。",
            "See at a glance whether your changes are live, recover cleanly after unexpected exits, " +
            "and enjoy smoother rule and profile edits.",
            Sec("\uE9D9", "意外退出也能自动恢复，上网设置不乱套", "Automatic Recovery After Unexpected Exits",
                ("异常关闭后重开自动修复：就算遇到断电、死机或强行结束进程，下次打开也会自动检查配置和备份是否完整，" +
                 "并把系统代理还原到接管前的状态，不会关了软件还打不开网页，也不会误改其他软件的代理。",
                 "Safe recovery after crashes or power loss: on next launch, Dart checks your profiles and backups " +
                 "and restores your previous Windows proxy settings so your browser never gets stuck offline."),
                ("一键加分流规则更干净：把网站在「直连 / 代理 / 拦截」之间改来改去时会自动清理旧的重复项，" +
                 "也不会把你之前手动关掉的规则组又悄悄打开。",
                 "Cleaner one-click quick rules: moving a site between Direct, Proxy, or Reject removes old duplicates " +
                 "automatically and never turns disabled rule groups back on.")),
            Sec("\uE968", "设置有没有生效一眼看清，改配置不怕丢内容", "Clear Live Status & Safer Editing",
                ("生效状态清清楚楚：如果设置已经保存、但运行中的内核没能立刻加载成功，控制台会直接提示原因并提供「重试应用」按钮；" +
                 "内核没启动时也会标明「待启动后生效」。",
                 "Know right away if a change is live: if a saved edit fails to load into the running core, Dashboard " +
                 "shows why with a one-click Retry Apply button (or notes that it will apply on next start)."),
                ("手改配置不怕被后台刷新顶掉：打开文本编辑器改配置时，如果正好遇到订阅在后台自动更新，会先提醒你而不会直接覆盖正在写的内容；" +
                 "大配置加载与日常切换也更顺畅。",
                 "No lost edits during auto-updates: if a subscription refreshes in the background while you are editing " +
                 "its text, Dart warns you instead of overwriting your draft, while keeping everyday switching snappy."))),
        Entry("3.1.1",
            "新增原生 Windows ARM64 安装包与便携版支持，核心订阅解析、配置生成与路由诊断全面提速约 2.5 倍。",
            "Adds native Windows ARM64 installers and portable builds with ~2.5x faster profile parsing and routing telemetry.",
            Sec("\uE945", "原生 Windows ARM64 与核心性能提速", "Native Windows ARM64 & Core Speedup",
                ("原生支持 Windows ARM64：同步提供 ARM64 与 x64 原生安装包及便携版，搭载原生 Fletch 专属内核，" +
                 "骁龙 / Windows on ARM 设备无需转译全速运行。",
                 "Native Windows ARM64 builds: ships native ARM64 and x64 installers and portable packages with " +
                 "native Fletch Core — zero emulation overhead on Windows on ARM."),
                ("大型订阅与实时面板更快：订阅解析最高提速 5 倍，配置生成、路由检查 CIDR 匹配、" +
                 "日志脱敏与实时连接分析整体提速约 2.5 倍。",
                 "Faster large profiles & live telemetry: up to 5x faster subscription parsing and ~2.5x faster " +
                 "config generation, CIDR route checks, redaction, and live connection stats."))),
        Entry("3.1.0",
            "新增 Fletch 专属内核原生 HALO 协议全链路支持（双栈自适应传输、多态路径派生与一键生成密钥），并支持全协议节点分享链接一键导出。",
            "Adds full native HALO protocol support for Fletch Core (dual-stack transport, polymorphic paths, " +
            "and one-click keygen) plus share link export.",
            Sec("\uE950", "Fletch 专属内核：原生 HALO 协议支持", "Fletch Core: Native HALO Protocol",
                ("HALO 节点开箱即用：全面支持订阅解析、halo:// 分享链接导入与本地表单创建，自动适配 QUIC / H2 / TCP 双栈传输与动态端口跳跃。",
                 "HALO nodes work out of the box across subscriptions, halo:// share links, and local forms with " +
                 "adaptive QUIC / H2 / TCP transport and port hopping."),
                ("智能表单联动与一键密钥生成：新建 HALO 节点支持一键随机生成 32 字节安全密钥；" +
                 "切换 halo-cdn（过 CDN）自动锁定 H2 传输，路径留空自动按密钥派生多态路径。",
                 "Smart form UX & one-click keygen: generate 32-byte keys in one click, auto-lock H2 in halo-cdn " +
                 "mode, and leave path blank for key-derived polymorphic routing."),
                ("完整接入链式代理与智能选路：HALO 节点可作为任意前置中转跳或落地跳参与链式代理（relay / dialer-proxy），" +
                 "并支持 Smart 传输探测分类。",
                 "Full chained-proxy & Smart support: use HALO as transit or landing hop in relay / dialer-proxy " +
                 "chains with transport-aware Smart probing.")),
            Sec("\uE968", "节点分享链接导出与诊断脱敏", "Share Link Export & Redaction Polish",
                ("一键复制分享链接：在「代理与策略」节点右键菜单与「节点管理 · 本地节点」卡片上均可一键复制标准分享链接" +
                 "（覆盖 HALO、VLESS Reality、VMess、Trojan、SS、Hysteria2、TUIC、AnyTLS、SOCKS5、HTTP/HTTPS）。",
                 "One-click Copy Share Link from node context menus and Local Node cards across HALO, VLESS Reality, " +
                 "VMess, Trojan, SS, Hysteria2, TUIC, AnyTLS, SOCKS5, and HTTP/S."),
                ("日志与诊断包自动脱敏：导出支持诊断包及日志脱敏时自动擦除 halo:// 链接中的密钥凭据，排查分享更安全。",
                 "Automatic halo:// credential redaction in logs and exported support bundles keeps troubleshooting safe."))),
        Entry("3.0.0",
            "全新 3.0 版本：Fletch 专属内核直连 Reality 并支持链式代理，大配置秒开不卡顿，挂后台更省内存、流量统计更准确。",
            "Version 3.0 brings direct Reality & chained proxy support, instant large-profile editing, lower tray RAM, and accurate traffic stats.",
            Sec("\uE950", "Fletch 专属内核：Reality 直连与链式代理", "Fletch Core: Direct Reality & Chained Proxies",
                ("Reality 节点开箱即用：无论是订阅导入、粘贴分享链接还是手动添加，VLESS Reality 节点现在都能直接连接。",
                 "VLESS Reality nodes now work out of the box across subscriptions, share links, and manual entries."),
                ("新增链式代理（前置中转）：添加或批量导入住宅 IP、落地节点时可一键指定「前置代理」（支持智能选路、自动测速或任意中转节点），同时兼容订阅自带的链式配置。",
                 "Chained proxy support: attach any transit proxy or Smart/Auto routing to local or batch-imported " +
                 "landing/residential IPs in one click, with built-in subscription relay compatibility."),
                ("完善 TUN 虚拟网卡与绕过设置：支持自定义绕过网段（系统路由级免进 TUN）、绕过进程与 Fake-IP 豁免域名，" +
                 "并提供 Fake-IP / 真实 IP 切换、多档 MTU 与局域网/Tailscale 绕过开关。",
                 "Full TUN controls & bypass: exclude subnets via Windows routes, bypass apps/processes, exempt " +
                 "Fake-IP domains, toggle Fake-IP/Redir-Host, LAN/Tailscale bypass, and multi-preset live MTU."),
                ("安装包更轻巧，更新不断网：精简掉旧版冗余组件，应用内一键更新内核或规则库实时生效，不中断当前连接。",
                 "Slimmer install without legacy bloat, and one-click core or rule updates apply live without dropping links.")),
            Sec("\uE945", "响应更快，编辑大配置不再卡顿", "Snappier App & Smooth Config Editing",
                ("大订阅秒加载：大幅精简并重写底层逻辑，导入含几万条规则的大型订阅、切换节点和查询分流去向几乎瞬间完成。",
                 "Streamlined under the hood so huge subscriptions, node switches, and route checks finish almost instantly."),
                ("全新配置编辑器：换用原生独立编辑窗口，上万行配置秒开，上下滚动、左右拖长行都很跟手，支持全文搜索与撤销。",
                 "New native editor window opens 10,000+ line configs right away with smooth scrolling, search, and undo."),
                ("画面更清晰跟手：优化多屏缩放与浅色/深色主题细节，页面切换干脆不闪烁，节点快慢与可用状态一眼分清。",
                 "Crisper multi-monitor scaling, clearer theme contrast, smooth transitions, and easy-to-read node health.")),
            Sec("\uE9D9", "挂后台更省心，流量统计不再漏算", "Lighter in the Tray & Accurate Traffic",
                ("全天挂机几乎不占资源：关窗退到托盘或息屏后自动休眠释放内存，鼠标移到托盘图标上就能直接查看实时网速。",
                 "Sleeps automatically in the tray or when the screen turns off to save RAM; hover the tray icon for speeds."),
                ("后台流量完整累计：修复关窗后台期间「会话流量」不统计、重开窗口又清零的问题，只要内核运行全程准确累计。",
                 "Fixed session traffic pausing in the tray or resetting on reopen; foreground and background bytes stay synced."),
                ("日常使用更稳当：全面修复实时连接切换、配置保存及覆盖安装升级前的细节问题，长时间运行更踏实。",
                 "Fixed connection tab switching, profile saving, and installer upgrade edge cases for steady all-day use."))),
        Entry("2.3.3",
            "升级为「节点管理」，应用与 Fletch 专属内核全面瘦身提速：下载上传更快、后台仅占几兆内存，满速下载时游戏语音依旧稳定。",
            "Node Management debuts alongside a faster app and Fletch Core (~2–11 MB RAM) for steady gaming under load.",
            Sec("\uE945", "桌面端更轻快、切换更顺滑", "Lighter App & Smoother Navigation",
                ("启动更迅速，最小化到托盘或开机静默启动时自动释放闲置内存；切节点、改规则与策略组即时生效。",
                 "Faster launches with automatic idle memory trimming in the tray, and instant node/rule switches."),
                ("页面过渡流畅自然，实时连接、DNS 记录与节点测速刷新数值稳定不闪烁。",
                 "Smooth page transitions and flicker-free live updates across Connections, DNS, and Node tests.")),
            Sec("\uE950", "Fletch 专属内核更快更省资源（v0.14.0）", "Faster, Lighter Fletch Core (v0.14.0)",
                ("多任务下载翻倍、大文件上传提速约 50%；内核待机约 2 MB、满速仅占约 5–11 MB，数万条规则下依旧秒连。",
                 "2x downloads and ~50% faster uploads in ~2 MB idle / 5–11 MB peak RAM even with 50k+ rules."),
                ("TUN 模式兼顾高负载与低延迟，改设置自动复用本地缓存并支持切换异常自动回退不掉线。",
                 "Low-latency TUN under load, local cache reuse across setting edits, and safe switch fallback.")),
            Sec("\uE968", "节点管理升级与实用改进", "Node Management & Handy Touches",
                ("区分「本地节点」与「远程订阅」，支持表单建节点与批量粘贴分享链接；新增路由检查器与内核更新静默徽标。",
                 "Local Nodes + Remote Subscriptions with form/link import, Route Inspector, and quiet update badges."))),
        Entry("2.3.2",
            "消除看视频与刷多图网页偶发卡图转圈问题，带来更干脆的长连接自愈与虚拟网卡（TUN）秒级回退。",
            "Eliminates stalled thumbnails during video playback with faster session recovery and instant TUN fallback.",
            Sec("\uE950", "看视频与刷大图不再偶发卡住（Fletch v0.13.0）", "Smooth Video & Image Loading (Fletch v0.13.0)",
                ("优化多路连接池调度避免高流量视频阻塞图片加载，并自动巡检剔除失活通道、按真实首包速度智能选路。",
                 "Improved pooling stops video from blocking thumbnails, with idle liveness sweeps and fast eviction.")),
            Sec("\uE968", "TUN 秒级回退与长连接保活", "Instant TUN Fallback & Keep-Alive",
                ("屏蔽代理 QUIC 时发送明确拒绝响应让浏览器毫秒级切回 TCP，启用系统级 TCP 保活并完整保留 ASN 分流数据。",
                 "Explicit UDP 443 reject enables instant TCP fallback, plus OS TCP keep-alive and intact ASN data."))),
        Entry("2.3.1",
            "大幅加快首次打开网页的域名解析速度，精简安装包体积，并加固 Windows 11 稳定性。",
            "Faster racing DNS resolution, slimmer installer footprint, and hardened Windows 11 stability.",
            Sec("\uE945", "域名解析竞速提速（Fletch v0.12.0）", "Faster Racing DNS Lookups (Fletch v0.12.0)",
                ("多上游 DNS 自动并发竞速并对慢速节点自动降权，复用加密 DoH 连接并后台静默续期节点域名。",
                 "Concurrent DNS racing deprioritizes slow servers, reuses DoH connections, and refreshes node hosts.")),
            Sec("\uE968", "策略组更干净、系统兼容更稳固", "Cleaner Policy Groups & Stability",
                ("保留原订阅直连/拦截策略并自动过滤流量到期提示假节点；默认锁定用户态 TUN 栈规避 Win11 驱动冲突。",
                 "Preserves direct/reject choices, filters quota pseudo-nodes, and defaults to userspace TUN stack."))),
        Entry("2.3.0",
            "后台待机内存最低仅约 2 MB，全面升级传输性能，正式带来全新的 Fletch 专属内核。",
            "Idle background memory down to ~2 MB, major throughput gains, and the debut of Fletch Core.",
            Sec("\uE945", "超低内存占用与性能飞跃", "Ultra-Low Memory & Performance",
                ("最小化托盘自动释放缓存进入深度休眠；原生编译启动迅捷，全新 TUN 收发引擎显著提升高带宽吞吐。",
                 "Deep-sleep tray trimming down to ~2 MB, native-compiled startup, and high-throughput TUN engine.")),
            Sec("\uE950", "认识全新的 Fletch 专属内核", "Meet Fletch Core",
                ("默认搭载轻量高速的 Fletch 专属内核，支持应用内一键热更新内核及四合一规则库且不打断现有连接。",
                 "Lightweight Fletch Core with one-click core updates and zero-drop 4-in-1 rule index hot reloads.")),
            Sec("\uE968", "更聪明的联网体验与桌面细节", "Smarter Networking & Desktop Polish",
                ("订阅私有 DNS 精准隔离，新增 DNS 记录、多维连接统计、MTU 9000 与 6 档日志，并修复多屏分屏贴靠边缘缝隙。",
                 "Isolated private DNS, DNS Records, connection stats, Jumbo MTU 9000, 6 log levels, and Snap fixes."))),
    }.ToDictionary(static e => e.Version, StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<ReleaseNotesEntry> QueryPrior(string norm, Func<int, bool> majorMatch) => Entries.Values
        .Where(e => TryParseMajor(e.Version, out var m) && majorMatch(m) && AppConstants.CompareVersionTags(norm, e.Version) > 0)
        .OrderByDescending(static e => e.Version, Comparer<string>.Create(AppConstants.CompareVersionTags));

    public static bool TryGetForVersion(string? version, out ReleaseNotesEntry? entry) {
        entry = AppConstants.NormalizeVersionString(version) is { } norm && Entries.TryGetValue(norm, out var found) ? found : null;
        return entry != null;
    }

    public static bool TryGetEffectiveForVersion(string? version, out ReleaseNotesEntry? entry) {
        if (TryGetForVersion(version, out entry)) return true;
        var norm = AppConstants.NormalizeVersionString(version);
        entry = !string.IsNullOrEmpty(norm) && TryParseMajor(norm, out var maj)
            ? QueryPrior(norm, m => m == maj).FirstOrDefault() : null;
        return entry != null;
    }

    public static IReadOnlyList<ReleaseNotesEntry> GetRecentEntries(string? currentVersion, int maxCount = 5) =>
        maxCount > 0 && AppConstants.NormalizeVersionString(currentVersion) is { Length: > 0 } norm &&
        TryParseMajor(norm, out var major) && major >= 2
            ? QueryPrior(norm, static m => m >= 2).Take(maxCount).ToList() : [];

    private static bool TryParseMajor(string? ver, out int major) {
        major = 0;
        if (string.IsNullOrWhiteSpace(ver)) return false;
        var s = ver.AsSpan().Trim().TrimStart("vV");
        var dot = s.IndexOf('.');
        return int.TryParse(dot > 0 ? s[..dot] : s, out major);
    }

    public static bool TryResolvePendingWhatsNew(
        string? currentVersion, string? lastSeenVersion, bool hadExistingConfig, bool hasPendingUpdateMarker,
        out ReleaseNotesEntry? entry) {
        entry = null;
        var cur = AppConstants.NormalizeVersionString(currentVersion);
        if (string.IsNullOrEmpty(cur) || !TryGetEffectiveForVersion(cur, out var cand) || cand == null) return false;
        var seen = AppConstants.NormalizeVersionString(lastSeenVersion);
        var unseen = string.IsNullOrEmpty(seen) || AppConstants.CompareVersionTags(cand.Version, seen) > 0;
        if (!unseen || (!hasPendingUpdateMarker && !hadExistingConfig)) return false;
        entry = cand;
        return true;
    }

    public static bool ShouldShowWhatsNew(
        string? currentVersion, string? lastSeenVersion, bool hadExistingConfig, bool hasPendingUpdateMarker) =>
        TryResolvePendingWhatsNew(currentVersion, lastSeenVersion, hadExistingConfig, hasPendingUpdateMarker, out _);
}
