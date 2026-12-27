using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Windows.UI;
using static Dart.App.Helpers.UiKit;
using AD = Dart.App.Dialogs.AppDialogs;

namespace Dart.App.Views;

[Bindable]
public sealed partial class ToolsView : ShellPageBase {
    private readonly StackPanel _groupsRoot = new() { Spacing = 16 };
    private bool _exportingBundle;
    private int _cols = 3, _builtCols = -1, _builtTheme = -1;
    private string _builtLang = "";
    public override string TabKey => "tools";
    protected override void BuildView() => Content = _groupsRoot;
    protected override void OnViewReady() => Refresh();
    protected override Task RefreshCoreAsync(CoreRuntimeStatus? s, bool f) { Refresh(); return Task.CompletedTask; }
    private Func<Task> D(Func<XamlRoot?, DartController, Task> fn) => () => fn(XamlRoot, Ctrl);
    private Func<Task> W(Func<XamlRoot?, Window, DartController, Task> fn) => () => fn(XamlRoot, Shell, Ctrl);
    protected override void OnResponsiveWidthChanged(double width, bool force) {
        var next = width < 560 ? 1 : width < 700 ? 2 : 3;
        if (!force && next == _cols) return;
        (_cols, _builtCols) = (next, force ? -1 : _builtCols);
        if (_builtLang.Length > 0) Refresh();
    }
    private void Refresh() {
        if (!Initialized || (_builtLang == Lang && _builtTheme == ThemeKey && _builtCols == _cols && _groupsRoot.Children.Count > 0)) return;
        (_builtLang, _builtTheme, _builtCols) = (Lang, ThemeKey, _cols);
        _groupsRoot.Children.Clear();
        void Add(string key, Color accent, (string, string, string, string, Func<Task>)[] cards) =>
            _groupsRoot.Children.Add(VStack(8, MakeSectionHeader(T(key)), BuildActionCardGrid(Ctrl, _cols, accent, Lang, cards, showBusy: true)));
        Add("tools.groupDiag", AccentBlue, [
            ("\uE9D2", "tools.diag", "Check proxy & egress IP", "检测代理服务与出口 IP", W(AD.ShowNetworkDiagnosticsDialogAsync)),
            ("\uE816", "tools.route", "Inspect matched rule & outbound", "查询域名或 IP 的命中规则与出站", D(AD.ShowRouteInspectorDialogAsync)),
            ("\uE774", "tools.dns", "Compare DNS resolvers", "对比多路 DNS 解析并检测污染风险", D(AD.ShowDnsCompareDialogAsync))]);
        Add("tools.groupConfig", AccentTeal, [
            ("\uE9D9", "tools.config", "Preview generated config & validate", "预览运行配置并验证语法有效性",
                D(AD.ShowConfigCheckerDialogAsync)),
            ("\uE943", "tools.mainConfig", "Edit global parameters, sniffer, TUN & DNS YAML", "编辑全局参数、嗅探、TUN 与 DNS 主配置",
                () => AD.ShowMainConfigEditorDialogAsync(XamlRoot, Ctrl)),
            ("\uE74E", "tools.backup", "Export or restore profiles", "导出全部配置与规则，或从备份恢复",
                W(AD.ShowBackupRestoreDialogAsync)),
            ("\uE8B7", "tools.bundle", "Export a redacted diagnostic bundle", "导出已脱敏的系统诊断包以便排查",
                ExportSupportBundleAsync)]);
        Add("tools.groupSys", StatusGreen, [
            ("\uE968", "tools.port", "Check proxy and API port usage", "检查本地代理与控制端口占用情况", D(AD.ShowPortInspectorDialogAsync)),
            ("\uE8F1", "tools.geodata", "Manage routing databases & index", "查看与更新分流规则库及规则索引", D(AD.ShowGeoDataDialogAsync)),
            ("\uECAA", "tools.uwp", "Manage Store app exemptions", "管理 Microsoft Store 应用代理豁免", D(AD.ShowUwpLoopbackDialogAsync)),
            ("\uE756", "tools.mcp", "Configure dartctl CLI & AI MCP server", "配置 dartctl 命令行与 AI 助手 MCP 接口", D(AD.ShowCliMcpDialogAsync))]);
    }
    private async Task ExportSupportBundleAsync() {
        if (_exportingBundle) return;
        _exportingBundle = true;
        try {
            var name = $"dart-diagnostic-bundle-{DateTime.Now:yyyyMMdd-HHmmss}.json";
            if (await PickSaveFileAsync(Shell, name, ".json", "Diagnostic Bundle") is not { Length: > 0 } dest) return;
            await Ctrl.Toolbox.ExportDiagnosticBundleAsync(dest, (await Ctrl.GetRuntimeStatusAsync()).SystemProxyOn);
            Toast($"Diagnostic bundle exported: {dest}", $"脱敏诊断包已导出：{dest}");
        } finally { _exportingBundle = false; }
    }
}
