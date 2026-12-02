using System.Diagnostics;
using System.Text.Json;
using Dart.App.Helpers;
using Dart.Core.Localization;
using Dart.Core.Models;
using Dart.Core.Runtime;
using Dart.Core.Serialization;
using Dart.Core.Storage;
using Dart.Core.SystemIntegration;
using Microsoft.UI.Text;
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
        var dlg = _currentDialog;
        if (dlg != null)
        {
            try { dlg.Hide(); } catch { }
        }
    }

    private static async Task<ContentDialogResult> ShowDialogSerializedAsync(ContentDialog dlg)
    {
        _currentDialog = dlg;
        try
        {
            return await dlg.ShowAsync();
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return ContentDialogResult.None;
        }
        finally
        {
            if (ReferenceEquals(_currentDialog, dlg))
                _currentDialog = null;
        }
    }

    public static async Task<ContentDialogResult> ShowCustomDialogAsync(XamlRoot? xamlRoot, Func<XamlRoot, ContentDialog> factory)
    {
        var root = ResolveXamlRoot(xamlRoot);
        if (root == null || _dialogActive) return ContentDialogResult.None;
        _dialogActive = true;
        try
        {
            var dlg = factory(root);
            return await ShowDialogSerializedAsync(dlg);
        }
        finally
        {
            _dialogActive = false;
        }
    }

    public static async Task<bool> ConfirmTunElevationAsync(XamlRoot? xamlRoot, string lang)
    {
        var root = ResolveXamlRoot(xamlRoot);
        if (root == null || _dialogActive) return false;
        _dialogActive = true;
        try
        {
            var isEn = lang == "en";
            var dlg = UiKit.CreateDialog(root, isEn ? "TUN mode requires administrator rights" : "TUN 模式需要管理员权限");
            dlg.Content = isEn
                ? "Restart Dart Network Control as administrator to enable TUN mode?"
                : "是否以管理员身份重新启动 Dart Network Control 并启用 TUN 模式？";
            dlg.PrimaryButtonText = isEn ? "Restart as administrator" : "以管理员身份重启";
            dlg.CloseButtonText = isEn ? "Cancel" : "取消";
            dlg.DefaultButton = ContentDialogButton.Primary;
            return await ShowDialogSerializedAsync(dlg) == ContentDialogResult.Primary;
        }
        finally
        {
            _dialogActive = false;
        }
    }

    public static async Task<bool> ShowWhatsNewAsync(XamlRoot? xamlRoot, ReleaseNotesEntry entry, string lang)
    {
        var root = ResolveXamlRoot(xamlRoot);
        if (root == null || _dialogActive) return false;
        _dialogActive = true;
        try
        {
            var isEn = string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase);
            var dlg = UiKit.CreateDialog(root, isEn ? entry.TitleEn : entry.TitleZh);

            var body = new StackPanel { Spacing = 12, MinWidth = 460, MaxWidth = 580 };

            var heroRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            heroRow.Children.Add(UiKit.MakeBadge($"v{entry.Version}", "accent"));
            heroRow.Children.Add(new TextBlock
            {
                Text = isEn ? entry.SubtitleEn : entry.SubtitleZh,
                FontSize = 12.5,
                Foreground = UiKit.SubtleTextBrush(),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 480
            });
            body.Children.Add(heroRow);

            var sectionsHost = new StackPanel { Spacing = 10 };
            foreach (var sec in entry.Sections)
            {
                var cardContent = new StackPanel { Spacing = 8 };
                var headRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var secIcon = UiKit.FluentIcon(sec.Glyph, 14);
                secIcon.Foreground = UiKit.BrushOf(UiKit.AccessibleAccentColor());
                headRow.Children.Add(secIcon);
                headRow.Children.Add(new TextBlock
                {
                    Text = isEn ? sec.HeadingEn : sec.HeadingZh,
                    FontSize = 13.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = UiKit.PrimaryTextBrush(),
                    VerticalAlignment = VerticalAlignment.Center
                });
                cardContent.Children.Add(headRow);

                var items = isEn ? sec.ItemsEn : sec.ItemsZh;
                foreach (var item in items)
                {
                    var line = new Grid { ColumnSpacing = 8 };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    line.Children.Add(new TextBlock
                    {
                        Text = "•",
                        FontSize = 13,
                        Foreground = UiKit.SubtleTextBrush(),
                        Margin = new Thickness(2, 0, 0, 0)
                    });
                    var txt = new TextBlock
                    {
                        Text = item,
                        FontSize = 12.5,
                        Foreground = UiKit.PrimaryTextBrush(),
                        TextWrapping = TextWrapping.Wrap
                    };
                    Grid.SetColumn(txt, 1);
                    line.Children.Add(txt);
                    cardContent.Children.Add(line);
                }

                sectionsHost.Children.Add(UiKit.MakePanel(cardContent, new Thickness(12, 10, 12, 10)));
            }

            body.Children.Add(new ScrollViewer
            {
                Content = sectionsHost,
                MaxHeight = 440,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            });

            dlg.Content = body;
            dlg.PrimaryButtonText = isEn ? "Got it" : "知道了";
            dlg.SecondaryButtonText = isEn ? "Full Release Notes" : "完整发行说明";
            dlg.DefaultButton = ContentDialogButton.Primary;

            var result = await ShowDialogSerializedAsync(dlg);
            if (result == ContentDialogResult.Secondary)
            {
                var url = $"https://github.com/{AppConstants.GitHubRepo}/releases/tag/v{entry.Version}";
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
            }
            return true;
        }
        finally
        {
            _dialogActive = false;
        }
    }

    private static void AddCompactKvRow(Panel parent, string key, string value)
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = key, FontSize = 12, Foreground = UiKit.SubtleTextBrush() });
        var v = new TextBlock { Text = value, FontSize = 12, Foreground = UiKit.PrimaryTextBrush(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        parent.Children.Add(g);
    }

    private static void AddKvRow(Panel parent, string key, string value)
    {
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(152) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.Children.Add(new TextBlock { Text = key, FontSize = 12, Foreground = UiKit.SubtleTextBrush() });
        var v = new TextBlock { Text = value, FontSize = 12, Foreground = UiKit.PrimaryTextBrush(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        parent.Children.Add(g);
    }
}
