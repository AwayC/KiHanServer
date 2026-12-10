# CLIENT_SYNC — 客户端镜像改动记录

服务端仓库在 `ClientMirror/` 维护客户端代码的镜像。镜像里的每一处改动都记录在这里，并能导出成可直接在客户端仓库 `git apply` 的补丁，客户端侧照着它反向对齐。

## 基线

| 项 | 值 |
|---|---|
| 当前 vendor tag | `server-base-v1` |
| 客户端提交 | `cb303b40a1367a76b182834601dd2adcde20cb5c` |
| vendor 提交 (`client-vendor`) | `d26b153` (`vendor: client server-base-v1 cb303b40a1367a76b182834601dd2adcde20cb5c`) |
| 基线合并提交 (主分支) | `9619ad5` |
| 基线 `run_all.sh` | Combat 2 项失败 (「起跳后落地触发 onLand」「落地前移 0.9 后惯性清零」，客户端遗留问题)，其余全部通过 |

镜像路径 (相对客户端仓库根，原样副本，不含 `.meta`)：`.agents/`、`Assets/Scripts/`、`Assets/Editor/`、`Tests/LogicTests/`、`.editorconfig`、`.gitattributes`、`.gitignore`、`action_template.json`、`example.json`、`skills_example.json`、`spawns_example.json` (Combat 场景 14 读取仓库根的 `action_template.json`)。

## 规则

1. `client-vendor` 分支只放客户端 tag 的原样副本，永不修改；用 `tools/vendor_client.sh <客户端仓库> <tag>` 生成 `vendor: client <tag> <sha>` 提交，再合并进主分支。
2. 镜像改动只在主分支做，一次改动一个提交，提交信息以 `mirror: M-编号` 开头，同一提交在本文件追加一条记录；镜像改动不混进服务端提交。
3. 记录的「提交」字段在改动提交之后由 `tools/export_client_patches.sh --fill-sha` 回填 (提交无法包含自身的 sha)；导出脚本按提交信息 `mirror: M-编号` 查找提交。
4. 补丁：`tools/export_client_patches.sh` 输出到 `CLIENT_SYNC/patches/`，每条记录一个 `M-编号.patch` (逐条审阅)，另有汇总补丁 `all-vs-<vendor tag>.patch` (= `git diff client-vendor HEAD --relative=ClientMirror`，以它为准在客户端 tag 上 `git apply`)。
5. 客户端发布新 tag：`tools/vendor_client.sh` → 合并进主分支 (冲突以客户端为准，镜像改动在新代码上重做并在记录中写明) → 已对齐的记录标「已对齐 @<tag>」→ `git diff client-vendor -- ClientMirror` 只剩未对齐的记录 → 重跑 `run_all.sh`、`--verify-replay` 与受影响的验收项。

## 记录

## M-001 Unity 替身补全：组件生命周期与 JsonUtility (P4)
- 提交: eec6a7e            - 补丁: CLIENT_SYNC/patches/M-001.patch
- 类型: 替身与工程
- 文件:
  - 修改 `Tests/LogicTests/Stubs/UnityStubs.cs`
  - 新增 `Tests/LogicTests/Stubs/JsonUtilityStub.cs`、`Tests/LogicTests/Stubs/AssetStubs.cs`
  - 新增 `Tests/LogicTests/Headless/Headless.csproj`、`Tests/LogicTests/Headless/HeadlessTest.cs`
  - 修改 `Tests/LogicTests/run_all.sh`、`Tests/LogicTests/run_all.ps1`、`.agents/testing.md`
- 原因: 无头客户端与服务器校验器要在没有 Unity 的进程里用 `CharacterFactory` 组装角色 (`new GameObject` + `AddComponent` + `SetActive(true)`，`CharacterObj.Awake()` 调 `SyncInputToAction()`)，并用 `JsonUtility` 解析角色配置；原替身 `AddComponent` / `SetActive` 不存在、`JsonUtility.FromJson` 返回 `default`。
- 行为变化: 只影响替身 (不进入游戏)。`GameObject` 默认激活、`AddComponent` 返回实例并按 Unity 时机调用 `Awake` / `OnEnable`、`GetComponent` 在所属对象上查找、`Behaviour.enabled` 默认 true、`ScriptableObject.CreateInstance`、`TextAsset(string)`；`JsonUtility.FromJson / FromJsonOverwrite / ToJson` 按 Unity 序列化规则实现 (见 testing.md 二.5.5)；`Debug.Sink` 为宿主可选日志出口；新增 `KiHan.Asset.AssetManager` 替身。
- 验证: `run_all.sh`：Compile 0 警告 0 错误；新增 `Headless` 全部通过 (生命周期 10 项、JsonUtility 字段规则与 null 规范化、`action_template.json` 经 JsonUtility 加载 8 个动作且 `onLand` 实例化为 Keep)；Combat 仍为基线的 2 项已知失败，其余通过。
- 客户端侧要做: 直接 apply (`Tests/` 在 `Assets` 之外，不需要 `.meta`)。JsonUtility 替身与 Unity 的一致性在拿到 P2 数据包后由解析一致性检查 (DTO 转储哈希，M-009) 自动复核。

## M-002 逻辑层类库工程 KiHan.Logic.csproj，CharacterFactory 纳入无头编译
- 提交: c6d58d2            - 补丁: CLIENT_SYNC/patches/M-002.patch
- 类型: 替身与工程
- 文件:
  - 新增 `KiHan.Logic.csproj`
  - 修改 `Tests/LogicTests/LogicSources.props` (加入 `Game/Core/CharacterFactory.cs`、`Config/CharacterManifest.cs`、`Config/CharacterRegistry.cs`、`Config/SecretScrollRegistry.cs`、`Config/PlayerLoadout.cs`)
  - 修改 `.gitignore` (放行根目录的 `KiHan.Logic.csproj`；原规则 `*.csproj` 会忽略它)
  - 修改 `Tests/LogicTests/Headless/HeadlessTest.cs`、`.agents/testing.md`
- 原因: 无头客户端与服务器以 `ProjectReference` 引用同一份逻辑代码；开局按角色 ID 装配角色要用 `CharacterFactory` (模板构建、秘卷、生成物池)，它依赖角色包清单与两张注册表。
- 行为变化: 无 (只新增编译工程与测试范围，游戏代码未改)。
- 验证: `dotnet build KiHan.Logic.csproj` 0 警告 0 错误；`run_all.sh` Compile 0 警告 0 错误，`Headless` 新增场景 5 (代码构造清单 → `BuildTemplate` 得到 8 个动作 / 8 个动画、暴击参数取清单默认值；`CreateSpawn` 装配后 Awake 同步输入组件) 通过；Combat 仍为 2 项已知失败，其余通过。
- 客户端侧要做: 直接 apply。根目录的 `KiHan.Logic.csproj` 不在 `Assets/` 下，Unity 不导入、不需要 `.meta`；Unity 重新生成解决方案时不会包含它，属正常。

## M-003 注册表注入接口 + 代码构造的开发角色包 (DevRoster)
- 提交: 5e02342            - 补丁: CLIENT_SYNC/patches/M-003.patch
- 类型: 数据
- 文件:
  - 修改 `Assets/Scripts/Config/CharacterRegistry.cs`、`Assets/Scripts/Config/SecretScrollRegistry.cs` (新增 `SetInstance`)
  - 新增 `Tests/LogicTests/Shared/DevRoster.cs`
  - 修改 `Tests/LogicTests/Headless/Headless.csproj`、`Tests/LogicTests/Headless/HeadlessTest.cs`
