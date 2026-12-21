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
    private Hmp1WorkloadAdapter? _hmp1KeyboardSource;
    private Exception? _hmp1KeyboardRestoreFailure;
    private bool _hmp1KeyboardPresentationClosed;

    private bool UsesHmp1KeyboardPresentation =>
        _workload is IHmp1TerminalOutputSource && Hmp1WorkloadAdapter.IsBytePresentation(_presentation);

    private async ValueTask WriteHmp1PresentationAsync(
        ReadOnlyMemory<byte> data, bool stateSync, Hmp1WorkloadAdapter? source, bool hasLocalReset, CancellationToken ct)
    {
        if (_rawModeEntryTask is not null)
            await _rawModeEntryTask.WaitAsync(ct);
        await _appPresentationLock.WaitAsync(ct);
        try
        {
            if (_disposed || _hmp1KeyboardPresentationClosed)
                return;
            if (_hmp1KeyboardSource is not null && !ReferenceEquals(_hmp1KeyboardSource, source))
                await TryPopHmp1KeyboardEntryOnDisconnectAsync();
            if (source?.KittyKeyboardNegotiated != true)
            {
                if (hasLocalReset && _presentation!.Capabilities.SupportsKittyKeyboard && data.Span.StartsWith("\u001bc"u8))
                {
                    // This RIS belongs to the local workload switch, not the legacy wire.
                    var reset = System.Text.Encoding.ASCII.GetBytes(Hmp1KeyboardPresentation.FullResetReplacement);
                    var output = new byte[reset.Length + data.Length - 2];
                    reset.CopyTo(output, 0);
                    data.Span[2..].CopyTo(output.AsSpan(reset.Length));
                    data = output;
                }
                await _presentation!.WriteOutputAsync(data, ct);
                return;
            }
            _hmp1KeyboardPresentation ??= new Hmp1KeyboardPresentation(_presentation!.Capabilities.SupportsKittyKeyboard);
            _hmp1KeyboardSource = source;
            await _hmp1KeyboardPresentation.WriteAsync(_presentation!, data, stateSync, ct);
        }
        finally
        {
            _appPresentationLock.Release();
        }
    }

    private async ValueTask CompleteHmp1KeyboardPresentationAsync()
    {
        if (!UsesHmp1KeyboardPresentation)
            return;
        await _appPresentationLock.WaitAsync();
        try
        {
            _hmp1KeyboardPresentationClosed = true;
            await TryPopHmp1KeyboardEntryOnDisconnectAsync();
            var earlier = _hmp1KeyboardRestoreFailure;
            _hmp1KeyboardRestoreFailure = null;
            if (earlier is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(earlier);
        }
        finally
        {
            _appPresentationLock.Release();
        }
    }

    private async ValueTask CompleteHmp1KeyboardPresentationOnDisconnectAsync()
    {
        await _appPresentationLock.WaitAsync();
        try
        {
            await TryPopHmp1KeyboardEntryOnDisconnectAsync();
        }
        finally
        {
            _appPresentationLock.Release();
        }
    }

    // Called with the presentation lock; a failed write isn't safe to retry.
    private async ValueTask TryPopHmp1KeyboardEntryOnDisconnectAsync()
    {
        _hmp1KeyboardSource = null;
        if (_hmp1KeyboardPresentation is null || _presentation is null)
            return;
        try
        {
            await _hmp1KeyboardPresentation.CompleteAsync(_presentation);
        }
        catch (Exception ex)
        {
            _hmp1KeyboardRestoreFailure ??= new IOException(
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

    private async ValueTask WriteAppPresentationAsync(
        ReadOnlyMemory<byte> data, int queryEpoch, bool popsKeyboard, Hmp1WorkloadAdapter? remoteSource,
        bool hasLocalReset, CancellationToken ct)
    {
        if (UsesHmp1KeyboardPresentation)
        {
            await WriteHmp1PresentationAsync(data, stateSync: false, remoteSource, hasLocalReset, ct);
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
