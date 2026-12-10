# KiHan 服务端 (Naruto.Server) + 无头客户端

一个进程提供 HTTP 登录、WebSocket 网关、大厅匹配、kcp2k 战斗服与服务器权威校验；无头客户端 `KiHan.HeadlessClient` 在服务器本机模拟真实玩家走完整联机流程，用于联调、回归与压测。逻辑与协议代码来自客户端镜像 `ClientMirror/` (与 Unity 客户端同一份源码，改动记录见 [CLIENT_SYNC.md](CLIENT_SYNC.md))。

```
            HTTP :8080 (/api/login 等)        WS :9000 (/ws?token=)            UDP :8888 (kcp2k)
 客户端 ───────────────────────────────▶ 账号 ──▶ 网关 ──▶ 大厅 (匹配) ──CreateRoom──▶ 战斗服 (网络线程 battle-net)
                                                         ▲                         │ 确认帧 (按广播顺序)
                                                         └──── ReportGameResult ───┤
                                                                                   ▼
                                                                    校验线程池 (每房间一个 BattleSession)
```

## 目录

| 路径 | 内容 |
|---|---|
| `Naruto.Server/` | 服务端 (.NET 8)：`Account/` 账号与 HTTP、`Gateway/` WS 网关、`Lobby/` 大厅与匹配、`Battle/` 战斗服 (kcp2k、房间、确认帧合成)、`Validation/` 校验线程池、`Bench/` 校验器基准 |
| `KiHan.HeadlessClient/` | 无头客户端 (.NET 8 控制台) |
| `ClientMirror/` | 客户端镜像 (原样副本 + 记录在案的改动)；`KiHan.Logic.csproj` 编译逻辑层、共享协议与 Unity 替身 |
| `tests/Naruto.Server.Tests/` | 服务端纯逻辑单元测试 (确认帧合成器) |
| `tools/` | `local_server.sh` 本机联调、`acceptance.sh` 本机验收回归、`export_client_patches.sh` 导出镜像补丁、`vendor_client.sh` 更新镜像 |
| `CLIENT_SYNC.md` / `CLIENT_SYNC/patches/` | 镜像改动记录、补丁与对齐清单 |

## 构建与部署

需要 .NET 8 SDK。

```bash
dotnet build KiHan.sln -c Release
# 发布 (框架依赖)
dotnet publish Naruto.Server -c Release -o /opt/kihan/server
dotnet publish KiHan.HeadlessClient -c Release -o /opt/kihan/headless
```

运行目录需要：

- `server.json` (可选，缺省用内置默认值；模板在 `Naruto.Server/server.json`，发布时会复制到输出目录)；
- 逻辑数据包 `data/logic_data.json`：**正式环境必须是客户端在 Unity 中导出的数据包** (CLIENT_SYNC M-009)，与线上客户端包的 `data_hash` 一致；开发环境可用 `KiHan.HeadlessClient export-dev-pack data/logic_data.json` 生成代码构造的 3 个开发角色。

```bash
cd /opt/kihan/run
/opt/kihan/server/Naruto.Server --config server.json            # 前台运行，Ctrl+C / SIGTERM 优雅退出
/opt/kihan/server/Naruto.Server print-config                    # 打印生效的配置
```

防火墙放行 HTTP、网关 (TCP) 与战斗 (UDP) 端口。服务器在 NAT 后时把对外的 `ip:port` 写进 `PublicBattleAddr` (1007 `game_udp_addr`)，为空时客户端回退为「网关 IP + 鉴权返回的 udp_port」。

启动时会：加载数据包并预加载全部角色模板 (之后只读、永不清理)；数据包有问题 (逻辑版本不一致、JSON 解析与 Unity 导出不一致等) 时打印错误并**自动关闭权威模式**；kcp2k 参数与客户端共享常量不一致时告警。

本机联调 (后台启动 / 停止，端口可用 `KH_HTTP_PORT` / `KH_GATEWAY_PORT` / `KH_BATTLE_PORT` 覆盖)：

```bash
tools/local_server.sh start [--Key value ...]
tools/local_server.sh status
tools/local_server.sh stop
```

## 配置项