- 原因: 无头环境没有资源系统，角色注册表与秘卷表必须由加载器构造后注入，`CharacterFactory.Create(id)` / `IsKnown` / 秘卷替换才能按角色 ID 工作；真实数据包 (P2) 到手前，用代码构造的开发角色包打通无头客户端与服务器流程。
- 行为变化: 无。`SetInstance` 只在无头环境调用，游戏中注册表仍在首次访问时从资源加载。`DevRoster` 只在测试与服务端开发模式使用：3 个角色 (99001 近战、99002 远程、99003 以 99001 为基础包的重型) + 秘卷 `dev_scroll`，配置为 JSON 文本，走 JsonUtility + DTO.ToRuntime 与 `CharacterFactory.BuildTemplate` 的正式路径。
- 验证: `Headless` 场景 6：注入后 3 个角色可用；近战模板 17 个动作 / 5 个技能 / 1 个生成物 / 1 个 Buff；重型继承基础包技能与生成物、普攻 1 覆盖为 80；佩戴秘卷后秘卷技能 CD 为 LOGIC_FPS×15 帧且模板不变；两个人机对打 900 帧双方掉血并产生生成物，全程无报错。`run_all.sh`：Combat 2 项已知失败，其余通过。
- 客户端侧要做: 直接 apply (只加方法，无 Unity 资源变动)。

## M-004 逻辑状态哈希 BattleStateHash (P3)
- 提交: 0f4b90b            - 补丁: CLIENT_SYNC/patches/M-004.patch
- 类型: 逻辑 (行为不变)
- 文件:
  - 新增 `Assets/Scripts/Game/Core/BattleStateHash.cs` (需在 Unity 生成 .meta)
  - 修改 `Tests/LogicTests/LogicSources.props`、`Tests/LogicTests/run_all.sh`、`Tests/LogicTests/run_all.ps1`、`.agents/testing.md`
  - 新增 `Tests/LogicTests/Session/Session.csproj`、`Tests/LogicTests/Session/SessionTest.cs`
- 原因: 服务器校验器与客户端逐帧比对逻辑状态 (2014 StateHashReport、回放每帧哈希)；结构性改动 (P1 抽出 BattleSession) 前后要用逐帧哈希证明行为不变，所以先于 P1 落地。`BattleSession.ComputeStateHash()` (M-005) 调用它。
- 行为变化: 无 (只读逻辑状态)。算法：FNV-1a 64 (offset 14695981039346656037，prime 1099511628211)，整数小端字节输入，FP 取 `RawValue`，字符串为长度 + UTF-16 码元 (null 记长度 -1)，不用 `GetHashCode`。覆盖：`World.FrameId`、`NextEntityId`；对局 `LineupSize / Phase / PhaseTick / Round / RemainingTicks / P1Index / P2Index / RoundResult / EndReason / Result`；按 EntityId 升序的每个角色与生成物：`EntityId / CharacterId / TeamId / InputSlot`、位置与速度 (x / y / z、`VelocityX / Y / Z`、`GravityScale`)、`Hp / maxHp / IsDead`、当前动作 id 与 `ActionSerial`、朝向、动画 key / 已播帧 / 切片步 / 步内帧 / 定格、`Hurt / StunTicks / LieTicks / InvincibleTicks / BanishTicks / IsPhantom`、抓取 / 被抓 / 放逐者 EntityId、技能数 / 查克拉 / 上限 / 释放中技能 / 每个技能 CD 与换段窗口、生成物 id / 寿命 / 回收中 / 主人 / 来源技能、Buff (id / 剩余帧 / 层编号)。
- 验证: `Session` 场景 1：两个相同的开发角色对打世界 1200 帧逐帧哈希一致；第 200 帧起改变 P1 输入后哈希在第 206 帧分叉；1200 帧出现 1200 个不同值。场景 2：重复计算结果相同；对局阶段帧参与；血量改变最小精度即改变哈希；预热后 1000 次计算托管分配 0 bytes。`run_all.sh`：Combat 2 项已知失败，其余通过。
- 客户端侧要做: apply 后在 Unity 生成 `BattleStateHash.cs.meta`。哈希只读状态，不影响对局。

## M-005 抽出对局会话 BattleSession，BattleManager 只保留表现 (P1)
- 提交: c840826            - 补丁: CLIENT_SYNC/patches/M-005.patch
- 类型: 逻辑 (行为不变)
- 文件:
  - 新增 `Assets/Scripts/Game/Core/BattleSession.cs` (需在 Unity 生成 .meta)
  - 修改 `Assets/Scripts/Game/Core/BattleManager.cs`
  - 修改 `Tests/LogicTests/LogicSources.props`、`Tests/LogicTests/Session/Session.csproj`、`Tests/LogicTests/Session/SessionTest.cs`
  - 新增 `Tests/LogicTests/Session/ReferenceBattle.cs`
- 原因: 无头客户端与服务器校验器要用与客户端完全相同的开局与逐帧流程，但 `BattleManager` 是 MonoBehaviour，逻辑与表现混在一起，无法在 Unity 之外编译。
- 行为变化: 无。逻辑原样移入纯 C# 的 `KiHan.Logic.BattleSession`：
  - 开局 (`CreateMatch` / `CreateTraining`)：建 `BattleWorld` 与 `SpawnPool`，登记秘卷 Buff；3v3 按 P1 → P2 阵容顺序预建 (生成物实例 + 角色 Buff)；按槽位生成 P1 / P2 (EntityId = 阵营 = 输入槽位 = game_id，出生点 (-2,0,0) / (2,0,0)，2P 朝左)；训练场创建 `TrainingSession`。
  - 每帧 (`Tick`)：`World.InputLocked = Match.InputLocked` → 训练场 `BeforeTick` → `World.Tick` → 训练场 `AfterTick` → `Match.Tick` → `TakeSwap` 换人 (清生成物、查克拉继承、留场者回出生点) → 结束判定。
  - 新增 `ComputeStateHash()` (调 M-004)、`WinnerSlot`、`HpOf(slot)`。
  - 表现通过 `IBattleSessionView` 在原来的位置同步回调：模板预建 → `PreloadActionEffects`，生成 → `SpawnView`，换下 → 注销并销毁视图与对象。`Tick` 返回 `BattleTickEvents` (换人 / 结束 / 训练场瞬移)，`BattleManager` 据此更新本机角色、`RosterVersion`、人机复位、视图对齐，联机 `ReportGameOver`。
  - `BattleManager` 的公开 API (World / Match / Training / P1 / P2 / 阵容 / LocalSlot / LocalCharacter / RosterVersion / SecretOf / CurrentLoadout 等) 全部保留，改为委托给 `Session`；新增 `Session` 属性。
  - 唯一可见差异：`SceneManager.InitWorld` 改在建世界之前调用 (它只预载特效、建伤害数字池，与世界无关)；未接入角色的警告日志前缀改为 `[BattleSession]`。
