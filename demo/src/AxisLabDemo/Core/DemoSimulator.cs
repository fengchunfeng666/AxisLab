using System.Diagnostics;

namespace AxisLabDemo;

/// <summary>某一时刻三根轴的位置和出胶阀状态（给界面读）。</summary>
public readonly record struct DemoSnapshot(double X, double Y, double Z, bool Valve, bool Running, int Cycle);

/// <summary>
/// 点胶循环仿真器：XY 定位 → Z 下降 → 开阀 → 直线 + 圆弧 + 直线（带停留）→ 关阀 → Z 抬起 → 回到起点。
/// 只为演示 AxisLab 查看器：每段运动按梯形加减速走，路径整体一条梯形速度曲线（拐角、圆弧向心加速度都不模拟）。
/// 它不是运动控制器，数据也不代表任何真实设备。
/// </summary>
public sealed class DemoSimulator
{
    public static readonly IReadOnlyList<DemoAxis> Axes = new[]
    {
        new DemoAxis(0, "X", "mm", -5, 200),
        new DemoAxis(1, "Y", "mm", -5, 150),
        new DemoAxis(2, "Z", "mm", -30, 5),
    };

    private const int TickMs = 16;
    private readonly DemoTelemetryHub _hub;
    private readonly object _gate = new();
    private readonly double[] _pos = { 0, 0, 0 };
    private long _nextId;
    private bool _valve;
    private bool _running;
    private int _cycle;

    public DemoSimulator(DemoTelemetryHub hub)
    {
        _hub = hub;
        for (var i = 0; i < 3; i++) _hub.Axis(i, _pos[i], "Standstill", true);
    }

    /// <summary>时间压缩倍数（只让演示跑得更快，不改变轨迹形状）。</summary>
    public double Speed { get; set; } = 1;

    /// <summary>命令开始、结束、取消时的文字记录（在运行线程上触发）。</summary>
    public event Action<string>? Log;

    public DemoSnapshot Current
    {
        get { lock (_gate) return new DemoSnapshot(_pos[0], _pos[1], _pos[2], _valve, _running, _cycle); }
    }

    /// <summary>跑一个完整循环。走完返回 true；被取消返回 false（在途命令记为 CANCELLED、阀关闭、轴停在当前位置）。</summary>
    public bool RunCycle(CancellationToken ct)
    {
        lock (_gate) { _running = true; _cycle++; }
        try
        {
            MoveTogether(ct, 200, (0, 20), (1, 25));
            MoveTogether(ct, 80, (2, -12));

            SetValve(true);
            Wait(0.08, ct);
            RunPath(ct, new[]
            {
                PathStep.Line(125, 25),
                PathStep.Arc(145, 45, 125, 45, clockwise: false),
                PathStep.Line(145, 95),
                PathStep.Dwell(180),
            }, feed: 60, acceleration: 600);

            MoveTogether(ct, 80, (2, 0));
            MoveTogether(ct, 200, (0, 20), (1, 25));
            return true;
        }
        catch (OperationCanceledException)
        {
            if (_valve) SetValve(false);
            return false;
        }
        finally
        {
            lock (_gate) _running = false;
        }
    }

    // ── 运动 ────────────────────────────────────────────────────

    /// <summary>几根轴同时各走各的点位（每根轴一条命令）。</summary>
    private void MoveTogether(CancellationToken ct, double velocity, params (int Axis, double Target)[] moves)
    {
        const double acceleration = 800;
        var items = moves.Select(m =>
        {
            var start = _pos[m.Axis];
            var id = Interlocked.Increment(ref _nextId);
            return (m.Axis, m.Target, Start: start, Id: id, Profile: Trapezoid.Plan(Math.Abs(m.Target - start), velocity, acceleration));
        }).ToArray();

        foreach (var it in items)
        {
            _hub.CommandStart(it.Id, "MoveAbsolute", new[] { it.Axis }, "Flow", new[] { it.Start },
                $"\"target\":{DemoTelemetryHub.Num(it.Target)},\"velocity\":{DemoTelemetryHub.Num(velocity)}");
            Log?.Invoke($"定位 {Axes[it.Axis].Name} → {it.Target:0.###}");
        }
        try
        {
            Run(items.Max(i => i.Profile.Duration), ct, t =>
            {
                foreach (var it in items)
                {
                    var s = it.Profile.Position(t);
                    SetAxis(it.Axis, it.Start + Math.Sign(it.Target - it.Start) * s, "Moving", false);
                }
            });
        }
        catch (OperationCanceledException)
        {
            foreach (var it in items) { SetAxis(it.Axis, _pos[it.Axis], "Standstill", true); _hub.CommandEnd(it.Id, false, "CANCELLED", "cancelled"); }
            Log?.Invoke("已取消");
            throw;
        }
        foreach (var it in items)
        {
            SetAxis(it.Axis, it.Target, "Standstill", true);
            _hub.CommandEnd(it.Id, true);
        }
    }

