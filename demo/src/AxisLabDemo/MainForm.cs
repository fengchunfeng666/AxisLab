using System.Diagnostics;
using System.Net.Sockets;

namespace AxisLabDemo;

/// <summary>
/// 演示主窗口：启停本机遥测服务、运行 / 循环点胶循环、打开浏览器里的查看器、保存录制。
/// 所有控件用代码创建，没有设计器文件，方便阅读和改。
/// </summary>
public sealed class MainForm : Form
{
    private readonly DemoTelemetryHub _hub = new(DemoSimulator.Axes);
    private readonly DemoSimulator _sim;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 33 };
    private readonly PreviewPanel _preview = new() { Dock = DockStyle.Fill };
    private readonly NumericUpDown _port = new() { Minimum = 1024, Maximum = 65535, Value = DemoTelemetryServer.DefaultPort, Width = 70 };
    private readonly Button _serverButton = new() { AutoSize = true, Text = "启动服务" };
    private readonly Button _openButton = new() { AutoSize = true, Text = "打开查看器" };
    private readonly Label _serverStatus = new() { AutoSize = true, Padding = new Padding(8, 6, 0, 0) };
    private readonly Button _runButton = new() { Text = "运行一次", Width = 100 };
    private readonly Button _stopButton = new() { Text = "停止", Width = 100, Enabled = false };
    private readonly CheckBox _loop = new() { Text = "循环运行", AutoSize = true };
    private readonly ComboBox _speed = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 70 };
    private readonly Label _readout = new() { AutoSize = true, Font = new Font(FontFamily.GenericMonospace, 10f) };
    private readonly ListBox _log = new() { Dock = DockStyle.Bottom, Height = 130, IntegralHeight = false };

    private DemoTelemetryServer? _server;
    private CancellationTokenSource? _runCts;
    private Task? _runTask;
    private volatile bool _loopRequested;
    private int _lastCycle;

    public MainForm()
    {
        Text = "AxisLab 演示程序（模拟数据）";
        ClientSize = new Size(880, 600);
        MinimumSize = new Size(760, 520);
        _sim = new DemoSimulator(_hub);
        _sim.Log += text => Post(() => AddLog(text));

        // 先加 Fill，后加其他：停靠按“后加先停靠”处理，Fill 要最后分到剩余空间
        Controls.Add(_preview);
        Controls.Add(BuildLeft());
        Controls.Add(_log);
        Controls.Add(BuildTop());

        _speed.Items.AddRange(new object[] { "×1", "×2", "×4" });
        _speed.SelectedIndex = 0;
        _serverButton.Click += (_, _) => ToggleServer();
        _openButton.Click += (_, _) => OpenViewer();
        _runButton.Click += (_, _) => StartRun();
        _stopButton.Click += (_, _) => _runCts?.Cancel();
        _loop.CheckedChanged += (_, _) => _loopRequested = _loop.Checked;
        _timer.Tick += (_, _) => Refresh_();
        Load += (_, _) => { StartServer(); _timer.Start(); };
        FormClosing += (_, _) => Shutdown();
        UpdateServerUi();
    }

    private Control BuildTop()
    {
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(8, 8, 8, 0), WrapContents = false };
        var save = new Button { AutoSize = true, Text = "保存录制…" };
        save.Click += (_, _) => SaveRecording();
        top.Controls.Add(new Label { AutoSize = true, Text = "端口", Padding = new Padding(0, 6, 4, 0) });
        top.Controls.Add(_port);
        top.Controls.Add(_serverButton);
        top.Controls.Add(_openButton);
        top.Controls.Add(save);
        top.Controls.Add(_serverStatus);
        return top;
    }

    private Control BuildLeft()
    {
        var left = new Panel { Dock = DockStyle.Left, Width = 240, Padding = new Padding(8) };
        var box = new GroupBox { Text = "点胶循环（模拟）", Dock = DockStyle.Top, Height = 230 };
        _runButton.Location = new Point(14, 28);
        _stopButton.Location = new Point(124, 28);
        _loop.Location = new Point(14, 66);
        var speedLabel = new Label { Text = "速度", AutoSize = true, Location = new Point(120, 69) };
        _speed.Location = new Point(158, 65);
        _readout.Location = new Point(14, 104);
        var hint = new Label
        {
            Location = new Point(14, 170), Size = new Size(205, 52), ForeColor = SystemColors.GrayText,
            Text = "数据是模拟的，不是真实控制器。浏览器里的查看器连的就是这个窗口。",
        };
        box.Controls.AddRange(new Control[] { _runButton, _stopButton, _loop, speedLabel, _speed, _readout, hint });
        left.Controls.Add(box);
        return left;
    }

    // ── 服务 ────────────────────────────────────────────────────

    private void ToggleServer()
    {
        if (_server != null) StopServer(); else StartServer();
    }

    private void StartServer()
    {
        try
        {
            _server = new DemoTelemetryServer(_hub, (int)_port.Value, ReadViewerFile);
            _server.Start();
            AddLog($"服务已启动：http://localhost:{_server.Port}/");
        }
        catch (SocketException ex)
        {
            _server?.Dispose();
            _server = null;
            AddLog("服务启动失败：" + ex.Message);
            MessageBox.Show(this, $"无法监听 127.0.0.1:{_port.Value}（{ex.Message}）。换一个端口再试。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        UpdateServerUi();
    }

    private void StopServer()
    {
        _server?.Dispose();
        _server = null;
        AddLog("服务已停止");
        UpdateServerUi();
    }

    private void UpdateServerUi()
    {
        var running = _server != null;
        _serverButton.Text = running ? "停止服务" : "启动服务";
        _port.Enabled = !running;
        _openButton.Enabled = running;
        _serverStatus.Text = running ? $"http://localhost:{_server!.Port}/" : "服务未启动";
    }

    /// <summary>查看器页面和脚本随程序复制在输出目录的 viewer\ 下；name 是相对路径（"index.html"、"vendor/three.min.js"）。</summary>
    private static byte[]? ReadViewerFile(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "viewer", name.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private void OpenViewer()
    {
        if (_server == null) return;
        try { Process.Start(new ProcessStartInfo($"http://localhost:{_server.Port}/") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, "打不开浏览器：" + ex.Message, Text); }
    }

    private void SaveRecording()
    {
        using var dialog = new SaveFileDialog { Filter = "AxisLab 录制 (*.jsonl)|*.jsonl", FileName = $"axislab-{_hub.SessionId}.jsonl" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        File.WriteAllText(dialog.FileName, string.Join("\n", _hub.Snapshot()) + "\n", new System.Text.UTF8Encoding(false));
        AddLog("已保存录制：" + dialog.FileName);
    }

    // ── 运行 ────────────────────────────────────────────────────

    private void StartRun()
    {
        if (_runTask is { IsCompleted: false }) return;
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        _sim.Speed = _speed.SelectedIndex switch { 1 => 2, 2 => 4, _ => 1 };
        _loopRequested = _loop.Checked;
        _runButton.Enabled = false;
        _stopButton.Enabled = true;
        _runTask = Task.Run(() =>
        {
            do
            {
                if (!_sim.RunCycle(ct)) break;
                if (_loopRequested) ct.WaitHandle.WaitOne(500);
            } while (_loopRequested && !ct.IsCancellationRequested);
        }).ContinueWith(_ => Post(() =>
        {
            _runButton.Enabled = true;
            _stopButton.Enabled = false;
        }), TaskScheduler.Default);
    }

    private void Refresh_()
    {
        var s = _sim.Current;
        if (s.Cycle != _lastCycle) { _lastCycle = s.Cycle; _preview.ClearTrail(); }
        _preview.Update(s.X, s.Y, s.Valve);
        _readout.Text = $"X {s.X,8:0.000} mm\nY {s.Y,8:0.000} mm\nZ {s.Z,8:0.000} mm\n出胶阀  {(s.Valve ? "开" : "关")}";
        if (_server != null)
            _serverStatus.Text = $"http://localhost:{_server.Port}/  ·  已连接查看器 {_server.ClientCount} 个";
    }

    // ── 小工具 ──────────────────────────────────────────────────

    private void AddLog(string text)
    {
        _log.Items.Add(DateTime.Now.ToString("HH:mm:ss") + "  " + text);
        if (_log.Items.Count > 300) _log.Items.RemoveAt(0);
        _log.TopIndex = _log.Items.Count - 1;
    }

    /// <summary>从其他线程回到界面线程；窗口已关闭时什么都不做。</summary>
    private void Post(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch (InvalidOperationException) { }
    }

    private void Shutdown()
    {
        _timer.Stop();
        _loopRequested = false;
        _runCts?.Cancel();
        try { _runTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _server?.Dispose();
    }
}
