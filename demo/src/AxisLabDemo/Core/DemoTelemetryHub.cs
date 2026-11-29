using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AxisLabDemo;

/// <summary>演示轴：编号、名称、单位、软限位。</summary>
public sealed record DemoAxis(int No, string Name, string Unit, double Min, double Max);

/// <summary>
/// 遥测中心：把轴位置、运动命令、出胶阀等拼成 axislab-telemetry/1 的 JSON Lines，
/// 保留最近的历史，实时分发给订阅者（WebSocket 客户端、录制文件……）。
/// 这是协议的最小实现：字段含义见 tools/axislab/README.md。
/// </summary>
public sealed class DemoTelemetryHub
{
    public const string Schema = "axislab-telemetry/1";

    private readonly object _gate = new();
    private readonly List<string> _history = new();
    private readonly List<Action<IReadOnlyList<string>>> _subscribers = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly IReadOnlyList<DemoAxis> _axes;
    private long _seq;

    public DemoTelemetryHub(IReadOnlyList<DemoAxis> axes, string controllerName = "AxisLabDemo", bool simulated = true)
    {
        _axes = axes;
        ControllerName = controllerName;
        Simulated = simulated;
        SessionId = Guid.NewGuid().ToString("N").Substring(0, 12);
        StartedAt = DateTimeOffset.Now;
    }

    public string SessionId { get; }
    public DateTimeOffset StartedAt { get; }
    public string ControllerName { get; }
    public bool Simulated { get; }

    /// <summary>保留给新连接的历史条数。</summary>
    public int HistoryLimit { get; set; } = 50000;

    public long NowUs() => _clock.ElapsedTicks * 1_000_000 / Stopwatch.Frequency;

    // ── 订阅 ────────────────────────────────────────────────────

    /// <summary>订阅：先收到会话头和全部历史，之后是实时消息（中间不会缺）。回调必须很快返回。</summary>
    public IDisposable Subscribe(Action<IReadOnlyList<string>> onBatch)
    {
        lock (_gate)
        {
            var first = new List<string>(_history.Count + 1) { SessionLine() };
            first.AddRange(_history);
            SafeInvoke(onBatch, first);
            _subscribers.Add(onBatch);
        }
        return new Unsubscriber(this, onBatch);
    }

    /// <summary>会话头 + 历史，用于导出录制。</summary>
    public IReadOnlyList<string> Snapshot()
    {
        lock (_gate)
        {
            var all = new List<string>(_history.Count + 1) { SessionLine() };
            all.AddRange(_history);
            return all;
        }
    }

    public string SessionLine()
    {
        var axes = string.Join(",", _axes.Select(a =>
            $"{{\"no\":{a.No},\"name\":{Str(a.Name)},\"unit\":{Str(a.Unit)},\"min\":{Num(a.Min)},\"max\":{Num(a.Max)}}}"));
        return "{\"type\":\"session\",\"schema\":" + Str(Schema) + ",\"sessionId\":" + Str(SessionId)
            + ",\"startedAt\":" + Str(StartedAt.ToString("o", CultureInfo.InvariantCulture))
            + ",\"source\":" + Str("AxisLab 演示程序（模拟数据，不是真实控制器）")
            + ",\"controller\":" + Str(ControllerName) + ",\"simulated\":" + (Simulated ? "true" : "false")
            + ",\"timeScale\":1,\"pollIntervalMs\":16,\"t\":" + NowUs().ToString(CultureInfo.InvariantCulture)
            + ",\"axes\":[" + axes + "]}";
    }

    // ── 消息 ────────────────────────────────────────────────────

    public void Axis(int axis, double position, string state, bool inPosition) =>
        Publish((seq, t) => $"{{\"type\":\"axis\",\"seq\":{seq},\"t\":{t},\"axis\":{axis},\"cmd\":{Num(position)},\"act\":{Num(position)}," +
            $"\"state\":{Str(state)},\"inPos\":{Bool(inPosition)},\"alarm\":false,\"servo\":true,\"src\":\"event\"}}");

    /// <summary>命令开始。<paramref name="extraJson"/> 是追加的字段，例如 <c>"target":50,"velocity":80</c> 或路径的 <c>"path":{...}</c>。</summary>
    public void CommandStart(long id, string kind, IReadOnlyList<int> axes, string source, IReadOnlyList<double> startPositions, string extraJson) =>
        Publish((seq, t) => $"{{\"type\":\"cmdStart\",\"seq\":{seq},\"t\":{t},\"id\":{id},\"kind\":{Str(kind)},\"axes\":[{string.Join(",", axes)}]," +
            $"\"source\":{Str(source)},\"start\":[{string.Join(",", startPositions.Select(Num))}]" + (extraJson.Length > 0 ? "," + extraJson : "") + "}");

    public void CommandEnd(long id, bool ok, string? code = null, string? message = null) =>
        Publish((seq, t) => $"{{\"type\":\"cmdEnd\",\"seq\":{seq},\"t\":{t},\"id\":{id},\"ok\":{Bool(ok)},\"code\":{StrOrNull(code)},\"message\":{StrOrNull(message)}}}");

    /// <summary>工艺动作：kind 为 valve（on）、dwell（phase start/end，ms）、wirePull（phase）。</summary>
    public void Process(string kind, string? phase = null, bool? on = null, double? ms = null, string? label = null) =>
        Publish((seq, t) =>
        {
            var sb = new StringBuilder($"{{\"type\":\"proc\",\"seq\":{seq},\"t\":{t},\"kind\":{Str(kind)}");
            if (phase != null) sb.Append(",\"phase\":").Append(Str(phase));
            if (on.HasValue) sb.Append(",\"on\":").Append(Bool(on.Value));
            if (ms.HasValue) sb.Append(",\"ms\":").Append(Num(ms.Value));
            if (label != null) sb.Append(",\"label\":").Append(Str(label));
            return sb.Append('}').ToString();
        });

    private void Publish(Func<long, long, string> build)
    {
        lock (_gate)
        {
            // 序号和时间在同一把锁里取：消息顺序、seq、t 三者一致
            var line = build(++_seq, NowUs());
            _history.Add(line);
            if (_history.Count > HistoryLimit) _history.RemoveRange(0, _history.Count - HistoryLimit);
            var one = new[] { line };
            foreach (var subscriber in _subscribers.ToArray()) SafeInvoke(subscriber, one);
        }
    }

    private static void SafeInvoke(Action<IReadOnlyList<string>> callback, IReadOnlyList<string> batch)
    {
        try { callback(batch); }
        catch { /* 订阅者出错不影响其他订阅者 */ }
    }

    private sealed class Unsubscriber : IDisposable
    {
        private readonly DemoTelemetryHub _hub;
        private readonly Action<IReadOnlyList<string>> _callback;
        public Unsubscriber(DemoTelemetryHub hub, Action<IReadOnlyList<string>> callback) { _hub = hub; _callback = callback; }
        public void Dispose() { lock (_hub._gate) _hub._subscribers.Remove(_callback); }
    }

    // ── JSON 小工具 ─────────────────────────────────────────────

    public static string Num(double v) =>
        double.IsNaN(v) || double.IsInfinity(v) ? "null" : Math.Round(v, 6).ToString("0.######", CultureInfo.InvariantCulture);

    public static string Bool(bool v) => v ? "true" : "false";

    public static string StrOrNull(string? s) => s == null ? "null" : Str(s);

    public static string Str(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20 || c == '\u2028' || c == '\u2029') sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