    /// <summary>插补路径：XY 联动，整条路径一条梯形速度曲线；最后的停留算在路径命令里。</summary>
    private void RunPath(CancellationToken ct, IReadOnlyList<PathStep> steps, double feed, double acceleration)
    {
        var id = Interlocked.Increment(ref _nextId);
        double x = _pos[0], y = _pos[1];
        var segments = new List<(double Len, Func<double, (double X, double Y)> At)>();
        double dwellMs = 0;
        foreach (var step in steps)
        {
            if (step.Kind == "dwell") { dwellMs += step.Ms; continue; }
            var seg = step.Kind == "arc" ? ArcSegment(x, y, step) : LineSegment(x, y, step);
            segments.Add(seg);
            x = step.X; y = step.Y;
        }
        var total = segments.Sum(s => s.Len);
        var profile = Trapezoid.Plan(total, feed, acceleration);

        _hub.CommandStart(id, "Path", new[] { 0, 1 }, "Flow", new[] { _pos[0], _pos[1] },
            "\"path\":{\"group\":\"Dispense:XY\",\"feed\":" + DemoTelemetryHub.Num(feed) + ",\"acc\":" + DemoTelemetryHub.Num(acceleration)
            + ",\"dec\":" + DemoTelemetryHub.Num(acceleration) + ",\"steps\":["
            + string.Join(",", steps.Select(s => s.ToJson())) + "]}");
        Log?.Invoke($"点胶路径 {segments.Count} 段，长 {total:0.#} mm");
        try
        {
            Run(profile.Duration, ct, t =>
            {
                var (px, py) = Locate(segments, profile.Position(t));
                SetAxis(0, px, "Moving", false);
                SetAxis(1, py, "Moving", false);
            });
            // 路径走完：关阀，再做停留（阀在路径外开关，查看器按阀事件画出胶线）
            SetAxis(0, x, "Standstill", true);
            SetAxis(1, y, "Standstill", true);
            SetValve(false);
            if (dwellMs > 0)
            {
                _hub.Process("dwell", "start", ms: dwellMs, label: "收胶停留");
                Wait(dwellMs / 1000, ct);
                _hub.Process("dwell", "end", ms: dwellMs, label: "收胶停留");
            }
        }
        catch (OperationCanceledException)
        {
            SetAxis(0, _pos[0], "Standstill", true);
            SetAxis(1, _pos[1], "Standstill", true);
            _hub.CommandEnd(id, false, "CANCELLED", "cancelled");
            Log?.Invoke("已取消");
            throw;
        }
        _hub.CommandEnd(id, true);
    }

    private static (double X, double Y) Locate(List<(double Len, Func<double, (double X, double Y)> At)> segments, double s)
    {
        foreach (var seg in segments)
        {
            if (s <= seg.Len) return seg.At(seg.Len > 0 ? s / seg.Len : 1);
            s -= seg.Len;
        }
        return segments[^1].At(1);
    }

    private static (double Len, Func<double, (double X, double Y)> At) LineSegment(double x0, double y0, PathStep s) =>
        (double.Hypot(s.X - x0, s.Y - y0), u => (x0 + (s.X - x0) * u, y0 + (s.Y - y0) * u));

