using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading.Channels;

namespace NostromoInfoPanel;

/// <summary>Discord answered a request with an error.</summary>
internal sealed class DiscordException(string message) : Exception(message);

/// <summary>One connection to the Discord app on this PC, over its local pipe. Requests can be made from any thread.</summary>
internal sealed class DiscordConnection : IAsyncDisposable
{
    private enum Op { Handshake, Frame, Close, Ping, Pong }

    private const int MaxFrame = 16 * 1024 * 1024;
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(15);

    // CurrentUserOnly refuses a pipe that another Windows user created under Discord's name.
    private readonly NamedPipeClientStream _pipe = new(".", "discord-ipc-0", PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    private readonly SemaphoreSlim _sending = new(1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _replies = new();
    private readonly Channel<JsonElement> _events = Channel.CreateUnbounded<JsonElement>();
    private readonly CancellationTokenSource _closing = new();
    private Task _receiving = Task.CompletedTask;

    /// <summary>Connects. Throws TimeoutException if Discord isn't running.</summary>
    public async Task Open(string clientId, CancellationToken cancel)
    {
        await _pipe.ConnectAsync(0, cancel);
        _receiving = Task.Run(ReceiveAll, CancellationToken.None);
        await Send(Op.Handshake, new { v = 1, client_id = clientId }, cancel);
        await Answered(NextEvent(cancel), ReplyTimeout, cancel); // READY
    }

    /// <summary>Sends a request and returns the data of its reply.</summary>
    public async Task<JsonElement> Request(string cmd, object args, CancellationToken cancel, string? evt = null, bool waitForUser = false)
    {
        var nonce = Guid.NewGuid().ToString();
        var reply = _replies[nonce] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (_receiving.IsCompleted) throw new IOException("Discord closed");
            await Send(Op.Frame, new { cmd, args, evt, nonce }, cancel);
            var message = await Answered(reply.Task, waitForUser ? Timeout.InfiniteTimeSpan : ReplyTimeout, cancel);
            var data = message.GetProperty("data");
            return Text(message, "evt") == "ERROR" ? throw new DiscordException(Text(data, "message") ?? "unknown error") : data;
        }
        finally { _replies.TryRemove(nonce, out _); }
    }

    public async Task<JsonElement> NextEvent(CancellationToken cancel)
    {
        try { return await _events.Reader.ReadAsync(cancel); }
        catch (ChannelClosedException e) { throw e.InnerException ?? new IOException("Discord closed"); }
    }

    /// <summary>Returns an event that has already arrived, if there is one.</summary>
    public bool TryNextEvent(out JsonElement message) => _events.Reader.TryRead(out message);

    public static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static async Task<JsonElement> Answered(Task<JsonElement> reply, TimeSpan timeout, CancellationToken cancel)
    {
        try { return await reply.WaitAsync(timeout, cancel); }
        catch (TimeoutException) { throw new IOException("Discord didn't answer"); }
    }

    // Every message is a type and a length (32-bit little-endian), then JSON.
    private async Task Send(Op op, object message, CancellationToken cancel)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message);
        var frame = new byte[8 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, (int)op);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), json.Length);
        json.CopyTo(frame, 8);
        await _sending.WaitAsync(cancel);
        try { await _pipe.WriteAsync(frame, _closing.Token); }
        finally { _sending.Release(); }
    }

    // Sorts incoming messages into replies and events until the connection ends, then fails whatever is still waiting.
    private async Task ReceiveAll()
    {
        Exception ended;
        try
        {
            while (true)
            {
                var message = await Receive();
                if (Text(message, "nonce") is { } nonce && _replies.TryGetValue(nonce, out var reply)) reply.TrySetResult(message);
                else if (Text(message, "cmd") == "DISPATCH") _events.Writer.TryWrite(message);
            }
        }
        catch (EndOfStreamException) { ended = new IOException("Discord closed"); }
        catch (Exception e) { ended = e; }
        _events.Writer.TryComplete(ended);
        foreach (var reply in _replies.Values) reply.TrySetException(ended);
    }

    private async Task<JsonElement> Receive()
    {
        var header = new byte[8];
        while (true)
        {
            await _pipe.ReadExactlyAsync(header, _closing.Token);
            var op = (Op)BinaryPrimitives.ReadInt32LittleEndian(header);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (length is < 0 or > MaxFrame) throw new IOException("Unexpected data from Discord");
            var body = new byte[length];
            await _pipe.ReadExactlyAsync(body, _closing.Token);

            var message = JsonSerializer.Deserialize<JsonElement>(body);
            if (op == Op.Close) throw new DiscordException(Text(message, "message") ?? "connection closed");
            if (op == Op.Ping) await Send(Op.Pong, message, _closing.Token);
            if (op == Op.Frame) return message;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        await _receiving;
        await _pipe.DisposeAsync();
    }
}
