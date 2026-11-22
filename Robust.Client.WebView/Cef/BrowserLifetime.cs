using System;
using System.Threading;

namespace Robust.Client.WebView.Cef;

/// <summary>Keep native callbacks alive until CEF finishes closing; release outside its callback stack.</summary>
internal sealed class BrowserLifetime(Action requestClose, Action release)
{
    private bool _closeRequested;
    private volatile bool _closed;
    private Action? _release = release;

    public void RequestClose()
    {
        if (_closeRequested || _closed)
            return;

        _closeRequested = true;
        requestClose();
    }

    public void OnBeforeClose() => _closed = true;

    // Called by the manager on the game thread, after DoMessageLoopWork returns.
    public bool ReleaseIfClosed()
    {
        if (!_closed)
            return false;

        Interlocked.Exchange(ref _release, null)?.Invoke();
        return true;
    }
}
