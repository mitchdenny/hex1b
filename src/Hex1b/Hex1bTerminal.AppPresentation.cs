namespace Hex1b;

public sealed partial class Hex1bTerminal
{
    private Task? _rawModeEntryTask;
    private readonly SemaphoreSlim _appPresentationLock = new(1, 1);
    private bool _appHostKeyboardPushed;
    private bool _appHostEnteredAlternateScreen;
    private int _presentedKeyboardQueryEpoch;
    // Query epoch of the oldest input still pending in the presentation parser.
    private int _pendingInputQueryEpoch;

    private Hmp1KeyboardPresentation? _hmp1KeyboardPresentation;
    private Exception? _hmp1KeyboardRestoreFailure;

    private bool UsesHmp1KeyboardPresentation =>
        _workload is IHmp1TerminalOutputSource &&
        _presentation is not null and not Hmp1PresentationAdapter and not ICellImpactAwarePresentationAdapter;

    private async ValueTask WriteHmp1PresentationAsync(ReadOnlyMemory<byte> data, bool stateSync, CancellationToken ct)
    {
        if (_rawModeEntryTask is not null)
            await _rawModeEntryTask.WaitAsync(ct);
        await _appPresentationLock.WaitAsync(ct);
        try
        {
            if (_disposed)
                return;
            _hmp1KeyboardPresentation ??= new Hmp1KeyboardPresentation(_presentation!.Capabilities.SupportsKittyKeyboard);
            await _hmp1KeyboardPresentation.WriteAsync(_presentation!, data, stateSync, ct);
        }
        finally
        {
            _appPresentationLock.Release();
        }
    }

    private async ValueTask CompleteHmp1KeyboardPresentationAsync()
    {
        await _appPresentationLock.WaitAsync();
        try
        {
            await PopHmp1KeyboardEntryAsync();
            if (Interlocked.Exchange(ref _hmp1KeyboardRestoreFailure, null) is { } earlier)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(earlier);
        }
        finally
        {
            _appPresentationLock.Release();
        }
    }

    private async ValueTask CompleteHmp1KeyboardPresentationOnDisconnectAsync()
    {
        try
        {
            await CompleteHmp1KeyboardPresentationAsync();
        }
        catch (IOException ex)
        {
            Interlocked.CompareExchange(ref _hmp1KeyboardRestoreFailure, ex, null);
        }
    }

    private async ValueTask PopHmp1KeyboardEntryAsync()
    {
        if (_hmp1KeyboardPresentation is null || _presentation is null)
            return;
        try
        {
            await _hmp1KeyboardPresentation.CompleteAsync(_presentation);
        }
        catch (Exception ex)
        {
            throw new IOException(
                "Failed to pop the HMP1 viewer's Kitty keyboard entry from the host; the host stack may retain it.", ex);
        }
    }

    private async ValueTask<Exception?> TryCompleteHmp1KeyboardPresentationAsync()
    {
        try
        {
            await CompleteHmp1KeyboardPresentationAsync();
            return null;
        }
        catch (IOException ex)
        {
            return ex;
        }
    }

    private async ValueTask WriteAppPresentationAsync(ReadOnlyMemory<byte> data, int queryEpoch, bool popsKeyboard, CancellationToken ct)
    {
        if (UsesHmp1KeyboardPresentation)
        {
            await WriteHmp1PresentationAsync(data, stateSync: false, ct);
            return;
        }
        if (_workload is not Hex1bAppWorkloadAdapter appAdapter)
        {
            await _presentation!.WriteOutputAsync(data, ct);
            return;
        }
        if (_rawModeEntryTask is not null)
            await _rawModeEntryTask.WaitAsync(ct);
        if (queryEpoch == 0 && !popsKeyboard)
        {
            await _presentation!.WriteOutputAsync(data, ct);
            return;
        }
        await _appPresentationLock.WaitAsync(ct);
        try
        {
            if (_disposed)
                return;
            if (popsKeyboard && data.Span.StartsWith("\x1b[<u"u8))
            {
                // Never retry an attempted pop: a partial write may already have applied it.
                if (!_appHostKeyboardPushed)
                    data = data[4..];
                _appHostKeyboardPushed = false;
            }
            await _presentation!.WriteOutputAsync(data, ct);
            if (popsKeyboard && data.Span.IndexOf("\x1b[?1049l"u8) >= 0)
                _appHostEnteredAlternateScreen = false;
            if (queryEpoch != 0)
            {
                // Record ownership only after the presentation accepted the push.
                _appHostKeyboardPushed = true;
                _appHostEnteredAlternateScreen = data.Span.IndexOf("\x1b[?1049h"u8) >= 0;
                // Only input read after the query was delivered may answer it. Input read
                // while the write was pending keeps the older stamp, so re-query: a genuine
                // reply that raced the write is not lost, while one read before delivery
                // cannot confirm. Without request IDs a late reply to an older query that
                // arrives after this point remains indistinguishable from a genuine one.
                lock (_presentationReadLock)
                {
                    _presentedKeyboardQueryEpoch = queryEpoch;
                    // A read begun before delivery can receive the first genuine reply,
                    // but a completed read must keep its stamp even if its await continuation
                    // has not run. GetResult consumes it under this same lock.
                    if (_presentationReadPending && !_presentationRead.IsCompleted)
                        _presentationReadQueryEpoch = queryEpoch;
                }
                await _presentation.WriteOutputAsync("\x1b[?u"u8.ToArray(), ct);
            }
        }
        catch
        {
            appAdapter.ClearKeyboardReporting(popsKeyboard ? false : null);
            throw;
        }
        finally
        {
            _appPresentationLock.Release();
        }
    }

    private async ValueTask CompleteAppKeyboardPresentationAsync()
    {
        if (_workload is not Hex1bAppWorkloadAdapter appAdapter)
            return;
        await _appPresentationLock.WaitAsync();
        try
        {
            if (!_appHostKeyboardPushed)
                return;
            // Attempt the pop once: a retry after a partial write could pop a host-owned entry.
            _appHostKeyboardPushed = false;
            try
            {
                await _presentation!.WriteOutputAsync("\x1b[<u"u8.ToArray());
            }
            finally
            {
                appAdapter.ClearKeyboardReporting(false);
            }
        }
        finally
        {
            _appPresentationLock.Release();
        }
    }
}
