namespace UnifiMcp;

/// <summary>
/// Keeps a held MCP response alive (<see cref="McpHost.KeepAlive"/>): a POST stream and a session's GET stream. The MCP SDK
/// (2.4.0) writes nothing on a tools/call stream while it waits for the client's answer to an <c>elicitation/create</c>,
/// and nothing on a GET stream until it has a message for it, so a proxy with an idle cut (Cloudflare's ~100 s) drops a
/// quiet stream. This wraps the response body and, once the response has started and nothing has been written for
/// <c>interval</c>, writes an SSE comment line, which every SSE parser ignores.
/// </summary>
/// <remarks>
/// The SDK writes each SSE event with one <see cref="Stream.WriteAsync(ReadOnlyMemory{byte}, CancellationToken)"/> and a
/// flush (SseEventWriter), so serialising writes here puts a comment only between events, never inside one. Nothing is
/// written before the response has started: on 2026-07-28 requests the SDK holds the status line back until the first
/// message, and an early write would commit it. The GET stream matters as much as the form's: the SDK lets a session open
/// its GET stream once and answers every later GET with 400 ("does not support multiple GET requests"), so with this SDK
/// a lost GET stream means the client must start a new session.
/// </remarks>
internal sealed class SseKeepAliveStream : Stream
{
    internal static readonly ReadOnlyMemory<byte> Comment = ": keep-alive\n\n"u8.ToArray();

    private readonly Stream _inner;
    private readonly HttpResponse _response;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private long _lastWrite;

    public SseKeepAliveStream(Stream inner, HttpResponse response, TimeSpan interval, TimeProvider time)
    {
        _inner = inner;
        _response = response;
        _interval = interval;
        _time = time;
        _lastWrite = time.GetTimestamp();
        _loop = LoopAsync();
    }

    private async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(_interval / 2, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                if (!_response.HasStarted || !IsEventStream() || _time.GetElapsedTime(Interlocked.Read(ref _lastWrite)) < _interval) continue;
                await _lock.WaitAsync(_stop.Token);
                try
                {
                    await _inner.WriteAsync(Comment, _stop.Token);
                    await _inner.FlushAsync(_stop.Token);
                    Interlocked.Exchange(ref _lastWrite, _time.GetTimestamp());
                }
                finally { _lock.Release(); }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { } // the client went away; the request ends on its own
        catch (ObjectDisposedException) { }
    }

    private bool IsEventStream() => _response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true;

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            await _inner.WriteAsync(buffer, cancellationToken);
            Interlocked.Exchange(ref _lastWrite, _time.GetTimestamp());
        }
        finally { _lock.Release(); }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try { await _inner.FlushAsync(cancellationToken); }
        finally { _lock.Release(); }
    }

    public override async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
        await base.DisposeAsync();
    }

    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
    public override void Flush() => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <summary>
    /// Wraps every POST and GET to the MCP endpoint, on every spelling routing accepts (<see cref="SessionBinding.IsMcp"/>);
    /// the wrapper only ever writes on a started text/event-stream response.
    /// </summary>
    public static void Use(WebApplication app, TimeSpan interval) => app.Use(async (ctx, next) =>
    {
        if (!(HttpMethods.IsPost(ctx.Request.Method) || HttpMethods.IsGet(ctx.Request.Method)) || !SessionBinding.IsMcp(ctx.Request.Path))
        {
            await next();
            return;
        }
        var original = ctx.Response.Body;
        // The wall clock, never the host's TimeProvider: a proxy's idle cut runs on real time, and tests fake the host's.
        await using var keepAlive = new SseKeepAliveStream(original, ctx.Response, interval, TimeProvider.System);
        ctx.Response.Body = keepAlive;
        try { await next(); }
        finally { ctx.Response.Body = original; }
    });
}