`server.json` 与命令行 `--Key value` (覆盖文件；嵌套用点号，如 `--Kcp.TimeoutMs 8000`)。

| 配置项 | 默认 | 说明 |
|---|---|---|
| `HttpPort` | 8080 | HTTP 登录服 (`/api/register`、`/api/login`、`/api/update_email`、`/api/update_password`、`/api/check_version`) 与本机管理接口 |
| `GatewayPort` | 9000 | WebSocket 网关 `ws://host:port/ws?token=` |
| `BattlePort` | 8888 | 战斗服 kcp2k UDP 端口 (也是网关鉴权 JSON 的 `udp_port`) |
| `PublicBattleAddr` | `""` | 1007 `game_udp_addr` (`ip:port`)；空则客户端回退为网关 IP + `udp_port` |
| `FrameWaitTimeoutMs` | 200 | 同一帧缺失输入的最长等待 (从该帧第一份输入到达起算)，超时复制缺失玩家上一帧输入填充 |
| `MaxInputLead` | 30 | 接受的输入帧号窗口 `[已确认 + 1, 已确认 + MaxInputLead]`，超出为非法包 |
| `MaxMatchFrames` | 18000 | 整场确认帧上限 (10 分钟 × 30 帧)，超过后按校验器当前状态强制结束 (reason 2) |
| `FrameResendIntervalMs` | 33 | 客户端 ack 落后时重发 2005 的最小间隔 |
| `IllegalPacketLimit` | 200 | 单个连接累计非法包超过即断开 |
| `EnterRoomTimeoutMs` | 15000 | kcp2k 连上后必须在此时间内进房 (2001) |
| `PrepareTimeoutMs` | 120000 | 建房后全员进房、提交阵容并准备的时限，超时未就绪方判负 (reason 1) |
| `ResultGraceMs` | 3000 | 校验器得出结果后等待各方 2006 的最长时间 (之后按校验器结果结算) |
| `MaxPingPerSecond` / `MaxEmojiPerSecond` | 10 / 3 | 每连接每秒 2012 / 2008 上限，超出计为非法包 |
| `Kcp.Mtu` / `NoDelay` / `Interval` / `FastResend` / `CongestionWindow` / `TimeoutMs` | 1200 / true / 10 / 2 / false / 10000 | kcp2k 参数，**须与客户端共享常量 `BattleNetConfig` 一致** (不一致启动告警)；`TimeoutMs` 即掉线判定 |
| `Kcp.SendWindowSize` / `ReceiveWindowSize` / `SocketBufferSize` | 256 / 256 / 4 MB | 服务端侧窗口与 socket 缓冲 |
| `ValidatorThreads` | 0 | 校验线程数，0 = CPU 核数 - 1 (至少 1)；房间按 `roomId % N` 固定在一个线程上串行执行 |
| `Authoritative` | true | 以服务器校验结果为准 (覆盖客户端 2006) |
| `LiveClientTag` | `""` | 线上客户端包对应的客户端 tag (客户端侧告知)。**与编译时镜像的 vendor tag 不同时权威模式不生效**：只记录不同步日志，结算取双方一致的 2006 |
| `LogicDataPath` | `data/logic_data.json` | 逻辑数据包 |
| `ReplayDir` | `replays` | 回放目录：`<日期>/room<房间>.khrp`，首次哈希不一致另存 `<日期>/desync/room<房间>-uid<uid>-f<帧>.khrp` |
| `DataDir` | `data` | 账号 (`accounts.json`) 与结算日志 (`game_results.jsonl`) |
| `AppVersion` | `1.0.0` | `/api/check_version` 接受的版本 (空 = 不检查) |
| `StatsLogIntervalSec` | 30 | 周期性统计日志 (房间、连接、确认帧、校验耗时 P50 / P99、校验线程忙碌率) |
| `LogFile` | `""` | 日志文件 (空 = 只输出到控制台) |

镜像的 vendor tag 在编译时从 `CLIENT_SYNC.md` 头部读取，写进程序集元数据，启动日志与 `/api/admin/stats` 会显示。

## 战斗协议要点

完整定义见镜像中的 [game_api.md](ClientMirror/Assets/Scripts/Managers/Network/game_api.md) 与 [client-api.md](ClientMirror/Assets/Scripts/Managers/Network/client-api.md)。

