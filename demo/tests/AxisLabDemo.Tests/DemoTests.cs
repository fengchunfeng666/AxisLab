using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AxisLabDemo;

namespace AxisLabDemo.Tests;

/// <summary>演示程序核心：遥测中心、仿真器、本机服务。</summary>
public sealed class DemoTests
{
    private static (DemoTelemetryHub Hub, DemoSimulator Sim, List<string> Lines) Start(double speed = 40)
    {
        var hub = new DemoTelemetryHub(DemoSimulator.Axes);
        var sim = new DemoSimulator(hub) { Speed = speed };
        var lines = new List<string>();
        hub.Subscribe(batch => { lock (lines) lines.AddRange(batch); });
        return (hub, sim, lines);
    }

    private static JsonElement[] Parse(List<string> lines)
    {
        lock (lines) return lines.Select(l => JsonDocument.Parse(l).RootElement.Clone()).ToArray();
    }

    // ── 仿真器 ──────────────────────────────────────────────────

    [Fact]
    public void A_cycle_reports_every_command_in_order_and_returns_the_axes_to_the_start()
    {
        var (_, sim, lines) = Start();

        Assert.True(sim.RunCycle(CancellationToken.None));

        var all = Parse(lines);
        Assert.Equal("session", all[0].GetProperty("type").GetString());
        Assert.Equal(new[] { "X", "Y", "Z" }, all[0].GetProperty("axes").EnumerateArray().Select(a => a.GetProperty("name").GetString()));

        var starts = all.Where(m => m.GetProperty("type").GetString() == "cmdStart").ToArray();
        var ends = all.Where(m => m.GetProperty("type").GetString() == "cmdEnd").ToArray();
        Assert.Equal(starts.Length, ends.Length);
        Assert.All(ends, e => Assert.True(e.GetProperty("ok").GetBoolean()));
        Assert.Equal(starts.Select(s => s.GetProperty("id").GetInt64()).OrderBy(i => i), ends.Select(e => e.GetProperty("id").GetInt64()).OrderBy(i => i));

        var path = Assert.Single(starts, s => s.GetProperty("kind").GetString() == "Path");
        Assert.Equal(new[] { "line", "arc", "line", "dwell" }, path.GetProperty("path").GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("k").GetString()));
        Assert.Equal(new[] { 20.0, 25.0 }, path.GetProperty("start").EnumerateArray().Select(v => v.GetDouble()));