- 验证: `ReferenceBattle` 把基线 `BattleManager` 的逻辑部分 (LoadBattle / Prewarm / SpawnPlayer / OnBattleTick / TickMatch / SwapFighters / ReplaceFighter) 逐行转写，只去掉表现调用。与 `BattleSession` 喂同一组输入，逐帧比对 `BattleStateHash`，全部一致：

  | 场景 | 结束帧 | 回合 | 换人 | 胜者 | 最终哈希 |
  |---|---|---|---|---|---|
  | 3v3 人机对打 | 3004 | 5 | 4 | 1 | d2b844165fa4b275 |
  | 3v3 随机输入 seed 7 | 10650 | 5 | 4 | 2 | e4a5bd02219952fb |
  | 3v3 随机输入 seed 20261209 | 8520 | 4 | 3 | 1 | 70ae9d28fb653cda |
  | 2v3 人机对打 | 1856 | 3 | 2 | 1 | a9967ace63b4f90a |
  | 1v1 镜像 | 866 | 1 | 0 | 0 (平局) | 8808788b6f95fdd9 |

  - 训练场 (无限血、自动攻击、每 300 帧瞬移) 1200 帧逐帧一致，瞬移事件一致。
  - 上报结果 (胜者、双方血量) 一致；结束事件只给出一次；表现回调的次数与顺序 (先移除后生成) 正确。
  - `BattleManager` 无法在 Unity 外运行：用一次性签名替身 (覆盖 GameFlow / LockstepManager / SceneManager / ViewManager 等) 分别编译基线版与新版，两者均 0 错误 0 警告。
  - `run_all.sh`：Combat 2 项已知失败，其余通过。
- 客户端侧要做: apply 后需 Unity 处理。
  - 生成 `BattleSession.cs.meta`。
  - 若 xLua 生成代码里包含 `BattleManager` 的包装 (XLuaGenConfig 列了该类型)，重新执行 Generate Code。
  - Unity 验证：训练场、换人 / 换秘卷重开、人机 3v3 换人 (视图对齐、HUD 重新绑定)、联机结算上报。
  - 客户端 apply 前后用同一黄金回放复核 (P7 录制的回放逐帧哈希不变)。

## M-006 Protobuf 工具：跳过未知字段、uint32 / uint64、截断报错
- 提交: c07b8ec            - 补丁: CLIENT_SYNC/patches/M-006.patch
- 类型: 协议
- 文件:
  - 修改 `Assets/Scripts/Managers/Network/ProtoUtil.cs`、`Assets/Scripts/Managers/Network/GameMessages.cs`、`Assets/Scripts/Managers/Network/LobbyMessages.cs`
  - 修改 `Tests/LogicTests/LogicSources.props`、`Tests/LogicTests/run_all.sh`、`Tests/LogicTests/run_all.ps1`、`.agents/testing.md`
  - 新增 `Tests/LogicTests/Protocol/Protocol.csproj`、`Tests/LogicTests/Protocol/ProtocolTest.cs`
- 原因:
  - 本次协议要在 2001 / 2007 / 1007 上新增字段，并新增 uint64 字段 (2014 哈希)。
  - 基线 `ProtoReader` 不跳过不认识的字段：读到新增字段时把字段值当成下一个 tag，后面全部错位。
  - 截断数据也不报错，静默得到错误的值。服务器解析的是不可信数据，必须能识别非法包。
  - 服务器与无头客户端要复用同一份消息定义，所以协议源码加入 `LogicSources.props` (`KiHan.Logic` 与 netstandard2.1 编译检查都覆盖)。
- 行为变化:
  - 编码不变：现有消息的输出逐字节相同 (用基线 `ProtoUtil` 编译同一组消息对比)。
  - 新增 `WriteUInt32` / `WriteUInt64` / `WriteBool` / `WriteMessageAlways`、`ReadUInt32` / `ReadUInt64` / `ReadBool`、`SkipField(wireType)` (varint / 64 位 / 长度前缀 / 32 位)。
  - 全部现有消息的解码循环在最后加 `else reader.SkipField(wireType)`。
  - 数据截断、长度越界、varint 超过 10 字节、group / 非法 wire type、字段号 0 时抛 `InvalidDataException` (基线为静默返回错误值)。
  - `ProtoReader(null)` 视为空数据。
- 验证: `Protocol` 场景 1~4：
  - 编码与基线一致 (`EnterRoomReq` / 负数 int32 的 `GameOverReq` / `EmojiReq`)。
  - 各 wire type 的未知字段 (含嵌套消息内) 被跳过，已知字段正确；`GameOverNtf` 带新增字段 3 / 4 时旧字段正确。
  - 5 类非法数据抛 `InvalidDataException`；空 payload 得到默认值。
  - uint32 / uint64 / bool 往返正确。
  - `run_all.sh`：Combat 2 项已知失败，其余通过 (含 netstandard2.1 编译检查)。
