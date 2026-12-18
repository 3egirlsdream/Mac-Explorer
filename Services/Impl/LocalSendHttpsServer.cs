using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace MacExplorer.Services.Impl;

internal sealed class LocalSendBadHttpRequestException(string message, int statusCode = 400, Exception? inner = null)
    : IOException(message, inner)
{
    public int StatusCode { get; } = statusCode;
}

internal readonly record struct LocalSendHttpResult(int StatusCode, byte[]? Body = null, string? ContentType = null)
{
    public static LocalSendHttpResult Ok() => new(200);
    public static LocalSendHttpResult NoContent() => new(204);
    public static LocalSendHttpResult BadRequest() => new(400);
    public static LocalSendHttpResult Status(int statusCode) => new(statusCode);
    public static LocalSendHttpResult Json<T>(T value, JsonTypeInfo<T> typeInfo)
        => new(200, JsonSerializer.SerializeToUtf8Bytes(value, typeInfo), "application/json; charset=utf-8");
}

internal sealed class LocalSendHttpContext
{
    private readonly Action<long?> _setBodyLimit;
    private readonly Action _beginDisconnectWatch;

    internal LocalSendHttpContext(
        string method,
        string path,
        IReadOnlyDictionary<string, string> query,
        long? contentLength,
        Stream body,
        IPAddress? remoteIpAddress,
        CancellationToken requestAborted,
        Action<long?> setBodyLimit,
        Action beginDisconnectWatch)
    {
        Method = method;
        Path = path;
        Query = query;
        ContentLength = contentLength;
        Body = body;
        RemoteIpAddress = remoteIpAddress;
        RequestAborted = requestAborted;
        _setBodyLimit = setBodyLimit;
        _beginDisconnectWatch = beginDisconnectWatch;
    }

    public string Method { get; }
    public string Path { get; }
    public IReadOnlyDictionary<string, string> Query { get; }
    public long? ContentLength { get; }
    public Stream Body { get; }
    public IPAddress? RemoteIpAddress { get; }
    public CancellationToken RequestAborted { get; }

    public string GetQuery(string key) => Query.TryGetValue(key, out var value) ? value : string.Empty;

    public void SetMaxRequestBodySize(long? maxBytes) => _setBodyLimit(maxBytes);

    public async Task<T?> ReadJsonAsync<T>(JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        var result = await JsonSerializer.DeserializeAsync(Body, typeInfo, cancellationToken).ConfigureAwait(false);
        _beginDisconnectWatch();
        return result;
    }
}

/// <summary>
/// Minimal, AOT-friendly HTTPS/1.1 server for LocalSend receiving. Replaces ASP.NET Core / Kestrel
/// so the host binary does not depend on Microsoft.AspNetCore.App.
/// </summary>
internal sealed class LocalSendHttpsServer : IAsyncDisposable
{
    private const int MaxHeaderBytes = 32 * 1024;
    private const int MaxHeaderLines = 128;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HeaderReadTimeout = TimeSpan.FromSeconds(15);
    private static readonly byte[] Continue100Bytes = "HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener;
    private readonly X509Certificate2 _certificate;
    private readonly Func<LocalSendHttpContext, Task<LocalSendHttpResult>> _handler;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ConcurrentDictionary<int, TcpClient> _activeClients = new();
    private readonly ConcurrentDictionary<int, Task> _activeTasks = new();
    private int _nextClientId;
    private Task? _acceptLoop;
    private bool _disposed;

    public int Port { get; private set; }

