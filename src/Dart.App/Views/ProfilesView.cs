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
using Microsoft.UI.Xaml.Media.Animation;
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
    private string _lastCardsRenderKey = "";
    private readonly HashSet<string> _updatingSubIds = new(StringComparer.Ordinal);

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

    private readonly TextBlock _listTitle = UiKit.MakeSectionHeader("");
    private readonly Border _listCountHost = new() { VerticalAlignment = VerticalAlignment.Center };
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
        UiKit.ApplyArmedPageEntrance(Content as UIElement);
    }

    public Task RefreshPageAsync(CoreRuntimeStatus? preloadedStatus = null)
    {
        EnsureBuilt();
        Refresh();
        return Task.CompletedTask;
    }

    public bool FocusSearchBox()
    {
        if (!_initialized) return false;
        return _urlInput.Focus(FocusState.Keyboard);
    }

    public void OnHostMetricsChanged(double viewportWidth, double viewportHeight, bool forceRelayout = false)
    {
        EnsureBuilt();
        if (viewportWidth > 0)
            ApplyResponsiveLayout(viewportWidth, force: forceRelayout);
    }

    private void EnsureBuilt()
    {
        if (_initialized) return;
        _ctrl ??= App.CurrentApp.Controller;
        _shell ??= App.CurrentApp.MainShell!;
        _initialized = true;

        _cardsStack.ChildrenTransitions = UiKit.CreateRepositionTransitions();

        var heroTop = new Grid { ColumnSpacing = 10 };
        heroTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heroTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var importIcon = UiKit.MakeIconChip("\uE8B7", UiKit.AccentBlue, 32, 15, 6);
        var importTitles = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _addTitle, _addDesc } };
        Grid.SetColumn(importIcon, 0);
        Grid.SetColumn(importTitles, 1);
        heroTop.Children.Add(importIcon);
        heroTop.Children.Add(importTitles);

        var pasteIcon = UiKit.FluentIcon("\uE77F", 13);
        pasteIcon.VerticalAlignment = VerticalAlignment.Center;
        _pasteBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { pasteIcon, _pasteLabel }
        };
        _pasteBtn.Click += async (_, _) =>
        {
            try
            {
                var pkg = Clipboard.GetContent();
                if (pkg.Contains(StandardDataFormats.Text))
                {
                    var text = (await pkg.GetTextAsync())?.Trim();
                    if (!string.IsNullOrEmpty(text))
                        _urlInput.Text = text;
                }
            }
            catch { }
        };

        // Official FileOpenPicker import per windows-apps-develop.pdf p. 1025
        var openIcon = UiKit.FluentIcon("\uE8E5", 13);
        openIcon.VerticalAlignment = VerticalAlignment.Center;
        _openFileBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { openIcon, _openFileLabel }
        };
        _openFileBtn.Click += async (_, _) =>
        {
            _openFileBtn.IsEnabled = false;
            try
            {
                var path = await UiKit.PickOpenFileAsync(_shell, ".yaml", ".yml", ".txt", ".conf");
                if (!string.IsNullOrEmpty(path))
                    await ImportLocalFileAsync(path);
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally { _openFileBtn.IsEnabled = true; }
        };

        _addIcon.VerticalAlignment = VerticalAlignment.Center;
        _addBtn.Style = UiKit.TryGetStyle("AccentButtonStyle");
        _addBtn.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _addRing, _addIcon, _addLabel }
        };
        _addBtn.Click += async (_, _) =>
        {
            if (_isAdding) return;
            _isAdding = true;
            var lang = _ctrl.Store.GetSettings().Language;
            _addBtn.IsEnabled = false;
            _addIcon.Visibility = Visibility.Collapsed;
            _addRing.Visibility = Visibility.Visible;
            _addRing.IsActive = true;
            _addLabel.Text = I18n.T("subs.fetching", lang);
            try
            {
                await _ctrl.AddSubscriptionAsync(_nameInput.Text, _urlInput.Text);
                _nameInput.Text = "";
                _urlInput.Text = "";
                Refresh();
            }
            catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            finally
            {
                _isAdding = false;
                _addRing.IsActive = false;
                _addRing.Visibility = Visibility.Collapsed;
                _addIcon.Visibility = Visibility.Visible;
                _addBtn.IsEnabled = true;
                _addLabel.Text = I18n.T("subs.addBtn", _ctrl.Store.GetSettings().Language);
            }
        };

        _formButtonsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _pasteBtn, _openFileBtn, _addBtn }
        };

        _addForm = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        _addForm.Children.Add(_nameInput);
        _addForm.Children.Add(_urlInput);
        _addForm.Children.Add(_formButtonsRow);

        var addStack = new StackPanel { Spacing = 8, Children = { heroTop, _addForm } };
        var listHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _listTitle, _listCountHost } };

        // Per windows-apps-develop.pdf pp. 809-815 ("Drag and drop"):
        // Drop target must have AllowDrop="True" and a non-null Background (Transparent) to receive pointer drop events anywhere.
        var root = new StackPanel
        {
            Spacing = 10,
            AllowDrop = true,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        EntranceNavigationTransitionInfo.SetIsTargetElement(root, true);
        root.DragOver += OnRootDragOver;
        root.Drop += OnRootDrop;

        root.Children.Add(UiKit.MakeLayerContainer(addStack, new Thickness(14, 10, 14, 10), 8));
        root.Children.Add(listHeader);
        root.Children.Add(_cardsStack);

        Content = root;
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
        var compact = width < 840;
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

        _addTitle.Text = isEn ? "Import Profile" : "导入配置";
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

        _listTitle.Text = I18n.T("subs.listTitle", lang);
        var subs = _ctrl.Store.ListSubscriptions(id => _ctrl.History.Has(id));
        _listCountHost.Child = UiKit.MakeBadge(isEn ? $"{subs.Count} profiles" : $"{subs.Count} 个配置", "accent");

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
            _cardsStack.Children.Add(UiKit.MakePanel(new TextBlock
            {
                Text = isEn
                    ? "No profiles saved yet. Import a subscription URL or drop a file above."
                    : "暂无已保存配置，请在上方导入订阅链接或拖放本地文件。",
                Foreground = UiKit.SubtleTextBrush(),
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            }));
            return;
        }

        foreach (var sub in subs)
        {
            var isActive = sub.Id == activeId;
            var cardGrid = new Grid { ColumnSpacing = 12 };
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconChip = UiKit.MakeIconChip(
                isActive ? "\uE73E" : "\uE8B7",
                isActive ? UiKit.StatusGreen : UiKit.AccentBlue,
                32, 15, 6);
            Grid.SetColumn(iconChip, 0);

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            titleRow.Children.Add(new TextBlock
            {
                Text = sub.Name,
                FontSize = 14.5,
                FontWeight = FontWeights.Bold,
                Foreground = UiKit.PrimaryTextBrush(),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (isActive)
                titleRow.Children.Add(UiKit.MakeBadge(I18n.T("subs.active", lang), "pass"));
            titleRow.Children.Add(UiKit.MakeBadge(isEn ? $"{sub.NodeCount} nodes" : $"{sub.NodeCount} 节点", "accent"));
            if (sub.ProviderCount > 0)
                titleRow.Children.Add(UiKit.MakeBadge(isEn ? $"{sub.ProviderCount} providers" : $"{sub.ProviderCount} 代理集", "teal"));
            if (sub.AutoUpdateMinutes > 0)
                titleRow.Children.Add(UiKit.MakeBadge(isEn ? $"Auto {sub.AutoUpdateMinutes}m" : "自动更新", "indigo"));

            if (sub.UserInfo?.Expire is > 0 && UiKit.TryParseUnixTimestamp(sub.UserInfo.Expire.Value, out var expUtc))
            {
                var exp = expUtc.ToLocalTime();
                var days = (int)Math.Ceiling((exp - DateTimeOffset.Now).TotalDays);
                titleRow.Children.Add(UiKit.MakeBadge(
                    days < 0 ? (isEn ? "Expired" : "已过期") : (isEn ? $"{days}d left" : $"剩余 {days} 天"),
                    days < 0 ? "fail" : days <= 7 ? "warn" : "neutral"));
            }

            var updatedStr = sub.UpdatedAt > 0 && UiKit.TryParseUnixTimestamp(sub.UpdatedAt, out var updatedUtc)
                ? updatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : "-";
            var metaLine = new TextBlock
            {
                Text = $"{(isEn ? "Updated " : "更新于 ")}{updatedStr}" +
                       (sub.UserInfo?.Total is > 0
                           ? $"  ·  {I18n.FormatBytes((sub.UserInfo.Upload ?? 0) + (sub.UserInfo.Download ?? 0))} / {I18n.FormatBytes(sub.UserInfo.Total.Value)}"
                           : ""),
                FontSize = 12,
                Foreground = UiKit.SubtleTextBrush()
            };

            var midStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { titleRow, metaLine } };
            if (sub.UserInfo?.Total is > 0)
            {
                var usedBytes = (sub.UserInfo.Upload ?? 0) + (sub.UserInfo.Download ?? 0);
                var pct = Math.Clamp((double)usedBytes / sub.UserInfo.Total.Value * 100.0, 0, 100);
                var pb = new ProgressBar { Minimum = 0, Maximum = 100, Value = pct, MaxWidth = 400, HorizontalAlignment = HorizontalAlignment.Left };
                AutomationProperties.SetName(pb, $"{sub.Name} {(isEn ? "quota usage" : "流量使用率")}");
                midStack.Children.Add(pb);
            }
            Grid.SetColumn(midStack, 1);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var subId = sub.Id;
            var subSnap = sub;

            if (!isActive)
            {
                var enableBtn = new Button
                {
                    Content = I18n.T("subs.enable", lang),
                    Style = UiKit.TryGetStyle("AccentButtonStyle"),
                    Height = 32,
                    MinHeight = 32,
                    MinWidth = 76,
                    Padding = new Thickness(14, 0, 14, 0),
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    CornerRadius = new CornerRadius(6)
                };
                enableBtn.Click += async (_, _) =>
                {
                    try { await _ctrl.ActivateSubscriptionAsync(subId); Refresh(); }
                    catch (OperationSupersededException) { }
                    catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                };
                actions.Children.Add(enableBtn);
            }

            var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
            var mEdit = new MenuFlyoutItem { Text = I18n.T("subs.edit", lang), Icon = UiKit.FluentIcon("\uE70F", 14) };
            mEdit.Click += async (_, _) =>
            {
                try
                {
                    await ShowEditMetadataDialogAsync(subSnap);
                    Refresh();
                }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };
            menu.Items.Add(mEdit);

            var mRaw = new MenuFlyoutItem { Text = I18n.T("subs.editRaw", lang), Icon = UiKit.FluentIcon("\uE943", 14) };
            mRaw.Click += async (_, _) =>
            {
                try
                {
                    await AppDialogs.ShowRawProfileEditorDialogAsync(XamlRoot, _ctrl, subId);
                    Refresh();
                }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };
            menu.Items.Add(mRaw);

            if (sub.CanRollback)
            {
                var mRollback = new MenuFlyoutItem { Text = I18n.T("subs.rollback", lang), Icon = UiKit.FluentIcon("\uE7A7", 14) };
                mRollback.Click += async (_, _) =>
                {
                    try { await _ctrl.RollbackSubscriptionAsync(subId); Refresh(); }
                    catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                };
                menu.Items.Add(mRollback);
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            var mDel = new MenuFlyoutItem { Text = I18n.T("subs.delete", lang), Icon = UiKit.FluentIcon("\uE74D", 14), Foreground = UiKit.BrushOf(UiKit.AccessibleDangerColor()) };
            mDel.Click += async (_, _) =>
            {
                try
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
                }
                catch (OperationSupersededException) { }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
            };
            menu.Items.Add(mDel);

            var hasUrl = !string.IsNullOrWhiteSpace(sub.Url);
            var isUpdating = _updatingSubIds.Contains(subId);
            var updRing = new ProgressRing { Width = 14, Height = 14, IsActive = isUpdating, Visibility = isUpdating ? Visibility.Visible : Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
            var updIcon = UiKit.FluentIcon(hasUrl ? "\uE72C" : "\uE943", 13);
            updIcon.VerticalAlignment = VerticalAlignment.Center;
            updIcon.Visibility = isUpdating ? Visibility.Collapsed : Visibility.Visible;
            var splitLabel = hasUrl ? I18n.T("subs.update", lang) : "YAML";
            var splitBtn = new SplitButton
            {
                Height = 32,
                MinHeight = 32,
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !isUpdating,
                Flyout = menu,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        updRing,
                        updIcon,
                        new TextBlock { Text = splitLabel, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            AutomationProperties.SetName(splitBtn, $"{splitLabel} {sub.Name}");
            splitBtn.Click += async (_, _) =>
            {
                if (!hasUrl)
                {
                    try
                    {
                        await AppDialogs.ShowRawProfileEditorDialogAsync(XamlRoot, _ctrl, subId);
                        Refresh();
                    }
                    catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                    return;
                }
                if (!_updatingSubIds.Add(subId)) return;
                splitBtn.IsEnabled = false;
                updIcon.Visibility = Visibility.Collapsed;
                updRing.Visibility = Visibility.Visible;
                updRing.IsActive = true;
                try
                {
                    var sum = await _ctrl.RefreshSubscriptionAsync(subId);
                    var toastIsEn = _ctrl.Store.GetSettings().Language == "en";
                    _ctrl.RaiseToast(toastIsEn
                        ? $"Updated ({sum.NodesAfter} nodes, +{sum.NodesAdded}/-{sum.NodesRemoved})"
                        : $"已更新（共 {sum.NodesAfter} 个节点，+{sum.NodesAdded} / -{sum.NodesRemoved}）", false);
                }
                catch (Exception ex) { _ctrl.RaiseToast(ex.Message, true); }
                finally
                {
                    _updatingSubIds.Remove(subId);
                    updRing.IsActive = false;
                    updRing.Visibility = Visibility.Collapsed;
                    updIcon.Visibility = Visibility.Visible;
                    splitBtn.IsEnabled = true;
                    Refresh();
                }
            };
            actions.Children.Add(splitBtn);
            Grid.SetColumn(actions, 2);

            cardGrid.Children.Add(iconChip);
            cardGrid.Children.Add(midStack);
            cardGrid.Children.Add(actions);

            var card = UiKit.MakePanel(cardGrid, new Thickness(12, 8, 12, 8), 8);
            if (isActive)
            {
                card.Background = UiKit.SelectedSurfaceBrush();
                card.BorderBrush = UiKit.SelectedBorderBrush();
            }
            _cardsStack.Children.Add(card);
        }
    }

    private async Task ShowEditMetadataDialogAsync(SubscriptionMetadata sub)
    {
        var isEn = _ctrl.Store.GetSettings().Language == "en";
        var nameBox = new TextBox { Header = isEn ? "Profile Name" : "配置名称", Text = sub.Name };
        var urlBox = new TextBox { Header = isEn ? "Subscription URL" : "订阅更新地址", Text = sub.Url };
        var autoCombo = new ComboBox { Header = isEn ? "Auto-Update Interval" : "自动更新周期", HorizontalAlignment = HorizontalAlignment.Stretch };
        (int Mins, string Zh, string En)[] intervals =
        [
            (0, "关闭", "Off"),
            (30, "30 分钟", "30 min"),
            (60, "1 小时", "1 h"),
            (180, "3 小时", "3 h"),
            (360, "6 小时", "6 h"),
            (720, "12 小时", "12 h"),
            (1440, "24 小时", "24 h")
        ];
        var selIdx = 0;
        for (var i = 0; i < intervals.Length; i++)
        {
            autoCombo.Items.Add(new ComboBoxItem { Content = isEn ? intervals[i].En : intervals[i].Zh, Tag = intervals[i].Mins });
            if (intervals[i].Mins == sub.AutoUpdateMinutes) selIdx = i;
        }
        autoCombo.SelectedIndex = selIdx;

        var viaProxySwitch = new ToggleSwitch
        {
            Header = I18n.T("subs.viaProxy", _ctrl.Store.GetSettings().Language),
            OnContent = isEn ? "On" : "开启",
            OffContent = isEn ? "Off" : "关闭",
            IsOn = sub.UpdateViaProxy
        };

        var result = await AppDialogs.ShowCustomDialogAsync(XamlRoot, root =>
        {
            var dlg = UiKit.CreateDialog(root, isEn ? "Edit Subscription" : "编辑配置属性");
            dlg.Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 420,
                Children = { nameBox, urlBox, autoCombo, viaProxySwitch }
            };
            dlg.PrimaryButtonText = isEn ? "Save" : "保存";
            dlg.CloseButtonText = isEn ? "Cancel" : "取消";
            dlg.DefaultButton = ContentDialogButton.Primary;
            return dlg;
        });

        if (result == ContentDialogResult.Primary)
        {
            _ctrl.Store.UpdateSubscriptionMetadata(sub.Id, e =>
            {
                e.Name = string.IsNullOrWhiteSpace(nameBox.Text) ? e.Name : nameBox.Text.Trim();
                e.Url = urlBox.Text.Trim();
                e.AutoUpdateMinutes = (autoCombo.SelectedItem as ComboBoxItem)?.Tag is int m ? m : 0;
                e.UpdateViaProxy = viaProxySwitch.IsOn;
            });
            _ctrl.RaiseStateChanged();
        }
    }
}
