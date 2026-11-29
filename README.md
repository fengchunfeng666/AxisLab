# AxisLab 运动查看器

浏览器里的**只读**运动查看器：实时或回放查看各轴位置、运动命令、插补路径（点胶轨迹）和节拍。它只接收数据，不下发运动，也不注入故障。

数据来自任何按 [`axislab-telemetry/1` 协议](docs/protocol.md)推送的程序，可以是你的运动控制软件，也可以是自带的[演示程序](demo/README.md)。

## 快速开始

没有运动控制软件也能看：

- **回放样例：** 用 Chrome 或 Edge 直接双击打开 `index.html`，点“打开录制…”，选 `samples/dispense-mock.jsonl`（仿真控制器录制的一个点胶循环）或 `samples/dispense-process.jsonl`（带出胶阀、停留、拉丝事件，用来看模拟出胶）。
- **实时看演示程序：** 在 Windows 上安装 .NET 10 SDK，运行 `dotnet run --project demo/src/AxisLabDemo`，点“打开查看器”，再点“运行一次”。演示程序是 WinForms 小程序，模拟点胶循环并通过同一套协议推给查看器，也是接入自己程序时的参考实现，详见 [demo/README.md](demo/README.md)。

## 接入自己的程序

让你的程序按 [docs/protocol.md](docs/protocol.md) 推送 JSON Lines：

- **实时：** 在本机提供 WebSocket（默认 `ws://localhost:17800/ws`）和页面（`http://localhost:17800/`）。浏览器打开页面会自动连接；也可以直接双击打开 `index.html`，在右上角填地址后点“连接”。
- **录制：** 把同样的消息一行一行写进 `.jsonl` 文件，在查看器里“打开录制…”回放。

`demo/src/AxisLabDemo/Core/` 下的 `DemoTelemetryHub.cs`（消息编码、历史、订阅）和 `DemoTelemetryServer.cs`（本机 HTTP + WebSocket 服务）不依赖 WinForms，可以直接拷走用。

## 界面

- **2D / 3D：** 画布右上角切换。2D 是 XY 俯视；3D 里可选等轴测 / 俯视 / 正视 / 侧视，Z 方向可放大显示，左键旋转、右键或 Shift 拖动平移、滚轮缩放。左侧“画布坐标”选哪根轴当横轴、纵轴、竖轴。
- **模拟出胶：** 阀开着时针头走过的地方画成胶线（走得慢处更宽），原地开阀画成胶点，位置比较等距打点画成一串点，拉丝画成逐渐变细的胶丝。3D 里胶线是实体胶条。只是示意，不是胶量的物理模拟。
- **回放：** 播放 / 单步 / 拖时间轴，倍率只影响观看速度；实时模式下可“跟随最新”，也可以“清空轨迹”（只清本页面）。
- **节拍泳道：** 按轴列出每条运动命令的起止时间，点击定位。
- “导出录制”保存当前收到的全部数据为 `.jsonl`。
- **清空回放 / 清空轨迹：** “清空回放”把载入的录制（或已断开的数据）整个清掉，时间轴、命令、2D / 3D 画面一起回到空白，之后可以重新打开录制或连接；实时连接中不可用。“清空轨迹”只清画面上已画的轨迹，保留各轴当前位置，实时模式下之后的运动接着画。

3D 需要浏览器支持 WebGL，并且 `vendor/three.min.js` 和 `index.html` 放在一起。

## 看数据时要知道的

- 位置是控制器报告的实际位置；速度、加速度由位置采样差分，只看趋势；Jerk 不提供。
- 节拍是命令开始到结束的时间；仿真倍率不为 1 时不可用（顶部会提示）。
- 仿真 / 虚拟卡的数据不代表实机到位或安全。查看器不是安全设备。

## 许可证

[MIT](LICENSE)，Copyright (c) 2026 fcf。

## 第三方

- `vendor/three.min.js`：[three.js](https://threejs.org/) r160（`build/three.min.js`，MIT，许可证见 `vendor/three.LICENSE.txt`），只用于 3D 视图。加载时控制台会提示这种构建已弃用，不影响使用。