    public LocalSendHttpsServer(
        int port,
        X509Certificate2 certificate,
        Func<LocalSendHttpContext, Task<LocalSendHttpResult>> handler)
    {
        _certificate = certificate;
        _handler = handler;
        _listener = TcpListener.Create(port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
    }

    public void Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public async Task StopAsync(CancellationToken timeoutToken)
    {
        try { _shutdown.Cancel(); }
        catch (ObjectDisposedException) { }

        try { _listener.Stop(); }
        catch { }

        var tasks = _activeTasks.Values.ToList();
        if (_acceptLoop != null) tasks.Add(_acceptLoop);
        if (tasks.Count > 0)
        {
            try { await Task.WhenAll(tasks).WaitAsync(timeoutToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { }
        }

        foreach (var (_, client) in _activeClients)
        {
            try { client.Close(); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await StopAsync(cts.Token).ConfigureAwait(false);
        _shutdown.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) when (_shutdown.IsCancellationRequested) { break; }
            catch { continue; }

            var id = Interlocked.Increment(ref _nextClientId);
            _activeClients[id] = client;
            var task = HandleConnectionAsync(id, client);
            _activeTasks[id] = task;
            _ = task.ContinueWith(_t =>
            {
                _activeTasks.TryRemove(id, out _);
                _activeClients.TryRemove(id, out _);
            }, TaskScheduler.Default);
        }
    }

    private async Task HandleConnectionAsync(int id, TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            using var network = client.GetStream();
            using var ssl = new SslStream(network, leaveInnerStreamOpen: false);

            try
            {
                using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                handshakeCts.CancelAfter(HandshakeTimeout);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = _certificate,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, handshakeCts.Token).ConfigureAwait(false);
            }
            catch
            {
                return;
            }

            using var requestAborted = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            var reader = new BufferedSocketStream(ssl);
            Task? disconnectWatch = null;

            LocalSendHttpResult result;
            try
            {
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted.Token);
                headerCts.CancelAfter(HeaderReadTimeout);

                var headerBytes = await reader.ReadHeadersAsync(MaxHeaderBytes, headerCts.Token).ConfigureAwait(false);
                if (headerBytes == null)
                    return;

                var parsed = ParseRequestHeaders(headerBytes);
                long? maxBodySize = 30L * 1024 * 1024;
                var expectContinue = parsed.ExpectContinue;

                async ValueTask SendContinueIfNeededAsync(CancellationToken ct)
                {
                    if (!expectContinue) return;
                    expectContinue = false;
                    await ssl.WriteAsync(Continue100Bytes, ct).ConfigureAwait(false);
                    await ssl.FlushAsync(ct).ConfigureAwait(false);
                }

                Stream bodyStream = parsed.IsChunked
                    ? new ChunkedRequestStream(reader, () => maxBodySize, SendContinueIfNeededAsync, requestAborted)
                    : parsed.ContentLength is > 0
                        ? new FixedLengthRequestStream(reader, parsed.ContentLength.Value, () => maxBodySize, SendContinueIfNeededAsync, requestAborted)
                        : Stream.Null;

                void BeginDisconnectWatch()
                {
                    if (disconnectWatch != null || requestAborted.IsCancellationRequested)
                        return;
                    // Responses always send Connection: close, so once the request body is consumed,
                    // any further EOF/close_notify or socket error indicates the sender aborted.
                    disconnectWatch = Task.Run(async () =>
                    {
                        var probe = new byte[1];
                        try
                        {
                            var read = await ssl.ReadAsync(probe, requestAborted.Token).ConfigureAwait(false);
                            if (read == 0)
                                requestAborted.Cancel();
                        }
                        catch
                        {
                            try { requestAborted.Cancel(); } catch (ObjectDisposedException) { }
                        }
                    });
                }

                var context = new LocalSendHttpContext(
                    parsed.Method,
                    parsed.Path,
                    parsed.Query,
                    parsed.ContentLength,
                    bodyStream,
                    remoteIp,
                    requestAborted.Token,
                    limit =>
                    {
                        maxBodySize = limit;
                        if (limit.HasValue && parsed.ContentLength.HasValue && parsed.ContentLength.Value > limit.Value)
                            throw new LocalSendBadHttpRequestException("Request body too large.", 413);
                    },
                    BeginDisconnectWatch);

                result = await _handler(context).ConfigureAwait(false);
            }
            catch (LocalSendBadHttpRequestException ex)
            {
                result = LocalSendHttpResult.Status(ex.StatusCode);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                result = LocalSendHttpResult.Status(500);
            }

            if (requestAborted.IsCancellationRequested)
                return;

            try
            {
                await WriteResponseAsync(ssl, result, _shutdown.Token).ConfigureAwait(false);
            }
            catch { }

            try { requestAborted.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private readonly record struct ParsedHeaders(
        string Method,
        string Path,
        Dictionary<string, string> Query,
        long? ContentLength,
        bool IsChunked,
        bool ExpectContinue);

    private static ParsedHeaders ParseRequestHeaders(byte[] headerBytes)
    {
        var text = Encoding.Latin1.GetString(headerBytes);
        var lines = text.Split("\r\n");
        if (lines.Length == 0 || lines.Length > MaxHeaderLines)
            throw new LocalSendBadHttpRequestException("Invalid HTTP request.");

        var requestParts = lines[0].Split(' ');
        if (requestParts.Length != 3 || !requestParts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new LocalSendBadHttpRequestException("Invalid HTTP request line.");

        var method = requestParts[0].ToUpperInvariant();
        var rawTarget = requestParts[1];
        if (string.IsNullOrEmpty(rawTarget) || rawTarget[0] != '/')
            throw new LocalSendBadHttpRequestException("Invalid request target.");

        string path;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var qIndex = rawTarget.IndexOf('?');
        if (qIndex >= 0)
        {
            path = rawTarget[..qIndex];
            ParseQueryString(rawTarget[(qIndex + 1)..], query);
        }
        else
        {
            path = rawTarget;
        }

        long? contentLength = null;
        var isChunked = false;
        var expectContinue = false;

        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
                throw new LocalSendBadHttpRequestException("Malformed header.");

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLength)
                    || (contentLength.HasValue && contentLength.Value != parsedLength))
                    throw new LocalSendBadHttpRequestException("Invalid Content-Length.");
                contentLength = parsedLength;
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    isChunked = true;
                else
                    throw new LocalSendBadHttpRequestException("Unsupported Transfer-Encoding.", 501);
            }
            else if (name.Equals("Expect", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains("100-continue", StringComparison.OrdinalIgnoreCase))
                    expectContinue = true;
            }
        }

        if (isChunked)
            contentLength = null;

        return new ParsedHeaders(method, path, query, contentLength, isChunked, expectContinue);
    }

