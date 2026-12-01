using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Options;

namespace OllamaBridge;

/// <summary>
/// Byte stream to the OS console (COM1) with a receive buffer that callers scan for markers.
/// Not thread-safe: AsmLlmSession serializes all access.
/// </summary>
public sealed class SerialLink(IOptions<BridgeOptions> options, ILogger<SerialLink> logger) : IAsyncDisposable
{
    private const int ReceiveBufferBytes = 4096;
    private const string PipePrefix = "pipe:";
    private const string TcpPrefix = "tcp:";

    private readonly byte[] _rx = new byte[ReceiveBufferBytes];
    private readonly List<byte> _pending = [];
    private Stream? _stream;

    /// <summary>Received bytes not consumed yet.</summary>
    public Span<byte> Pending => CollectionsMarshal.AsSpan(_pending);

    /// <summary>Connects if needed; returns true when a new connection was opened.</summary>
    public async Task<bool> EnsureConnectedAsync(CancellationToken ct)
    {
        if (_stream is not null)
            return false;
        _pending.Clear();
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connect.CancelAfter(TimeSpan.FromSeconds(options.Value.ConnectTimeoutSeconds));
        _stream = await OpenAsync(options.Value.Transport, connect.Token);
        logger.LogInformation("Connected to asm-llm OS via {Transport}", options.Value.Transport);
        return true;
    }

    public async Task ResetAsync()
    {
        if (_stream is not null)
            await _stream.DisposeAsync();
        _stream = null;
        _pending.Clear();
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        var stream = _stream ?? throw new IOException("Serial link is not connected");
        await stream.WriteAsync(data, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Reads more bytes into <see cref="Pending"/>.</summary>
    public async Task FillAsync(CancellationToken ct)
    {
        var stream = _stream ?? throw new IOException("Serial link is not connected");
        var n = await stream.ReadAsync(_rx, ct);
        if (n == 0)
            throw new IOException("Serial link closed by the VM");
        _pending.AddRange(_rx.AsSpan(0, n));
    }

    public void Consume(int count) => _pending.RemoveRange(0, count);

    /// <summary>Consumes input up to and including <paramref name="marker"/>; returns the bytes before it.</summary>
    public async Task<byte[]> ReadUntilAsync(ReadOnlyMemory<byte> marker, CancellationToken ct)
    {
        while (true)
        {
            var i = Pending.IndexOf(marker.Span);
            if (i >= 0)
            {
                var before = Pending[..i].ToArray();
                Consume(i + marker.Length);
                return before;
            }
            await FillAsync(ct);
        }
    }

    public ValueTask DisposeAsync() => new(ResetAsync());

    private static async Task<Stream> OpenAsync(string transport, CancellationToken ct)
    {
        if (transport.StartsWith(PipePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var pipe = new NamedPipeClientStream(".", transport[PipePrefix.Length..], PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(ct);
            return pipe;
        }
        if (transport.StartsWith(TcpPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var hostPort = transport[TcpPrefix.Length..];
            var colon = hostPort.LastIndexOf(':');
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(hostPort[..colon], int.Parse(hostPort[(colon + 1)..]), ct);
            return new NetworkStream(tcp.Client, ownsSocket: true);
        }
        throw new InvalidOperationException($"Unknown Bridge:Transport '{transport}' (use pipe:NAME or tcp:HOST:PORT)");
    }
}
