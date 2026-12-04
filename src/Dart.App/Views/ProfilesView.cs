using Dart.App.Dialogs;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Dart.App.Views;

public sealed partial class ProfilesView : Page, IShellPage
{
    private DartController _ctrl = null!;
    private MainWindow _shell = null!;
    private bool _initialized;
    private bool _isCompactWidth;
    private bool _isAdding;
    private bool _isDropping;
    private string _activeSubTab = "local";
    private bool _suppressTabEvents;
    private Action<UIElement, int, bool> _navigateSubTab = null!;
    private string _lastLocalRenderKey = "";
    private string _lastCardsRenderKey = "";
    private readonly HashSet<string> _updatingSubIds = new(StringComparer.Ordinal);

    private readonly SelectorBar _tabBar = new();
    private readonly SelectorBarItem _tabLocalItem = new() { Tag = "local", FontSize = 14 };
    private readonly SelectorBarItem _tabRemoteItem = new() { Tag = "remote", FontSize = 14 };
    private readonly BadgeSlot _listCountBadge = new() { HorizontalAlignment = HorizontalAlignment.Left };
    private readonly Button _addLocalBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "N" };
    private readonly TextBlock _addLocalLabel = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private Action<double> _applyHeaderWidth = null!;

    // Pane 1: Local Nodes
    private readonly StackPanel _localPane = new() { Spacing = 8 };
    private readonly StackPanel _localCardsStack = new() { Spacing = 6 };

    // Pane 2: Remote Subscriptions
    private readonly StackPanel _remotePane = new() { Spacing = 8, AllowDrop = true, Background = UiKit.BrushOf(Microsoft.UI.Colors.Transparent) };
    private readonly TextBlock _addTitle = UiKit.MakeSectionHeader("");
    private readonly TextBlock _addDesc = new() { FontSize = 12, Foreground = UiKit.SubtleTextBrush(), TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _nameInput = new() { Height = 32, MinHeight = 32, FontSize = 13, Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly TextBox _urlInput = new() { Height = 32, MinHeight = 32, FontSize = 13, Padding = new Thickness(10, 5, 10, 5), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6) };
    private readonly Button _pasteBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "V" };
    private readonly TextBlock _pasteLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _openFileBtn = new() { Height = 32, MinHeight = 32, Padding = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "O" };
    private readonly TextBlock _openFileLabel = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _addBtn = new() { Height = 32, MinHeight = 32, MinWidth = 88, Padding = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(6), AccessKey = "A" };
    private readonly ProgressRing _addRing = new() { Width = 14, Height = 14, IsActive = false, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly FontIcon _addIcon = UiKit.FluentIcon("\uE710", 13);
    private readonly TextBlock _addLabel = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

    private Grid _addForm = null!;
    private StackPanel _formButtonsRow = null!;
    private readonly StackPanel _cardsStack = new() { Spacing = 6 };

    public string TabKey => "subs";

    public ProfilesView()
    {
        InitializeComponent();
        SizeChanged += OnProfilesSizeChanged;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        EnsureBuilt();
        if (e.Parameter is string sub && sub is "local" or "remote")
            SetSubTab(sub);
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        Refresh();
        return Task.CompletedTask;
    }

    public bool FocusSearchBox() =>
        _initialized && _activeSubTab == "remote" && _urlInput.Focus(FocusState.Keyboard);

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
    }

    private void SetSubTab(string sub)
    {
        _activeSubTab = sub == "remote" ? "remote" : "local";
        _suppressTabEvents = true;
        _tabBar.SelectedItem = _activeSubTab == "remote" ? _tabRemoteItem : _tabLocalItem;
        _suppressTabEvents = false;
        _addLocalBtn.Visibility = _activeSubTab == "local" ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
        _navigateSubTab(_activeSubTab == "local" ? _localPane : _remotePane, _activeSubTab == "remote" ? 1 : 0, true);
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _shell ??= App.CurrentApp.MainShell!;
        _initialized = true;

        _localCardsStack.ChildrenTransitions = UiKit.CreateRepositionTransitions();
        _cardsStack.ChildrenTransitions = UiKit.CreateRepositionTransitions();

        _tabLocalItem.Icon = UiKit.FluentIcon("\uE774", 16);
        _tabRemoteItem.Icon = UiKit.FluentIcon("\uE753", 16);
        _tabBar.Items.Add(_tabLocalItem);
        _tabBar.Items.Add(_tabRemoteItem);
        _tabBar.SelectedItem = _tabLocalItem;
        _tabBar.SelectionChanged += (_, _) =>
        {
            if (_suppressTabEvents || _tabBar.SelectedItem is not SelectorBarItem { Tag: string key }) return;
            var idx = _tabBar.Items.IndexOf(_tabBar.SelectedItem);
            _activeSubTab = key;
            _addLocalBtn.Visibility = key == "local" ? Visibility.Visible : Visibility.Collapsed;
            Refresh();
            _navigateSubTab(key == "local" ? _localPane : _remotePane, idx, false);
        };

        _addLocalBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _addLocalBtn.Content = UiKit.HStack(6, UiKit.FluentIcon("\uE710", 13), _addLocalLabel);
        _addLocalBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
        {
            if (await AppDialogs.ShowCustomNodeDialogAsync(XamlRoot, _ctrl))
                Refresh();
        });

        var (topHeaderGrid, applyHeaderWidth) = UiKit.CreateReflowCommandHeader(_tabBar, _listCountBadge, _addLocalBtn, wrapBelowWidth: 680);
        _applyHeaderWidth = applyHeaderWidth;

        _localPane.Children.Add(_localCardsStack);

        var heroTop = UiKit.Cols("Auto,*", 10,
            UiKit.MakeIconChip("\uE8B7", UiKit.AccentBlue, 32, 15, 6),
            UiKit.VStack(2, _addTitle, _addDesc));

        _pasteBtn.Content = UiKit.HStack(6, UiKit.FluentIcon("\uE77F", 13), _pasteLabel);
        _pasteBtn.Click += async (_, _) =>
        {
            try
            {
                var pkg = Clipboard.GetContent();
                if (pkg.Contains(StandardDataFormats.Text) && (await pkg.GetTextAsync())?.Trim() is { Length: > 0 } text)
                    _urlInput.Text = text;
            }
            catch { }
        };

        _openFileBtn.Content = UiKit.HStack(6, UiKit.FluentIcon("\uE8E5", 13), _openFileLabel);
        _openFileBtn.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, async () =>
        {
            var path = await UiKit.PickOpenFileAsync(_shell, ".yaml", ".yml", ".txt", ".conf");
            if (!string.IsNullOrEmpty(path)) await ImportLocalFileAsync(path);
        }, _openFileBtn);

        _addIcon.VerticalAlignment = VerticalAlignment.Center;
        _addBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _addBtn.Content = UiKit.HStack(6, _addRing, _addIcon, _addLabel);
        _addBtn.Click += async (_, _) =>
        {
            if (_isAdding) return;
            _isAdding = true;
            _addLabel.Text = I18n.T("subs.fetching", _ctrl.Store.CurrentLanguage);
            await UiKit.RunSafeAsync(_ctrl, async () =>
            {
                await _ctrl.AddSubscriptionAsync(_nameInput.Text, _urlInput.Text);
                _nameInput.Text = _urlInput.Text = "";
                Refresh();
            }, _addBtn, _addRing, _addIcon);
            _isAdding = false;
            _addLabel.Text = I18n.T("subs.addBtn", _ctrl.Store.CurrentLanguage);
        };

        _formButtonsRow = UiKit.HStack(8, _pasteBtn, _openFileBtn, _addBtn);
        _addForm = new Grid { ColumnSpacing = 8, RowSpacing = 8, Children = { _nameInput, _urlInput, _formButtonsRow } };

        _remotePane.Children.Add(UiKit.MakeLayerContainer(UiKit.VStack(8, heroTop, _addForm), new Thickness(14, 10, 14, 10), 8));
        _remotePane.Children.Add(_cardsStack);
        _remotePane.DragOver += OnRootDragOver;
        _remotePane.Drop += OnRootDrop;

        var (subTabFrame, navSubTab) = UiKit.CreateSubTabFrame(_localPane, 0);
        _navigateSubTab = navSubTab;
        _addLocalBtn.Visibility = Visibility.Visible;
        Content = UiKit.VStack(8, UiKit.MakePanel(topHeaderGrid, new Thickness(10, 4, 10, 4)), subTabFrame);
        ApplyResponsiveLayout(ActualWidth > 0 ? ActualWidth : 1024, force: true);
        Refresh();
    }

    private void OnProfilesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_initialized) return;
        ApplyResponsiveLayout(e.NewSize.Width, force: false);
    }

    private void ApplyResponsiveLayout(double width, bool force)
    {
        _applyHeaderWidth(width);
        var compact = width < 700;
        if (!force && compact == _isCompactWidth) return;
        _isCompactWidth = compact;

        _addForm.ColumnDefinitions.Clear();
        _addForm.RowDefinitions.Clear();
        if (compact)
        {
            _addForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            _addForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _addForm.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _addForm.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(_nameInput, 0); Grid.SetRow(_nameInput, 0);
            Grid.SetColumn(_urlInput, 1); Grid.SetRow(_urlInput, 0);
            Grid.SetColumn(_formButtonsRow, 0); Grid.SetRow(_formButtonsRow, 1);
            Grid.SetColumnSpan(_formButtonsRow, 2);
            _formButtonsRow.HorizontalAlignment = HorizontalAlignment.Right;
        }
        else
        {
            _addForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(176) });
            _addForm.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _addForm.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_nameInput, 0); Grid.SetRow(_nameInput, 0);
            Grid.SetColumn(_urlInput, 1); Grid.SetRow(_urlInput, 0);
            Grid.SetColumn(_formButtonsRow, 2); Grid.SetRow(_formButtonsRow, 0);
            Grid.SetColumnSpan(_formButtonsRow, 1);
            _formButtonsRow.HorizontalAlignment = HorizontalAlignment.Right;
        }
    }

    // ==================== DRAG & DROP HANDLERS (PDF pp. 813-814) ====================
    private void OnRootDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems) ||
            e.DataView.Contains(StandardDataFormats.Text) ||
            e.DataView.Contains(StandardDataFormats.WebLink))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            var isEn = _ctrl.Store.GetSettings().Language == "en";
            e.DragUIOverride.Caption = isEn ? "Drop to import Clash YAML or subscription" : "拖放导入 Clash YAML 或订阅配置";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
        }
    }

    private async void OnRootDrop(object sender, DragEventArgs e)
    {
        if (_isDropping) return;
        _isDropping = true;
        var deferral = e.GetDeferral();
        var isEn = _ctrl.Store.GetSettings().Language == "en";
        List<string>? droppedPaths = null;
        string? droppedUriOrText = null;
        var unsupportedStorage = false;
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                var items = await e.DataView.GetStorageItemsAsync();
                droppedPaths = [];
                foreach (var item in items)
                {
                    if (item is StorageFile file && !string.IsNullOrEmpty(file.Path))
                        droppedPaths.Add(file.Path);
                }
                if (droppedPaths.Count == 0)
                    unsupportedStorage = true;
            }
            else if (e.DataView.Contains(StandardDataFormats.WebLink))
            {
                var uri = await e.DataView.GetWebLinkAsync();
                droppedUriOrText = uri?.ToString();
            }
            else if (e.DataView.Contains(StandardDataFormats.Text))
            {
                droppedUriOrText = (await e.DataView.GetTextAsync())?.Trim();
            }
        }
        catch (Exception ex)
        {
            _ctrl.RaiseToast(ex.Message, true);
        }
        finally
        {
            deferral.Complete();
        }

        try
        {
            if (unsupportedStorage)
            {
                _ctrl.RaiseToast(isEn ? "Unsupported file dropped." : "不支持所拖放的项目类型。", true);
                return;
            }

            if (droppedPaths is { Count: > 0 })
            {
                foreach (var filePath in droppedPaths)
                    await ImportLocalFileAsync(filePath);
                return;
            }

            if (!string.IsNullOrEmpty(droppedUriOrText))
            {
                await _ctrl.AddSubscriptionAsync(_nameInput.Text, droppedUriOrText);
                Refresh();
            }
        }
        catch (Exception ex)
        {
            _ctrl.RaiseToast(ex.Message, true);
        }
        finally
        {
            _isDropping = false;
        }
    }

    private async Task ImportLocalFileAsync(string filePath)
    {
        var isEn = _ctrl.Store.GetSettings().Language == "en";
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists)
                throw new FileNotFoundException(isEn ? "Selected file does not exist." : "所选文件不存在。", filePath);
            if (info.Length > Dart.Core.Parsers.SubscriptionService.MaxSubscriptionBytes)
                throw new InvalidDataException(isEn ? "Profile file exceeds the 32 MB limit." : "配置文件超过 32 MB 大小限制。");

            var raw = await File.ReadAllTextAsync(filePath);
            var suggestedName = !string.IsNullOrWhiteSpace(_nameInput.Text)
                ? _nameInput.Text.Trim()
                : Path.GetFileNameWithoutExtension(filePath);
            var saved = await _ctrl.AddSubscriptionAsync(suggestedName, raw);
            _nameInput.Text = "";
            Refresh();
            _ctrl.RaiseToast(isEn
                ? $"Imported '{saved.Name}' ({saved.NodeCount} nodes)."
                : $"已导入本地配置「{saved.Name}」（{saved.NodeCount} 个节点）。", false);
        }
        catch (Exception ex)
        {
            _ctrl.RaiseToast(ex.Message, true);
        }
    }

    public void Refresh()
    {
        if (!_initialized) return;
        var lang = _ctrl.Store.GetSettings().Language;
        var isEn = lang == "en";
        var activeId = _ctrl.Store.ActiveSubId;

        _suppressTabEvents = true;
        _tabLocalItem.Text = isEn ? "Local Nodes" : "本地节点";
        _tabRemoteItem.Text = isEn ? "Remote Subscriptions" : "远程订阅";
        _tabBar.SelectedItem = _activeSubTab == "remote" ? _tabRemoteItem : _tabLocalItem;
        _suppressTabEvents = false;
        _addLocalBtn.Visibility = _activeSubTab == "local" ? Visibility.Visible : Visibility.Collapsed;

        _addLocalLabel.Text = isEn ? "Add Node" : "添加节点";
        UiKit.SetA11y(_addLocalBtn, _addLocalLabel.Text, isEn ? "Add local node (Alt+N)" : "添加本地节点 (Alt+N)");

        var localNodes = _ctrl.Store.ListCustomNodes();
        var subs = _ctrl.Store.ListSubscriptions(id => _ctrl.History.Has(id));
        if (_activeSubTab == "local")
            _listCountBadge.Set(isEn ? $"{localNodes.Count} nodes" : $"{localNodes.Count} 个节点", "indigo");
        else
            _listCountBadge.Set(isEn ? $"{subs.Count} subscriptions" : $"{subs.Count} 个订阅", "accent");

        RenderLocalNodes(isEn, localNodes);

        _addTitle.Text = isEn ? "Import Remote Subscription" : "导入远程订阅";
        _addDesc.Text = isEn
            ? "Paste a subscription URL, open a local file, or drag and drop a profile here"
            : "支持粘贴订阅链接、选择本地文件，或直接拖放配置文件至此";
        _nameInput.PlaceholderText = I18n.T("subs.namePlaceholder", lang);
        AutomationProperties.SetName(_nameInput, _nameInput.PlaceholderText);
        _urlInput.PlaceholderText = I18n.T("subs.urlPlaceholder", lang);
        AutomationProperties.SetName(_urlInput, _urlInput.PlaceholderText);

        _pasteLabel.Text = isEn ? "Paste" : "粘贴";
        ToolTipService.SetToolTip(_pasteBtn, isEn ? "Paste from clipboard (Alt+V)" : "从剪贴板粘贴 (Alt+V)");
        _openFileLabel.Text = isEn ? "Open File" : "打开文件";
        ToolTipService.SetToolTip(_openFileBtn, isEn ? "Import local YAML/text profile (Alt+O)" : "导入本地 YAML / 文本配置 (Alt+O)");
        _addLabel.Text = _isAdding ? I18n.T("subs.fetching", lang) : I18n.T("subs.addBtn", lang);
        ToolTipService.SetToolTip(_addBtn, $"{I18n.T("subs.addBtn", lang)} (Alt+A)");

        // Skip tearing down and recreating subscription cards when nothing changed
        // (especially during the post-navigation RefreshPageAsync while EntranceNavigationTransitionInfo is playing).
        var cardsKey = $"{lang}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{activeId}|" +
                       string.Join(';', subs.Select(s =>
                           $"{s.Id}:{s.Name}:{s.Url}:{s.NodeCount}:{s.ProviderCount}:{s.AutoUpdateMinutes}:{s.UpdatedAt}:{s.CanRollback}:{_updatingSubIds.Contains(s.Id)}:{s.UserInfo?.Upload}:{s.UserInfo?.Download}:{s.UserInfo?.Total}:{s.UserInfo?.Expire}"));
        if (cardsKey == _lastCardsRenderKey && _cardsStack.Children.Count > 0)
            return;
        _lastCardsRenderKey = cardsKey;

        _cardsStack.Children.Clear();
        if (subs.Count == 0)
        {
            _cardsStack.Children.Add(UiKit.MakeEmptyPanel(isEn
                ? "No remote subscriptions saved yet. Import a subscription URL or drop a file above."
                : "暂无远程订阅，请在上方导入订阅链接或拖放本地文件。"));
            return;
        }

        foreach (var sub in subs)
        {
            var isActive = sub.Id == activeId;
            var iconChip = UiKit.MakeIconChip(isActive ? "\uE73E" : "\uE8B7", isActive ? UiKit.StatusGreen : UiKit.AccentBlue, 32, 15, 6);

            var titleRow = UiKit.HStack(8, UiKit.Txt(sub.Name, size: 14.5, bold: true));
            if (isActive) titleRow.Children.Add(UiKit.MakeBadge(I18n.T("subs.active", lang), "pass"));
            titleRow.Children.Add(UiKit.MakeBadge(isEn ? $"{sub.NodeCount} nodes" : $"{sub.NodeCount} 节点", "accent"));
            if (sub.ProviderCount > 0) titleRow.Children.Add(UiKit.MakeBadge(isEn ? $"{sub.ProviderCount} providers" : $"{sub.ProviderCount} 代理集", "teal"));
            if (sub.AutoUpdateMinutes > 0) titleRow.Children.Add(UiKit.MakeBadge(isEn ? $"Auto {sub.AutoUpdateMinutes}m" : "自动更新", "indigo"));

            if (sub.UserInfo?.Expire is > 0 && UiKit.TryParseUnixTimestamp(sub.UserInfo.Expire.Value, out var expUtc))
            {
                var days = (int)Math.Ceiling((expUtc.ToLocalTime() - DateTimeOffset.Now).TotalDays);
                titleRow.Children.Add(UiKit.MakeBadge(
                    days < 0 ? (isEn ? "Expired" : "已过期") : (isEn ? $"{days}d left" : $"剩余 {days} 天"),
                    days < 0 ? "fail" : days <= 7 ? "warn" : "neutral"));
            }

            var updatedStr = sub.UpdatedAt > 0 && UiKit.TryParseUnixTimestamp(sub.UpdatedAt, out var updatedUtc)
                ? updatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "-";
            var metaLine = UiKit.Txt(
                $"{(isEn ? "Updated " : "更新于 ")}{updatedStr}" +
                (sub.UserInfo?.Total is > 0 ? $"  ·  {I18n.FormatBytes((sub.UserInfo.Upload ?? 0) + (sub.UserInfo.Download ?? 0))} / {I18n.FormatBytes(sub.UserInfo.Total.Value)}" : ""),
                size: 12, subtle: true);

            var midStack = UiKit.VStack(4, titleRow, metaLine);
            midStack.VerticalAlignment = VerticalAlignment.Center;
            if (sub.UserInfo?.Total is > 0)
            {
                var usedBytes = (sub.UserInfo.Upload ?? 0) + (sub.UserInfo.Download ?? 0);
                var (track, fillCol, restCol, _) = UiKit.CreateProportionalTrack(UiKit.BrushOf(UiKit.AccessibleAccentColor()), height: 5, cornerRadius: 2.5);
                track.MaxWidth = 400;
                track.HorizontalAlignment = HorizontalAlignment.Stretch;
                UiKit.SetProportionalTrack(fillCol, restCol, Math.Clamp((double)usedBytes / sub.UserInfo.Total.Value, 0.0, 1.0));
                AutomationProperties.SetName(track, $"{sub.Name} {(isEn ? "quota usage" : "流量使用率")}");
                midStack.Children.Add(track);
            }

            var actions = UiKit.HStack(8);
            var subId = sub.Id;
            var subSnap = sub;

            if (!isActive)
            {
                var enableBtn = new Button
                {
                    Content = I18n.T("subs.enable", lang),
                    Style = UiKit.TryGetStyle("AccentButtonStyle"),
                    Height = 32, MinHeight = 32, MinWidth = 76,
                    Padding = new Thickness(14, 0, 14, 0),
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    CornerRadius = new CornerRadius(6)
                };
                enableBtn.Click += async (_, _) => await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    await _ctrl.ActivateSubscriptionAsync(subId);
                    Refresh();
                });
                actions.Children.Add(enableBtn);
            }

            var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
            menu.Items.Add(UiKit.MakeMenuItem(I18n.T("subs.edit", lang), "\uE70F", async () =>
                await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    if (await AppDialogs.ShowProfileMetadataDialogAsync(XamlRoot, _ctrl, subSnap)) Refresh();
                })));
            menu.Items.Add(UiKit.MakeMenuItem(I18n.T("subs.editRaw", lang), "\uE943", async () =>
                await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    await AppDialogs.ShowRawProfileEditorDialogAsync(XamlRoot, _ctrl, subId);
                    Refresh();
                })));
            if (sub.CanRollback)
            {
                menu.Items.Add(UiKit.MakeMenuItem(I18n.T("subs.rollback", lang), "\uE7A7", async () =>
                    await UiKit.RunSafeAsync(_ctrl, async () =>
                    {
                        await _ctrl.RollbackSubscriptionAsync(subId);
                        Refresh();
                    })));
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(UiKit.MakeMenuItem(I18n.T("subs.delete", lang), "\uE74D", async () =>
                await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    var deletingActive = _ctrl.Store.ActiveSubId == subId;
                    _ctrl.Store.RemoveSubscription(subId);
                    _ctrl.History.Remove(subId);
                    if (deletingActive && _ctrl.Core.IsRunning)
                    {
                        if (_ctrl.Store.ActiveSubId != null) await _ctrl.RestartCoreIfRunningAsync();
                        else await _ctrl.StopCoreAsync(rememberStopped: true);
                    }
                    _ctrl.RaiseStateChanged();
                    Refresh();
                }), danger: true));

            var hasUrl = !string.IsNullOrWhiteSpace(sub.Url);
            var isUpdating = _updatingSubIds.Contains(subId);
            var updRing = new ProgressRing { Width = 14, Height = 14, IsActive = isUpdating, Visibility = isUpdating ? Visibility.Visible : Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
            var updIcon = UiKit.FluentIcon(hasUrl ? "\uE72C" : "\uE943", 13);
            updIcon.VerticalAlignment = VerticalAlignment.Center;
            updIcon.Visibility = isUpdating ? Visibility.Collapsed : Visibility.Visible;
            var splitLabel = hasUrl ? I18n.T("subs.update", lang) : "YAML";
            var splitBtn = new SplitButton
            {
                Height = 32, MinHeight = 32, CornerRadius = new CornerRadius(6), VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !isUpdating, Flyout = menu,
                Content = UiKit.HStack(6, updRing, updIcon, UiKit.Txt(splitLabel, size: 13))
            };
            AutomationProperties.SetName(splitBtn, $"{splitLabel} {sub.Name}");
            splitBtn.Click += async (_, _) =>
            {
                if (!hasUrl)
                {
                    await UiKit.RunSafeAsync(_ctrl, async () => { await AppDialogs.ShowRawProfileEditorDialogAsync(XamlRoot, _ctrl, subId); Refresh(); });
                    return;
                }
                if (!_updatingSubIds.Add(subId)) return;
                await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    var sum = await _ctrl.RefreshSubscriptionAsync(subId);
                    _ctrl.RaiseToast(_ctrl.Store.CurrentLanguage == "en"
                        ? $"Updated ({sum.NodesAfter} nodes, +{sum.NodesAdded}/-{sum.NodesRemoved})"
                        : $"已更新（共 {sum.NodesAfter} 个节点，+{sum.NodesAdded} / -{sum.NodesRemoved}）", false);
                }, splitBtn, updRing, updIcon);
                _updatingSubIds.Remove(subId);
                Refresh();
            };
            actions.Children.Add(splitBtn);

            var card = UiKit.MakePanel(UiKit.Cols("Auto,*,Auto", 12, iconChip, midStack, actions), new Thickness(12, 8, 12, 8), 8);
            if (isActive)
            {
                card.Background = UiKit.SelectedSurfaceBrush();
                card.BorderBrush = UiKit.SelectedBorderBrush();
            }
            _cardsStack.Children.Add(card);
        }
    }

    private void RenderLocalNodes(bool isEn, List<CustomNodeRecord> localNodes)
    {
        var key = $"{isEn}|{UiKit.IsDarkTheme}|{UiKit.IsHighContrast}|{_ctrl.Store.CustomNodesVersion}|{localNodes.Count}|" +
                  string.Join(';', localNodes.Select(static c => $"{c.Id}:{c.Enabled}:{c.UpdatedAt}:{c.Node.Name}:{c.Node.Type}:{c.Node.Server}:{c.Node.Port}:{c.Node.Tls}"));
        if (key == _lastLocalRenderKey && _localCardsStack.Children.Count > 0)
            return;
        _lastLocalRenderKey = key;

        _localCardsStack.Children.Clear();
        if (localNodes.Count == 0)
        {
            _localCardsStack.Children.Add(UiKit.MakeEmptyPanel(isEn
                ? "No local nodes yet. Click Add Node above to add manually or import links."
                : "暂无本地节点，点击右上角「添加节点」可手动填写或批量导入。"));
            return;
        }

        foreach (var rec in localNodes)
        {
            var recSnap = rec;
            var n = rec.Node;
            var iconChip = UiKit.MakeIconChip("\uE774", rec.Enabled ? UiKit.AccentIndigo : UiKit.MutedGray, 32, 15, 6);

            var titleRow = UiKit.HStack(8,
                UiKit.Txt(n.Name, size: 14, bold: true, ellipsis: true),
                UiKit.MakeBadge(n.Type.ToUpperInvariant(), "indigo"));
            if (n.Tls == true) titleRow.Children.Add(UiKit.MakeBadge("TLS", "teal"));
            if (!rec.Enabled) titleRow.Children.Add(UiKit.MakeBadge(isEn ? "Disabled" : "已停用"));

            var meta = $"{n.Server}:{n.Port}"
                + (!string.IsNullOrWhiteSpace(n.Network) && !string.Equals(n.Network, "tcp", StringComparison.OrdinalIgnoreCase) ? $"  ·  {n.Network}" : "")
                + (!string.IsNullOrWhiteSpace(n.Servername) ? $"  ·  {n.Servername}" : "");
            var midStack = UiKit.VStack(3, titleRow, UiKit.Txt(meta, size: 12, subtle: true, mono: true, ellipsis: true));
            midStack.VerticalAlignment = VerticalAlignment.Center;

            var toggle = new ToggleSwitch
            {
                IsOn = rec.Enabled,
                OnContent = null,
                OffContent = null,
                MinWidth = 0,
                Margin = new Thickness(0, 0, -12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            UiKit.SetA11y(toggle, isEn ? $"Enable {n.Name}" : $"启用 {n.Name}");
            toggle.Toggled += async (_, _) =>
            {
                recSnap.Enabled = toggle.IsOn;
                await UiKit.RunSafeAsync(_ctrl, async () =>
                {
                    await _ctrl.SaveCustomNodeAsync(recSnap);
                    Refresh();
                }, toggle);
            };

            var editBtn = new Button
            {
                Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
                Content = UiKit.FluentIcon("\uE70F", 13), VerticalAlignment = VerticalAlignment.Center
            };
            UiKit.SetA11y(editBtn, isEn ? "Edit" : "编辑");
            editBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
            {
                if (await AppDialogs.ShowCustomNodeDialogAsync(XamlRoot, _ctrl, recSnap)) Refresh();
            });

            var delIcon = UiKit.FluentIcon("\uE74D", 13);
            delIcon.Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor());
            var delBtn = new Button
            {
                Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
                Content = delIcon, VerticalAlignment = VerticalAlignment.Center
            };
            UiKit.SetA11y(delBtn, isEn ? "Delete" : "删除");
            delBtn.Click += (_, _) => _ = UiKit.RunSafeAsync(_ctrl, async () =>
            {
                if (await _ctrl.RemoveCustomNodeAsync(recSnap.Id))
                {
                    _ctrl.RaiseToast(isEn ? $"Removed local node '{n.Name}'." : $"已删除本地节点「{n.Name}」。", false);
                    Refresh();
                }
            });

            var card = UiKit.MakePanel(UiKit.Cols("Auto,*,Auto", 12, iconChip, midStack, UiKit.HStack(6, toggle, editBtn, delBtn)), new Thickness(12, 8, 12, 8), 8);
            if (!rec.Enabled) card.Opacity = 0.65;
            _localCardsStack.Children.Add(card);
        }
    }
}