    private static void ParseQueryString(string queryText, Dictionary<string, string> target)
    {
        if (string.IsNullOrEmpty(queryText)) return;
        foreach (var pair in queryText.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var rawKey = eq >= 0 ? pair[..eq] : pair;
            var rawVal = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
            var key = DecodeQueryComponent(rawKey);
            var val = DecodeQueryComponent(rawVal);
            target[key] = val;
        }
    }

    private static string DecodeQueryComponent(string value)
    {
        try { return Uri.UnescapeDataString(value.Replace('+', ' ')); }
        catch (UriFormatException) { throw new LocalSendBadHttpRequestException("Invalid query encoding."); }
    }

    private static async Task WriteResponseAsync(Stream stream, LocalSendHttpResult result, CancellationToken ct)
    {
        var body = result.Body ?? Array.Empty<byte>();
        var sb = new StringBuilder(160);
        sb.Append("HTTP/1.1 ").Append(result.StatusCode).Append(' ').Append(ReasonPhrase(result.StatusCode)).Append("\r\n");
        if (!string.IsNullOrEmpty(result.ContentType))
            sb.Append("Content-Type: ").Append(result.ContentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ReasonPhrase(int statusCode) => statusCode switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        409 => "Conflict",
        412 => "Precondition Failed",
        413 => "Payload Too Large",
        422 => "Unprocessable Entity",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        503 => "Service Unavailable",
        _ => "Status"
    };

    private sealed class BufferedSocketStream(Stream inner)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _offset;
        private int _count;

        public async Task<byte[]?> ReadHeadersAsync(int maxBytes, CancellationToken ct)
        {
            using var ms = new MemoryStream(512);
            while (true)
            {
                if (_count == 0)
                {
                    _offset = 0;
                    _count = await inner.ReadAsync(_buffer, ct).ConfigureAwait(false);
                    if (_count == 0)
                        return ms.Length == 0 ? null : throw new LocalSendBadHttpRequestException("Unexpected EOF in headers.");
                }

                var span = _buffer.AsSpan(_offset, _count);
                var prevLen = (int)ms.Length;
                ms.Write(span);
                var all = ms.GetBuffer().AsSpan(0, (int)ms.Length);
                var searchStart = Math.Max(0, prevLen - 3);
                var relEnd = all[searchStart..].IndexOf("\r\n\r\n"u8);
                if (relEnd >= 0)
                {
                    var headerEnd = searchStart + relEnd;
                    if (headerEnd > maxBytes)
                        throw new LocalSendBadHttpRequestException("Headers too large.", 431);
                    var consumedFromChunk = (headerEnd + 4) - prevLen;
                    _offset += consumedFromChunk;
                    _count -= consumedFromChunk;
                    return all[..headerEnd].ToArray();
                }

                _offset = 0;
                _count = 0;
                if (ms.Length > maxBytes)
                    throw new LocalSendBadHttpRequestException("Headers too large.", 431);
            }
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct)
        {
            if (_count > 0)
            {
                var toCopy = Math.Min(_count, destination.Length);
                _buffer.AsSpan(_offset, toCopy).CopyTo(destination.Span);
                _offset += toCopy;
                _count -= toCopy;
                return toCopy;
            }

            return await inner.ReadAsync(destination, ct).ConfigureAwait(false);
        }

        public async ValueTask<string> ReadLineAsync(int maxLength, CancellationToken ct)
        {
            var bytes = new List<byte>(32);
            var one = new byte[1];
            while (true)
            {
                if (bytes.Count > maxLength)
                    throw new LocalSendBadHttpRequestException("Line too long.");
                var read = await ReadAsync(one, ct).ConfigureAwait(false);
                if (read == 0)
                    throw new LocalSendBadHttpRequestException("Unexpected EOF.");
                var b = one[0];
                if (b == '\n')
                {
                    if (bytes.Count > 0 && bytes[^1] == '\r')
                        bytes.RemoveAt(bytes.Count - 1);
                    return Encoding.ASCII.GetString(bytes.ToArray());
                }
                bytes.Add(b);
            }
        }
    }

