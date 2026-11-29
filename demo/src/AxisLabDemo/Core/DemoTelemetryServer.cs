using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace AxisLabDemo;

/// <summary>
/// 本机遥测服务：只监听 127.0.0.1，只读。
///   GET /                      查看器页面
///   GET /vendor/名称.js         页面附带的脚本（three.js）
///   GET /api/session           会话头
///   GET /api/recording.jsonl   会话头 + 历史（录制）
///   GET /ws                    WebSocket：先发会话头和历史，再实时推送；客户端发来的数据忽略
/// 只接受 Host 为本机名的请求（防 DNS 重绑定）；浏览器来源只认本机页面或本地文件。
/// 页面和脚本的内容由 <c>files</c> 提供（参数是相对路径，如 "index.html"、"vendor/three.min.js"，没有返回 null）。
/// </summary>
public sealed class DemoTelemetryServer : IDisposable
{
    public const int DefaultPort = 17800;
    private const int MaxHeaderBytes = 16 * 1024;
    private const int ClientQueueLimit = 20000;
    private const long MaxDrainBytes = 1024 * 1024;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly DemoTelemetryHub _hub;
    private readonly Func<string, byte[]?> _files;
    private readonly ConcurrentDictionary<int, Client> _clients = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private int _nextClientId;

    public DemoTelemetryServer(DemoTelemetryHub hub, int port = DefaultPort, Func<string, byte[]?>? files = null)
    {
        _hub = hub;
        Port = port;
        _files = files ?? (_ => null);
    }

    /// <summary>监听端口；构造时给 0 则启动后为系统分配的端口。</summary>
    public int Port { get; private set; }
    public bool IsRunning => _listener != null;
    public int ClientCount => _clients.Count;

    public void Start()
    {
        if (_listener != null) return;
        var listener = new TcpListener(IPAddress.Loopback, Port);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _listener = listener;
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _ = Task.Run(() => AcceptLoop(listener, token));
    }

    public void Stop()
    {
        var listener = _listener;
        if (listener == null) return;
        _listener = null;
        _stop?.Cancel();
        try { listener.Stop(); } catch { }
        foreach (var client in _clients.Values) client.Close();
    }

    public void Dispose() => Stop();

