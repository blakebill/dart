namespace Dart.Core.SystemIntegration;

public enum ProxyEnvShell {
    PowerShell,
    Cmd,
    Bash
}

public static class TrayMenuFormatting {
    public const int DefaultMixedPort = 7890;
    public const int MaxTrayNodes = 25;

    public static int NormalizePort(int port) => port is > 0 and <= 65535 ? port : DefaultMixedPort;

    public static string FormatProxyEnvCommand(ProxyEnvShell shell, int port) {
        var p = NormalizePort(port);
        return shell switch {
            ProxyEnvShell.PowerShell =>
                $"$env:HTTP_PROXY=\"http://127.0.0.1:{p}\"; $env:HTTPS_PROXY=\"http://127.0.0.1:{p}\"; $env:ALL_PROXY=\"socks5://127.0.0.1:{p}\"",
            ProxyEnvShell.Cmd =>
                $"set HTTP_PROXY=http://127.0.0.1:{p} && set HTTPS_PROXY=http://127.0.0.1:{p} && set ALL_PROXY=socks5://127.0.0.1:{p}",
            ProxyEnvShell.Bash =>
                $"export http_proxy=http://127.0.0.1:{p} https_proxy=http://127.0.0.1:{p} all_proxy=socks5://127.0.0.1:{p}",
            _ => throw new ArgumentOutOfRangeException(nameof(shell), shell, null)
        };
    }

    public static string EscapeMenuText(string? text) =>
        string.IsNullOrEmpty(text) ? "" : text.Replace("&", "&&", StringComparison.Ordinal);

    public static string FormatNodeMenuLabel(string? name, int? delayMs) {
        var escaped = EscapeMenuText(name);
        return delayMs is > 0 ? $"{escaped} ({delayMs.Value} ms)" : escaped;
    }

    public static string FormatMoreNodesLabel(string baseText, int overflowCount) {
        var escaped = EscapeMenuText(baseText);
        return overflowCount > 0 ? $"{escaped} (+{overflowCount})" : escaped;
    }

    public static (IReadOnlyList<T> Visible, int OverflowCount) PlanCappedItems<T>(
        IReadOnlyList<T> items, int maxItems = MaxTrayNodes, Func<T, bool>? isSelected = null) {
        if (items.Count == 0) return ([], 0);
        if (maxItems <= 0) return ([], items.Count);
        if (items.Count <= maxItems) return (items, 0);

        var visible = new List<T>(maxItems);
        var selectedIndex = -1;
        if (isSelected != null) {
            for (var i = 0; i < items.Count; i++) {
                if (isSelected(items[i])) {
                    selectedIndex = i;
                    break;
                }
            }
        }

        if (selectedIndex >= maxItems) {
            for (var i = 0; i < maxItems - 1; i++) visible.Add(items[i]);
            visible.Add(items[selectedIndex]);
        } else {
            for (var i = 0; i < maxItems; i++) visible.Add(items[i]);
        }

        return (visible, items.Count - maxItems);
    }
}

public sealed class TrayContextMenuSession {
    private int _active;

    public bool IsActive => Volatile.Read(ref _active) != 0;

    public bool TryBegin<TSnapshot>(
        Func<TSnapshot> prepareInBackground,
        Func<Action, bool> tryEnqueueUi,
        Action<TSnapshot> showOnUi,
        Action<Exception>? onError = null) {
        ArgumentNullException.ThrowIfNull(prepareInBackground);
        ArgumentNullException.ThrowIfNull(tryEnqueueUi);
        ArgumentNullException.ThrowIfNull(showOnUi);
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            return false;

        try {
            _ = Task.Run(() => {
                var handedOffToUi = false;
                try {
                    var snapshot = prepareInBackground();
                    handedOffToUi = tryEnqueueUi(() => {
                        try {
                            showOnUi(snapshot);
                        } catch (Exception ex) {
                            onError?.Invoke(ex);
                        } finally {
                            Volatile.Write(ref _active, 0);
                        }
                    });
                } catch (Exception ex) {
                    onError?.Invoke(ex);
                } finally {
                    if (!handedOffToUi)
                        Volatile.Write(ref _active, 0);
                }
            });
            return true;
        } catch (Exception ex) {
            Volatile.Write(ref _active, 0);
            onError?.Invoke(ex);
            return false;
        }
    }
}