    private sealed class FixedLengthRequestStream(
        BufferedSocketStream source,
        long contentLength,
        Func<long?> getLimit,
        Func<CancellationToken, ValueTask> sendContinue,
        CancellationTokenSource aborted) : Stream
    {
        private long _readTotal;
        private bool _started;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => contentLength;
        public override long Position { get => _readTotal; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                var limit = getLimit();
                if (limit.HasValue && contentLength > limit.Value)
                    throw new LocalSendBadHttpRequestException("Request body too large.", 413);
                await sendContinue(cancellationToken).ConfigureAwait(false);
            }

            var remaining = contentLength - _readTotal;
            if (remaining <= 0) return 0;

            var slice = buffer.Length > remaining ? buffer[..(int)remaining] : buffer;
            int read;
            try
            {
                read = await source.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                try { aborted.Cancel(); } catch (ObjectDisposedException) { }
                throw new LocalSendBadHttpRequestException("Connection aborted while reading body.", 409, ex);
            }

            if (read == 0)
            {
                try { aborted.Cancel(); } catch (ObjectDisposedException) { }
                throw new LocalSendBadHttpRequestException("Unexpected EOF while reading body.", 409);
            }

            _readTotal += read;
            var currentLimit = getLimit();
            if (currentLimit.HasValue && _readTotal > currentLimit.Value)
                throw new LocalSendBadHttpRequestException("Request body too large.", 413);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ChunkedRequestStream(
        BufferedSocketStream source,
        Func<long?> getLimit,
        Func<CancellationToken, ValueTask> sendContinue,
        CancellationTokenSource aborted) : Stream
    {
        private long _chunkRemaining;
        private long _totalRead;
        private bool _started;
        private bool _eof;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _totalRead; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_eof) return 0;
            if (!_started)
            {
                _started = true;
                await sendContinue(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                while (_chunkRemaining == 0)
                {
                    var line = await source.ReadLineAsync(128, cancellationToken).ConfigureAwait(false);
                    var semi = line.IndexOf(';');
                    var hex = (semi >= 0 ? line[..semi] : line).Trim();
                    if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) || size < 0)
                        throw new LocalSendBadHttpRequestException("Invalid chunk size.");

                    if (size == 0)
                    {
                        // Drain optional trailer headers until blank line.
                        while ((await source.ReadLineAsync(4096, cancellationToken).ConfigureAwait(false)).Length > 0) { }
                        _eof = true;
                        return 0;
                    }
                    _chunkRemaining = size;
                }

                var slice = buffer.Length > _chunkRemaining ? buffer[..(int)_chunkRemaining] : buffer;
                var read = await source.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    try { aborted.Cancel(); } catch (ObjectDisposedException) { }
                    throw new LocalSendBadHttpRequestException("Unexpected EOF in chunked body.", 409);
                }

                _chunkRemaining -= read;
                _totalRead += read;
                var limit = getLimit();
                if (limit.HasValue && _totalRead > limit.Value)
                    throw new LocalSendBadHttpRequestException("Request body too large.", 413);

                if (_chunkRemaining == 0)
                {
                    var trailing = await source.ReadLineAsync(4, cancellationToken).ConfigureAwait(false);
                    if (trailing.Length != 0)
                        throw new LocalSendBadHttpRequestException("Invalid chunk terminator.");
                }

                return read;
            }
            catch (LocalSendBadHttpRequestException) { throw; }
            catch (IOException ex)
            {
                try { aborted.Cancel(); } catch (ObjectDisposedException) { }
                throw new LocalSendBadHttpRequestException("Connection aborted while reading chunked body.", 409, ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