- 客户端侧要做: 直接 apply (纯 C#，无新增 Unity 资源)。注意：收到格式错误的包时 `Deserialize` 现在会抛异常，原来是静默解析出错误值。

## M-007 共享战斗协议 Battle/ (P5)：帧包编解码、冗余窗口与 ack、帧同步核心、2001~2014 消息
- 提交: 1d198ea            - 补丁: CLIENT_SYNC/patches/M-007.patch
- 类型: 协议
- 文件:
  - 新增 `Assets/Scripts/Managers/Network/Battle/BattleProtocol.cs`、`BattlePackets.cs`、`FrameRedundancy.cs`、`LockstepCore.cs`、`PingTracker.cs` (需在 Unity 生成 .meta，含 `Battle` 目录)
  - 修改 `Assets/Scripts/Managers/Network/GameMessages.cs`、`Assets/Scripts/Game/GameConfig.cs`
  - 修改 `Tests/LogicTests/LogicSources.props`、`Tests/LogicTests/Protocol/Protocol.csproj`、`Tests/LogicTests/Protocol/ProtocolTest.cs`
  - 新增 `Tests/LogicTests/Protocol/ReferenceLockstep.cs`
- 原因: Unity 客户端、无头客户端、服务器三方共用同一份协议代码 (任务第四节)；无头客户端必须与 `LockstepManager` 的节奏逐条一致，所以把节奏抽成纯 C# 核心共用。
- 行为变化: 本条只新增共享代码，Unity 客户端的网络行为不变 (P6 / M-009 才切换)。
  - 外层：每条消息 `[CmdID u16 BE][Payload]`，不加长度前缀。可靠通道：2001~2003、2006~2011、2014；不可靠通道：2004、2005、2012、2013 (`BattleCmd.IsUnreliable`)。
  - 2004 (C→S，大端)：`[ackFrame u32][firstFrame u32][count u8 1..32] count × [Joystick u8][Buttons u8]`。解码校验：长度与 count 一致、count 1..32、firstFrame ≥ 1、帧号不溢出；摇杆合法值 {0..7, 255} (`InputPacket.IsValidJoystick`)。
  - 2005 (S→C，大端)：`[inputAck u32][firstFrame u32][count u8 1..64][playerCount u8] count × playerCount × [Joystick u8][Buttons u8]`，按 game_id 1..playerCount 排列。
  - 2012：`[seq u32][clientTimeMs u32][myRttMs u16]`。2013：`[seq u32][clientTimeMs u32 原样回传][playerCount u8] × [gameId u8][rttMs u16]`。
  - kcp2k 参数 (`BattleNetConfig.CreateKcpConfig`)：Mtu 1200、NoDelay、Interval 10、FastResend 2、CongestionWindow 关、Timeout 10000 ms、仅 IPv4；默认 MaxInputLead = LOGIC_FPS、FrameWaitTimeoutMs = 200、重发间隔 33 ms、Ping 间隔 500 ms、哈希上报间隔 LOGIC_FPS 帧。
  - 冗余：`InputSendWindow` 每步发「服务器 inputAck + 1」到最新输入，最多 32 帧，最旧的优先；全部已确认时只带最新一帧，用来携带 ackFrame。`ConfirmedFrameReceiver` 按帧号去重，记录已连续收到的帧号作为 ackFrame，乱序窗口 256 帧。`ConfirmedFrameLog` 是服务器的确认帧历史，用于组 2005 分包、校验器和回放。`PingTracker` 做整数毫秒 EWMA，处理 u32 回绕。
  - `LockstepCore`：`LockstepManager` 节奏的逐条转写 (1/30 秒累加器、输入延迟、确认帧未到停等、积压 > 2 帧追帧且每步最多 3 帧、单次最多 4 步、落后过多丢弃时间)。采样 / 每步发包 / 执行改为回调；新增追帧次数与丢弃时间次数统计。
  - 消息 (protobuf)：
    - 2001 `EnterRoomReq` 新增 `uint32 conn_id = 2; uint32 conn_key = 3; string logic_version = 4; string data_hash = 5;`；2007 `GameOverNtf` 新增 `int32 winner_game_id = 3; int32 reason = 4;`。
    - 新增 2014 `StateHashReport { uint32 frame_id = 1; uint64 hash = 2; }`，错误码 `-3005 GAME_ERR_VERSION_MISMATCH`，结束原因 `GameOverReason` (0 正常 / 1 对方掉线 / 2 超时强制结束)。
    - 2001~2014 全部消息补齐双向编解码 (服务器与无头客户端共用)；新字段为空时旧编码逐字节不变。
  - `GameConfig.LOGIC_VERSION = "1"`：会改变逻辑结果的改动必须递增它。`BattleIdentity` 提供逻辑版本与数据包哈希 (`DataHash` 由加载数据的一方设置，见 P2)。
  - kcp2k V1.41 源码与 `Battle/` 加入 `LogicSources.props`：netstandard2.1 编译检查覆盖，`KiHan.Logic` 供服务器与无头客户端引用。
- 验证: `Protocol` 场景 5~9：
  - 消息往返 (含 uint32 > 2^31、uint64 最大值、character_id 0 的成员)，新字段为空时编码与基线相同。
  - 帧包字节布局与往返，非法包 (长度、count 0 / 33、firstFrame 0、帧号溢出、playerCount 0) 拒绝。
  - 冗余窗口：最旧 32 帧优先、ack 只增不减、ack 越过最新输入。接收：乱序 / 重复 / 越界 / 环形复用。延迟：间隔、平滑、u32 回绕、无效回包。
  - `LockstepCore` 与逐行转写的基线 `LockstepManager` (`ReferenceLockstep`) 在随机帧间隔 (含 0.2 / 1.5 秒卡顿)、随机乱序重复到达、中途停止重开下，4 组种子逐事件 (采样帧号、执行帧号) 一致，插值进度与停等计数逐次一致。
  - 端到端：两个客户端 (`LockstepCore` + 冗余窗口 + 接收) 经最小中继、双向损伤链路。丢包 20% / 延迟 80±30ms / 乱序 5% / 重复 2% 打 1800 帧，0% 丢包打 900 帧，丢包 50% / 延迟 150±80ms 打 600 帧：双方按序执行全部帧，与服务器日志一致，输入无丢失，无非法包。
  - 已知现象 (客户端设计，不是本条引入)：输入延迟固定 2 帧时，同时在途最多约 3 帧。往返延迟约 160 ms 时有效帧率约 19 帧/秒，对局变成慢动作 (上例 1800 帧用了 151 秒)。
  - `run_all.sh`：Combat 2 项已知失败，其余通过 (含 netstandard2.1 编译检查)。
- 客户端侧要做: 直接 apply，之后在 Unity 生成 `Battle` 目录与 5 个新文件的 .meta。Unity 网络行为在 M-009 (P6) 切换前不变。

## M-008 大厅消息双向编解码 + 1007 新增 game_udp_addr
- 提交: ad3e92a            - 补丁: CLIENT_SYNC/patches/M-008.patch
- 类型: 协议
- 文件: 修改 `Assets/Scripts/Managers/Network/LobbyMessages.cs`、`Tests/LogicTests/Protocol/ProtocolTest.cs`
- 原因:
  - 任务第四节 1：game_server 直接起 kcp2k 监听战斗端口，匹配成功通知要告诉客户端连哪里。
  - 服务端大厅与无头客户端复用同一份消息定义，需要另一方向的编解码 (原来 Req 只能编码、Rsp / Ntf 只能解码)。
- 行为变化:
  - 1007 `MatchGameNtf` 新增 `string game_udp_addr = 5;` (`ip:port`)，为空时客户端回退为网关 IP + 鉴权返回的 `udp_port` (P6 实现)。
  - 新增 `LobbyCmd` 命令号常量、1002 `LogoutReq` / `LogoutRsp`。
  - 1001~1009 全部消息补齐双向编解码。现有方向的编码不变。
- 验证: `Protocol` 场景 10：`MatchGameNtf` 含 / 不含 `game_udp_addr` 往返，`LoginRsp` (uid > 2^31、UTF-8 昵称、-2202)，CreateRole / MatchGame / MatchStop / GetOnlineCount / GetPlayerData / Logout 往返，命令号与 lobby-api.md 一致。`run_all.sh`：Combat 2 项已知失败，其余通过。
- 客户端侧要做: 直接 apply。`MatchGameNtf` 在 xLua 生成列表 (XLuaGenConfig) 中，新增字段 `game_udp_addr` 后重新执行 Generate Code (Lua 目前不读该字段，不重新生成也不影响运行)。

## M-009 逻辑数据包导出 + 纯 C# 加载器 + data_hash (P2)
- 提交: 304ada0            - 补丁: CLIENT_SYNC/patches/M-009.patch
- 类型: 数据
- 文件:
  - 新增 `Assets/Scripts/Game/Data/LogicDataPack.cs`、`Assets/Scripts/Game/Data/LogicDtoDump.cs` (需在 Unity 生成 .meta，含 `Data` 目录)
  - 新增 `Assets/Editor/Server/LogicDataExporter.cs` (需在 Unity 生成 .meta，含 `Server` 目录)
  - 修改 `Assets/Editor/Build/BundleBuilder.cs`
  - 修改 `Tests/LogicTests/LogicSources.props`、`Tests/LogicTests/run_all.sh`、`Tests/LogicTests/run_all.ps1`、`.agents/testing.md`
  - 新增 `Tests/LogicTests/Data/Data.csproj`、`Tests/LogicTests/Data/DataTest.cs`
- 原因: 角色数据在 ScriptableObject (`CharacterManifest` / `AnimationFrameData` / `CharacterSpriteLibrary` / 两张注册表) 和 JsonUtility 解析的 JSON 里，服务器与无头客户端没有 Unity 资源系统。要用与客户端完全相同的数据构建模板，并且能证明两端数据一致 (data_hash)。
- 行为变化: 逻辑无变化 (加载器还原同样的对象图后由 `CharacterFactory.BuildTemplate` 原样构建)。
  - 数据包 (`LogicDataPack`，JsonUtility 紧凑 JSON，UTF-8 无 BOM)，DTO 只含整数 / 字符串 / 布尔 / 下标：
    - 帧库：帧名、锚点、受击盒 / 攻击盒 (中心、尺寸、纵深、标签)。
    - 动画：资源名 (animKey)、AnimName、帧库下标、步 (帧下标、时长)。
    - 角色：id、资源名、显示名、暴击率 / 倍率、基础包下标、actions / skills / spawns / buffs 原文及是否存在、动画下标 (保持清单顺序与空引用)。
    - 注册表：顺序、启用、角色下标。秘卷：id、名称、CD、Buff 配置。
    - 不含表现资源 (Sprite / 模型 / 特效 / 资源表)。
  - `data_hash` = 数据包字节的 FNV-1a 64 (16 位小写十六进制)。同样的数据导出同样的字节 (`source` 不含时间)。
  - 解析一致性检查：
    - 导出时用 Unity 真实 JsonUtility 解析每个配置，记下 DTO 规范化转储 (`LogicDtoDump`：全部实例字段按名字排序，浮点按位，Unity 数学类型按分量) 的哈希；秘卷 Buff 记 Unity 资源反序列化结果的转储哈希。
    - 加载时用本端解析重算，不一致记入 `LogicDataSet.Problems`。服务器据此拒绝把校验器用于裁决，防止替身与 Unity 的语义差异造成误判。
  - 加载器 `LogicDataSet.Load / Install / PreloadTemplates`：注入两张注册表 (M-003 的 `SetInstance`)、设置 `BattleIdentity.DataHash`、预加载全部模板 (服务器启动后只读)。拒绝 BOM、未知格式、下标越界；导出时的逻辑版本与本端不同也记入问题。
  - 秘卷图标不进数据包：它只决定秘卷技能的图标 key (表现)，加载后无头环境的该 key 保持角色自己的。
  - Unity 侧：
    - 菜单 `KiHan/服务器/导出逻辑数据包` 与命令行 `-executeMethod KiHan.Editor.LogicDataExporter.ExportBatch [-logicDataOut 目录]`，写出 `ServerData/logic_data.json` (另按哈希留档)。导出后用真实 JsonUtility 重新加载自检；命令行有问题时退出码 1。
    - `BundleBuilder.Build` 开头更新 `Assets/AssetPackages/Res/Config/LogicDataHash.txt`，哈希随 AB 包下发，热更新数据时一起更新。
    - `LogicDataHash.Resolve()`：编辑器内按当前数据现场计算，打包后读该资源。
- 验证: `Data` 场景 1~4：
  - 开发角色包导出两次字节相同 (85577 字节)；结构正确 (3 角色、基础包下标、35 段动画、秘卷)。
  - 加载无问题，`data_hash` = `863441354ec466b5`。3 个角色的模板 (动作 / 技能 / 生成物 / Buff / 暴击 / 查克拉 / 动画步 / 判定盒 / 锚点) 转储与直接构造逐字一致。
  - 3v3 人机对打 3004 帧逐帧状态哈希一致，最终 `d2b844165fa4b275` (与 M-005 同一场景相同)。
  - 篡改转储哈希时报告具体角色与文件；JSON 只改空白时解析一致但 `data_hash` 改变；逻辑版本不同时报告；BOM / 空数据 / 未知格式 / 下标越界拒绝。
  - 编辑器脚本用 UnityEditor 签名替身在 `UNITY_EDITOR` 下编译 0 错误 0 警告。
  - `run_all.sh`：Combat 2 项已知失败，其余通过。
- 客户端侧要做: apply 后需 Unity 处理。
  - 生成新目录与新文件的 .meta。
  - Unity 验证：执行 `KiHan/服务器/导出逻辑数据包`，自检通过 (0 项问题)；构建 AB 后 `Res/Config/LogicDataHash.txt` 与导出的 data_hash 一致。
  - 把 `ServerData/logic_data.json` 交给服务端 (正式验收必须用它)。
  - 自检若报告问题，说明 JsonUtility 替身与 Unity 在该数据上的解析不同，把问题列表反馈给服务端修替身。

## M-010 回放格式 + 离线重放校验 (P7 / 服务器回放 / --verify-replay 共用)
- 提交: 88be7a6            - 补丁: CLIENT_SYNC/patches/M-010.patch
- 类型: 工具
- 文件:
  - 新增 `Assets/Scripts/Game/Data/BattleReplay.cs` (需在 Unity 生成 .meta)
  - 修改 `Tests/LogicTests/Data/DataTest.cs`、`.agents/testing.md`
- 原因: 服务器每局落盘回放，无头客户端 `--verify-replay` 离线复现裁决，Unity 客户端录黄金回放 (P7)。三方必须共用同一格式与同一重放流程，否则对拍没有意义。
- 行为变化: 无 (新增类型，不改已有逻辑)。
  - 格式 (大端；字符串为 `[u16 字节数][UTF-8]`)：
    ```
    "KHRP" | u16 格式版本=1 | str logic_version | str data_hash | i32 room_id | u8 来源 (0 服务器 / 1 Unity / 2 无头) | u8 玩家数
    玩家数 × ( u32 uid | str 昵称 | u8 阵容人数 | 人数 × ( i32 character_id | str secret ) )
    u32 帧数 | 帧数 × 玩家数 × [Joystick u8][Buttons u8]      (帧 1 起，按 game_id 排列，与 2005 的帧布局相同)
    u32 哈希数 | 哈希数 × ( u32 帧号 | u64 哈希 )               (帧号递增；服务器每 30 帧一个，黄金回放每帧一个)
    i32 胜者 game_id (-1 未结束 / 0 平局) | i32 结束原因 | i32 1P 血量 | i32 2P 血量 | u32 结束帧
    str 备注 | u64 以上全部字节的 FNV-1a 64
    ```
  - `ReplayVerifier.Run`：按回放阵容 `BattleSession.CreateMatch(..., HpMode.Normal)`，逐帧 Tick 并比对回放中的哈希。返回第一个不一致的帧 (期望 / 实际)、重放得到的结束帧、胜者、血量、最终哈希；可选逐帧回调。
  - `SetFrames(ConfirmedFrameLog)` 供服务器直接写入确认帧日志；`AppendFrame(RoomFrame)` 供客户端录制。
- 验证: `Data` 场景 5~6：
  - 录一局 3v3 人机 (3034 帧，每帧哈希)，序列化往返字节相同，头部字段往返一致。
  - 重放逐帧哈希 3034 个全部一致；结束帧 3004、胜者 1、血量 798/0 与现场一致。
  - 只留每 30 帧的哈希 (服务器回放形态) 同样通过 (101 个)。
  - `ConfirmedFrameLog` 写入的回放与录制的逐字节相同。
  - 篡改第 500~559 帧 1P 摇杆：在第 510 帧报告不一致。改回放里的一个哈希：在该帧报告，实际值等于现场哈希。
  - 损坏 1 位、截断、文件头、格式版本、录制帧号不连续都被拒绝。
  - `run_all.sh`：Combat 2 项已知失败，其余通过。
- 客户端侧要做: 直接 apply；生成 `BattleReplay.cs.meta`。

## M-011 Unity 客户端战斗网络切换到 kcp2k + 不可靠帧协议 (P6)
- 提交: 61ae6ff            - 补丁: CLIENT_SYNC/patches/M-011.patch
- 类型: 客户端网络 (需 Unity 验证)
- 文件:
  - 新增 `Assets/Scripts/Managers/Network/Battle/LockstepClient.cs`、`Assets/Scripts/Managers/Network/Battle/KcpBattleChannel.cs` (需在 Unity 生成 .meta)
  - 修改 `Assets/Scripts/Managers/Network/Battle/BattlePackets.cs`、`BattleProtocol.cs`、`FrameRedundancy.cs`、`LockstepCore.cs`
  - 修改 `Assets/Scripts/Managers/Network/INetworkChannel.cs`、`KcpNetworkManager.cs`、`VirtualNetworkManager.cs`
  - 修改 `Assets/Scripts/Managers/LockstepManager.cs`、`Assets/Scripts/Managers/LobbyManager.cs`、`Assets/Scripts/Game/Core/BattleManager.cs`、`Assets/Scripts/Game/GameFlow.cs`
  - 新增 `Tests/LogicTests/Protocol/ClientScenes.cs`；修改 `Tests/LogicTests/Protocol/Protocol.csproj`、`ProtocolTest.cs`、`.agents/testing.md`
- 原因: 任务二要求战斗通道改用 kcp2k，控制消息走可靠通道，帧输入 / 确认帧走不可靠通道 + 冗余，消除 KCP 可靠流的队头阻塞。同时把联机客户端逻辑抽成纯 C#，无头客户端与 Unity 用同一份代码，保证节奏与协议行为一致。
- 行为变化 (逻辑结果不变：同样的确认帧算出同样的状态；变的是网络层)：
  - 共享层 (纯 C#，无头客户端也用)：
    - `LockstepClient`：LockstepCore 节奏 + 2004 冗余 (InputSendWindow) + 2005 去重与 ack (ConfirmedFrameReceiver) + 2012/2013 延迟 + 每 30 帧 2014 状态哈希 + 2001/2002/2003/2006/2007/2009/2011 解析回调。
    - 开局 (2003) 前到达的 2005 丢弃且不确认：不可靠通道可能先于 2003 到达，服务器按 ack 落后重发，开局清空不会丢帧。
    - 确认帧 RoomFrame 复用，单机回环稳定运行零分配。
    - 本机非法摇杆值归一化为 255：逻辑上与「无方向」等价，避免服务器按非法包丢弃。
  - `KcpBattleChannel`：kcp2k KcpClient (`BattleNetConfig.CreateKcpConfig`) + `[CmdID u16 BE][Payload]` 封包，通道按命令号选择。握手 (cookie) 完成前的可靠消息排队，连上后按序发出；不可靠消息丢弃。本端主动断开不触发 Disconnected，超时 (10s) 或对端断开触发。
  - `LockstepCore` 的待执行确认帧从 SortedList 改为 Dictionary：只按帧号查找，不依赖顺序。.NET 的 SortedList.ContainsKey 每次分配 24 字节。行为与原 LockstepManager 逐事件一致 (场景 8)。
  - `FramePacket.CopyTo` (写入复用的 RoomFrame)；`ConfirmedFrameReceiver.Accept` 增加以 (包, 下标) 回调的重载。
  - `BattleEndpoint`：解析 1007 `game_udp_addr` (`ip:port` / `host:port` / `[ipv6]:port`)。为空回退网关 IP + `udp_port`，格式错误回退并告警。
  - `INetworkChannel` 继承 `IBattleChannel` (新增 `Send(ushort, ArraySegment<byte>)`)。`OnMessageReceived` 改为 `Action<ushort, ArraySegment<byte>>`，payload 只在回调期间有效。
  - `KcpNetworkManager`：
    - 改为 kcp2k，直连战斗服，去掉 9 字节网关 UDP 头与后台线程，主线程驱动：`[DefaultExecutionOrder(-1000)]` Update 收包、LateUpdate 发送。
    - `Connect(host, port)`，进房凭证改由 2001 携带。新事件 `OnDisconnected`。kcp2k 日志接到 Debug (Info 静默)。
  - `VirtualNetworkManager`：
    - 说与联机相同的协议：解码 2004 输入包，为新帧合成确认帧 (玩家 2 = 训练场敌人 / 人机，计算时机与原来相同)，以 2005 同步回送，同时确认输入。
    - 进房回包改为完整序列化：`my_game_id` = 1、room 999。原临时实现只写 err_code，单机 MyGameId 为 0；单机只有联机表情会用到它，无影响。
  - `LockstepManager`：
    - 改为 LockstepClient 的 Unity 适配层，Lua 与 BattleManager 用到的公开成员 (OnExecuteFrame、OnGameStart、MyGameId、RoomId、Lineups、OnRoomEntered、OnLineupReceived、OnEmojiReceived、OnPingUpdated、OnServerGameOver、SubmitLineup、SendEmoji、ReportGameOver、ReportPing、TickAlpha、CurrentFrameId、BufferedFrames、StalledSteps、InputDelayFrames、Init、StartGame、StopGame、InjectLocalFrame) 保持。`Lineups` 由字段改为同类型只读属性。
    - 新增 `EnterRoom(roomId, connId, connKey)`、`StateHashSource`、`OnEnterRoomFailed`、`OnServerGameResult`、`OnDisconnected`、`NotifyDisconnected`、`Client` (统计)。
    - `OnPingUpdated` 现在由 2013 驱动：本机为自己测得的平滑 RTT，对方取服务器表中的值。
  - `BattleManager`：
    - 联机按 `LobbyManager.LastMatch.game_udp_addr` 连接战斗服，设置 `BattleIdentity.DataHash = LogicDataHash.Resolve()` 后进房 (2001 带 conn_id / conn_key / logic_version / data_hash)。
    - 开战时登记 `StateHashSource`：本帧会话推进过才给哈希。
  - `LobbyManager`：记住最近一次成功的 1007 (`LastMatch`)。
  - `GameFlow`：进房失败 (-3005 提示更新)、战斗服断开、服务器结束原因 (对手掉线 / 超时) 给出提示并回大厅；本地对局已结束 (正在结算) 时不打断。
  - 不再使用 `Assets/Scripts/3rd/Kcp` (KumoKyaku KCP)。未删除，客户端可自行移除。
- 验证 (`Protocol` 场景 11~15，`run_all.sh`：Combat 2 项已知失败，其余通过)：
  - 11 单机回环：LockstepClient + 与新 VirtualNetworkManager 相同的本地服务器，对比原 LockstepManager (ReferenceLockstep) + 原虚拟网络。人机输入依赖已执行状态，计算时机不同就会不同。3 个种子 (含 0.2s / 1.5s 卡顿) 逐帧 (所在 Update、帧号、双方输入) 一致，插值进度、停等、积压逐 Update 一致。稳定运行 3000 步分配 0 字节。
  - 12 联机端到端：两个 LockstepClient + 最小战斗服 (进房校验逻辑身份、阵容 2011 早于 2003、全员准备开局、收齐输入确认、ack 落后 33ms 重发、延迟表、哈希与结果记录)，在 3 组损伤下跑 1200 / 1200 / 900 帧：无损 30±5ms；丢包 0.2、80±30ms、乱序 0.05、重复 0.02；丢包 0.4、120±50ms。
    - 双方执行的帧与服务器确认帧逐帧一致，输入无丢失。
    - 2014 每 30 帧上报且双方一致；进房 / 阵容 / 开局 / 2006 结果往返正确；双方都显示本机与对方延迟。
    - 在 80ms 单程 (RTT 约 170ms) 下 1200 帧用时约 101s：输入延迟 2 帧 (66ms) 覆盖不了往返，客户端停等，表现为慢动作。这是现有客户端设计 (固定输入延迟、不预测)，本记录不改。
  - 13 细节：
    - 2001 字段；-3005 不记为进房且不测延迟；2013 本机延迟按回传时间计算。
    - 开局前的 2005 不确认，开局后重发可收；2004 只带未确认帧并捎带 ackFrame；inputAck 超过本机最新输入 (服务器超时填充) 时只带最新一帧。
    - 2014 只在 30 的倍数帧上报，哈希不可用时跳过；InjectFrame 拷贝；截断的消息计为非法不抛出。
  - 14 `game_udp_addr` 解析 11 种写法与回退。
  - 15 kcp2k 真实回环 (KcpBattleChannel ↔ KcpServer，127.0.0.1)：
    - 握手前的可靠消息按序补发，不可靠消息丢弃。
    - 2004 / 2012 走不可靠、2010 走可靠 (7092 字节分片完整送达)，消息边界保持；2005 (64 帧) 与 2003 下发到达。
    - 服务器断开触发 Disconnected，本端断开不触发；kcp2k 参数符合第四节。
  - Unity 侧 7 个文件 (BattleManager、GameFlow、LockstepManager、LobbyManager、INetworkChannel、KcpNetworkManager、VirtualNetworkManager) 用签名替身编译 0 错误 (`Time.unscaledDeltaTime`、协程、`DefaultExecutionOrder` 等替身只在一次性检查中使用，不提交)。
- 客户端侧要做: apply 后需 Unity 处理。**须与 M-014 一起 apply** (本记录漏改了 `GatewayManager`，单独 apply 会编译失败)。
  - 生成 `LockstepClient.cs`、`KcpBattleChannel.cs` 的 .meta；确认 kcp2k 源码 (`Assets/Scripts/3rd/kcp2k`) 已在工程中参与编译。
  - xLua：`LobbyManager` 在生成列表中，新增的 `LastMatch` 只给 C# 用，建议重新 Generate Code。
  - Unity 验证：
    - 单机训练场 / 人机对战手感与之前一致 (输入延迟 0，本地回环)。
    - 联机走完 进房 → 选人 → 2011 → 2003 → 对局 → 结算，HUD 显示双方延迟。
    - 版本不一致时收到 -3005 提示。
    - 对局中断网 10s 后提示断开。
  - 注意：kcp2k 在主线程驱动，移动端切到后台超过 10s (Timeout) 会被判掉线。原实现用后台线程收发，后台期间连接不会超时。需要后台保活时另行处理 (如 `Application.runInBackground` 或切后台提示)。

## M-012 Unity 客户端录制对局回放 (P7 黄金回放)
- 提交: 54a0ab5            - 补丁: CLIENT_SYNC/patches/M-012.patch
- 类型: 工具 (需 Unity 验证)
- 文件:
  - 新增 `Assets/Scripts/Game/Data/BattleReplayRecorder.cs` (需在 Unity 生成 .meta)
  - 修改 `Assets/Scripts/Game/Core/BattleManager.cs`、`Assets/Scripts/Config/DebugConfig.cs` (ScriptableObject 新字段)
  - 修改 `Tests/LogicTests/Data/DataTest.cs`、`.agents/testing.md`
- 原因: 验收第一项需要 Unity 真实运行的一局作为基准 (阵容 + 全部确认帧 + 每帧状态哈希)，用来对拍无头逻辑与 Unity 逻辑。
- 行为变化: 默认关闭，不影响逻辑与表现。
  - 开启方式：`LocalDebugConfig.recordReplay = true`，或命令行参数 `-recordReplay`。
  - 3v3 (人机对战、联机) 开局时开始录制。之后每执行一个确认帧，记录该帧输入和执行后的 `Session.ComputeStateHash()` (每帧一个)。
  - 对局结束 (MatchFinished) 记下胜者、血量、结束帧，再录 30 帧后停止。退出战斗清理时保存为 `BattleReplay` (M-010 格式，来源 UnityClient)：编辑器写到 `工程根目录/Replays/`，打包后写到 `persistentDataPath/Replays/`，文件名 `replay_UnityClient_<房间>_<时间>.khrp`。
  - 回放里的 data_hash：联机取进房时上报的值，人机取 `LogicDataHash.Resolve()`。
  - 只能录逐帧连续推进的会话：有帧没有交给会话时 (如 `GameFlow.IsGameRunning` 为 false 时 OnBattleTick 直接返回)，录制失效、停止且不保存，日志给出原因。
  - 训练场 (HpMode 可能为 Refill，无 3v3 对局) 不录。
- 验证: `Data` 场景 7：
  - 按 BattleManager 的做法录一局 3v3 人机：第 2784 帧结束，再录 30 帧，共 2814 帧、2814 个哈希。
  - 落盘后重新加载，离线重放 2814 个哈希全部一致，胜者、结束帧、血量一致。
  - 中途漏交一帧时录制失效且不保存；空阵容拒绝。
  - `run_all.sh`：Combat 2 项已知失败，其余通过。BattleManager 用签名替身编译 0 错误。
- 客户端侧要做: apply 后需 Unity 处理。
  - 生成 `BattleReplayRecorder.cs.meta`。
  - `Replays/` 加入客户端 `.gitignore`。
  - Unity 验证：打开 `recordReplay`，先执行 `KiHan/服务器/导出逻辑数据包` (M-009)，再打一局人机 3v3 到结算并退出，确认日志「回放已保存」。
  - 把该 `.khrp` 和同一时刻导出的 `logic_data.json` 一起交给服务端，作为黄金回放。可以的话再录一局联机。

## M-013 协议文档对齐 (game_api.md / client-api.md / lobby-api.md)
- 提交: 5cd9103            - 补丁: CLIENT_SYNC/patches/M-013.patch
- 类型: 协议
- 文件: 修改 `Assets/Scripts/Managers/Network/game_api.md`、`Assets/Scripts/Managers/Network/client-api.md`、`Assets/Scripts/Managers/Network/lobby-api.md`
- 原因: 文档已过期 (仍写服务器按 33ms 推帧、2004 为 protobuf 包装的 6 字节、2005 为 RoomFrameUpdate、战斗走网关 9 字节头 + KCP 字节流)，与客户端代码和 M-006~M-012 的新协议不一致。
- 行为变化: 无 (只改文档)。
  - `game_api.md` 按代码重写：
    - 错误码 -3005；kcp2k 直连拓扑与配置；两个通道的划分与 `[CmdID u16 BE][Payload]` 封包。
    - 2001 新字段；2004 / 2005 / 2012 / 2013 字节布局；2007 新字段与 reason；2014。
    - 客户端驱动时钟 (输入延迟、停等、追帧)；确认帧合成与超时填充；掉线；服务器权威校验与回放。
  - `client-api.md` 第 3 节改为战斗 kcp2k 通道说明，鉴权 JSON 中 conn_id / key / udp_port 的用途更新。
  - `lobby-api.md` 1007 增加 `game_udp_addr`；通道说明只保留 WebSocket。
- 验证: 文档中的字段号、字节布局、常量逐项对照 `GameMessages.cs`、`LobbyMessages.cs`、`Battle/BattlePackets.cs`、`Battle/BattleProtocol.cs`；UTF-8 无 BOM、LF。
- 客户端侧要做: 直接 apply。

## M-014 修复 M-011 引入的编译错误：GatewayManager 不再实现 INetworkChannel
- 提交: d8e71b7            - 补丁: CLIENT_SYNC/patches/M-014.patch
- 类型: 客户端网络 (需 Unity 验证)
- 文件: 修改 `Assets/Scripts/Managers/Network/GatewayManager.cs`
- 原因: M-011 给 `INetworkChannel` 增加了 `Send(ushort, ArraySegment<byte>)`，并把 `OnMessageReceived` 改为 `Action<ushort, ArraySegment<byte>>`。`GatewayManager` 也声明实现该接口，M-011 漏改了它 (当时的编译检查没有包含这个文件)，在 Unity 里会报 CS0535 / CS0738。
- 行为变化: 无。
  - `INetworkChannel` 作为类型只在 `LockstepManager.Init` 中使用，`GatewayManager` 从未传给它。战斗已直连战斗服 (kcp2k)，网关不再是战斗通道，所以去掉接口声明。
  - `GatewayManager` 的公开成员 (`SendMsg`、`IsConnected`、`Action<ushort, byte[]> OnMessageReceived` 等) 原样保留。`LobbyManager` 订阅的 byte[] 事件与 Lua (`LoginPanel.lua` 的 `Instance` / `Connect`) 不受影响。
- 验证: 一次性编译检查，用 M-011 时的签名替身，并加入真实的 `GatewayManager.cs` 与其依赖的 `Assets/Scripts/3rd/Kcp` (开启 unsafe，与客户端工程一致)。
  - 修复前：报 `CS0535: 'GatewayManager' does not implement interface member 'IBattleChannel.Send(ushort, ArraySegment<byte>)'` 和 `CS0738 ... OnMessageReceived ... Action<ushort, ArraySegment<byte>>`。
  - 修复后：与 BattleManager、GameFlow、LockstepManager、LobbyManager、INetworkChannel、KcpNetworkManager、VirtualNetworkManager 一起编译 0 错误。
  - 该文件不在 `LogicSources.props` 中，`run_all.sh` 不受影响。
- 客户端侧要做: 与 M-011 一起 apply (单独 apply M-011 会编译失败)。xLua 生成列表中有 `GatewayManager`，去掉接口后建议重新 Generate Code。

## 对齐清单 (未对齐记录，按建议的 apply 顺序)

基线 `server-base-v1`，记录 M-001 ~ M-014 均未对齐。本批没有「改变逻辑结果」的记录，`GameConfig.LOGIC_VERSION` 仍为 `"1"`。

**推荐做法**：在客户端仓库 `server-base-v1` 上一次 apply 汇总补丁 `CLIENT_SYNC/patches/all-vs-server-base-v1.patch` (导出脚本已在该 tag 上 `git apply --check` 通过)，再按下表完成 Unity 侧事项。逐条 apply 时按下表顺序 (M-014 紧跟 M-011；已验证按此顺序逐条 apply 到 `server-base-v1` 后与镜像完全一致)，**M-011 与 M-014 必须同一批**，否则编译失败。

| 顺序 | 记录 | 类型 | 方式 | apply 后的事项 |
|---|---|---|---|---|
| 1 | M-001 Unity 替身补全 | 替身与工程 | 直接 apply | 无 (`Tests/` 不在 `Assets/` 下) |
| 2 | M-002 KiHan.Logic.csproj | 替身与工程 | 直接 apply | 无 (根目录工程 Unity 不导入) |
| 3 | M-003 注册表注入 + DevRoster | 数据 | 直接 apply | 无 |
| 4 | M-004 BattleStateHash | 逻辑 (行为不变) | apply 后需 Unity 处理 | 生成 `BattleStateHash.cs.meta` |
| 5 | M-005 抽出 BattleSession | 逻辑 (行为不变) | apply 后需 Unity 处理 | 生成 `BattleSession.cs.meta`；xLua 重新 Generate Code；Unity 验证训练场、换人 / 换秘卷重开、人机 3v3 换人、联机结算上报；apply 前后用同一黄金回放复核逐帧哈希 |
| 6 | M-006 Protobuf 工具 | 协议 | 直接 apply | 无 (格式错误的包现在抛 `InvalidDataException`，原来静默解析出错误值) |
| 7 | M-007 共享战斗协议 `Battle/` | 协议 | apply 后需 Unity 处理 | 生成 `Battle` 目录与新文件的 .meta |
| 8 | M-008 大厅消息双向编解码 + `game_udp_addr` | 协议 | 直接 apply | 建议 xLua 重新 Generate Code (`MatchGameNtf` 新字段，Lua 暂不读取) |
| 9 | M-009 逻辑数据包导出 + 加载器 | 数据 | apply 后需 Unity 处理 | 生成 .meta；执行 `KiHan/服务器/导出逻辑数据包` 自检 0 问题；构建 AB 后 `LogicDataHash.txt` 与导出的 data_hash 一致；**把 `logic_data.json` 交给服务端** |
| 10 | M-010 回放格式 + 离线重放 | 工具 | 直接 apply | 生成 `BattleReplay.cs.meta` |
| 11 | M-011 Unity 战斗网络切到 kcp2k + 不可靠帧协议 | 客户端网络 | apply 后需 Unity 处理 (与 M-014 同批) | 生成 .meta；确认 `3rd/kcp2k` 参与编译；xLua 重新 Generate Code；Unity 验证联机全流程 (进房 → 选人 → 2011 → 2003 → 对局 → 结算，HUD 显示双方延迟)、-3005 提示、断网 10s 提示断开；评估移动端切后台超过 10s 被判掉线的处理 |
| 12 | M-014 GatewayManager 去掉 `INetworkChannel` | 客户端网络 | 与 M-011 同批 apply | xLua 重新 Generate Code |
| 13 | M-012 Unity 录制对局回放 | 工具 | apply 后需 Unity 处理 | 生成 .meta；`Replays/` 加入客户端 `.gitignore`；打开 `recordReplay` 打一局人机 3v3，**把 `.khrp` 与同时导出的 `logic_data.json` 交给服务端** (验收 1 黄金对拍) |
| 14 | M-013 协议文档 | 协议 | 直接 apply | 无 |

客户端侧还需告知服务端：线上客户端包对应的 tag (服务器配置 `LiveClientTag`；与镜像 vendor tag 不同时服务器只记录不同步、不覆盖客户端结果)。

服务端对客户端的约束 (不在镜像中，供 UI 参考)：昵称 1~16 个字符 (超出返回 -2000)；账号名 1~32 个字符 (字母、数字、`_` `-` `.`)。

## 服务端联调观察 (供客户端参考，不是镜像改动)

- **高延迟下对局变慢**：客户端固定输入延迟 2 帧、不预测，帧 N 的输入在执行帧 N-3 时发出，所以每个 RTT 最多推进约 3 帧，RTT 超过约 100ms 后逻辑帧率就低于 30。无头客户端验收 3 (双向 80ms 延迟、30ms 抖动、20% 丢包，RTT 约 200ms) 中，84 秒的对局用了 238 秒 (约 10.6 帧/秒)，没有不同步，但玩家会感到明显变慢。如需改善 (例如按 RTT 自适应输入延迟)，会改变 `LockstepManager` / `LockstepCore` 的语义，需客户端决定后双方同时改。
- **移动端切后台**：见 M-011 的注意事项 (kcp2k 在主线程驱动，切后台超过 10 秒会被判掉线)。