- 封包 `[CmdID u16 BE][Payload]`；2004 / 2005 / 2012 / 2013 走 kcp2k Unreliable (定长二进制，大端)，其余走 Reliable (protobuf)。服务器按命令号强制通道，走错通道计为非法包。
- 进房流程：2001 (携带网关签发的 `conn_id` / `conn_key` 与 `logic_version` / `data_hash`) → 2010 + 2002 → 双方阵容齐后广播 2011 → 全员准备后 2003。逻辑版本或数据哈希不一致返回 `-3005` 并在 500ms 后断开。
- 时钟由客户端驱动：服务器不按固定间隔推帧，帧 N 在全部在线玩家的 N 帧输入到齐时立即确认；从帧 N 第一份输入到达起超过 `FrameWaitTimeoutMs` 仍缺的玩家复制上一帧输入填充。
- 2005 发「客户端 ackFrame + 1」到最新确认帧 (单包 ≤ 64 帧，单次 ≤ 4 包)；有新帧立即发，客户端 ack 落后且距上次 ≥ 33ms 时重发。`inputAck` = max(连续收到的输入帧, 已确认帧)。
- 结算：服务器 `BattleMatch` 进入 `Finished` 后等各方 2006 (最多 `ResultGraceMs`)，按服务器结果下发 2007 (`winner_game_id`、`winner_uid`、`reason` 0 正常 / 1 对方掉线 / 2 超时) 并上报大厅；2006 只做比对与日志。掉线与超帧通过校验器屏障拿到「已广播的全部帧执行完」时的状态再裁决 (若对局在已确认帧内已结束，仍按 reason 0)。
- 超帧裁决：剩余可出战人数多者胜；相同比当前出战者血量 (定点数比较)；再相同平局。

## 服务器权威校验

- 每个房间一个 `BattleSession`，用 2011 的阵容构建 (与客户端相同的槽位、出生点、`HpMode.Normal`)，按确认帧**广播出去的顺序和内容**逐帧 Tick：网络线程先下发 2005，再把同一批帧投递给校验线程，不阻塞下发。
- 模板在启动时预加载，之后只读；房间固定在一个校验线程上，逻辑层没有跨线程共享的可变状态 (Unity 替身中的反射缓存已加锁)。`bench` 子命令验证「同一回放单房间跑 vs 100 房间并发跑哈希完全一致」。
- 客户端每 30 帧上报 2014，服务器与自己同帧的哈希比对；某玩家第一次不一致时记录 `[Desync]` (玩家、帧号、双方哈希) 并落盘一份回放，不中断对局。2006 胜者与最终结果不同记录 `[ResultMismatch]`。不同步的 uid 写进结算日志。
- 校验器抛异常时该房间停止校验，结算只能取双方一致的 2006 (否则平局)，日志为 ERR。

## 管理接口 (只允许本机访问)

- `GET /api/admin/stats`：运行统计 (逻辑版本、data_hash、镜像 tag、权威模式、在线、房间、确认帧、校验帧、校验耗时 P50 / P99、非法包、已上报结算数)。
- `GET /api/admin/room?id=N`：已结算房间的摘要 (结果、来源、结束帧、每 30 帧服务器哈希、每名玩家的填充 / 迟到 / 重复 / 非法输入、哈希比对、2006、RTT、回放路径)。无头客户端用它核对服务器哈希与填充统计。

## 无头客户端

```
KiHan.HeadlessClient [run] [选项]                         联机 (默认)
KiHan.HeadlessClient --verify-replay FILE [--data FILE]   离线重放回放，逐帧比对哈希与结果
KiHan.HeadlessClient export-dev-pack OUT                  导出开发数据包 (DevRoster)
```

联机流程与真实客户端一致：HTTP `/api/login` (密码 MD5；账号不存在自动注册) → `ws://<gateway>/ws?token=` 等 JSON 鉴权 (`conn_id` / `key` / `udp_port`) → 1001 (收到 1004 则 1003 建角后重发 1001) → 1005 → 1007 → 连战斗服 kcp2k → 2001 → 2010 + 2002 → 2011 → 2003 → 帧同步 → 本地结束时 2006 → 2007 → 1008 核对大厅结算 → 退出。

