using System.Collections.Frozen;
using System.Globalization;

namespace Dart.Core.Localization;

public static class I18n
{
    private static readonly FrozenDictionary<string, (string Zh, string En)> Strings = new Dictionary<string, (string Zh, string En)>(StringComparer.Ordinal)
    {
        // Nav & Sidebar
        ["nav.settings"] = ("设置", "Settings"),
        ["status.running"] = ("运行中", "Running"),
        ["status.stopped"] = ("已停止", "Stopped"),
        ["power.start"] = ("启动", "Start"),
        ["power.stop"] = ("停止", "Stop"),
        ["theme.system"] = ("跟随系统", "System"),
        ["theme.light"] = ("浅色", "Light"),
        ["theme.dark"] = ("深色", "Dark"),

        // Dashboard
        ["dash.sysProxy"] = ("系统代理", "System Proxy"),
        ["dash.activeConns"] = ("活动连接", "Active Connections"),
        ["dash.sessionDown"] = ("会话 ↓", "Session ↓"),
        ["dash.sessionUp"] = ("会话 ↑", "Session ↑"),
        ["mode.rule"] = ("规则", "Rule"),
        ["mode.global"] = ("全局", "Global"),
        ["mode.direct"] = ("直连", "Direct"),
        ["mode.block"] = ("黑洞", "Block"),
        ["dash.missingCore"] = ("未检测到 Mihomo 内核，请先前往「设置」下载安装后再启动。", "Mihomo core not found. Download and install it in Settings before starting."),
        ["dash.missingFletch"] = ("未检测到 Fletch 内核，可点击右侧按钮一键在线下载安装。", "Fletch Core not found. Click Manage Core to download and install it online."),
        ["dash.quickActions"] = ("快速操作", "Quick Actions"),
        ["dash.testAll"] = ("全部测速", "Test All"),
        ["dash.updateProfile"] = ("更新当前配置", "Update Profile"),
        ["dash.diagnostics"] = ("网络诊断", "Diagnostics"),
        ["dash.routeCheck"] = ("路由检查", "Route Check"),
        ["dash.netQuality"] = ("网络质量", "Network Quality"),
        ["dash.events"] = ("运行事件", "Runtime Events"),
        ["dash.noEvents"] = ("暂无重要事件", "No important events yet"),
        ["dash.viewLogs"] = ("查看日志", "View Logs"),

        // Profiles
        ["subs.namePlaceholder"] = ("名称（留空随机生成）", "Name (random if empty)"),
        ["subs.urlPlaceholder"] = ("配置链接或分享链接", "Profile URL or share links"),
        ["subs.addBtn"] = ("添加", "Add"),
        ["subs.fetching"] = ("拉取中...", "Fetching..."),
        ["subs.listTitle"] = ("配置列表", "Profile List"),
        ["subs.enable"] = ("启用", "Enable"),
        ["subs.active"] = ("已启用", "Active"),
        ["subs.update"] = ("更新", "Update"),
        ["subs.edit"] = ("编辑", "Edit"),
        ["subs.editRaw"] = ("编辑内容", "Edit Content"),
        ["subs.rollback"] = ("恢复上一版本", "Restore Previous"),
        ["subs.delete"] = ("删除", "Remove"),
        ["subs.viaProxy"] = ("通过代理更新", "Update via proxy"),

        // Nodes
        ["nodes.searchPlaceholder"] = ("搜索节点...", "Search nodes..."),
        ["nodes.test"] = ("测速", "Test"),
        ["nodes.timeout"] = ("超时", "Timeout"),
        ["nodes.allRegions"] = ("全部地区", "All regions"),
        ["nodes.forcePin"] = ("强制覆盖当前策略组", "Force override active group"),
        ["nodes.clearPin"] = ("取消强制覆盖", "Clear force override"),
        ["quality.probing"] = ("采样中", "Sampling"),
        ["quality.good"] = ("稳定", "Stable"),
        ["quality.mid"] = ("中等", "Moderate"),
        ["quality.bad"] = ("较差", "Degraded"),
        ["quality.unavailable"] = ("不可用", "Unavailable"),

        // Connections
        ["conns.searchPlaceholder"] = ("搜索域名、IP、规则或节点...", "Search host, IP, rule, or node..."),
        ["conns.allNetworks"] = ("全部网络", "All networks"),
        ["conns.allRoutes"] = ("全部路由", "All routes"),
        ["conns.closeMatches"] = ("关闭筛选结果", "Close Matches"),
        ["conns.closeAll"] = ("关闭全部", "Close All"),
        ["conns.reset"] = ("重置", "Reset"),

        // DNS
        ["dns.searchPlaceholder"] = ("搜索域名、IP 或上游...", "Search domain, IP, or upstream..."),
        ["dns.allSources"] = ("全部来源", "All sources"),
        ["dns.allTypes"] = ("全部类型", "All types"),
        ["dns.clearCache"] = ("清理缓存", "Clear Cache"),
        ["dns.flushDns"] = ("刷新 DNS 缓存", "Flush DNS Cache"),
        ["dns.flushFakeIp"] = ("清空 Fake-IP 映射池", "Flush Fake-IP Pool"),
        ["dns.clearList"] = ("清空", "Clear"),
        ["dns.reset"] = ("重置", "Reset"),

        // Rules
        ["rules.activeTitle"] = ("当前生效规则", "Active Rules"),
        ["rules.local"] = ("本地规则", "Local Rules"),
        ["rules.remote"] = ("远程规则集", "Remote Rule-Sets"),

        // Tools
        ["tools.groupDiag"] = ("常用诊断", "Quick Diagnostics"),
        ["tools.groupConfig"] = ("配置维护", "Config Maintenance"),
        ["tools.groupSys"] = ("系统工具", "System Tools"),
        ["tools.diag"] = ("一键网络诊断", "Network Diagnostics"),
        ["tools.route"] = ("路由检查器", "Route Inspector"),
        ["tools.dns"] = ("DNS 对比", "DNS Comparison"),
        ["tools.config"] = ("配置检查器", "Config Checker"),
        ["tools.backup"] = ("备份与恢复", "Backup & Restore"),
        ["tools.bundle"] = ("导出诊断包", "Diagnostic Bundle"),
        ["tools.port"] = ("端口检查", "Port Inspector"),
        ["tools.geodata"] = ("GeoData 规则库", "GeoData & Index"),
        ["tools.uwp"] = ("UWP 回环豁免", "UWP Loopback"),

        // Logs
        ["logs.all"] = ("全部", "All"),
        ["logs.debug"] = ("调试", "Debug"),
        ["logs.info"] = ("信息", "Info"),
        ["logs.warn"] = ("警告", "Warning"),
        ["logs.error"] = ("错误", "Error"),
        ["logs.autoScroll"] = ("自动滚动", "Auto-scroll"),
        ["logs.clear"] = ("清空", "Clear"),

        // Tray
        ["tray.running"] = ("● 运行中", "● Running"),
        ["tray.stopped"] = ("○ 已停止", "○ Stopped"),
        ["tray.proxyMode"] = ("代理模式", "Proxy mode"),
        ["tray.showWindow"] = ("显示窗口", "Show window"),
        ["tray.quit"] = ("退出", "Quit")
    }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static IReadOnlyCollection<string> AllKeys => Strings.Keys;

