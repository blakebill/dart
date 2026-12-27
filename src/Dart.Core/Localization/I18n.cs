using System.Collections.Frozen;
using System.Globalization;

namespace Dart.Core.Localization;

public static class I18n {
    private const string Table =
        "nav.nodes|节点与策略|Nodes & Groups;nav.subs|配置与订阅|Profiles;nav.settings|设置|Settings;" +
        "profile.active|当前配置|Active Profile;profile.switchActive|切换当前配置|Switch Active Profile;" +
        "profile.localOnly|仅本地节点|Local Nodes Only;profile.noneActive|未启用配置|No Active Profile;" +
        "profile.none|暂无配置|No Profiles;profile.manage|管理配置|Manage Profiles;" +
        "status.running|运行中|Running;status.stopped|已停止|Stopped;power.start|启动|Start;" +
        "power.stop|停止|Stop;theme.system|跟随系统|System;theme.light|浅色|Light;theme.dark|深色|Dark;" +
        "dash.sysProxy|系统代理|System Proxy;dash.activeConns|活动连接|Active Connections;" +
        "dash.availableNodes|可用节点|Available Nodes;" +
        "settings.catRouting|路由与 DNS|Routing & DNS;settings.builtinRules|使用精简内置分流规则|Built-in Rules;" +
        "settings.builtinRulesDesc|启用内置精简分流规则（国内直连与广告拦截）|Use built-in China-direct and ad-blocking rules;" +
        "dash.sessionDown|会话 ↓|Session ↓;dash.sessionUp|会话 ↑|Session ↑;mode.rule|规则|Rule;mode.global|全局|Global;" +
        "mode.direct|直连|Direct;mode.block|黑洞|Block;dash.missingFletch|未检测到 Fletch 内核，可点击右侧按钮一键在线下载安装。|" +
        "Fletch Core not found. Click Manage Core to download and install it online.;" +
        "dash.quickActions|快速操作|Quick Actions;dash.testAll|全部测速|Test All;" +
        "dash.updateProfile|更新当前配置|Update Profile;dash.diagnostics|网络诊断|Diagnostics;" +
        "dash.routeCheck|路由检查|Route Check;dash.netQuality|网络质量|Network Quality;" +
        "dash.events|运行事件|Runtime Events;dash.noEvents|暂无重要事件|No important events yet;" +
        "dash.viewLogs|查看日志|View Logs;subs.namePlaceholder|名称（留空随机生成）|Name (random if empty);" +
        "subs.urlPlaceholder|配置链接或分享链接|Profile URL or share links;subs.addBtn|添加|Add;" +
        "subs.fetching|拉取中...|Fetching...;subs.enable|启用|Enable;subs.disable|停用|Disable;subs.active|已启用|Active;" +
        "subs.update|更新|Update;subs.edit|编辑|Edit;subs.editRaw|编辑内容|Edit Content;subs.editOverride|编辑覆写 YAML|Edit Override YAML;" +
        "subs.openPage|打开提供商主页|Open Provider Page;" +
        "subs.rollback|恢复上一版本|Restore Previous;subs.delete|删除|Remove;subs.viaProxy|通过代理更新|Update via proxy;" +
        "nodes.searchPlaceholder|搜索节点...|Search nodes...;nodes.test|测速|Test;nodes.timeout|超时|Timeout;" +
        "nodes.allRegions|全部地区|All regions;nodes.forcePin|强制覆盖当前策略组|Force override active group;" +
        "nodes.clearPin|取消强制覆盖|Clear force override;quality.good|稳定|Stable;" +
        "quality.excellent|极佳|Excellent;quality.fair|一般|Fair;quality.poor|较差|Poor;quality.offline|离线|Offline;" +
        "conns.searchPlaceholder|搜索域名、IP、规则或节点...|Search host, IP, rule, or node...;" +
        "conns.closeMatches|断开匹配连接|Close Matches;conns.closeAll|断开全部|Close All;conns.reset|重置|Reset;" +
        "dns.searchPlaceholder|搜索域名、IP 或上游...|Search domain, IP, or upstream...;" +
        "dns.clearCache|清理缓存|Clear Cache;dns.flushDns|刷新 DNS 缓存|Flush DNS Cache;" +
        "dns.flushFakeIp|清空 Fake-IP 映射池|Flush Fake-IP Pool;dns.clearList|清空|Clear;dns.reset|重置|Reset;" +
        "rules.activeTitle|当前生效规则|Active Rules;rules.local|本地规则|Local Rules;rules.remote|远程规则集|Remote Rule-Sets;" +
        "tools.groupDiag|常用诊断|Quick Diagnostics;tools.groupConfig|配置维护|Config Maintenance;" +
        "tools.groupSys|系统工具|System Tools;tools.diag|一键网络诊断|Network Diagnostics;" +
        "tools.route|路由检查器|Route Inspector;tools.dns|DNS 对比|DNS Comparison;tools.config|配置检查器|Config Checker;" +
        "tools.mainConfig|主配置编辑器|Main Config Editor;tools.backup|备份与恢复|Backup & Restore;" +
        "tools.bundle|导出诊断包|Diagnostic Bundle;tools.port|端口检查|Port Inspector;tools.geodata|GeoData 规则库|GeoData & Index;" +
        "tools.uwp|UWP 回环豁免|UWP Loopback;tools.mcp|CLI 与 MCP 接入|CLI & MCP;" +
        "logs.all|全部|All;logs.debug|调试|Debug;logs.info|信息|Info;" +
        "logs.warn|警告|Warning;logs.error|错误|Error;logs.autoScroll|自动滚动|Auto-scroll;logs.clear|清空|Clear;" +
        "logs.export|导出|Export;logs.openFolder|打开目录|Open Folder;" +
        "tray.running|● 运行中|● Running;tray.stopped|○ 已停止|○ Stopped;tray.setupRequired|○ 需要配置|○ Setup Required;" +
        "tray.proxyMode|代理模式|Proxy mode;" +
        "tray.tunMode|TUN 模式|TUN Mode;tray.profiles|切换配置|Switch Profile;tray.localNodes|仅本地节点|Local Nodes Only;" +
        "tray.noProfile|未添加配置|No Profile;tray.outbound|出站节点|Outbound;tray.moreNodes|更多节点...|More Nodes...;" +
        "tray.copyProxyEnv|复制终端代理命令|Copy Proxy Env;" +
        "tray.copiedPowerShell|已复制 PowerShell 代理命令。|Copied PowerShell proxy command.;" +
        "tray.copiedCmd|已复制 CMD 代理命令。|Copied CMD proxy command.;" +
        "tray.copiedBash|已复制 Bash 代理命令。|Copied Bash proxy command.;" +
        "tray.showWindow|显示窗口|Show window;tray.quit|退出|Quit;" +
        "tray.startupTunAuth|TUN 自动恢复需要授权|TUN auto-resume requires authorization;" +
        "tray.startupCoreFailed|内核自动启动失败|Core failed to start automatically;" +
        "tray.startupInitFailed|启动初始化失败|Startup initialization failed;" +
        "status.setupRequired|需要配置|Setup Required;power.setup|前往配置|Complete Setup;" +
        "setup.title|开始使用 Dart|Get Started with Dart;" +
        "setup.subtitle|完成以下两步即可启动代理服务。|Complete these two steps to start proxying.;" +
        "setup.step1Title|1. 安装 Fletch 内核|1. Fletch Core;" +
        "setup.step1ReadyDesc|内核已就绪。|Core binary installed and ready.;" +
        "setup.step1MissingDesc|在线下载并安装 Fletch 内核以启用代理服务。|Download and install Fletch Core inline to enable proxying.;" +
        "setup.manageCore|管理内核|Manage Core;setup.installCore|安装 Fletch 内核|Install Fletch Core;" +
        "setup.installing|正在下载并安装 Fletch 内核...|Downloading and installing Fletch Core...;" +
        "setup.ready|已就绪|Ready;" +
        "setup.step2Title|2. 导入订阅或添加本地节点|2. Import Subscription or Local Node;" +
        "setup.step2ReadyDesc|已存在可用配置。安装 Fletch 内核后即可启动代理。|A profile is ready. Install Fletch Core above to start proxying.;" +
        "setup.namePlaceholder|可选名称|Optional name;" +
        "setup.urlPlaceholder|粘贴 Clash 订阅链接，或将 YAML 文件拖放到此处|Paste Clash subscription URL or drop YAML file here;" +
        "setup.paste|粘贴|Paste;setup.pasteTip|从剪贴板粘贴|Paste from clipboard;" +
        "setup.openFile|打开文件|Open File;setup.openFileTip|导入本地 Clash YAML 或文本配置|Import local Clash YAML or text profile;" +
        "setup.dropHint|拖放 Clash YAML 配置文件到此卡片任意位置|Drag and drop a Clash YAML file anywhere on this card;" +
        "setup.dropCaption|拖放导入 Clash YAML 或订阅配置|Drop to import Clash YAML or subscription;" +
        "setup.autoStart|导入后自动启动内核|Start Core after import;" +
        "setup.addLocalNode|添加本地节点|Add Local Node;" +
        "setup.importAndStart|导入并启动|Import & Start;setup.importOnly|导入|Import;" +
        "setup.importing|正在导入...|Importing...;" +
        "setup.unsupportedDrop|不支持所拖放的项目类型。|Unsupported file dropped.;" +
        "setup.fileMissing|所选文件不存在。|Selected file does not exist.;" +
        "setup.fileTooLarge|配置文件超过 32 MB 大小限制。|Profile file exceeds the 32 MB limit.";

