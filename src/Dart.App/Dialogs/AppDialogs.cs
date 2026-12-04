using Dart.App.Helpers;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Dart.App.Dialogs;

public static partial class AppDialogs
{
    private static bool _dialogActive;
    private static ContentDialog? _currentDialog;

    private static XamlRoot? ResolveXamlRoot(XamlRoot? candidate) =>
        candidate ?? App.CurrentApp.MainShell?.Content?.XamlRoot;

    public static void DismissActiveDialog()
    {
        if (_currentDialog is { } dlg) { try { dlg.Hide(); } catch { } }
    }

    private static async Task<ContentDialogResult> ShowDialogSerializedAsync(ContentDialog dlg)
    {
        _currentDialog = dlg;
        try { return await dlg.ShowAsync(); }
        catch (System.Runtime.InteropServices.COMException) { return ContentDialogResult.None; }
        finally { if (ReferenceEquals(_currentDialog, dlg)) _currentDialog = null; }
    }

    internal static async Task<ContentDialogResult> ShowDialogCancellableAsync(
        ContentDialog dlg, CancellationTokenSource cts, Func<Task?>? getActiveOp = null, Action? onClosed = null)
    {
        dlg.Closed += (_, _) =>
        {
            onClosed?.Invoke();
            try { cts.Cancel(); } catch { }
        };
        try { return await ShowDialogSerializedAsync(dlg); }
        finally
        {
            try { cts.Cancel(); } catch { }
            if (getActiveOp?.Invoke() is { } op) { try { await op; } catch { } }
        }
    }

    internal static void BindDeferredClick(
        ContentDialog dlg, bool primary, Func<ContentDialogButtonClickEventArgs, Task> action,
        InfoBar? errBar = null, DartController? toastCtrl = null, bool cancelOnError = true)
    {
        void Handler(ContentDialog s, ContentDialogButtonClickEventArgs e) => _ = RunAsync(e);
        async Task RunAsync(ContentDialogButtonClickEventArgs e)
        {
            var d = e.GetDeferral();
            try
            {
                if (errBar != null) { errBar.IsOpen = false; errBar.Visibility = Visibility.Collapsed; }
                await action(e);
            }
            catch (OperationSupersededException) { }
            catch (Exception ex)
            {
                if (cancelOnError) e.Cancel = true;
                if (errBar != null) ShowDialogError(errBar, ex.Message);
                else toastCtrl?.RaiseToast(ex.Message, true);
            }
            finally { d.Complete(); }
        }
        if (primary) dlg.PrimaryButtonClick += Handler;
        else dlg.SecondaryButtonClick += Handler;
    }

    internal static TextBox MakeBox(string header, string? val = null, string? ph = null) => new()
    {
        Header = header, Text = val ?? "", PlaceholderText = ph ?? "", HorizontalAlignment = HorizontalAlignment.Stretch
    };

    internal static ToggleSwitch MakeSwitch(string label, bool isOn) => new()
    {
        Header = label, IsOn = isOn, OnContent = null, OffContent = null, MinWidth = 0
    };

    internal static ComboBox MakeTagCombo(string? header, IEnumerable<(string Tag, string Label)> opts, string? initTag, bool editable = false)
    {
        var cb = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = editable };
        if (!string.IsNullOrEmpty(header)) cb.Header = header;
        var matched = false;
        foreach (var (tag, label) in opts)
        {
            var item = new ComboBoxItem { Tag = tag, Content = label };
            cb.Items.Add(item);
            if (!matched && initTag != null && string.Equals(tag, initTag, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedItem = item;
                matched = true;
            }
        }
        if (!matched)
        {
            if (editable && !string.IsNullOrWhiteSpace(initTag)) cb.Text = initTag;
            else if (cb.Items.Count > 0) cb.SelectedIndex = 0;
        }
        return cb;
    }

    internal static string SelectedComboTag(ComboBox cb, string fallback = "") =>
        cb.SelectedItem is ComboBoxItem { Tag: string t } ? t : (!string.IsNullOrWhiteSpace(cb.Text) ? cb.Text.Trim() : fallback);

