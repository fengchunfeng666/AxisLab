# 遥测协议 `axislab-telemetry/1`

查看器不关心数据从哪来：只要程序按这个协议推送，就能看。协议是 **JSON Lines**，一行一条；实时（WebSocket，一帧可含多行，用换行分隔）和录制文件（`.jsonl`）是同一种格式。

## 通用规则

- 第一条必须是 `session`。之后的每条消息都有递增的 `seq` 和 `t`（会话开始后的微秒，不减）；`session` 没有 `seq`。
- 位置是**实际位置**；单位在 `session.axes[].unit` 里。
- 命令成对：每条 `cmdStart` 都要有一条同 `id` 的 `cmdEnd`，取消也要发（`ok:false`、`code:"CANCELLED"`）。
- 查看器不下发任何东西：连上之后它发来的数据一律忽略。

## 消息

| type | 何时发 | 字段 |
|---|---|---|
| `session` | 每次连接、录制文件第一行 | `schema`（固定 `axislab-telemetry/1`）、`sessionId`、`startedAt`、`source`（来源说明）、`controller`、`simulated`（**如实填**：仿真 / 虚拟卡为 true，查看器据此标“仿真”或“实机”）、`timeScale`、`pollIntervalMs`、`t`、`axes[]`：`no`、`name`、`unit`、`min`、`max`（软限位，可为 null） |
| `axis` | 轴位置或状态变化 | `seq`、`t`、`axis`（轴号）、`cmd`（指令位置）、`act`（实际位置）、`state`（`Disabled`、`Standstill`、`Homing`、`Moving`、`Stopping`、`ErrorStop`）、`inPos`、`alarm`、`servo`、`src`（`event` 推送 / `poll` 轮询） |
| `cmdStart` | 一条运动命令开始 | `seq`、`t`、`id`、`kind`（`MoveAbsolute`、`MoveRelative`、`Home`、`Jog`、`Path`…）、`axes[]`、`source`（谁下的：手动、流程…）、`start[]`（开始时各轴位置，不知道填 null）、单轴命令可带 `target` / `distance` / `velocity`、路径命令带 `path` |
| `cmdEnd` | 命令结束 | `seq`、`t`、`id`、`ok`、`code`、`message` |
| `proc` | 工艺动作 | `kind`：`valve`（`on`，开关阀）、`dwell`（`phase` 为 `start` / `end`，`ms`）、`wirePull`（`phase`，拉丝）；可带 `label` |
| `timeScale` | 仿真时间倍率变化 | `factor`；不为 1 时查看器提示“节拍不可用” |
| `dropped` | 发送方因积压丢了轴采样 | `count`（累计） |

### 插补路径 `path`

`cmdStart.kind` 为 `Path` 时带上几何，查看器据此画规划路径：

```json
"path":{"group":"Dispense:XY","feed":60,"acc":600,"dec":600,
  "steps":[{"k":"line","to":[125,25]},
           {"k":"arc","to":[145,45],"c":[125,45],"cw":false},
           {"k":"dwell","ms":180}]}
```

- `steps[].k`：`line`（`to` 终点）、`arc`（`to` 终点、`c` 圆心、`cw` 是否顺时针，XY 平面）、`dwell`（`ms`）、`out`（`no` 输出号、`on`，路径里的同步输出，例如开关阀）。每步可带自己的 `feed`。
- 每步的起点是前一步的终点；第一步的起点是 `cmdStart.start`。`to` 里的坐标顺序与 `cmdStart.axes` 一致，不涉及的轴填 null。
- 按位置比较等距打点时另带 `pulse`：`no`、`start`（第一个点离起点多远）、`interval`、`count`、`widthUs`。
- 路径外开关阀就发 `proc`（`kind:"valve"`）；路径内用 `out` 步骤。两种查看器都认。

## 本机服务约定

数据源程序如果自己提供网页和 WebSocket，请遵守下面这些（演示程序的 `DemoTelemetryServer` 是一份参考实现）：

| 路径 | 内容 |
|---|---|
| `GET /` | 查看器页面 `index.html` |
| `GET /vendor/名称.js` | 页面附带脚本（three.js），只认单层 `.js` 文件名，不能有路径或 `..` |
| `GET /api/session` | 会话头 |
| `GET /api/recording.jsonl` | 会话头 + 保留的历史，即当前录制 |
| `GET /ws` | WebSocket：先发会话头和历史，再实时推送 |

- **只监听 127.0.0.1，只读**（非 GET 回 405）；只接受 `Host` 为 `localhost` / `127.0.0.1` / `::1` 的请求，浏览器来源（`Origin`）只认本机页面或本地文件，防止被别的网页读到数据。
- 客户端发来的 WebSocket 数据一律忽略，只处理关闭和 ping。
- 客户端积压过多（实现里用 2 万条）就断开它，不要让它拖住数据源；**连接时一次补发的会话头和历史不算积压**，否则程序跑久了新连接一连上就被断开。
- 回完普通 HTTP 响应后，先关发送方向，再把请求里剩下的数据读掉（限大小、限时间）才关连接；直接关会让 Windows 上的客户端收到“连接被重置”。
- 默认端口 17800；端口被占用时给出提示，不要让数据源程序因此退出。

## 查看器怎么用这些数据

- 速度、加速度由位置采样差分得到，只供看趋势；Jerk 不提供。
- 节拍是 `cmdStart` 到 `cmdEnd` 的时间差，用的是 `t`，所以 `t` 要用数据源自己的单调时钟，不要用会被校时影响的系统时间。
- 模拟出胶只是示意：阀开着时针头走过的地方画成胶线，原地开阀画成胶点，不是胶量的物理模拟。