    private static (double Len, Func<double, (double X, double Y)> At) ArcSegment(double x0, double y0, PathStep s)
    {
        var r = double.Hypot(x0 - s.Cx, y0 - s.Cy);
        var a0 = Math.Atan2(y0 - s.Cy, x0 - s.Cx);
        var sweep = Math.Atan2(s.Y - s.Cy, s.X - s.Cx) - a0;
        if (!s.Clockwise && sweep <= 0) sweep += 2 * Math.PI;
        if (s.Clockwise && sweep >= 0) sweep -= 2 * Math.PI;
        return (r * Math.Abs(sweep), u => (s.Cx + r * Math.Cos(a0 + sweep * u), s.Cy + r * Math.Sin(a0 + sweep * u)));
    }

    // ── 基础 ────────────────────────────────────────────────────

    private void SetAxis(int axis, double position, string state, bool inPosition)
    {
        lock (_gate) _pos[axis] = position;
        _hub.Axis(axis, position, state, inPosition);
    }

    private void SetValve(bool on)
    {
        lock (_gate) _valve = on;
        _hub.Process("valve", on: on, label: "出胶阀");
        Log?.Invoke(on ? "开阀" : "关阀");
    }

    private void Wait(double seconds, CancellationToken ct) => Run(seconds, ct, _ => { });

    /// <summary>按墙钟推进（乘时间压缩倍数），每 16 ms 回调一次，直到走完 <paramref name="duration"/> 秒的仿真时间。</summary>
    private void Run(double duration, CancellationToken ct, Action<double> onTick)
    {
        var clock = Stopwatch.StartNew();
        var speed = Math.Max(0.1, Speed);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var t = clock.Elapsed.TotalSeconds * speed;
            if (t >= duration) { onTick(duration); return; }
            onTick(t);
            Thread.Sleep(TickMs);
        }
    }
}

/// <summary>路径步骤：直线、圆弧、停留。</summary>
public sealed record PathStep(string Kind, double X, double Y, double Cx, double Cy, bool Clockwise, double Ms)
{
    public static PathStep Line(double x, double y) => new("line", x, y, 0, 0, false, 0);
    public static PathStep Arc(double x, double y, double cx, double cy, bool clockwise) => new("arc", x, y, cx, cy, clockwise, 0);
    public static PathStep Dwell(double ms) => new("dwell", 0, 0, 0, 0, false, ms);

    public string ToJson()
    {
        var n = DemoTelemetryHub.Num;
        return Kind switch
        {
            "line" => $"{{\"k\":\"line\",\"to\":[{n(X)},{n(Y)}]}}",
            "arc" => $"{{\"k\":\"arc\",\"to\":[{n(X)},{n(Y)}],\"c\":[{n(Cx)},{n(Cy)}],\"cw\":{DemoTelemetryHub.Bool(Clockwise)}}}",
            _ => $"{{\"k\":\"dwell\",\"ms\":{n(Ms)}}}",
        };
    }
}

/// <summary>梯形速度曲线：从静止加速到限速、匀速、减速到静止；行程太短时变三角形。</summary>
public readonly struct Trapezoid
{
    private readonly double _distance, _peak, _accel, _ta, _tc;

    private Trapezoid(double distance, double peak, double accel, double ta, double tc)
    {
        _distance = distance; _peak = peak; _accel = accel; _ta = ta; _tc = tc;
    }

    public double Duration => 2 * _ta + _tc;

    public static Trapezoid Plan(double distance, double maxVelocity, double acceleration)
    {
        distance = Math.Abs(distance);
        if (distance <= 0) return new Trapezoid(0, 0, acceleration, 0, 0);
        var ta = maxVelocity / acceleration;
        if (distance >= maxVelocity * ta)   // 够长：梯形
            return new Trapezoid(distance, maxVelocity, acceleration, ta, (distance - maxVelocity * ta) / maxVelocity);
        var peak = Math.Sqrt(distance * acceleration);   // 太短：三角形
        return new Trapezoid(distance, peak, acceleration, peak / acceleration, 0);
    }

    /// <summary>时刻 t（秒）已走过的距离。</summary>
    public double Position(double t)
    {
        if (_distance <= 0) return 0;
        t = Math.Clamp(t, 0, Duration);
        if (t < _ta) return 0.5 * _accel * t * t;
        var accelDistance = 0.5 * _accel * _ta * _ta;
        if (t < _ta + _tc) return accelDistance + _peak * (t - _ta);
        var td = t - _ta - _tc;
        return Math.Min(_distance, accelDistance + _peak * _tc + _peak * td - 0.5 * _accel * td * td);
    }
}