帧同步直接使用镜像中的 `LockstepClient` / `LockstepCore` (与 Unity 的 `LockstepManager` 同一份代码：1/30 秒累加器、输入延迟 2、确认帧未到停等、积压 > 2 帧追帧且每步最多 3 帧、每次 Update 最多 4 步、落后过多丢弃时间)；每个客户端按 60Hz「渲染帧」驱动，顺序与 Unity 相同 (`TickIncoming` → `Update(dt)` → `TickOutgoing`)；确认帧交给 `BattleSession.Tick`。

| 选项 | 说明 |
|---|---|
| `--http URL` / `--gateway HOST:PORT` | 登录服与网关 (默认 `http://127.0.0.1:8080`、`127.0.0.1:9000`) |
| `--data FILE` | 逻辑数据包 (须与服务器相同) |
| `--clients N` / `--rooms N` | 本进程客户端数 (默认 2) / 压测起 2N 个客户端，两两匹配 |
| `--input bot\|random\|idle\|replay` | 输入源：`MeleeBotBrain` 控制本方角色 / 定种随机 (`--seed N`，只由种子、客户端序号、帧号决定) / 不操作 / 按回放 (`--replay-file`) 中本方 game_id 的输入 |
| `--lineup IDS` | 阵容，如 `99001+dev_scroll,99002,99003` (默认数据包前 3 个角色) |
| `--loss P --delay MS --jitter MS --reorder P --dup P` | 网络损伤 (包在 kcp2k 的 UDP socket 外，两个方向各自施加；`--impair-dir up\|down` 只施加一个方向；`--net-seed`) |
| `--update-hz N` / `--time-scale X` / `--timeout-sec N` | 渲染帧频率 / 时间倍率 / 总超时 |
| `--record DIR` | 每个客户端录一份逐帧哈希回放 |
| `--tamper-result` / `--tamper-hash` (`--tamper-client K`) | 第 K 个客户端在 2006 谎报胜者 / 在 2014 上报假哈希 |
| `--fake-version V` / `--fake-data-hash H` | 进房时冒充不同的逻辑版本 / 数据包 (期望 -3005 并被断开) |
| `--freeze-at-frame N` (`--freeze-client K`) | 第 K 个客户端执行到第 N 帧后不再收发 (进程内模拟被杀) |
| `--quiet` | 只输出汇总 |

输出：每个房间一行 `[OK]` / `[FAIL]`，含确认帧、结果、最终哈希 (本端与服务器)，以及每个客户端的帧数、停等步数、追帧次数 / 帧数、丢弃时间次数、填充帧数 (服务器统计)、RTT、哈希比对、本地结果、大厅结算与网络损伤统计。逐项核对：2007 reason 0 时与本地结果一致；本端每 30 帧、结束帧与收到 2007 时的哈希与服务器一致；服务器没有记录本端不同步；大厅 `data_json.last_room` 为本局。任一不满足、超时或异常时退出码为 1。

## 回放格式

`BattleReplay` (镜像 `Assets/Scripts/Game/Data/BattleReplay.cs`，服务器、Unity 录制、无头客户端共用)，大端，字符串为 `[u16 字节数][UTF-8]`：

```
"KHRP" | u16 格式版本 (1) | str logic_version | str data_hash | i32 room_id | u8 来源 (0 服务器 / 1 Unity / 2 无头) | u8 玩家数
玩家数 × ( u32 uid | str 昵称 | u8 阵容人数 | 人数 × ( i32 character_id | str secret ) )
u32 帧数 | 帧数 × 玩家数 × [Joystick u8][Buttons u8]        (帧 1 起连续，按 game_id 排列)
u32 哈希数 | 哈希数 × ( u32 帧号 | u64 状态哈希 )             (帧号递增)
i32 胜者 game_id (-1 未结束 / 0 平局) | i32 结束原因 | i32 1P 血量 | i32 2P 血量 | u32 结束帧
str 备注 | u64 以上全部字节的 FNV-1a 64
```

