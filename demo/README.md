# AxisLab 演示程序

一个 WinForms 小程序，用来**不依赖任何运动控制框架**就把 AxisLab 运动查看器跑起来看效果：它模拟一个点胶循环（XY 定位 → Z 下降 → 开阀 → 直线 + 圆弧 + 直线 → 关阀 → 停留 → 抬针 → 回程），通过 AxisLab 的遥测协议推给浏览器里的查看器。

**它是什么：** 演示数据源 + 协议的最小实现（约 840 行核心代码），可以当接入自己程序时的参考。
**它不是什么：** 不是运动控制器。每段运动按梯形加减速走，路径整体一条梯形速度曲线；拐角过渡、圆弧向心加速度都不模拟。数据不代表任何真实设备。

## 运行

需要 Windows 和 .NET 10 SDK：

```bash
cd demo
dotnet run --project src/AxisLabDemo
```

窗口打开后服务自动启动（默认端口 17800，只监听本机），点“打开查看器”会用默认浏览器打开 `http://localhost:17800/`，点“运行一次”或勾选“循环运行”就能在查看器里看到轨迹、出胶线和节拍。

| 窗口上的 | 作用 |
|---|---|
| 端口 / 启动服务 / 停止服务 | 本机遥测服务；端口被占用时会提示换一个 |
| 打开查看器 | 用默认浏览器打开查看器页面（页面随程序复制在输出目录 `viewer\`） |
| 保存录制… | 把到现在为止的全部数据存成 `.jsonl`，可在查看器里“打开录制…”回放 |
| 运行一次 / 循环运行 / 停止 / 速度 | 点胶循环；停止会把在途命令记为 `CANCELLED`、关阀；速度只是时间压缩，不改轨迹形状 |
| 预览 | 窗口里的 XY 俯视小图（出胶段加粗），细看用浏览器里的查看器 |

## 接入自己的程序

协议是 JSON Lines，字段见 [../docs/protocol.md](../docs/protocol.md)。`src/AxisLabDemo/Core/` 下两个文件不依赖 WinForms，可以直接拷走用：

```csharp
var hub = new DemoTelemetryHub(new[] { new DemoAxis(0, "X", "mm", 0, 200) });
using var server = new DemoTelemetryServer(hub, 17800, name => File.ReadAllBytes(Path.Combine(viewerDir, name)));
server.Start();                                  // 浏览器打开 http://localhost:17800/

hub.CommandStart(1, "MoveAbsolute", new[] { 0 }, "Flow", new[] { 0.0 }, "\"target\":50,\"velocity\":100");
hub.Axis(0, 12.5, "Moving", false);              // 运动过程中按需推送轴位置
hub.CommandEnd(1, true);
```

服务的安全约束（接入时请保留）：只监听 127.0.0.1、只读、只认本机 Host 和来源、客户端积压过多就断开它、回完响应后先读掉剩余请求再关连接（否则 Windows 上客户端会收到连接重置）。

## 目录

```
src/AxisLabDemo/
  Core/DemoTelemetryHub.cs      协议编码、历史、订阅（165 行）
  Core/DemoTelemetryServer.cs   本机 HTTP + WebSocket 服务（390 行）
  Core/DemoSimulator.cs         点胶循环仿真器（286 行）
  MainForm.cs, PreviewPanel.cs  界面（全部用代码创建，没有设计器文件）
tests/AxisLabDemo.Tests/        核心的测试，链接核心源文件，Linux 上也能跑
```

## 测试

```bash
cd demo
dotnet test tests/AxisLabDemo.Tests
```

覆盖：循环的命令顺序与起止位置、消息序号与时间递增、开关阀与停留时序、路径位置只增不减、中途取消（命令记 `CANCELLED`、阀关闭、轴停住）、梯形数值、历史上限与晚到订阅者、JSON 转义、服务（页面、会话头、WebSocket 实时推送、跑久后新连接补发全部历史且不被当作“太慢”断开、非本机 Host 与来源拒绝、POST 拒绝且不发连接重置、`/vendor/` 路径白名单）。
WinForms 窗口本身没有自动化测试。

## 许可证与第三方

[MIT](../LICENSE)，Copyright (c) 2026 fcf。`../vendor/three.min.js` 是 three.js r160（MIT，许可证文件在 `../vendor/three.LICENSE.txt`），已随程序复制到输出目录的 `viewer\vendor\`。界面和文档只有中文。
