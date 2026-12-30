using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using static System.Math;
using static Dart.App.Helpers.UiKit;
using static Dart.App.Services.VelopackLifecycle;
using static Microsoft.UI.Xaml.Visibility;
using HAlign = Microsoft.UI.Xaml.HorizontalAlignment;

namespace Dart.App.Dialogs;

public static partial class AppDialogs {
    // ==================== CORE, GEODATA, UWP & BACKUP/RESTORE ====================
    private static string FgdCats(int gs, int gi, bool asn = false) => $"{gs} GeoSite / {gi} GeoIP{(asn ? " / ASN" : "")}";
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
            var (cancelled, info, err) = await AwaitDialogTaskAsync(ctrl.Updates.CheckFletchCoreUpdateAsync(
                curVer, ctrl.Core.IsRunning ? ctrl.Store.CurrentMixedPort : 0, scope.Token));
            if (cancelled || err != null || info == null) return;
            ctrl.RecordDetectedCoreUpdate(info.HasUpdate ? info.LatestVersion : null, curVer);
            if (scope.Closed || scope.Busy || seq != checkSeq) return;
            if (info.HasUpdate && !string.IsNullOrWhiteSpace(info.LatestVersion)) {
                var cur = string.IsNullOrWhiteSpace(curVer) ? T("unknown", "未知") : $"v{curVer}";
                msg.Text = T($"New Fletch Core v{info.LatestVersion} is available (current {cur}). Click below to update.",
                    $"发现 Fletch 新版本 v{info.LatestVersion}（当前 {cur}），点击下方按钮即可独立更新内核（无需升级主程序）。");
            } else if (!string.IsNullOrWhiteSpace(curVer))
                msg.Text = T($"Fletch Core v{curVer} is up to date. Core updates are independent from Dart app releases.",
                    $"当前 Fletch 内核（v{curVer}）已是最新版本；内核支持独立在线更新，无需升级主程序。");
        }
        bool CanRestartCore() => ctrl.Core.IsRunning || ctrl.GetStartReadiness(bypassBinaryCache: true).IsReady;
        void ApplyUi(string? ver, string? bin, bool kSmart, CoreRuntimeStatus? live, bool pending = false, bool check = false) {
            (dlg.PrimaryButtonText, dlg.IsPrimaryButtonEnabled, dlg.IsSecondaryButtonEnabled) = (pending
                ? T("Download & Install Fletch", "下载安装 Fletch") : T("Download / Update Fletch", "下载 / 更新 Fletch"),
                !scope.Busy, !scope.Busy && !pending && CanRestartCore());
            pathText.Text = $"{(ver != null ? $"Fletch v{ver}" : T("Not installed", "未安装"))}\n{bin ?? ctrl.Core.FletchDirectory}";
            smartBadge.Set(pending ? T("Not installed", "尚未安装") : kSmart ? T("Supported", "支持") : T("App-managed", "客户端接管"),
                pending || !kSmart ? "neutral" : "pass");
            var geoMissing = live is { Running: true } && EqI(live.GeodataBackend, "none");
            var (gTxt, gTone) = IsFgdMmapActive(live)
                ? (T($"Fast Index · {FgdCats(live!.FgdGeositeCategories, live.FgdGeoipCategories)}",
                     $"规则加速已启用 · {FgdCats(live.FgdGeositeCategories, live.FgdGeoipCategories)}"), "teal")
                : geoMissing ? (T("GeoData Missing", "缺少 GeoData"), "fail")
                : live is { Running: true } && !string.IsNullOrEmpty(live.GeodataBackend) ? (T("Standard Mode", "常规模式"), "warn")
                : FileUtils.IsValidFletchGeoFile(ctrl.Core.FletchGeoDataPath) ? (T("fletch.fgd ready", "fletch.fgd 已就绪"), "pass")
                : (T("fletch.fgd missing", "缺少 fletch.fgd"), "neutral");
            geoBadge.Set(gTxt, gTone);
            if (pending) msg.Text = T("Fletch Core is not installed yet. Click below to download and install Fletch Core.",
                "尚未安装 Fletch 内核。点击下方按钮将自动下载安装最新 Fletch 内核（如缺少规则索引将同步拉取）。");
            else if (geoMissing && msg.Text.Length == 0) msg.Text = T(
                "GeoData is missing (fletch.fgd not loaded). GEOSITE, GEOIP, and DNS GeoIP filters are inactive; open GeoData and click Update GeoData to restore them.",
                "未加载 GeoData（缺少 fletch.fgd），GEOSITE、GEOIP 和 DNS 地理过滤规则当前未生效；请打开 GeoData 点击「更新 GeoData」恢复。");
            else if (msg.Text.Length == 0) msg.Text = T(
                "Fletch Core supports independent online updates without upgrading Dart, with mmap fast rule indexing.",
                "Fletch 内核支持独立在线更新（无需升级主程序），已集成 mmap 快速规则索引。");
            if (!pending && check) scope.Track(CheckUpdateAsync(ver));
        }
        if (ctrl.Core.ResolveBinaryPath() == null) ApplyUi(null, null, false, null, pending: true);
        else ApplyUi(verStr, st.CoreBinaryPath, st.KernelSmart, st, check: true);
        BindProgressPrimary(dlg, scope, progress, msg, T("Downloading and verifying SHA-256...", "正在下载并校验 SHA-256..."), async ct => {
            var fresh = ctrl.Core.ResolveBinaryPath() == null;
            string ver;
            if (fresh) {
                var (cancelled, res, err) = await AwaitDialogTaskAsync(ctrl.InstallFletchCoreAsync((p, s) => { if (!scope.Closed) (progress.Value, msg.Text) = (Clamp(p * 100, 0, 100), s); }, ct));
                if (err != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err).Throw();
                if (cancelled || scope.Closed) return;
                ver = res.Version;
            } else {
                var (cancelled, res, err) = await AwaitDialogTaskAsync(
                    ctrl.UpdateFletchCoreSafelyAsync(MakeDialogProgress(scope, progress), ct));
                if (err != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err).Throw();
                if (cancelled || scope.Closed) return;
                ver = res!;
            }
            if (!scope.Closed) {
                var (stCancelled, nextSt, stErr) = await AwaitDialogTaskAsync(ctrl.GetRuntimeStatusAsync(ct: ct));
                if (stErr != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stErr).Throw();
                if (stCancelled || scope.Closed || nextSt == null) return;
                var nextBin = ctrl.Core.ResolveBinaryPath(bypassCache: true);
                msg.Text = fresh ? T($"Downloaded and installed Fletch Core v{ver}.", $"已下载安装 Fletch 内核 v{ver}。")
                                 : T($"Updated Fletch Core to v{ver}.", $"已更新至 Fletch v{ver}。");
                ApplyUi(ver, nextBin, nextSt.KernelSmart || nextBin != null, nextSt);
            }
            ctrl.RaiseStateChanged();
        }, lockSecondary: true, onClick: () => checkSeq++, canEnableSecondary: CanRestartCore);
        BindDeferredClick(dlg, false, async e => {
            if (scope.Busy || scope.Closed) { e.Cancel = true; return; }
            if (!CanRestartCore()) { e.Cancel = true; return; }
            Exception? fail = null;
            await scope.RunExclusiveAsync(ct => ctrl.Core.IsRunning ? ctrl.RestartCoreIfRunningAsync(ct) : ctrl.StartCoreAsync(ct),
                busy => {
                    dlg.IsPrimaryButtonEnabled = !busy;
                    dlg.IsSecondaryButtonEnabled = !busy && CanRestartCore();
                }, ex => fail = ex);
            if (fail != null) throw fail;
        }, toastCtrl: ctrl, cancelOnError: true);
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
            var missing = live is { Running: true } && (string.IsNullOrWhiteSpace(live.GeodataBackend) || EqI(live.GeodataBackend, "none"));
            if (live is { Running: true }) {
                var cats = $"{live.FgdGeositeCategories} GeoSite · {live.FgdGeoipCategories} GeoIP";
                var (title, badge, tone) = mmap
                    ? (T($"Fletch fast rule index active · {cats}", $"Fletch 快速规则索引已启用 · {cats}"),
                       T("Fast Index", "规则加速"), "teal")
                    : missing
                        ? (T("GeoData is missing; GEOSITE, GEOIP, and DNS GeoIP filters are inactive. Click Update GeoData to install fletch.fgd.",
                             "缺少 GeoData，GEOSITE、GEOIP 和 DNS 地理过滤规则当前未生效。请点击「更新 GeoData」安装 fletch.fgd。"),
                           T("Missing", "缺失"), "fail")
                        : (T("Fletch is in standard rule mode; update fletch.fgd to enable fast rule index",
                             "Fletch 当前为常规规则读取模式，更新 fletch.fgd 即可启用规则加速"),
                           T("Standard", "常规模式"), "warn");
                banner.Child = MakeBadgeRowCard(Txt(title, 12, semi: true, wrap: true), badge, tone, sub: true);
            }
            list.Children.Clear();
            foreach (var it in items) {
                var meta = (it.Size > 0 ? I18n.FormatBytes(it.Size) : "-") + (it.GeositeCategories > 0 || it.GeoipCategories > 0
                    ? $" · {FgdCats(it.GeositeCategories, it.GeoipCategories, it.HasAsn)}" : "");
                var (bText, bTone) = it.Status == "compiled" && mmap ? (T("Fast Index", "规则加速"), "teal")
                    : it.Status switch {
                        "compiled" => (T("Ready", "已就绪"), "teal"),
                        "corrupt" => (T("Corrupt", "已损坏"), "fail"),
                        _ => (T("Missing", "未就绪"), "fail")
                    };
                list.Children.Add(MakeBadgeRowCard(Txt($"{it.Name}  ({meta})", 14, ellipsis: true), bText, bTone));
            }
        }
        using var scope = new DialogAsyncScope();
        var dlg = BuildDlg(root, "GeoData", VStack(12, banner, list, progress, status),
            pri: T("Update GeoData", "更新 GeoData"), close: T("Close", "关闭"), minW: 460);
        async Task RefreshAsync() {
            if (scope.Closed) return;
            var t1 = Task.Run(() => ctrl.Core.GetGeoDataInventory());
            var t2 = ctrl.GetRuntimeStatusAsync(ct: scope.Token);
            var (cancelled, err) = await AwaitDialogTaskAsync(Task.WhenAll(t1, t2));
            if (!cancelled && err == null && !scope.Closed) Render(t1.Result, t2.Result);
        }
        scope.Track(RefreshAsync());
        BindProgressPrimary(dlg, scope, progress, status,
            T("Downloading & verifying fletch.fgd.zst...", "正在下载并校验 fletch.fgd.zst..."), async ct => {
                var (cancelled, err) = await AwaitDialogTaskAsync(
                    ctrl.UpdateGeoDataSafelyAsync(MakeDialogProgress(scope, progress), ct));
                if (err != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err).Throw();
                if (cancelled || scope.Closed) return;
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
        public void Bind(UwpAppItem it, bool on) {
            _suppress = true;
            try { (_sid, Content, IsChecked) = (it.Sid, it.Name, on); } finally { _suppress = false; }
        }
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
            if (await ctrl.RelaunchElevatedAndShutdownAsync()) { exitForElevation = true; return; }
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
        var (noticeBar, showNotice, stopNotice) = CreateDialogNoticeBar();
        var pickerBusy = false;
        var dlg = BuildDlg(root, I18n.T("tools.backup", ctrl.Store.CurrentLanguage),
            VStack(12, HStack(8, exportBtn, selectBtn), summaryPanel, noticeBar), close: T("Close", "关闭"), minW: 460);
        dlg.Closed += (_, _) => stopNotice();
        async Task RunPickerAsync(Func<Task> action) {
            if (pickerBusy) return;
            pickerBusy = true; exportBtn.IsEnabled = selectBtn.IsEnabled = false;
            try { await action(); } finally { pickerBusy = false; exportBtn.IsEnabled = selectBtn.IsEnabled = true; }
        }
        exportBtn.Click += async (_, _) => await RunPickerAsync(async () => {
            try {
                var path = await PickSaveFileAsync(ownerWindow, $"Dart-backup-{DateTime.Now:yyyyMMdd}.json", ".json", "Dart Backup");
                if (string.IsNullOrEmpty(path)) return;
                await Task.Run(() => ctrl.Backups.ExportBackup(path));
                showNotice(T($"Backup saved: {path}", $"备份已导出：{path}"), false);
            } catch (Exception ex) { showNotice(ex.Message, true); }
        });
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
                if (!ctrl.IsCustomDataDirectory) await AutoLaunchService.ApplyAsync(r.AutoLaunch, r.SilentStart, false);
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

    public static async Task ShowCliMcpDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return;
        string T(string e, string z) => en ? e : z;
        var modeOpts = new (string, string, string)[] {
            (ControlConstants.ModeOff, "已关闭", "Disabled"),
            (ControlConstants.ModeReadOnly, "仅只读诊断（推荐）", "Read-Only (Default)"),
            (ControlConstants.ModeReadWrite, "允许切流与规则控制", "Read & Routing Control")
        };
        var curMode = ControlConstants.NormalizeMode(ctrl.Store.GetSettings().ControlMode);
        var modeBadge = new BadgeSlot();
        var pathBadge = new BadgeSlot();
        var curCliPath = CliEnvironmentService.ResolveStableCliExePath();
        var customRoot = ctrl.IsCustomDataDirectory ? ctrl.Store.RootDirectory : null;
        var curFmt = "json";
        var pathText = MakeSelTxt(curCliPath);
        var syncHint = Txt(size: 11.5, subtle: true, wrap: true);
        syncHint.Visibility = Collapsed;
        var (noticeBar, showNotice, stopNotice) = CreateDialogNoticeBar();
        var mcpBox = MakeMonoBox("", "", h: 124, wrap: false);
        mcpBox.IsReadOnly = true;
        mcpBox.FontSize = 12;
        ScrollViewer.SetHorizontalScrollBarVisibility(mcpBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(mcpBox, ScrollBarVisibility.Auto);
        SetName(mcpBox, T("MCP Client Config", "MCP 客户端配置"));

        var copyCodexAddBtn = MakeBtn(T("Copy codex mcp add", "复制 codex 添加命令"), () => {
            CopyText(CliEnvironmentService.BuildCodexMcpAddCommand(curCliPath, customRoot));
            showNotice(T("Copied 'codex mcp add' command.", "已复制 codex mcp add 终端命令。"), false);
        });
        copyCodexAddBtn.Visibility = Collapsed;

        void UpdateMcpBox() {
            mcpBox.Text = curFmt == "codex"
                ? CliEnvironmentService.BuildCodexMcpConfigToml(curCliPath, customRoot)
                : CliEnvironmentService.BuildMcpClientConfigJson(curCliPath, customRoot);
            mcpBox.Select(0, 0);
            SetVis(copyCodexAddBtn, curFmt == "codex");
        }

        var fmtSpecs = new (string, string?)[] { ("json", null), ("codex", null) };
        var (fmtBar, _, syncFmtBar) = CreateSelectorBar(fmtSpecs, curFmt, (key, _) => {
            curFmt = key;
            UpdateMcpBox();
        }, fontSize: 12.5, itemPadding: new(10, 4, 10, 4));
        syncFmtBar(new[] { T("JSON", "JSON 通用"), "Codex (TOML)" }, curFmt);
        UpdateMcpBox();

        void UpdateModeBadge(string m) {
            var (txt, tone) = m switch {
                ControlConstants.ModeReadWrite => (T("Read & Write", "读写控制"), "warn"),
                ControlConstants.ModeReadOnly => (T("Read-Only", "只读诊断"), "teal"),
                _ => (T("Disabled", "已关闭"), "neutral")
            };
            modeBadge.Set(txt, tone);
        }

        var (modeCombo, syncCombo) = CreateLocalizedComboBox(modeOpts, curMode, next => {
            try {
                ctrl.SetControlMode(next);
                UpdateModeBadge(next);
                showNotice(null, false);
            } catch (Exception ex) {
                showNotice(ex.Message, true);
            }
        });
        syncCombo(en, curMode);
        modeCombo.MinWidth = 180;
        UpdateModeBadge(curMode);

        var inPath = !ctrl.IsCustomDataDirectory && CliEnvironmentService.IsInUserPath();
        var pathBtn = MakeBtn("");
        void UpdatePathUi(bool registered) {
            inPath = registered;
            pathBadge.Set(registered ? T("In User PATH", "已加入 PATH") : T("Not in PATH", "未加入 PATH"),
                registered ? "pass" : "neutral");
            pathBtn.Content = registered ? T("Remove from PATH", "移出用户 PATH") : T("Add to User PATH", "加入用户 PATH");
            pathBtn.IsEnabled = !ctrl.IsCustomDataDirectory;
        }
        UpdatePathUi(inPath);

        pathBtn.Click += async (_, _) => {
            pathBtn.IsEnabled = false;
            try {
                var target = !inPath;
                await Task.Run(() => CliEnvironmentService.SetUserPathEnabled(target));
                UpdatePathUi(CliEnvironmentService.IsInUserPath());
                showNotice(target
                    ? T("Added dartctl directory to user PATH. Reopen terminals to use 'dartctl'.",
                        "已将 dartctl 目录加入用户 PATH，重新打开终端即可使用 dartctl。")
                    : T("Removed dartctl directory from user PATH.", "已将 dartctl 目录移出用户 PATH。"), false);
            } catch (Exception ex) {
                UpdatePathUi(inPath);
                showNotice(ex.Message, true);
            }
        };

        var copyCliBtn = MakeBtn(T("Copy CLI Examples", "复制终端示例"), () => {
            CopyText("dartctl status\ndartctl route explain github.com\ndartctl node list");
            showNotice(T("Copied dartctl CLI examples.", "已复制 dartctl 终端命令示例。"), false);
        });
        var copyMcpBtn = MakeBtn(T("Copy MCP Config", "复制 MCP 配置"), () => {
            if (!string.IsNullOrWhiteSpace(mcpBox.Text)) {
                CopyText(mcpBox.Text);
                showNotice(curFmt == "codex"
                    ? T("Copied Codex config.toml snippet (paste into ~/.codex/config.toml).",
                        "已复制 Codex config.toml 配置（粘贴至 ~/.codex/config.toml）。")
                    : T("Copied MCP server JSON config.", "已复制 MCP JSON 配置到剪贴板。"), false);
            }
        }, accent: true);

        var modeCard = MakeRowCard(VStack(8,
            Cols("1*,Auto", 8, Txt(T("Named Pipe Control Interface", "命名管道控制接口"), 13.5, semi: true), modeBadge),
            Txt(T("Current-user SID isolated IPC. Credentials, subscription URLs, and keys are not exposed.",
                "基于当前登录用户 SID 隔离的本地命名管道，不暴露节点密钥、UUID 与订阅原文。"), 11.5, subtle: true, wrap: true),
            Cols("1*,Auto", 8, Txt(T("Access Permission", "接口权限"), 12.5, subtle: true), modeCombo)));

        var cliCard = MakeRowCard(VStack(8,
            Cols("1*,Auto", 8, Txt("dartctl CLI", 13.5, semi: true), pathBadge),
            pathText, syncHint, HStack(8, pathBtn, copyCliBtn)));

        var mcpHeader = Cols("1*,Auto", 8,
            VStack(2,
                Txt(T("MCP Client Config", "MCP 客户端配置"), 13.5, semi: true),
                Txt("Claude / Cursor / Codex / VS Code / Antigravity", 11.5, subtle: true, wrap: true)),
            fmtBar);

        var body = VStack(10, modeCard, cliCard, mcpHeader, mcpBox, HStack(8, copyMcpBtn, copyCodexAddBtn), noticeBar);
        var dlg = BuildDlg(root, I18n.T("tools.mcp", ctrl.Store.CurrentLanguage), body,
            close: T("Close", "关闭"), w: DlgW(root, 460, 560), maxW: 620);

        using var scope = new DialogAsyncScope();
        async Task RefreshCliAsync() {
            var res = await Task.Run(() => ctrl.IsCustomDataDirectory
                ? (Ok: true, TargetPath: CliEnvironmentService.ResolveSourceCliExePath()
                    ?? CliEnvironmentService.ResolveStableCliExePath(), StagedPending: false, Error: (string?)null)
                : CliEnvironmentService.SyncCliBinaryToStablePath());
            if (scope.Closed) return;
            curCliPath = res.TargetPath;
            pathText.Text = curCliPath;
            var hint = res.StagedPending
                ? T("An active MCP client is using dartctl.exe; the updated binary will swap in automatically on next start.",
                    "检测到外部 AI 客户端正在占用 dartctl.exe，新版已暂存，下次启动时将自动替换。")
                : !res.Ok
                    ? T($"dartctl.exe not found yet ({res.Error}). Build or install a release package containing dartctl.exe.",
                        $"暂未找到 dartctl.exe（{res.Error}），请使用包含 dartctl.exe 的完整发行包。")
                    : "";
            syncHint.Text = hint;
            SetVis(syncHint, hint.Length > 0);
            UpdateMcpBox();
        }
        scope.Track(RefreshCliAsync());
        await scope.ShowAsync(dlg, stopNotice);
    }

    public static async Task<bool> ShowSystemProxyBypassDialogAsync(XamlRoot? xamlRoot, DartController ctrl) {
        using var g = Enter(xamlRoot, ctrl, out var root, out var en); if (!g.Ok) return false;
        string T(string e, string z) => en ? e : z;
        var cur = ctrl.Store.GetSettings();
        var hint = Txt(T(
            "Hosts, domains, wildcards, or IPs listed here bypass Windows System Proxy (ProxyOverride). Changes apply live without restarting the core.",
            "此处列出的域名、通配符或 IP 将绕过 Windows 系统代理（ProxyOverride），保存后实时生效且无需重启内核。"),
            12, subtle: true, wrap: true);
        var useDefaultToggle = MakeLabeledSwitch(
            T("Include default local & LAN bypass entries", "包含默认本地与局域网绕过条目"),
            cur.UseDefaultSystemProxyBypass, en);
        var defaultPreviewBox = MakeMonoBox(
            T("Default Bypass Entries (read-only)", "默认绕过条目（只读）"),
            AppConstants.DefaultProxyBypass.Replace(";", "\n"), h: 112, wrap: true);
        defaultPreviewBox.IsReadOnly = true;
        defaultPreviewBox.Opacity = cur.UseDefaultSystemProxyBypass ? 1.0 : 0.5;
        useDefaultToggle.Toggled += (_, _) => defaultPreviewBox.Opacity = useDefaultToggle.IsOn ? 1.0 : 0.5;
        var customBox = MakeMonoBox(
            T("Custom Bypass Entries (one per line, or separated by ; / ,)", "自定义绕过条目（每行一条，或用分号 / 逗号分隔）"),
            string.Join('\n', cur.SystemProxyBypass),
            "dcg.microsoft.com\n*.corp.local\n192.168.50.*", h: 168, wrap: true);
        var errBar = MakeErrorBar();
        var body = VStack(10, hint, useDefaultToggle, defaultPreviewBox, customBox, errBar);
        var dlg = BuildDlg(root, T("System Proxy Bypass", "系统代理绕过列表"), body,
            pri: T("Save", "保存"), sec: T("Reset", "恢复默认"), close: T("Cancel", "取消"),
            w: DlgW(root, 420, 520), maxW: 560);
        char[] entrySeps = ['\r', '\n', ',', ';'];
        var saved = false;
        BindDeferredClick(dlg, true, async _ => {
            List<string> entries = [];
            foreach (var raw in SplitTrimmed(customBox.Text, entrySeps)) {
                if (!ModelNormalizers.TryNormalizeSystemProxyBypassEntry(raw, out var norm)) {
                    throw new ArgumentException(T(
                        $"Invalid bypass entry: '{raw}'. Entries cannot contain spaces or control characters.",
                        $"无效的绕过条目：「{raw}」（不能包含空白或控制字符）。"));
                }
                entries.Add(norm);
            }
            var appliedLive = await ctrl.SetSystemProxyBypassAsync(useDefaultToggle.IsOn, entries);
            saved = true;
            var cnt = ctrl.Store.GetSettings().SystemProxyBypass.Count;
            ctrl.RaiseToast(appliedLive
                ? T($"Applied System Proxy bypass ({cnt} custom).", $"已实时应用系统代理绕过列表（{cnt} 条自定义）。")
                : T($"Saved System Proxy bypass ({cnt} custom).", $"已保存系统代理绕过列表（{cnt} 条自定义）。"), false);
        }, errBar: errBar);
        BindDeferredClick(dlg, false, async _ => {
            var appliedLive = await ctrl.SetSystemProxyBypassAsync(true, []);
            saved = true;
            ctrl.RaiseToast(appliedLive
                ? T("Reset System Proxy bypass to defaults (applied live).", "已恢复默认系统代理绕过列表并实时应用。")
                : T("Reset System Proxy bypass to defaults.", "已恢复默认系统代理绕过列表。"), false);
        }, errBar: errBar);
        await ShowDialogSerializedAsync(dlg);
        return saved;
    }

}