服务器每局落盘：全部确认帧、每 30 帧的服务器哈希，以及结束帧 (或掉线 / 超帧裁决帧) 的哈希；备注为结果来源。`--verify-replay` 用同一份逻辑重放并逐个比对哈希、结束帧与胜者 (要求数据包 `data_hash` 与回放一致)。

## 测试

```bash
dotnet run -c Release --project tests/Naruto.Server.Tests          # 确认帧合成器单元测试
bash ClientMirror/Tests/LogicTests/run_all.sh                       # 镜像逻辑测试 (基线已知 Combat 2 项失败)
Naruto.Server bench --rooms 100 --games 16 [--save-replays DIR]     # 校验耗时 + 单房间 vs 并发哈希一致性 (在含 data/logic_data.json 的目录运行)
tools/acceptance.sh [2 3 4 5 6 7]                                   # 联机验收 (服务端须已启动)，约 15 分钟
```

## 压测数据

环境：4 核 Neoverse-N1 (arm64) 云服务器，.NET 8.0.34，Release。数据包为开发数据包 (DevRoster，代码构造的 3 个角色，data_hash `863441354ec466b5`)。**真实角色数据 (P2) 的判定盒、技能、生成物更多，拿到后要重测**：`Naruto.Server bench` 与 `tools/acceptance.sh 7`。

**校验器 (`Naruto.Server bench --rooms 100 --games 16`)**：用 `MeleeBotBrain` 生成 16 局，阵容与人数各不相同 (936 ~ 3088 帧)。

| 项 | 结果 |
|---|---|
| 单房间单线程 (每帧 Tick + 状态哈希，比线上每 30 帧算一次哈希更保守) | 33728 帧，每帧 **P50 4.5µs / P99 10.7µs**，平均 5.0µs，max 2.9ms (首帧 JIT)；196523 帧/秒 ≈ **单核约 6500 房间** (每房间 30 帧/秒) |
| 100 房间并发 (3 个校验线程，各房间交错投递) | 212984 帧，比对 7054 个哈希 + 结束帧 / 胜者 / 最终哈希，**不一致 0 个房间**；每帧 P50 2.3µs / P99 9.7µs |

**联机 (`--rooms 100`，200 个无头客户端与服务器在同一台机器上)**：

| 项 | bot 输入 (100 局相同) | random 输入 (`--seed 7`，100 局各不相同) |
|---|---|---|
| 结果 | 100 / 100 房间通过，用时 84s | 100 / 100 房间通过，用时 357s；1P 胜 45、2P 胜 45、平局 10；最终哈希 100 种 |
| 服务器校验耗时 (运行时统计，含 JIT 预热) | P50 6.1µs / P99 约 30µs | P50 8.1µs / P99 26.1µs |
| 校验线程忙碌率 | 约 1% | 约 1% |
| 服务器进程 CPU | — | 110.6 CPU 秒 / 357 秒 ≈ **0.31 核承载 100 个房间** (主要是 kcp2k 收发：200 个连接，每个连接每秒约 30 个 2004 和 30 个以上 2005) |
| 客户端 | 停等平均 1 步，RTT 12 ~ 16ms，填充 0 | 停等平均 3.5 步，RTT 平均 14ms (最大 19ms)，填充 0 |

结论：校验本身单核可承载约 6500 个房间，不是瓶颈；整体按网络与校验合计约每核 300 个房间估算 (本机测量，客户端与服务器争用同 4 核)。校验耗时的 max 偶有几十到一百多毫秒 (GC 或操作系统调度)，校验在广播之后异步执行，不影响下发。

## 验收 (第七节)

`tools/acceptance.sh [项 ...]` 一键执行 2~7 (服务端先用 `tools/local_server.sh start` 启动)，输出保存在 `run/acceptance/`。以下为本机最终一轮的结果 (端口 18080 / 19000 / 18888；9000 端口被本机其他容器占用)。

**1. 黄金对拍 —— 待客户端交付。** 需要客户端在 Unity 中导出的数据包 (M-009) 和录制的回放 (M-012)。拿到后执行：

```bash
KiHan.HeadlessClient --verify-replay <Unity 回放.khrp> --data <导出的 logic_data.json>
```

