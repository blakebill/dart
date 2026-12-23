using System.Globalization;
using System.Text.Json;
using Dart.App.Helpers;
using Dart.Core.Converter;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Parsers;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Dart.App.Services.VelopackLifecycle;
using static Microsoft.UI.Xaml.Visibility;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;
using VAlign = Microsoft.UI.Xaml.VerticalAlignment;

namespace Dart.App.Dialogs;

public static partial class AppDialogs {
    private static string FgdCats(int gs, int gi, bool asn = false) => $"{gs} GeoSite / {gi} GeoIP{(asn ? " / ASN" : "")}";

    // ==================== CORE, REGIONS, GEODATA & UWP ====================
    public static async Task ShowCoreManageDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var st = await ctrl.GetRuntimeStatusAsync(); var verStr = st.CoreVersion ?? await ctrl.Core.GetCoreVersionAsync();
        TextBlock pathText = MakeSelTxt(), msg = Txt(size: 12, subtle: true, wrap: true);
        BadgeSlot smartBadge = new(), geoBadge = new(); var progress = MakeProgress();
        var openDirBtn = MakeBtn(T("Open Core Folder", "打开内核目录"), () => TryIgnore(() => {
            var dir = Path.GetDirectoryName(ctrl.Core.ResolveBinaryPath()) ?? ctrl.Core.FletchDirectory;
            Directory.CreateDirectory(dir); TryOpenShellTarget(dir);
        }));
        var dlg = BuildDlg(root, T("Manage Fletch Core", "管理 Fletch 内核"),
            VStack(12, pathText, openDirBtn, HStack(8, Txt("Kernel Smart:", 14), smartBadge),
                HStack(8, Txt(T("GeoData Engine:", "GeoData 加速:"), 14), geoBadge), progress, msg),
            pri: T("Download / Update Fletch", "下载 / 更新 Fletch"), sec: T("Restart Core", "重启内核"),
            close: T("Close", "关闭"), minW: 440);
        using var scope = new DialogAsyncScope(); var checkSeq = 0;
        async Task CheckUpdateAsync(string? curVer) {
            var seq = ++checkSeq;
            try {
                var info = await ctrl.Updates.CheckFletchCoreUpdateAsync(
                    curVer, ctrl.Core.IsRunning ? ctrl.Store.CurrentMixedPort : 0, scope.Token);
                ctrl.RecordDetectedCoreUpdate(info.HasUpdate ? info.LatestVersion : null, curVer);
                if (scope.Closed || scope.Busy || seq != checkSeq) return;
                if (info.HasUpdate && !string.IsNullOrWhiteSpace(info.LatestVersion)) {
                    var cur = string.IsNullOrWhiteSpace(curVer) ? T("unknown", "未知") : $"v{curVer}";
                    msg.Text = T($"New Fletch Core v{info.LatestVersion} is available (current {cur}). Click below to update.",
                        $"发现 Fletch 新版本 v{info.LatestVersion}（当前 {cur}），点击下方按钮即可独立更新内核（无需升级主程序）。");
                } else if (!string.IsNullOrWhiteSpace(curVer))
                    msg.Text = T($"Fletch Core v{curVer} is up to date. Core updates are independent from Dart app releases.",
                        $"当前 Fletch 内核（v{curVer}）已是最新版本；内核支持独立在线更新，无需升级主程序。");
            } catch { }
        }
        void ApplyUi(string? ver, string? bin, bool kSmart, CoreRuntimeStatus? live, bool pending = false, bool check = false) {
            (dlg.PrimaryButtonText, dlg.IsPrimaryButtonEnabled) = (pending
                ? T("Download & Install Fletch", "下载安装 Fletch") : T("Download / Update Fletch", "下载 / 更新 Fletch"), !scope.Busy);
            pathText.Text = $"{(ver != null ? $"Fletch v{ver}" : T("Not installed", "未安装"))}\n{bin ?? ctrl.Core.FletchDirectory}";
            smartBadge.Set(pending ? T("Not installed", "尚未安装") : kSmart ? T("Supported", "支持") : T("App-managed", "客户端接管"),
                pending || !kSmart ? "neutral" : "pass");
            var (gTxt, gTone) = IsFgdMmapActive(live)
                ? (T($"Fast Index · {FgdCats(live!.FgdGeositeCategories, live.FgdGeoipCategories)}",
                     $"规则加速已启用 · {FgdCats(live.FgdGeositeCategories, live.FgdGeoipCategories)}"), "teal")
                : live is { Running: true } && !string.IsNullOrEmpty(live.GeodataBackend) ? (T("Standard Mode", "常规模式"), "warn")
                : FileUtils.IsValidFletchGeoFile(ctrl.Core.FletchGeoDataPath) ? (T("fletch.fgd ready", "fletch.fgd 已就绪"), "pass")
                : (T("fletch.fgd missing", "缺少 fletch.fgd"), "neutral");
            geoBadge.Set(gTxt, gTone);
            if (pending) msg.Text = T("Fletch Core is not installed yet. Click below to download and install Fletch Core.",
                "尚未安装 Fletch 内核。点击下方按钮将自动下载安装最新 Fletch 内核（如缺少规则索引将同步拉取）。");
            else if (msg.Text.Length == 0) msg.Text = T(
                "Fletch Core supports independent online updates without upgrading Dart, with mmap fast rule indexing.",
                "Fletch 内核支持独立在线更新（无需升级主程序），已集成 mmap 快速规则索引。");
            if (!pending && check) scope.Track(CheckUpdateAsync(ver));
        }
        if (ctrl.Core.ResolveBinaryPath() == null) ApplyUi(null, null, false, null, pending: true);
        else ApplyUi(verStr, st.CoreBinaryPath, st.KernelSmart, st, check: true);
        BindProgressPrimary(dlg, scope, progress, msg, T("Downloading and verifying SHA-256...", "正在下载并校验 SHA-256..."), async ct => {
            var fresh = ctrl.Core.ResolveBinaryPath() == null;
            var ver = fresh ? (await ctrl.InstallFletchCoreAsync((p, s) =>
                { if (!scope.Closed) (progress.Value, msg.Text) = (Clamp(p * 100, 0, 100), s); }, ct)).Version
                : await ctrl.UpdateFletchCoreSafelyAsync(MakeDialogProgress(scope, progress), ct);
            if (!scope.Closed) {
                var (nextBin, nextSt) = (ctrl.Core.ResolveBinaryPath(bypassCache: true), await ctrl.GetRuntimeStatusAsync(ct: ct));
                msg.Text = fresh ? T($"Downloaded and installed Fletch Core v{ver}.", $"已下载安装 Fletch 内核 v{ver}。")
                                 : T($"Updated Fletch Core to v{ver}.", $"已更新至 Fletch v{ver}。");
                ApplyUi(ver, nextBin, nextSt.KernelSmart || nextBin != null, nextSt);
            }
            ctrl.RaiseStateChanged();
        }, lockSecondary: true, onClick: () => checkSeq++);
        BindDeferredClick(dlg, false, async e => {
            if (scope.Busy || scope.Closed) { e.Cancel = true; return; }
            Exception? fail = null;
            await scope.RunExclusiveAsync(ct => ctrl.Core.IsRunning ? ctrl.RestartCoreIfRunningAsync(ct) : ctrl.StartCoreAsync(ct),
                busy => dlg.IsPrimaryButtonEnabled = dlg.IsSecondaryButtonEnabled = !busy, ex => fail = ex);
            if (fail != null) throw fail;
        }, toastCtrl: ctrl, cancelOnError: false);
        await scope.ShowAsync(dlg);
    }

    public static async Task ShowGeoDataDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var banner = new Border { Visibility = Collapsed }; var list = new StackPanel { Spacing = 8 };
        var progress = MakeProgress(); var status = Txt(size: 12, subtle: true, wrap: true);
        void Render(List<GeoDataFileInfo> items, CoreRuntimeStatus? live) {
            SetVis(banner, live is { Running: true });
            var mmap = IsFgdMmapActive(live);
            if (live is { Running: true }) {
                var cats = $"{live.FgdGeositeCategories} GeoSite · {live.FgdGeoipCategories} GeoIP";
                var title = mmap ? T($"Fletch fast rule index active · {cats}", $"Fletch 快速规则索引已启用 · {cats}")
                    : T("Fletch is in standard rule mode; update fletch.fgd to enable fast rule index",
                        "Fletch 当前为常规规则读取模式，更新 fletch.fgd 即可启用规则加速");
                banner.Child = MakeBadgeRowCard(Txt(title, 12, semi: true, wrap: true),
                    mmap ? T("Fast Index", "规则加速") : T("Standard", "常规模式"), mmap ? "teal" : "warn", sub: true);
            }
            list.Children.Clear();
            foreach (var it in items) {
                var meta = (it.Size > 0 ? I18n.FormatBytes(it.Size) : "-") + (it.GeositeCategories > 0 || it.GeoipCategories > 0
                    ? $" · {FgdCats(it.GeositeCategories, it.GeoipCategories, it.HasAsn)}" : "");
                var (bText, bTone) = it.Status == "compiled" && mmap ? (T("Fast Index", "规则加速"), "teal")
                    : it.Status switch { "compiled" => (T("Ready", "已就绪"), "teal"), "corrupt" => (T("Corrupt", "已损坏"), "fail"),
                        _ => (T("Missing", "未就绪"), "fail") };
                list.Children.Add(MakeBadgeRowCard(Txt($"{it.Name}  ({meta})", 14, ellipsis: true), bText, bTone));
            }
        }
        using var scope = new DialogAsyncScope();
        var dlg = BuildDlg(root, "GeoData", VStack(12, banner, list, progress, status),
            pri: T("Update GeoData", "更新 GeoData"), close: T("Close", "关闭"), minW: 460);
        async Task RefreshAsync() { try {
            var t1 = Task.Run(() => ctrl.Core.GetGeoDataInventory()); var t2 = ctrl.GetRuntimeStatusAsync(ct: scope.Token);
            await Task.WhenAll(t1, t2); if (!scope.Closed) Render(t1.Result, t2.Result);
        } catch { } }
        scope.Track(RefreshAsync());
        BindProgressPrimary(dlg, scope, progress, status,
            T("Downloading & verifying fletch.fgd.zst...", "正在下载并校验 fletch.fgd.zst..."), async ct => {
                await ctrl.UpdateGeoDataSafelyAsync(MakeDialogProgress(scope, progress), ct);
                await RefreshAsync();
                if (!scope.Closed) status.Text = T("fletch.fgd updated successfully.", "fletch.fgd 规则索引更新完成。");
            });
        await scope.ShowAsync(dlg);
    }

    private sealed partial class UwpCheckRowControl : CheckBox {
        private string _sid = "";
        private bool _suppress;
        public UwpCheckRowControl(Action<string, bool> onToggled) {
            HorizontalAlignment = HAlign.Stretch;
            Checked += (_, _) => { if (!_suppress && _sid.Length > 0) onToggled(_sid, true); };
            Unchecked += (_, _) => { if (!_suppress && _sid.Length > 0) onToggled(_sid, false); };
        }
        public void Bind(UwpAppItem it, bool on) { (_suppress, _sid, Content, IsChecked) = (true, it.Sid, it.Name, on); _suppress = false; }
    }

    public static async Task ShowUwpLoopbackDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var searchBox = CreateSearchBox(T("Filter UWP apps...", "搜索 UWP 应用..."));
        var showSys = MakeCheck(T("Include system packages", "显示系统组件"), false);
        var ring = MakeProgressRing(24, true);
        var empty = Txt(T("No matching UWP packages.", "未找到匹配的 UWP 应用。"), 12.5, subtle: true);
        (ring.HorizontalAlignment, empty.HorizontalAlignment, empty.Visibility) = (HAlign.Center, HAlign.Center, Collapsed);
        List<UwpAppItem> allApps = [], filtered = [];
        HashSet<string> initSids = new(StringComparer.OrdinalIgnoreCase), selSids = new(StringComparer.OrdinalIgnoreCase);
        var (repeater, factory) = CreatePooledRepeater(
            () => new UwpCheckRowControl((sid, on) => { if (on) selSids.Add(sid); else selSids.Remove(sid); }),
            (row, i) => { if ((uint)i < (uint)filtered.Count) row.Bind(filtered[i], selSids.Contains(filtered[i].Sid)); },
            spacing: 4, maxPool: 24);
        var boundCount = -1;
        void RenderFiltered() {
            var q = searchBox.Text.Trim(); var incSys = showSys.IsChecked == true;
            filtered = allApps.Where(a => (incSys || !a.IsSystem)
                && (q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();
            SyncRepeater(repeater, filtered.Count, ref boundCount,
                (el, i) => { if (el is UwpCheckRowControl r) r.Bind(filtered[i], selSids.Contains(filtered[i].Sid)); });
            SetVis(empty, ring.Visibility == Collapsed && filtered.Count == 0);
        }
        searchBox.TextChanged += (_, _) => RenderFiltered(); searchBox.QuerySubmitted += (_, _) => RenderFiltered();
        showSys.Checked += (_, _) => RenderFiltered(); showSys.Unchecked += (_, _) => RenderFiltered();
        var errBar = MakeErrorBar();
        var body = VStack(10, searchBox, showSys, !AdminService.IsAdministrator()
            ? Txt(T("Modifying exemptions requires Administrator UAC approval and a brief restart.",
                "修改回环豁免需要管理员授权（UAC）并短暂重启应用。"), 11.5, subtle: true, wrap: true) : null,
            new Grid { Height = 340, Children = { MakeDialogScroll(repeater), ring, empty } }, errBar);
        var dlg = BuildDlg(root, T("UWP Loopback Exemptions", "UWP 回环豁免"), body,
            pri: T("Apply", "应用"), close: T("Close", "关闭"), minW: 460);
        dlg.IsPrimaryButtonEnabled = false;
        using var scope = new DialogAsyncScope();
        async Task LoadAsync() {
            try {
                allApps = await Task.Run(() => ctrl.Uwp.ListAppsAsync()); if (scope.Closed) return;
                foreach (var a in allApps) if (a.Exempt) { initSids.Add(a.Sid); selSids.Add(a.Sid); }
                SetSpinnerActive(ring, false);
                dlg.IsPrimaryButtonEnabled = true; RenderFiltered();
            } catch (Exception ex) {
                if (!scope.Closed) { SetSpinnerActive(ring, false); (empty.Text, empty.Visibility) = (ex.Message, Visible); }
            }
        }
        scope.Track(LoadAsync());
        var exitForElevation = false;
        BindDeferredClick(dlg, true, async e => {
            var picked = selSids.ToList();
            if (initSids.SetEquals(picked)) { ctrl.RaiseToast(T("No UWP loopback changes to apply.", "UWP 回环豁免无变动。"), false); return; }
            if (AdminService.IsAdministrator()) {
                await ctrl.Uwp.ApplyExemptionsAsync(picked);
                ctrl.RaiseToast(T("UWP loopback updated.", "UWP 回环豁免已更新。"), false); return;
            }
            ctrl.Store.SetPendingUwpSids(picked);
            if (await ctrl.RelaunchElevatedAndShutdownAsync(forTun: false)) { exitForElevation = true; return; }
            ctrl.Store.SetPendingUwpSids(null);
            throw new InvalidOperationException(T("Administrator authorization was canceled.", "已取消管理员授权，未应用更改。"));
        }, errBar: errBar);
        await scope.ShowAsync(dlg, MakeDialogCleanup(ring, factory.TrimPool));
        if (exitForElevation) App.CurrentApp.ExitAfterControllerShutdown();
    }

    public static async Task ShowBackupRestoreDialogAsync(XamlRoot? xamlRoot, Window ownerWindow, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        Button exportBtn = MakeBtn(T("Export Backup", "导出备份"), accent: true, minW: 120),
            selectBtn = MakeBtn(T("Select Backup File...", "选择备份文件..."));
        var summaryPanel = new StackPanel { Spacing = 8 }; BackupSummary? selectedSummary = null;
        var pickerBusy = false;
        var dlg = BuildDlg(root, I18n.T("tools.backup", ctrl.Store.CurrentLanguage),
            VStack(12, HStack(8, exportBtn, selectBtn), summaryPanel), close: T("Close", "关闭"), minW: 460);
        async Task RunPickerAsync(Func<Task> action) {
            if (pickerBusy) return;
            pickerBusy = true; exportBtn.IsEnabled = selectBtn.IsEnabled = false;
            try { await action(); }
            finally { pickerBusy = false; exportBtn.IsEnabled = selectBtn.IsEnabled = true; }
        }
        exportBtn.Click += async (_, _) => await RunPickerAsync(() => RunSafeAsync(ctrl, async () => {
            var path = await PickSaveFileAsync(ownerWindow, $"Dart-backup-{DateTime.Now:yyyyMMdd}.json", ".json", "Dart Backup");
            if (string.IsNullOrEmpty(path)) return;
            await Task.Run(() => ctrl.Backups.ExportBackup(path)); ctrl.RaiseToast(T($"Backup saved: {path}", $"备份已导出：{path}"), false);
        }));
        selectBtn.Click += async (_, _) => await RunPickerAsync(async () => {
            try {
                var path = await PickOpenFileAsync(ownerWindow, ".json"); if (string.IsNullOrEmpty(path)) return;
                summaryPanel.Children.Clear(); selectedSummary = await Task.Run(() => ctrl.Backups.SelectBackupFile(path));
                AddKvRows(summaryPanel, [
                    (T("File", "备份文件"), selectedSummary.FileName), (T("Created", "创建时间"), selectedSummary.CreatedAt),
                    (T("Profiles / Nodes", "配置 / 节点数"), $"{selectedSummary.Configs} / {selectedSummary.Nodes}"),
                    (T("Rules (Local / Remote)", "规则（本地 / 远程）"), $"{selectedSummary.LocalRules} / {selectedSummary.RemoteRules}")
                ]);
                dlg.PrimaryButtonText = T("Restore Backup", "确认恢复");
            } catch (Exception ex) {
                (selectedSummary, dlg.PrimaryButtonText) = (null, ""); ShowPanelError(summaryPanel, ex.Message);
            }
        });
        BindDeferredClick(dlg, true, async e => {
            if (selectedSummary == null) return;
            var token = selectedSummary.Token; var restoredOk = false;
            try {
                var startErr = await ctrl.RestoreSelectedBackupAsync(token);
                (restoredOk, selectedSummary, dlg.PrimaryButtonText) = (true, null, "");
                var r = ctrl.Store.GetSettings(); var rEn = IsEnLang(r.Language);
                if (!ctrl.IsCustomDataDirectory) await AutoLaunchService.ApplyAsync(r.AutoLaunch, r.SilentStart, false, false);
                if (App.CurrentApp.MainShell is { } sh) { sh.ApplyConfiguredTheme(); sh.ApplyLanguageImmediately(r.Language); }
                var (toastMsg, toastErr) = startErr != null
                    ? (rEn ? $"Backup data restored, but core did not start. Check port conflicts and retry. ({startErr})"
                           : $"备份数据已恢复，但内核未启动。请检查端口占用后重试。（{startErr}）", true)
                    : ctrl.Core.IsRunning
                        ? (rEn ? "Backup restored and applied to running core." : "备份数据已恢复并已重新启动内核。", false)
                        : (rEn ? "Backup data restored (core is stopped; takes effect on next start)."
                               : "备份数据已恢复（内核停止中，下次启动后生效）。", false);
                ctrl.RaiseToast(toastMsg, toastErr);
            } catch when (!restoredOk) { e.Cancel = true; throw; }
        }, toastCtrl: ctrl, cancelOnError: false);
        await ShowDialogSerializedAsync(dlg);
    }

}
