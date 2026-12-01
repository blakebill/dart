using System.Diagnostics;
using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.App.Services;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

namespace Dart.App.Views;

public sealed partial class ToolsView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private bool _initialized;
    private int _columnsPerRow = 3;
    private string _builtLang = "";
    private string _builtThemeKey = "";
    private int _builtCols = -1;
    private readonly StackPanel _groupsRoot = new() { Spacing = 16 };

    public string TabKey => "tools";

    public ToolsView()
    {
        InitializeComponent();
        SizeChanged += OnToolsSizeChanged;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        EnsureBuilt();
        UiKit.ApplyArmedPageEntrance(Content as UIElement);
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        Refresh();
        return Task.CompletedTask;
    }

    public bool FocusSearchBox() => false;

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        var w = viewportWidth > 0 ? viewportWidth : ActualWidth;
        if (w <= 0) return;
        var cols = ComputeColumns(w);
        if (forceRelayout || cols != _columnsPerRow)
        {
            _columnsPerRow = cols;
            if (forceRelayout) _builtCols = -1;
            Refresh();
        }
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _shell ??= App.CurrentApp.MainShell!;
        _initialized = true;
        EntranceNavigationTransitionInfo.SetIsTargetElement(_groupsRoot, true);
        Content = _groupsRoot;
        _columnsPerRow = ComputeColumns(ActualWidth > 0 ? ActualWidth : 1024);
        Refresh();
    }

    private static int ComputeColumns(double width) =>
        width < 560 ? 1 : (width < 820 ? 2 : 3);

    private void OnToolsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        var cols = ComputeColumns(e.NewSize.Width);
        if (cols != _columnsPerRow)
        {
            _columnsPerRow = cols;
            Refresh();
        }
    }

    public void Refresh()
    {
        if (!_initialized) return;
        var lang = _ctrl.Store.GetSettings().Language;
        var themeKey = $"{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}";
        if (_builtLang == lang && _builtThemeKey == themeKey && _builtCols == _columnsPerRow && _groupsRoot.Children.Count > 0)
            return;
        _builtLang = lang;
        _builtThemeKey = themeKey;
        _builtCols = _columnsPerRow;
        var isEn = lang == "en";
        _groupsRoot.Children.Clear();

        AddToolGroup(I18n.T("tools.groupDiag", lang), UiKit.AccentBlue,
        [
            ("\uE9D2", I18n.T("tools.diag", lang), isEn ? "Check proxy service, connectivity, and egress IP" : "检测代理服务、网络连通性与出口 IP",
                () => AppDialogs.ShowNetworkDiagnosticsDialogAsync(XamlRoot, _shell, _ctrl)),
            ("\uE816", I18n.T("tools.route", lang), isEn ? "Inspect matched rule and outbound for a host" : "查询域名或 IP 的命中规则与出站",
                () => AppDialogs.ShowRouteInspectorDialogAsync(XamlRoot, _ctrl)),
            ("\uE774", I18n.T("tools.dns", lang), isEn ? "Compare DNS resolvers to detect hijacking" : "对比多路 DNS 解析并检测污染风险",
                () => AppDialogs.ShowDnsCompareDialogAsync(XamlRoot, _ctrl))
        ]);

        AddToolGroup(I18n.T("tools.groupConfig", lang), UiKit.AccentTeal,
        [
            ("\uE9D9", I18n.T("tools.config", lang), isEn ? "Preview generated config and validate syntax" : "预览运行配置并验证语法有效性",
                () => AppDialogs.ShowConfigCheckerDialogAsync(XamlRoot, _ctrl)),
            ("\uE74E", I18n.T("tools.backup", lang), isEn ? "Export all profiles and settings or restore" : "导出全部配置与规则，或从备份恢复",
                () => AppDialogs.ShowBackupRestoreDialogAsync(XamlRoot, _shell, _ctrl)),
            ("\uE8B7", I18n.T("tools.bundle", lang), isEn ? "Export a redacted diagnostic bundle" : "导出已脱敏的系统诊断包以便排查",
                ExportSupportBundleAsync)
        ]);

        AddToolGroup(I18n.T("tools.groupSys", lang), UiKit.StatusGreen,
        [
            ("\uE968", I18n.T("tools.port", lang), isEn ? "Check whether proxy and API ports are in use" : "检查本地代理与控制端口占用情况",
                () => AppDialogs.ShowPortInspectorDialogAsync(XamlRoot, _ctrl)),
            ("\uE8F1", I18n.T("tools.geodata", lang), isEn ? "View and update routing databases and Fletch rule index" : "查看与更新分流规则库及 Fletch 规则索引",
                () => AppDialogs.ShowGeoDataDialogAsync(XamlRoot, _ctrl)),
            ("\uECAA", I18n.T("tools.uwp", lang), isEn ? "Manage loopback proxy exemptions for Store apps" : "管理 Microsoft Store 应用代理豁免",
                () => AppDialogs.ShowUwpLoopbackDialogAsync(XamlRoot, _ctrl))
        ]);
    }

    private void AddToolGroup(string groupTitle, Color accent, (string Glyph, string Title, string Desc, Func<Task> Action)[] cards)
    {
        var section = new StackPanel { Spacing = 8 };
        section.Children.Add(UiKit.MakeSectionHeader(groupTitle));

        var cols = Math.Max(1, _columnsPerRow);
        var rows = (cards.Length + cols - 1) / cols;
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        for (var cIdx = 0; cIdx < cols; cIdx++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var rIdx = 0; rIdx < rows; rIdx++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < cards.Length; i++)
        {
            var c = cards[i];
            var tBlock = new TextBlock { Text = c.Title, FontWeight = FontWeights.Bold, FontSize = 13.5, Foreground = UiKit.PrimaryTextBrush() };
            var dBlock = new TextBlock { Text = c.Desc, FontSize = 11.5, Foreground = UiKit.SubtleTextBrush(), TextWrapping = TextWrapping.Wrap };

            var btn = UiKit.MakeActionCardButton(c.Glyph, accent, tBlock, dBlock, showChevron: true);
            btn.MinHeight = 72;
            btn.Click += async (_, _) =>
            {
                try { await c.Action(); }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };
            Grid.SetColumn(btn, i % cols);
            Grid.SetRow(btn, i / cols);
            grid.Children.Add(btn);
        }

        section.Children.Add(grid);
        _groupsRoot.Children.Add(section);
    }

    private bool _exportingBundle;

    private async Task ExportSupportBundleAsync()
    {
        if (_exportingBundle) return;
        _exportingBundle = true;
        try
        {
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            var dest = await UiKit.PickSaveFileAsync(_shell, $"dart-diagnostic-bundle-{DateTime.Now:yyyyMMdd-HHmmss}.json", ".json", "Diagnostic Bundle");
            if (string.IsNullOrEmpty(dest)) return;

            var st = await _ctrl.GetRuntimeStatusAsync();
            await _ctrl.Toolbox.ExportDiagnosticBundleAsync(dest, st.SystemProxyOn);
            _ctrl.RaiseToast(isEn ? $"Diagnostic bundle exported: {dest}" : $"脱敏诊断包已导出：{dest}", false);
        }
        finally
        {
            _exportingBundle = false;
        }
    }
}