已用同一流程验证无头客户端录制的回放 (见第 2 项) 与服务器回放 (见第 7 项)。

**2. 2 个 bot 打完一整场 3v3**：`KiHan.HeadlessClient --input bot --record run/acceptance/02_records`

```
[OK] 房间 1002 | 确认帧 2520 | 结果 2P 胜 reason 0 (结束帧 2518) | 最终哈希 dc181d91b58f55cc@2518 服务器 dc181d91b58f55cc | c2(1P uid 10615) 帧 2518 停等 1 追帧 0次/0帧 丢时 0 填充 0 RTT 12ms 哈希 84/84 本地 2P 胜 大厅已结算 | c1(2P uid 10616) 帧 2518 停等 1 追帧 0次/0帧 丢时 0 填充 0 RTT 16ms 哈希 84/84 本地 2P 胜 大厅已结算
--verify-replay 02_records:  VERIFY OK: 回放 2 个，不一致 0 个 (每个回放 2518 个逐帧哈希)
大厅 game_results.jsonl: {"room_id":1002,"winner_game_id":2,"winner_uid":10616,"reason":0,"source":"server","desync_uids":[],"end_frame":2518}
```

双方每 30 帧的 2014 哈希与服务器一致 (84/84)，2007 结果与双方 2006 一致，大厅已收到结算。

**3. 损伤网络**：`--input bot --loss 0.2 --delay 80 --jitter 30 --reorder 0.05 --dup 0.02` (两个方向都施加)

```
[OK] 房间 1003 | 确认帧 2524 | 结果 2P 胜 reason 0 (结束帧 2518) | 最终哈希 dc181d91b58f55cc@2518 服务器 dc181d91b58f55cc | c2(1P uid 10617) 帧 2524 停等 4548 追帧 0次/0帧 丢时 0 填充 5 RTT 193ms 哈希 85/85 本地 2P 胜 大厅已结算 损伤 上行丢 1754/8533 下行丢 1887/9417 乱序 770 重复 281 | c1(2P uid 10618) 帧 2522 停等 4543 追帧 0次/0帧 丢时 0 填充 4 RTT 214ms 哈希 85/85 本地 2P 胜 大厅已结算 损伤 上行丢 1667/8496 下行丢 1904/9433 乱序 737 重复 266
```

约 20% 的包被丢弃时对局仍正常打完，没有不同步，追帧与丢弃时间都为 0。服务器为两名玩家分别填充 5 帧和 4 帧，结果与无损伤时相同。

停等 4548 步按逻辑步 (1/30 秒) 计，约 152 秒。客户端固定输入延迟 2 帧、不预测，帧 N 的输入在执行帧 N-3 时发出，所以每个 RTT 最多推进约 3 帧。RTT 约 200ms 时逻辑帧率上限约 15 帧/秒，加上丢包实测约 10.6 帧/秒：84 秒的对局实际用了 238 秒，玩家会感到明显变慢。这是客户端帧同步设计 (`LockstepManager`) 在高延迟下的行为，无头客户端照搬、未改；RTT 超过约 100ms 就会出现。是否改为按 RTT 自适应输入延迟由客户端侧决定 (会改变 `LockstepManager` 语义，需双方同时改)。

**4. 对局中 kill -9 一个客户端**：两个进程各 `--clients 1`，20 秒后 `kill -9` 其中一个

```
kill -9 于 00:54:41.809
[OK] 房间 1004 | 确认帧 700 | 结果 1P 胜 reason 1 (结束帧 700) | 最终哈希 bd06e3ff715ed96e@700 服务器 bd06e3ff715ed96e | c1(1P uid 10619) 帧 700 停等 185 追帧 0次/0帧 丢时 0 填充 0 RTT 12ms 哈希 24/24 大厅已结算
00:54:51.807 INF [battle] 连接 1150273121 kcp2k 超时: ... Connection timed out after not receiving any message for 10000ms. Disconnecting.
00:54:51.807 INF [room] 房间 1004 h39628a5c217bde5(10620) 对局中掉线 (帧 700)
00:54:51.810 INF [room] 房间 1004 结算: reason OpponentDisconnected，胜者 game_id 1 (uid 10619)，来源 rule，结束帧 700 ...
存活方从 kill 到退出 10.1s
```