    private static readonly FrozenDictionary<string, (string Zh, string En)> Strings = Table.Split(';')
        .Select(static e => e.Split('|')).ToFrozenDictionary(static p => p[0], static p => (p[1], p[2]), StringComparer.Ordinal);
    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB"];

    internal static IReadOnlyCollection<string> AllKeys => Strings.Keys;

    public static string T(string key, string? lang = "zh") =>
        Strings.TryGetValue(key, out var p)
            ? (string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? p.En : p.Zh) : key;

    private static string FormatScaled(long bytes, bool isRate) {
        if (bytes <= 0) return isRate ? "0 B/s" : "0 B";
        double v = bytes;
        var idx = 0;
        while (v >= 1024 && idx < ByteUnits.Length - 1) { v /= 1024; idx++; }
        var whole = idx == 0 || v >= 100;
        var num = (whole && isRate ? Math.Round(v) : v).ToString(whole ? "0" : isRate ? "0.0" : "0.00", CultureInfo.InvariantCulture);
        return $"{num} {ByteUnits[idx]}{(isRate ? "/s" : "")}";
    }

    public static string FormatBytes(long bytes) => FormatScaled(bytes, isRate: false);
    public static string FormatRate(long bytesPerSec) => FormatScaled(bytesPerSec, isRate: true);

