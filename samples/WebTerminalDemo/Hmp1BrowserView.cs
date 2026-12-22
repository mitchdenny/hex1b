using Hex1b;

namespace WebTerminalDemo;

internal sealed class Hmp1BrowserView : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop;
    private readonly Stream _serverStream;
    private readonly Stream _clientStream;
    private Hmp1ClientHandle? _peer;
    private Hex1bTerminal? _replica;
    private Task<int>? _completion;
    private int _disposed;

    private Hmp1BrowserView(CancellationToken ct)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        (_serverStream, _clientStream) = DuplexPipeStream.CreatePair();
    }

    internal Hwt1PresentationAdapter Presentation { get; } = new();

    internal static async Task<Hmp1BrowserView> CreateAsync(
        Hmp1PresentationAdapter producer, string? name, CancellationToken ct)
    {
        var view = new Hmp1BrowserView(ct);
        if (producer.ReflowEnabled)
            view.Presentation.WithReflow(producer);
        var connected = false;
        try
        {
            // The builder client offers Kitty keyboard presentation for HWT1 views, so remote
            // keyboard stacks reach the browser and its key events reach the producer encoded.
            var viewerConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view._replica = Hex1bTerminal.CreateBuilder()
                .WithHmp1Stream(view._clientStream, options =>
                {
                    options.DisplayName = name;
                    options.DefaultRole = Hmp1Role.Secondary;
                    options.OnConnected = (_, _) =>
                    {
                        viewerConnected.TrySetResult();
                        return Task.CompletedTask;
                    };
                })
                .WithPresentation(view.Presentation)
                .WithScrollback(1000)
                .Build();
            var running = view._replica.RunAsync(view._stop.Token);
            view._completion = running;

            // Both halves use real HMP1 frames and bounded pipes. Browser commands such as
            // requestPrimary need a connected viewer, so wait for both handshakes. If the
            // viewer ends first, cancel the producer handshake and surface the viewer's failure.
            var accepting = view.AcceptAsync(producer);
            var handshakes = Task.WhenAll(accepting, viewerConnected.Task);
            if (await Task.WhenAny(handshakes, running) != handshakes)
            {
                await view._stop.CancelAsync();
                view._completion = null;
                try { await accepting; }
                catch (OperationCanceledException) { }
                await running;
                ct.ThrowIfCancellationRequested();
                throw new IOException("The HMP1 viewer ended during its handshake.");
            }
            view._peer = await accepting;
            connected = true;
            return view;
        }
        finally
        {
            if (!connected)
                await view.DisposeAsync();
        }
    }

    private async Task<Hmp1ClientHandle> AcceptAsync(Hmp1PresentationAdapter producer)
    {
        try
        {
            return await producer.AddClient(_serverStream, _stop.Token);
        }
        catch
        {
            // Stop the viewer, which would otherwise wait for a Hello that never arrives.
            await _stop.CancelAsync();
            throw;
        }
    }

    internal async Task DrainAsync(CancellationToken ct)
    {
        await _completion!.WaitAsync(ct);
        await Presentation.DrainAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        using var stop = _stop;
        await using var serverStream = _serverStream;
        await using var clientStream = _clientStream;
        await using var presentation = Presentation;
        await using var peer = _peer;
        await using var replica = _replica;
        await stop.CancelAsync();
        if (_completion is not null)
        {
            try { await _completion; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