被杀的一方停止输入后，服务器按 `FrameWaitTimeoutMs` 为它填充，对局继续推进，直到 kcp2k 判定超时 (10 秒)。存活方收到 2007 (reason 1)；它在第 700 帧的状态哈希与服务器的裁决帧哈希一致。大厅已结算 (`reason 1`，`source rule`)。

**5. 篡改客户端**：`--input bot --tamper-result --tamper-hash --tamper-client 1`

```
[OK] 房间 1005 | ... 结果 2P 胜 reason 0 (结束帧 2518) | 最终哈希 dc181d91b58f55cc@2518 服务器 dc181d91b58f55cc | ...
WRN [desync] [Desync] 房间 1005 hd2f5b66_1(10621) game_id 2 帧 30 哈希不一致: 客户端 1b79b4c189f45574，服务器 1a5af1a6005f989b，回放 .../replays/20261210/desync/room1005-uid10621-f30.khrp
INF [room] 房间 1005 hd2f5b66_1(10621) 上报 2006: 胜者 game_id 1，血量 0 / 5
WRN [desync] [ResultMismatch] 房间 1005 hd2f5b66_1(10621) game_id 2 上报胜者 1 (血量 0 / 5)，最终结果 2 (来源 server，血量 0 / 5)
INF [room] 房间 1005 结算: reason Normal，胜者 game_id 2 (uid 10621)，来源 server ...
大厅 game_results.jsonl: {"room_id":1005,"winner_game_id":2,"winner_uid":10621,"reason":0,"source":"server","desync_uids":[10621],"end_frame":2518}
```

篡改方第一次哈希不一致时服务器记录日志并落盘回放，对局不中断。它在 2006 中谎报自己输，结果仍按服务器裁决 (2P 胜)。不同步的 uid 写进了结算记录。

**6. 版本 / 数据包不一致**：`--fake-data-hash deadbeefdeadbeef` 与 `--fake-version 999`

```
[OK] 房间 1108 | c1(0P uid 10828) 进房 -3005 (符合预期，已被断开) | c2(0P uid 10827) 进房 -3005 (符合预期，已被断开)
[OK] 房间 1109 | c1(0P uid 10829) 进房 -3005 (符合预期，已被断开) | c2(0P uid 10830) 进房 -3005 (符合预期，已被断开)
01:09:45.746 WRN [battle] 连接 1150223398 (127.0.0.1:27209) 进房 1108 逻辑不一致: logic_version 1 / data_hash deadbeefdeadbeef，服务器 1 / 863441354ec466b5，返回 -3005 并断开
```

无头客户端要求收到 -3005 后 5 秒内被服务器断开 (实际 500ms)。双方都没进房的房间在 `PrepareTimeoutMs` 后结算为未开局。

**7. `--rooms 100` 并发**：`--input random --seed 7 --rooms 100 --quiet`，然后把这 100 局的服务器回放逐个离线单房间重放，再跑 `Naruto.Server bench`

```
汇总: 200 个客户端，100 个房间，失败房间 0，用时 355.5s
--verify-replay 07_server_replays:  VERIFY OK: 回放 100 个，不一致 0 个，用时 2572ms
BENCH OK: 100 房间并发与单房间重放哈希完全一致；单核约 6551 房间 (P50 4.5us / P99 10.7us 每帧)
```

联机时每个房间都比对了双方 2014 与服务器哈希、2007 与本地结果、大厅结算。服务器回放在单房间离线重放下，每 30 帧的哈希、结束帧与胜者全部一致，说明并发校验没有改写共享模板。校验耗时见上节。

**其他兜底** (不在第七节，已手动验证)：

- `--no-report` (双方都不发 2006)：服务器在校验器结束后等满 `ResultGraceMs` (3 秒) 按自己的结果结算，来源 server。
- `--MaxMatchFrames 900`：确认帧达到上限后强制结束。校验器裁决「回合 2，剩余 2 / 2，血量 955 / 0」，1P 胜，reason 2，大厅已结算。此时客户端执行到第 898 帧就收到 2007，没有同帧哈希可比，汇总行显示「服务器 -」；周期哈希 29/29 一致。