        var end = sim.Current;
        Assert.Equal(20, end.X, 6);
        Assert.Equal(25, end.Y, 6);
        Assert.Equal(0, end.Z, 6);
        Assert.False(end.Running);
    }

    [Fact]
    public void Messages_have_strictly_increasing_seq_and_non_decreasing_time()
    {
        var (_, sim, lines) = Start();
        sim.RunCycle(CancellationToken.None);

        var all = Parse(lines).Skip(1).ToArray();   // 会话头没有 seq
        var seq = all.Select(m => m.GetProperty("seq").GetInt64()).ToArray();
        var t = all.Select(m => m.GetProperty("t").GetInt64()).ToArray();
        Assert.True(seq.Zip(seq.Skip(1), (a, b) => b > a).All(x => x));
        Assert.True(t.Zip(t.Skip(1), (a, b) => b >= a).All(x => x));
    }

    [Fact]
    public void The_valve_opens_before_the_path_and_closes_when_it_ends_with_the_dwell_after()
    {
        var (_, sim, lines) = Start();
        sim.RunCycle(CancellationToken.None);

        var all = Parse(lines);
        var proc = all.Where(m => m.GetProperty("type").GetString() == "proc").ToArray();
        Assert.Equal(new[] { "valve", "valve", "dwell", "dwell" }, proc.Select(p => p.GetProperty("kind").GetString()));
        Assert.Equal(new[] { true, false }, proc.Take(2).Select(p => p.GetProperty("on").GetBoolean()));
        Assert.Equal(new[] { "start", "end" }, proc.Skip(2).Select(p => p.GetProperty("phase").GetString()));

        var path = all.Single(m => m.GetProperty("type").GetString() == "cmdStart" && m.GetProperty("kind").GetString() == "Path");
        var pathEnd = all.Single(m => m.GetProperty("type").GetString() == "cmdEnd" && m.GetProperty("id").GetInt64() == path.GetProperty("id").GetInt64());
        Assert.True(proc[0].GetProperty("t").GetInt64() < path.GetProperty("t").GetInt64());     // 开阀在路径开始前
        Assert.True(proc[1].GetProperty("t").GetInt64() < pathEnd.GetProperty("t").GetInt64());  // 关阀在路径命令结束前（之后还有停留）
    }

    [Fact]
    public void The_path_keeps_the_planned_speed_and_never_goes_backwards()
    {
        // 倍速别太高：Windows 上 Sleep 的实际间隔偏长，20 倍速时整条路径只采到 8 个点
        var (_, sim, lines) = Start(speed: 4);
        sim.RunCycle(CancellationToken.None);

        var all = Parse(lines);
        var path = all.Single(m => m.GetProperty("type").GetString() == "cmdStart" && m.GetProperty("kind").GetString() == "Path");
        var pathEnd = all.Single(m => m.GetProperty("type").GetString() == "cmdEnd" && m.GetProperty("id").GetInt64() == path.GetProperty("id").GetInt64());
        var inPath = all.Where(m => m.GetProperty("type").GetString() == "axis" && m.GetProperty("axis").GetInt32() == 0
            && m.GetProperty("t").GetInt64() > path.GetProperty("t").GetInt64() && m.GetProperty("t").GetInt64() < pathEnd.GetProperty("t").GetInt64())
            .Select(m => m.GetProperty("act").GetDouble()).ToArray();

        // 路径里 X 从 20 走到 145（经过 125 后圆弧再到 145），只增不减
        Assert.True(inPath.Length > 10);
        Assert.True(inPath.Zip(inPath.Skip(1), (a, b) => b >= a - 1e-9).All(x => x));
        Assert.Equal(145, inPath.Last(), 6);
    }

    [Fact]
    public void Cancelling_mid_path_ends_the_command_as_cancelled_closes_the_valve_and_stops_the_axes()
    {
        var (_, sim, lines) = Start(speed: 5);
        using var cts = new CancellationTokenSource();
        var run = Task.Run(() => sim.RunCycle(cts.Token));
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!(sim.Current.Valve && sim.Current.X > 40)) { Assert.True(DateTime.UtcNow < deadline, "never reached the path"); Thread.Sleep(5); }

        cts.Cancel();
        Assert.False(run.Result);

        var all = Parse(lines);
        var cancelled = Assert.Single(all, m => m.GetProperty("type").GetString() == "cmdEnd" && !m.GetProperty("ok").GetBoolean());
        Assert.Equal("CANCELLED", cancelled.GetProperty("code").GetString());
        Assert.False(sim.Current.Valve);
        Assert.False(sim.Current.Running);
        Assert.Equal(new[] { true, false }, all.Where(m => m.GetProperty("type").GetString() == "proc" && m.GetProperty("kind").GetString() == "valve")
            .Select(m => m.GetProperty("on").GetBoolean()));
        var last = all.Last(m => m.GetProperty("type").GetString() == "axis" && m.GetProperty("axis").GetInt32() == 0);
        Assert.Equal("Standstill", last.GetProperty("state").GetString());
    }

    [Fact]
    public void The_trapezoid_matches_the_textbook_numbers()
    {
        var t = Trapezoid.Plan(10, 10, 20);   // 加速 0.5 s 走 2.5，匀速 0.5 s 走 5，减速 0.5 s 走 2.5
        Assert.Equal(1.5, t.Duration, 9);
        Assert.Equal(2.5, t.Position(0.5), 9);
        Assert.Equal(7.5, t.Position(1.0), 9);
        Assert.Equal(10, t.Position(1.5), 9);
        Assert.Equal(10, t.Position(9), 9);

        var triangle = Trapezoid.Plan(2, 10, 20);   // 到不了限速：峰值 sqrt(2×20)
        Assert.Equal(2 * Math.Sqrt(40) / 20, triangle.Duration, 9);
        Assert.Equal(2, triangle.Position(triangle.Duration), 9);
        Assert.Equal(0, Trapezoid.Plan(0, 10, 20).Duration);
    }

    // ── 中心 ────────────────────────────────────────────────────

    [Fact]
    public void A_late_subscriber_gets_the_session_and_the_history_and_the_history_is_capped()
    {
        var hub = new DemoTelemetryHub(DemoSimulator.Axes) { HistoryLimit = 5 };
        for (var i = 0; i < 12; i++) hub.Axis(0, i, "Moving", false);

        var late = new List<string>();
        hub.Subscribe(batch => late.AddRange(batch));

        Assert.Equal(6, late.Count);
        Assert.StartsWith("{\"type\":\"session\"", late[0]);
        Assert.Contains("\"cmd\":11,", late[^1]);
    }

    [Fact]
    public void Strings_are_escaped_into_valid_json()
    {
        var hub = new DemoTelemetryHub(DemoSimulator.Axes);
        var lines = new List<string>();
        hub.Subscribe(batch => lines.AddRange(batch));

        hub.Process("valve", on: true, label: "出\"胶\"\\阀\n\u2028");

        var proc = JsonDocument.Parse(lines.Last()).RootElement;
        Assert.Equal("出\"胶\"\\阀\n\u2028", proc.GetProperty("label").GetString());
    }

    // ── 服务 ────────────────────────────────────────────────────

    [Fact]
    public async Task The_server_serves_the_page_the_session_a_live_websocket_and_refuses_foreign_hosts()
    {
        var (hub, sim, _) = Start(speed: 40);
        using var server = new DemoTelemetryServer(hub, port: 0, files: name => name == "index.html" ? Encoding.UTF8.GetBytes("<html>viewer</html>") : null);
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + server.Port + "/") };

        Assert.Equal("<html>viewer</html>", await http.GetStringAsync("/"));
        Assert.Contains("\"type\":\"session\"", await http.GetStringAsync("api/session"));
        using (var foreign = new HttpRequestMessage(HttpMethod.Get, "api/session"))
        {
            foreign.Headers.Host = "evil.example";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await http.SendAsync(foreign)).StatusCode);
        }
        using (var crossSite = new HttpRequestMessage(HttpMethod.Get, "api/session"))
        {
            crossSite.Headers.Add("Origin", "https://evil.example");
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await http.SendAsync(crossSite)).StatusCode);
        }
        Assert.Equal(System.Net.HttpStatusCode.MethodNotAllowed, (await http.PostAsync("api/session", new StringContent("x"))).StatusCode);

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://127.0.0.1:" + server.Port + "/ws"), CancellationToken.None);
        var received = new StringBuilder();
        var reader = Task.Run(async () =>
        {
            var buffer = new byte[64 * 1024];
            while (socket.State == WebSocketState.Open)
            {
                var frame = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (frame.MessageType == WebSocketMessageType.Close) break;
                lock (received) received.Append(Encoding.UTF8.GetString(buffer, 0, frame.Count)).Append('\n');
            }
        });

        sim.RunCycle(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (received) if (received.ToString().Contains("\"type\":\"proc\"") && received.ToString().Contains("\"ok\":true")) break;
            Assert.True(DateTime.UtcNow < deadline, "nothing over the websocket");
            await Task.Delay(20);
        }
        string text;
        lock (received) text = received.ToString();
        Assert.StartsWith("{\"type\":\"session\"", text);
        Assert.All(text.Split('\n', StringSplitOptions.RemoveEmptyEntries), line => JsonDocument.Parse(line).Dispose());
        Assert.Contains("\"type\":\"cmdStart\"", await http.GetStringAsync("api/recording.jsonl"));

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
        await reader;
    }

    [Fact]
    public async Task A_new_connection_after_a_long_run_gets_the_whole_history_and_is_not_kicked_as_too_slow()
    {
        // 回归：程序跑久了历史超过单个客户端的积压上限（2 万条），
        // 补发的历史本身就超限，新连接一连上就被判“太慢”断开。补发的历史不算积压。
        var hub = new DemoTelemetryHub(DemoSimulator.Axes);
        for (var i = 0; i < 25000; i++) hub.Axis(0, i * 0.01, "Moving", false);
        using var server = new DemoTelemetryServer(hub, port: 0);
        server.Start();

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://127.0.0.1:" + server.Port + "/ws"), CancellationToken.None);
        var received = new StringBuilder();
        WebSocketCloseStatus? closed = null;
        var reader = Task.Run(async () =>
        {
            var buffer = new byte[256 * 1024];
            while (socket.State == WebSocketState.Open)
            {
                var frame = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (frame.MessageType == WebSocketMessageType.Close) { closed = socket.CloseStatus ?? frame.CloseStatus; break; }
                lock (received) received.Append(Encoding.UTF8.GetString(buffer, 0, frame.Count)).Append('\n');
            }
        });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (received) if (received.ToString().Contains("\"cmd\":249.99,")) break;
            Assert.True(closed == null, "kicked with close status " + closed);
            Assert.True(DateTime.UtcNow < deadline, "the history never arrived");
            await Task.Delay(20);
        }

        hub.Axis(0, 1, "Standstill", true);   // 补发之后的实时消息照常
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            lock (received) if (received.ToString().Contains("\"state\":\"Standstill\"")) break;
            Assert.True(DateTime.UtcNow < deadline, "live message after the history never arrived");
            await Task.Delay(20);
        }
        Assert.Null(closed);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
        await reader;
    }

    [Theory]
    [InlineData("POST /api/session HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 4096\r\n\r\n", "405")]
    [InlineData("GET /api/session HTTP/1.1\r\nHost: evil.example\r\nContent-Length: 4096\r\n\r\n", "403")]
    public async Task A_refused_request_with_a_body_gets_its_answer_and_a_clean_close_not_a_reset(string head, string status)
    {
        var hub = new DemoTelemetryHub(DemoSimulator.Axes);
        using var server = new DemoTelemetryServer(hub, port: 0);
        server.Start();
        for (var round = 0; round < 5; round++)
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", server.Port);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
            await Task.Delay(round * 15);   // 请求体比请求头晚到
            try { await stream.WriteAsync(new byte[4096]); } catch (IOException) { }
            await Task.Delay(50);

            var response = new MemoryStream();
            var buffer = new byte[1024];
            int read;
            while ((read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5))) > 0) response.Write(buffer, 0, read);

            Assert.StartsWith("HTTP/1.1 " + status, Encoding.ASCII.GetString(response.ToArray()));
        }
    }

    [Fact]
    public async Task Only_the_viewers_own_script_is_served_from_vendor()
    {
        var hub = new DemoTelemetryHub(DemoSimulator.Axes);
        var asked = new List<string>();
        using var server = new DemoTelemetryServer(hub, port: 0, files: name =>
        {
            lock (asked) asked.Add(name);
            return name == "vendor/three.min.js" ? Encoding.UTF8.GetBytes("/* three */") : null;
        });
        server.Start();
        using var http = new HttpClient { BaseAddress = new Uri("http://127.0.0.1:" + server.Port + "/") };

        var ok = await http.GetAsync("vendor/three.min.js");
        Assert.Equal(System.Net.HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("application/javascript", ok.Content.Headers.ContentType!.MediaType);

        foreach (var bad in new[] { "vendor/missing.js", "vendor/..%2Fappsettings.json", "vendor/sub/three.min.js", "vendor/three.min.json" })
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await http.GetAsync(bad)).StatusCode);
        lock (asked) Assert.Equal(new[] { "vendor/three.min.js", "vendor/missing.js" }, asked);
    }

    [Fact]
    public void Only_local_hosts_and_local_pages_are_accepted()
    {
        Assert.True(DemoTelemetryServer.IsLocalHost("localhost:17800"));
        Assert.True(DemoTelemetryServer.IsLocalHost("127.0.0.1:17800"));
        Assert.True(DemoTelemetryServer.IsLocalHost("[::1]:17800"));
        Assert.False(DemoTelemetryServer.IsLocalHost("evil.example:17800"));
        Assert.False(DemoTelemetryServer.IsLocalHost(null));
        Assert.True(DemoTelemetryServer.IsAllowedOrigin(null));
        Assert.True(DemoTelemetryServer.IsAllowedOrigin("null"));
        Assert.True(DemoTelemetryServer.IsAllowedOrigin("http://localhost:17800"));
        Assert.False(DemoTelemetryServer.IsAllowedOrigin("http://localhost.evil.example"));
        Assert.False(DemoTelemetryServer.IsAllowedOrigin("https://evil.example"));
    }
}