    public static double ComputeNiceGraphCeiling(double peakBytesPerSec) {
        const double minFloor = 10 * 1024;
        var target = Math.Max(minFloor, peakBytesPerSec * 1.12);
        double unit = 1024.0;
        ReadOnlySpan<int> steps = [1, 2, 5, 10, 20, 50, 100, 200, 500];
        for (var u = 0; u < 4; u++, unit *= 1024.0) {
            foreach (var s in steps) {
                var cand = s * unit;
                if (cand >= target) return cand;
            }
        }
        return target;
    }

    public static string FormatGraphScaleRate(double bytesPerSec) {
        if (bytesPerSec < 1) return "0 B/s";
        if (bytesPerSec < 1024) return $"{Math.Round(bytesPerSec).ToString("0", CultureInfo.InvariantCulture)} B/s";
        double v = bytesPerSec;
        var idx = 0;
        while (v >= 1024 && idx < ByteUnits.Length - 1) { v /= 1024; idx++; }
        var r = v >= 100 ? Math.Round(v) : Math.Round(v, 1);
        if (r >= 1024 && idx < ByteUnits.Length - 1) { v = r / 1024; idx++; r = Math.Round(v, 1); }
        var whole = r >= 100 || Math.Abs(r - Math.Round(r)) < 0.05;
        return $"{r.ToString(whole ? "0" : "0.0", CultureInfo.InvariantCulture)} {ByteUnits[idx]}/s";
    }
}