    internal static void SelectComboTag(ComboBox cb, string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return;
        foreach (var obj in cb.Items)
            if (obj is ComboBoxItem { Tag: string t } item && string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))
            { cb.SelectedItem = item; return; }
        if (cb.IsEditable) cb.Text = tag;
    }

    private static Task RunDialogAsync(XamlRoot? candidate, Func<XamlRoot, Task> body) =>
        RunDialogAsync(candidate, false, async root => { await body(root); return true; });

    private static async Task<T> RunDialogAsync<T>(XamlRoot? candidate, T fallback, Func<XamlRoot, Task<T>> body)
    {
        var root = ResolveXamlRoot(candidate);
        if (root == null || _dialogActive) return fallback;
        _dialogActive = true;
        try { return await body(root); }
        finally { _dialogActive = false; }
    }

    private static ScrollViewer MakeDialogScroll(UIElement content, double maxHeight = 0, double height = 0, double width = 0)
    {
        var sv = new ScrollViewer
        {
            Content = content, HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        if (maxHeight > 0) sv.MaxHeight = maxHeight;
        if (height > 0) sv.Height = height;
        if (width > 0) sv.Width = width;
        return sv;
    }

    private static InfoBar MakeErrorBar() => new()
    {
        Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false, Visibility = Visibility.Collapsed
    };

    private static void ShowDialogError(InfoBar bar, string message)
    {
        bar.IsOpen = false;
        bar.Message = message;
        bar.Visibility = Visibility.Visible;
        bar.IsOpen = true;
    }

    internal static (NavigationView Bar, NavigationViewItem[] Items, Func<int> GetSelectedIndex, Action<int> Select) CreateDialogSelectorBar(
        (string Text, string Glyph)[] tabs, Action<int> onSelectionChanged, int initialIndex = 0)
    {
        var nav = new NavigationView
        {
            PaneDisplayMode = NavigationViewPaneDisplayMode.Top,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed,
            IsSettingsVisible = false, IsPaneToggleButtonVisible = false,
            AlwaysShowHeader = false, IsTitleBarAutoPaddingEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(-4, -6, -4, 0)
        };
        var items = new NavigationViewItem[tabs.Length];
        var activeIndex = initialIndex;
        var suppress = true;

        for (var i = 0; i < tabs.Length; i++)
        {
            items[i] = new NavigationViewItem { Content = tabs[i].Text, Icon = UiKit.FluentIcon(tabs[i].Glyph, 14), Tag = i, SelectsOnInvoked = true };
            nav.MenuItems.Add(items[i]);
        }
        if (initialIndex >= 0 && initialIndex < items.Length) nav.SelectedItem = items[initialIndex];

        nav.SelectionChanged += (_, args) =>
        {
            if (suppress || args.SelectedItem is not NavigationViewItem { Tag: int idx } || idx == activeIndex) return;
            activeIndex = idx;
            onSelectionChanged(idx);
        };
        suppress = false;

        void Select(int idx) { if (idx >= 0 && idx < items.Length && idx != activeIndex) nav.SelectedItem = items[idx]; }
        return (nav, items, () => activeIndex, Select);
    }

    private static async Task ShowInputToolDialogAsync(
        XamlRoot xamlRoot, string title, string initialText, string placeholder, string inputA11yName,
        string runLabel, bool autoRun, bool isEn, Func<string, StackPanel, CancellationToken, Task> runAsync, bool useScroll = true)
    {
        var input = new TextBox { Text = initialText, PlaceholderText = placeholder, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(input, inputA11yName);
        var runBtn = new Button { Content = runLabel, MinWidth = 100, CornerRadius = new CornerRadius(6), Style = UiKit.TryGetStyle("AccentButtonStyle") };
        var outputPanel = new StackPanel { Spacing = 8, Padding = useScroll ? new Thickness(0, 0, 14, 0) : new Thickness(0) };
        UIElement resultHost = useScroll ? MakeDialogScroll(outputPanel, maxHeight: 360) : outputPanel;
        if (useScroll && !autoRun) resultHost.Visibility = Visibility.Collapsed;

        using var cts = new CancellationTokenSource();
        var closed = false;

        async Task ExecuteAsync()
        {
            runBtn.IsEnabled = false;
            outputPanel.Children.Clear();
            resultHost.Visibility = Visibility.Visible;
            try { await runAsync(input.Text, outputPanel, cts.Token); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!closed) outputPanel.Children.Add(new TextBlock { Text = ex.Message, Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()), TextWrapping = TextWrapping.Wrap });
            }
            finally { if (!closed) runBtn.IsEnabled = true; }
        }

        runBtn.Click += async (_, _) => await ExecuteAsync();
        if (autoRun) _ = ExecuteAsync();

        var root = UiKit.VStack(12, UiKit.Cols("1*,Auto", 8, input, runBtn), resultHost);
        if (useScroll) root.Width = Math.Clamp(xamlRoot.Size.Width - 120, 440, 560);
        else root.MinWidth = 460;

        var dlg = UiKit.CreateDialog(xamlRoot, title);
        if (useScroll) dlg.Resources["ContentDialogMaxWidth"] = 640.0;
        dlg.Content = root;
        dlg.CloseButtonText = isEn ? "Close" : "关闭";
        await ShowDialogCancellableAsync(dlg, cts, onClosed: () => closed = true);
    }

    private static Border BuildReleaseNoteSectionCard(ReleaseNoteSection sec, bool isEn)
    {
        var secIcon = UiKit.FluentIcon(sec.Glyph, 14);
        secIcon.Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());
        var cardContent = UiKit.VStack(8, UiKit.HStack(8, secIcon, UiKit.Txt(isEn ? sec.HeadingEn : sec.HeadingZh, 13.5, semi: true)));
        foreach (var item in isEn ? sec.ItemsEn : sec.ItemsZh)
        {
            var bullet = new TextBlock { Text = "•", FontSize = 13, Foreground = UiKit.SubtleTextBrush(), Margin = new Thickness(2, 0, 0, 0) };
            var txt = UiKit.Txt(item, 12.5, wrap: true);
            txt.VerticalAlignment = VerticalAlignment.Top;
            cardContent.Children.Add(UiKit.Cols("Auto,1*", 8, bullet, txt));
        }
        return UiKit.MakePanel(cardContent, new Thickness(12, 10, 12, 10));
    }

    public static Task<bool> ShowWhatsNewAsync(XamlRoot? xamlRoot, ReleaseNotesEntry entry, string lang) =>
        RunDialogAsync(xamlRoot, false, async root =>
        {
            var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
            var dlg = UiKit.CreateDialog(root, isEn ? entry.TitleEn : entry.TitleZh);
            var recentEntries = ReleaseNotesCatalog.GetRecentEntries(entry.Version);
            var activeTagVersion = entry.Version;

            var body = new StackPanel { Spacing = 10, Width = Math.Clamp(root.Size.Width - 120, 420, 540) };
            dlg.Resources["ContentDialogMaxWidth"] = 620.0;

            (StackPanel Pane, ScrollViewer Scroll, bool HasHero) BuildSinglePane(ReleaseNotesEntry target, string tone)
            {
                var heroRow = UiKit.Cols("Auto,*", 8, new BadgeSlot($"v{target.Version}", tone), UiKit.Txt(isEn ? target.SubtitleEn : target.SubtitleZh, 12.5, subtle: true, wrap: true));
                var host = new StackPanel { Spacing = 10, Padding = new Thickness(0, 0, 12, 4) };
                foreach (var sec in target.Sections) host.Children.Add(BuildReleaseNoteSectionCard(sec, isEn));
                var sv = MakeDialogScroll(host);
                return (UiKit.VStack(10, heroRow, sv), sv, true);
            }

            var thisPane = BuildSinglePane(entry, "accent");
            (StackPanel Pane, ScrollViewer Scroll, bool HasHero)? recentPane = null;

            (StackPanel Pane, ScrollViewer Scroll, bool HasHero) EnsureRecentPane()
            {
                if (recentPane != null) return recentPane.Value;
                if (recentEntries.Count == 1) recentPane = BuildSinglePane(recentEntries[0], "teal");
                else
                {
                    var host = new StackPanel { Spacing = 10, Padding = new Thickness(0, 0, 12, 4) };
                    foreach (var recent in recentEntries)
                    {
                        var head = UiKit.Cols("Auto,*", 8, UiKit.MakeBadge($"v{recent.Version}", "teal"), UiKit.Txt(isEn ? recent.SubtitleEn : recent.SubtitleZh, 12.5, subtle: true, wrap: true));
                        head.Margin = new Thickness(0, host.Children.Count > 0 ? 6 : 0, 0, 0);
                        host.Children.Add(head);
                        foreach (var sec in recent.Sections) host.Children.Add(BuildReleaseNoteSectionCard(sec, isEn));
                    }
                    var sv = MakeDialogScroll(host);
                    recentPane = (UiKit.VStack(0, sv), sv, false);
                }
                SyncScrollMaxHeight();
                return recentPane.Value;
            }

            void SyncScrollMaxHeight()
            {
                dlg.Resources["ContentDialogMaxHeight"] = Math.Max(756.0, root.Size.Height - 32.0);
                thisPane.Scroll.MaxHeight = Math.Clamp(root.Size.Height - 372.0, 160.0, 640.0);
                if (recentPane is { } rp) rp.Scroll.MaxHeight = Math.Clamp(root.Size.Height - (rp.HasHero ? 372.0 : 300.0), 160.0, 640.0);
            }

            SyncScrollMaxHeight();
            if (recentEntries.Count > 0)
            {
                var (paneFrame, navPane) = UiKit.CreateSubTabFrame(thisPane.Pane, 0);
                var (selectorBar, _, _, _) = CreateDialogSelectorBar(
                    [(isEn ? $"This Release (v{entry.Version})" : $"本次更新 (v{entry.Version})", "\uE946"),
                     (isEn ? "Recent Updates" : "近期更新", "\uE81C")],
                    idx =>
                    {
                        var showRecent = idx == 1;
                        activeTagVersion = showRecent ? recentEntries[0].Version : entry.Version;
                        var target = showRecent ? EnsureRecentPane() : thisPane;
                        target.Scroll.ChangeView(null, 0, null, disableAnimation: true);
                        navPane(target.Pane, idx, false);
                    });
                body.Children.Add(selectorBar);
                body.Children.Add(paneFrame);
            }
            else body.Children.Add(thisPane.Pane);

            Windows.Foundation.TypedEventHandler<XamlRoot, XamlRootChangedEventArgs> onRootChanged = (_, _) => SyncScrollMaxHeight();
            root.Changed += onRootChanged;
            dlg.Closed += (_, _) => root.Changed -= onRootChanged;

            dlg.Content = body;
            dlg.PrimaryButtonText = isEn ? "Got it" : "知道了";
            dlg.SecondaryButtonText = isEn ? "Full Release Notes" : "完整发行说明";
            dlg.DefaultButton = ContentDialogButton.Primary;

            if (await ShowDialogSerializedAsync(dlg) == ContentDialogResult.Secondary)
                UiKit.TryOpenShellTarget($"https://github.com/{AppConstants.GitHubRepo}/releases/tag/v{activeTagVersion}");
            return true;
        });

    private static void AddCompactKvRow(Panel parent, string key, string value) => AddKvRow(parent, key, value, 108, 10);

    private static void AddKvRow(Panel parent, string key, string value, double keyWidth = 152, double spacing = 12)
    {
        var k = new TextBlock { Text = key, FontSize = 12, Foreground = UiKit.SubtleTextBrush(), VerticalAlignment = VerticalAlignment.Top };
        var v = new TextBlock { Text = value, FontSize = 12, Foreground = UiKit.PrimaryTextBrush(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Top };
        parent.Children.Add(UiKit.Cols($"{keyWidth},1*", spacing, k, v));
    }
}