    private async Task AcceptLoop(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => Handle(tcp, token));
        }
    }

    private async Task Handle(TcpClient tcp, CancellationToken token)
    {
        using (tcp)
        {
            try
            {
                tcp.NoDelay = true;
                var stream = tcp.GetStream();
                if (await Respond(stream, token).ConfigureAwait(false))
                    await CloseGracefully(tcp, stream).ConfigureAwait(false);
            }
            catch { /* 单个连接的问题不影响服务 */ }
        }
    }

    /// <summary>处理一个请求。回了普通 HTTP 响应返回 true；WebSocket 会话结束或请求不完整返回 false。</summary>
    private async Task<bool> Respond(NetworkStream stream, CancellationToken token)
    {
        var request = await ReadRequest(stream, token).ConfigureAwait(false);
        if (request == null) return false;
        if (!request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            return await Reply(stream, 405, "text/plain", "Read only.", token);
        if (!IsLocalHost(request.Header("Host")) || !IsAllowedOrigin(request.Header("Origin")))
            return await Reply(stream, 403, "text/plain", "Local access only.", token);

        var path = request.Path;
        var query = path.IndexOf('?');
        if (query >= 0) path = path.Substring(0, query);
        switch (path)
        {
            case "/ws":
                var key = request.Header("Sec-WebSocket-Key");
                if (!"websocket".Equals(request.Header("Upgrade"), StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(key))
                    return await Reply(stream, 400, "text/plain", "WebSocket upgrade required.", token);
                await RunWebSocket(stream, key!, token).ConfigureAwait(false);
                return false;
            case "/api/session":
                return await Reply(stream, 200, "application/json; charset=utf-8", _hub.SessionLine(), token);
            case "/api/recording.jsonl":
                return await Reply(stream, 200, "application/x-ndjson; charset=utf-8", string.Join("\n", _hub.Snapshot()) + "\n", token,
                    "Content-Disposition: attachment; filename=\"axislab-" + _hub.SessionId + ".jsonl\"");
            case "/":
            case "/index.html":
                var page = _files("index.html");
                return page == null
                    ? await Reply(stream, 404, "text/plain", "Viewer page is not installed.", token)
                    : await Reply(stream, 200, "text/html; charset=utf-8", page, token);
            default:
                var asset = path.StartsWith("/vendor/", StringComparison.Ordinal) ? path.Substring("/vendor/".Length) : null;
                var bytes = asset != null && IsAssetName(asset) ? _files("vendor/" + asset) : null;
                return bytes != null
                    ? await Reply(stream, 200, "application/javascript; charset=utf-8", bytes, token)
                    : await Reply(stream, 404, "text/plain", "Not found.", token);
        }
    }

    // ── WebSocket ───────────────────────────────────────────────

    private async Task RunWebSocket(NetworkStream stream, string key, CancellationToken token)
    {
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid)));
        var handshake = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + "Sec-WebSocket-Accept: " + accept + "\r\n\r\n");
        await stream.WriteAsync(handshake, token).ConfigureAwait(false);

        var id = Interlocked.Increment(ref _nextClientId);
        using var client = new Client();
        _clients[id] = client;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, client.Closed);
        using var subscription = _hub.Subscribe(client.Offer);
        try
        {
            var reader = Task.Run(() => ReadFrames(stream, client, linked.Token));
            while (!linked.IsCancellationRequested)
            {
                var batch = await client.Take(linked.Token).ConfigureAwait(false);
                if (batch == null) break;
                if (batch.Length > 0) await WriteFrame(stream, 0x1, Encoding.UTF8.GetBytes(batch), linked.Token).ConfigureAwait(false);
                if (client.PendingPong) { client.PendingPong = false; await WriteFrame(stream, 0xA, Array.Empty<byte>(), linked.Token).ConfigureAwait(false); }
            }
            // 客户端积压太多时告知原因再断开；客户端主动关闭时回关闭帧
            if (client.Overflowed)
                try { await WriteFrame(stream, 0x8, CloseBody(1008, "client too slow"), CancellationToken.None).ConfigureAwait(false); } catch { }
            else if (client.CloseRequested)
                try { await WriteFrame(stream, 0x8, CloseBody(1000, string.Empty), CancellationToken.None).ConfigureAwait(false); } catch { }
            client.Close();
            try { await reader.ConfigureAwait(false); } catch { }
        }
        catch { /* 连接断开 */ }
        finally { _clients.TryRemove(id, out _); }
    }

    /// <summary>读客户端帧：只处理关闭和 ping，其余丢弃（服务只读）。</summary>
    private static async Task ReadFrames(NetworkStream stream, Client client, CancellationToken token)
    {
        var header = new byte[14];
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await ReadExact(stream, header, 2, token).ConfigureAwait(false)) break;
                var opcode = header[0] & 0x0F;
                var masked = (header[1] & 0x80) != 0;
                long length = header[1] & 0x7F;
                if (length == 126) { if (!await ReadExact(stream, header, 2, token).ConfigureAwait(false)) break; length = (header[0] << 8) | header[1]; }
                else if (length == 127) { if (!await ReadExact(stream, header, 8, token).ConfigureAwait(false)) break; length = 0; for (var i = 0; i < 8; i++) length = (length << 8) | header[i]; }
                if (length > 64 * 1024) break;
                if (masked && !await ReadExact(stream, header, 4, token).ConfigureAwait(false)) break;
                var payload = new byte[length];
                if (length > 0 && !await ReadExact(stream, payload, (int)length, token).ConfigureAwait(false)) break;
                if (opcode == 0x8) { client.CloseRequested = true; break; }
                if (opcode == 0x9) client.Ping();
            }
        }
        catch { /* 读失败按断开处理 */ }
        client.Close();
    }

    private static async Task WriteFrame(Stream stream, int opcode, byte[] payload, CancellationToken token)
    {
        byte[] header;
        if (payload.Length < 126) header = new[] { (byte)(0x80 | opcode), (byte)payload.Length };
        else if (payload.Length <= ushort.MaxValue) header = new[] { (byte)(0x80 | opcode), (byte)126, (byte)(payload.Length >> 8), (byte)payload.Length };
        else
        {
            header = new byte[10];
            header[0] = (byte)(0x80 | opcode); header[1] = 127;
            long length = payload.Length;
            for (var i = 9; i >= 2; i--) { header[i] = (byte)length; length >>= 8; }
        }
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        if (payload.Length > 0) await stream.WriteAsync(payload, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }

    private static byte[] CloseBody(int code, string reason)
    {
        var text = Encoding.UTF8.GetBytes(reason);
        var body = new byte[2 + text.Length];
        body[0] = (byte)(code >> 8); body[1] = (byte)code;
        Buffer.BlockCopy(text, 0, body, 2, text.Length);
        return body;
    }

    private sealed class Client : IDisposable
    {
        private readonly ConcurrentQueue<string> _pending = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _closed = new();
        private volatile bool _overflowed;

        // 积压上限。第一批（会话头 + 历史，最多约 5 万条）是连接时一次补发的，不算积压：
        // 上限在它之上再加 ClientQueueLimit，这批发出后恢复原值。否则程序跑久了历史超过上限，新连接一连上就被判“太慢”断开。
        private volatile int _limit = -1;

        public CancellationToken Closed => _closed.Token;
        public bool Overflowed => _overflowed;
        public volatile bool PendingPong;
        public volatile bool CloseRequested;

        /// <summary>中心线程调用：只入队。</summary>
        public void Offer(IReadOnlyList<string> batch)
        {
            if (_overflowed) return;
            if (_limit < 0) _limit = ClientQueueLimit + batch.Count;
            foreach (var line in batch) _pending.Enqueue(line);
            if (_pending.Count > _limit) { _overflowed = true; Close(); return; }
            _signal.Release();
        }

        public void Ping() { PendingPong = true; _signal.Release(); }

        /// <summary>取出当前所有待发消息，用换行连成一帧；没有消息只有 ping 时返回空串；关闭返回 null。</summary>
        public async Task<string?> Take(CancellationToken token)
        {
            while (true)
            {
                if (!_pending.IsEmpty)
                {
                    var lines = new List<string>();
                    while (_pending.TryDequeue(out var line)) lines.Add(line);
                    _limit = ClientQueueLimit;
                    return string.Join("\n", lines);
                }
                if (PendingPong) return string.Empty;
                try { await _signal.WaitAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return null; }
            }
        }

        public void Close() { try { _closed.Cancel(); } catch (ObjectDisposedException) { } }
        public void Dispose() { Close(); _signal.Dispose(); _closed.Dispose(); }
    }

    // ── HTTP ────────────────────────────────────────────────────

    private sealed class HttpRequest
    {
        private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
        public HttpRequest(string method, string path) { Method = method; Path = path; }
        public string Method { get; }
        public string Path { get; }
        public void Add(string name, string value) => _headers[name] = value;
        public string? Header(string name) => _headers.TryGetValue(name, out var v) ? v : null;
    }

    private static async Task<HttpRequest?> ReadRequest(NetworkStream stream, CancellationToken token)
    {
        var buffer = new List<byte>(1024);
        var one = new byte[1];
        while (buffer.Count < MaxHeaderBytes)
        {
            if (await stream.ReadAsync(one, token).ConfigureAwait(false) <= 0) return null;
            buffer.Add(one[0]);
            var n = buffer.Count;
            if (n >= 4 && buffer[n - 4] == '\r' && buffer[n - 3] == '\n' && buffer[n - 2] == '\r' && buffer[n - 1] == '\n') break;
        }
        if (buffer.Count >= MaxHeaderBytes) return null;
        var lines = Encoding.ASCII.GetString(buffer.ToArray()).Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length < 2) return null;
        var request = new HttpRequest(parts[0], parts[1]);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0) request.Add(lines[i].Substring(0, colon).Trim(), lines[i].Substring(colon + 1).Trim());
        }
        return request;
    }

    private static Task<bool> Reply(Stream stream, int status, string contentType, string body, CancellationToken token, string? extraHeader = null) =>
        Reply(stream, status, contentType, Encoding.UTF8.GetBytes(body), token, extraHeader);

    private static async Task<bool> Reply(Stream stream, int status, string contentType, byte[] body, CancellationToken token, string? extraHeader = null)
    {
        var reason = status switch { 200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Error" };
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n"
            + "Cache-Control: no-store\r\n" + (extraHeader != null ? extraHeader + "\r\n" : string.Empty) + "Connection: close\r\n\r\n");
        await stream.WriteAsync(head, token).ConfigureAwait(false);
        await stream.WriteAsync(body, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// 回完响应后再关：先关发送方向，再把客户端剩余的请求数据（例如被拒请求的请求体）读掉。
    /// 接收缓冲里还有没读的数据时直接关，Windows 会发 RST，客户端读响应时报“远程主机强迫关闭了一个现有的连接”。
    /// 最多读 1 MB、等 2 秒，超出就直接关。
    /// </summary>
    private static async Task CloseGracefully(TcpClient tcp, NetworkStream stream)
    {
        try { tcp.Client.Shutdown(SocketShutdown.Send); } catch { return; }
        var buffer = new byte[8192];
        long drained = 0;
        using var timeout = new CancellationTokenSource(DrainTimeout);
        try
        {
            while (drained < MaxDrainBytes)
            {
                var read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (read <= 0) return;
                drained += read;
            }
        }
        catch { /* 超时或连接已断：直接关 */ }
    }

    private static async Task<bool> ReadExact(Stream stream, byte[] buffer, int count, CancellationToken token)
    {
        var offset = 0;
        while (count > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count), token).ConfigureAwait(false);
            if (read <= 0) return false;
            offset += read; count -= read;
        }
        return true;
    }

    /// <summary>页面附带文件名：字母、数字、点、横线、下划线，以 .js 结尾，不含路径。</summary>
    internal static bool IsAssetName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64 || name.StartsWith('.') || !name.EndsWith(".js", StringComparison.Ordinal)) return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '.' || c == '-' || c == '_')) return false;
        return !name.Contains("..");
    }

    /// <summary>Host 头只能是本机名（可带端口）。</summary>
    internal static bool IsLocalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var name = host.Trim();
        if (name.StartsWith('['))
        {
            var end = name.IndexOf(']');
            name = end > 0 ? name.Substring(1, end - 1) : name;
        }
        else
        {
            var colon = name.LastIndexOf(':');
            if (colon >= 0) name = name.Substring(0, colon);
        }
        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name == "127.0.0.1" || name == "::1";
    }

    /// <summary>浏览器来源：没有（非浏览器）、本地文件（null）、或本机页面。</summary>
    internal static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin) || origin == "null") return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
        return uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host == "127.0.0.1" || uri.Host == "[::1]" || uri.Host == "::1";
    }
}
