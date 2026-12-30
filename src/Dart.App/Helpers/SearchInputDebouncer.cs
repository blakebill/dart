using Dart.Core.Runtime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace Dart.App.Helpers;

public sealed class SearchInputDebouncer {
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(SearchDebounceGate.DefaultDelayMs);
    private readonly DispatcherQueueTimer _timer;
    private readonly SearchDebounceGate _gate;

    public SearchInputDebouncer(DispatcherQueue dispatcherQueue, Action callback, TimeSpan? interval = null) {
        ArgumentNullException.ThrowIfNull(dispatcherQueue);
        ArgumentNullException.ThrowIfNull(callback);
        _timer = dispatcherQueue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Interval = interval is { } iv && iv > TimeSpan.Zero ? iv : DefaultInterval;
        _gate = new SearchDebounceGate(callback, _timer.Start, _timer.Stop);
        _timer.Tick += (_, _) => _gate.OnTimerTick();
    }

    public bool IsPending => _gate.IsPending;
    public void Schedule() => _gate.Schedule();
    public void FlushNow() => _gate.FlushNow();
    public void Cancel() => _gate.Cancel();

    public void HandleTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && !string.IsNullOrWhiteSpace(sender.Text))
            Schedule();
        else
            FlushNow();
    }
}
