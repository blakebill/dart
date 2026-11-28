using Dart.Core.Models;
using Dart.Core.SystemIntegration;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Dart.App.Services;

/// <summary>
/// Implements Windows App SDK local notifications per windows-apps-develop.pdf
/// ("Use app notifications with a .NET app", pp. 2103-2107).
/// Note: Per official specification (p. 2103), notifications for elevated (admin) apps
/// are not supported, and NotificationInvoked must be subscribed before Register()
/// and before AppInstance.GetCurrent().GetActivatedEventArgs() (p. 2105).
/// </summary>
public static class AppNotificationService
{
    private static readonly Lock Gate = new();
    private static bool _registered;
    private static Action<string?>? _onActivateTab;
    private static string? _pendingActivationTab;

    public static void InitializeEarly(bool isCustomDataDir)
    {
        // Skip COM server registration in custom test data directories or elevated sessions (PDF p. 2103).
        if (isCustomDataDir || AdminService.IsAdministrator())
            return;

        AppNotificationManager? manager = null;
        try
        {
            if (!AppNotificationManager.IsSupported())
                return;

            manager = AppNotificationManager.Default;
            manager.NotificationInvoked += OnNotificationInvoked;
            manager.Register();
            _registered = true;
        }
        catch
        {
            if (manager != null)
            {
                try { manager.NotificationInvoked -= OnNotificationInvoked; } catch { }
            }
            _registered = false;
        }
    }

    public static void SetActivationHandler(Action<string?> onActivateTab)
    {
        string? pending;
        lock (Gate)
        {
            _onActivateTab = onActivateTab;
            pending = _pendingActivationTab;
            _pendingActivationTab = null;
        }
        if (pending != null)
            onActivateTab(pending);
    }

    public static void TryShowNotification(string title, string message, string targetTab = "dashboard")
    {
        if (!_registered)
            return;

        try
        {
            var notification = new AppNotificationBuilder()
                .AddArgument("action", "open")
                .AddArgument("tab", targetTab)
                .AddText(title)
                .AddText(message)
                .BuildNotification();

            AppNotificationManager.Default.Show(notification);
        }
        catch
        {
            // Ignore notification failures on unsupported shell configurations.
        }
    }

    public static void Unregister()
    {
        if (!_registered)
            return;

        try
        {
            var manager = AppNotificationManager.Default;
            manager.NotificationInvoked -= OnNotificationInvoked;
            manager.Unregister();
        }
        catch { }
        finally
        {
            _registered = false;
        }
    }

    private static void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        string? tab = null;
        try
        {
            if (args.Arguments != null && args.Arguments.TryGetValue("tab", out var parsedTab))
                tab = parsedTab;
        }
        catch { }

        var resolved = string.IsNullOrWhiteSpace(tab) ? AppConstants.ShortName : tab;
        Action<string?>? handler;
        lock (Gate)
        {
            handler = _onActivateTab;
            if (handler == null)
                _pendingActivationTab = resolved;
        }
        handler?.Invoke(resolved);
    }
}