    public static string T(string key, string? lang = "zh")
    {
        if (!Strings.TryGetValue(key, out var pair)) return key;
        return string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase) ? pair.En : pair.Zh;
    }

    private static readonly string[] ByteUnits = ["B", "KB", "MB", "GB", "TB"];
    private static readonly string[] CompactAxisUnits = ["K", "M", "G", "T"];

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        double v = bytes;
        var idx = 0;
        while (v >= 1024 && idx < ByteUnits.Length - 1)
        {
            v /= 1024;
            idx++;
        }
        return idx == 0
            ? $"{(long)v} B"
            : $"{v.ToString(v >= 100 ? "0" : "0.00", CultureInfo.InvariantCulture)} {ByteUnits[idx]}";
    }

    public static string FormatRate(long bytesPerSec)
    {
        if (bytesPerSec < 1) return "0 B/s";
        double v = bytesPerSec;
        var idx = 0;
        while (v >= 1024 && idx < ByteUnits.Length - 1)
        {
            v /= 1024;
            idx++;
        }
        return idx == 0 || v >= 100
            ? $"{Math.Round(v).ToString("0", CultureInfo.InvariantCulture)} {ByteUnits[idx]}/s"
            : $"{v.ToString("0.0", CultureInfo.InvariantCulture)} {ByteUnits[idx]}/s";
    }

    public static string FormatCompactAxisRate(double bytesPerSec)
    {
        if (bytesPerSec < 1) return "0";
        if (bytesPerSec < 1024) return $"{Math.Round(bytesPerSec):0}B/s";
        var v = bytesPerSec;
        var i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < CompactAxisUnits.Length - 1);
        return (v >= 10 ? Math.Round(v).ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.0", CultureInfo.InvariantCulture))
               + CompactAxisUnits[i] + "/s";
    }
}
