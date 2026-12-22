using System.Diagnostics;
using kcp2k;
using KiHan.Config;
using KiHan.Logic;
using KiHan.Logic.Data;
using KiHan.Network;
using KiHan.Network.Battle;

namespace KiHan.HeadlessClient;

/// <summary>
/// 一个客户端的战斗部分 (只在 BattleLoop 线程上访问)：kcp2k 通道 (可选网络损伤) + LockstepClient (与 Unity 同一份帧同步代码) + BattleSession。
/// 时序照搬 Unity：连接后立即 2001 (通道排队)；进房成功后提交阵容 + 准备 (2010 + 2002)；2003 时按 2011 阵容构建会话并开局；
/// 每个「渲染帧」TickIncoming → LockstepClient.Update(dt) → TickOutgoing；会话结束时上报 2006；收到 2007 后结束
/// </summary>
public sealed class BattleRunner
{
    public enum Phase { Connecting, Entering, Preparing, Playing, Done }

    private readonly ClientOptions _opt;
    private readonly int _index;
    private readonly KcpBattleChannel _channel;
    private readonly LockstepClient _client = new LockstepClient();
    private readonly IInputSource _input;
    private readonly List<LineupMember> _lineup;
    private readonly string _host;
    private readonly ushort _port;
    private readonly int _roomId;
    private readonly uint _connId;
    private readonly uint _connKey;
    private readonly long _startTicks = Stopwatch.GetTimestamp();
    private long _lastUpdateTicks;
    private long _nextUpdateTicks;
    private readonly long _updateIntervalTicks;
    private BattleReplayRecorder _recorder;
    private bool _frozen;
    private double _enterErrorAtMs = -1;

    public readonly TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly ImpairmentStats NetStats = new ImpairmentStats();

    public Phase State { get; private set; } = Phase.Connecting;
    public BattleSession Session { get; private set; }
    public int MyGameId => _client.MyGameId;
    public LockstepClient Client => _client;
    public KcpBattleChannel Channel => _channel;

    // ---- 结果 ----
    public int EnterError;
    public GameOverNtf GameOver;
    public string Error;
    public bool LocalFinished;
    public uint LocalFinishedFrame;
    public int LocalWinner = -1;
    public int LocalP1Hp, LocalP2Hp;
    public uint LastFrame;
    public ulong LastHash;
    public int MyRttMs = -1;
    public int PeerRttMs = -1;
    public long StartedAtMs = -1;
    public long EndedAtMs = -1;
    public string RecordedReplay;

    /// <summary>本端每 30 帧与结束帧的真实状态哈希 (与服务器比对用)</summary>
    public readonly SortedDictionary<uint, ulong> Hashes = new SortedDictionary<uint, ulong>();

    public BattleRunner(ClientOptions opt, int index, string host, ushort port, int roomId, uint connId, uint connKey, List<LineupMember> lineup, IInputSource input)
    {
        _opt = opt;
        _index = index;
        _host = host;
        _port = port;
        _roomId = roomId;
        _connId = connId;
        _connKey = connKey;
        _lineup = lineup;
        _input = input;
        _updateIntervalTicks = Stopwatch.Frequency / System.Math.Max(1, opt.UpdateHz);

        NetImpairment net = opt.Net;
        int seed = (int)(opt.NetSeed * 7919 + index);
        _channel = net.Enabled
            ? new KcpBattleChannel(null, (c, d, x, e, cfg) => new ImpairedKcpClient(c, d, x, e, cfg, net, seed, NetStats))
            : new KcpBattleChannel();
    }

    private double ElapsedMs => (Stopwatch.GetTimestamp() - _startTicks) * 1000.0 / Stopwatch.Frequency;

    public void Start()
    {
        _client.Channel = _channel;
        _client.Core.InputDelayFrames = LockstepCore.OnlineInputDelayFrames;
        _client.CaptureLocalInput = (frameId, input) => _input.Fill(frameId, input);
        _client.ExecuteFrame = ExecuteFrame;
        _client.StateHash = StateHash;
        _client.RoomEntered = OnRoomEntered;
        _client.GameStarted = _ => OnGameStarted();
        _client.GameOver = OnGameOver;
        _client.PingUpdated = (gid, ms) =>
        {
            if (gid == _client.MyGameId) MyRttMs = ms;
            else PeerRttMs = ms;
        };
        _channel.MessageReceived += _client.HandleMessage;
        _channel.Disconnected += reason =>
        {
            if (State == Phase.Done) return;
            if (EnterError == BattleErrorCode.VersionMismatch)
            {
                Log($"被服务器断开 (-3005 之后): {reason}");
                Finish(null);
                return;
            }
            Finish($"战斗连接断开: {(string.IsNullOrEmpty(reason) ? "超时 / 对端断开" : reason)}");
        };

        _channel.Connect(_host, _port);
        State = Phase.Entering;
        if (_opt.FakeVersion != null || _opt.FakeDataHash != null)
        {
            // 冒充不同的逻辑版本 / 数据包 (验收：服务器应返回 -3005 并断开)
            _channel.Send(BattleCmd.EnterRoom, new ArraySegment<byte>(new EnterRoomReq
            {
                room_id = _roomId,
                conn_id = _connId,
                conn_key = _connKey,
                logic_version = _opt.FakeVersion ?? BattleIdentity.LogicVersion,
                data_hash = _opt.FakeDataHash ?? BattleIdentity.DataHash,
            }.Serialize()));
        }
        else
        {
            _client.EnterRoom(_roomId, _connId, _connKey);
        }
        _lastUpdateTicks = Stopwatch.GetTimestamp();
        _nextUpdateTicks = _lastUpdateTicks;
    }

    /// <summary>由 BattleLoop 每轮调用：到了「渲染帧」时间则走一帧</summary>
    public void Poll(long nowTicks)
    {
        if (State == Phase.Done || _frozen) return;
        if (nowTicks < _nextUpdateTicks) return;
        _nextUpdateTicks += _updateIntervalTicks;
        if (_nextUpdateTicks < nowTicks) _nextUpdateTicks = nowTicks + _updateIntervalTicks;

        double dt = (nowTicks - _lastUpdateTicks) / (double)Stopwatch.Frequency * _opt.TimeScale;
        _lastUpdateTicks = nowTicks;
        try
        {
            _channel.TickIncoming();
            if (State == Phase.Done) return;
            _client.Update(dt);
            _channel.TickOutgoing();
        }
        catch (Exception e)
        {
            Finish($"异常: {e}");
            return;
        }

        if (_opt.FreezeAtFrame > 0 && _client.Core.CurrentFrameId >= _opt.FreezeAtFrame && _index == _opt.FreezeClient)
        {
            // 模拟客户端被杀：不再收发任何数据 (不发断开通知)，服务器只能靠 kcp2k 超时发现
            _frozen = true;
            Log($"帧 {_client.Core.CurrentFrameId} 冻结 (模拟进程被杀)，不再收发");
            Finish("frozen");
            return;
        }
        if (_enterErrorAtMs >= 0 && ElapsedMs - _enterErrorAtMs > 5000) Finish($"收到 {EnterError} 后 5 秒内服务器没有断开连接");
        if (ElapsedMs > _opt.TimeoutSec * 1000.0) Finish($"超时 ({_opt.TimeoutSec}s)，阶段 {State}，帧 {_client.Core.CurrentFrameId}");
    }

    private void OnRoomEntered(EnterRoomRsp rsp)
    {
        if (rsp.err_code != 0)
        {
            EnterError = rsp.err_code;
            _enterErrorAtMs = ElapsedMs;
            Log($"进房失败: {rsp.err_code}");
            if (rsp.err_code != BattleErrorCode.VersionMismatch) Finish($"进房失败 {rsp.err_code}");
            return;
        }
        State = Phase.Preparing;
        _client.SubmitLineup(_lineup);
    }

    private void OnGameStarted()
    {
        PlayerLoadout[] p1 = ToLoadouts(BattleSession.P1Slot), p2 = ToLoadouts(BattleSession.P2Slot);
        if (p1 == null || p2 == null)
        {
            Finish("开局时没有收到双方阵容 (2011 应早于 2003)");
            return;
        }
        Session = BattleSession.CreateMatch(new MapLogic(), p1, p2, HpMode.Normal);
        _input.OnMatchStart(Session, _client.MyGameId);
        if (_opt.RecordDir != null)
        {
            _recorder = BattleReplayRecorder.Begin(ReplaySource.HeadlessClient, _roomId, BattleIdentity.DataHash, p1, p2, note: $"headless client {_index} game_id {_client.MyGameId} input {_input.Name}");
        }
        State = Phase.Playing;
        StartedAtMs = (long)ElapsedMs;
    }

    private PlayerLoadout[] ToLoadouts(int gameId)
    {
        if (!_client.Lineups.TryGetValue(gameId, out List<LineupMember> members) || members.Count == 0) return null;
        return members.Select(m => new PlayerLoadout { characterId = m.character_id, secret = m.secret ?? string.Empty }).ToArray();
    }

    private void ExecuteFrame(RoomFrame frame)
    {
        if (Session == null) return;
        BattleTickEvents events = Session.Tick(frame);
        LastFrame = frame.FrameId;
        if (_recorder != null && _recorder.Recording)
        {
            ulong h = Session.ComputeStateHash();
            _recorder.Record(frame, h);
            if ((events & BattleTickEvents.MatchFinished) != 0) _recorder.Finish(Session.WinnerSlot, Session.HpOf(BattleSession.P1Slot), Session.HpOf(BattleSession.P2Slot), frame.FrameId);
        }
        if ((events & BattleTickEvents.FightersSwapped) != 0) _input.OnSwapped();
        if ((events & BattleTickEvents.MatchFinished) != 0 && !LocalFinished)
        {
            LocalFinished = true;
            LocalFinishedFrame = frame.FrameId;
            LocalWinner = Session.WinnerSlot;
            LocalP1Hp = Session.HpOf(BattleSession.P1Slot);
            LocalP2Hp = Session.HpOf(BattleSession.P2Slot);
            ulong h = Session.ComputeStateHash();
            Hashes[frame.FrameId] = h;
            int report = LocalWinner;
            if (_opt.TamperResult && _index == _opt.TamperClient)
            {
                // 篡改：谎报对方赢 (平局时谎报自己赢)
                report = LocalWinner == 0 ? _client.MyGameId : (LocalWinner == BattleSession.P1Slot ? BattleSession.P2Slot : BattleSession.P1Slot);
                Log($"[篡改] 2006 谎报胜者 {report} (实际 {LocalWinner})");
            }
            if (_opt.NoReport) Log($"[验收] 不发 2006 (本地胜者 {LocalWinner})");
            else _client.ReportGameOver(report, LocalP1Hp, LocalP2Hp);
        }
    }

    private bool StateHash(uint frameId, out ulong hash)
    {
        if (Session == null || Session.World.FrameId != frameId)
        {
            hash = 0;
            return false;
        }
        hash = Session.ComputeStateHash();
        Hashes[frameId] = hash;
        LastHash = hash;
        if (_opt.TamperHash && _index == _opt.TamperClient)
        {
            hash ^= 0x0123456789ABCDEFUL;
        }
        return true;
    }

    private void OnGameOver(GameOverNtf ntf)
    {
        GameOver = ntf;
        if (Session != null && Session.World.FrameId > 0)
        {
            // 收到 2007 时已执行到的帧：服务器按掉线 / 超帧裁决时会给出同一帧的哈希
            LastHash = Session.ComputeStateHash();
            LastFrame = Session.World.FrameId;
            Hashes[LastFrame] = LastHash;
        }
        Finish(null);
    }

    private void Finish(string error)
    {
        if (State == Phase.Done) return;
        State = Phase.Done;
        Error ??= error;
        EndedAtMs = (long)ElapsedMs;
        if (_recorder != null && _opt.RecordDir != null)
        {
            try
            {
                Directory.CreateDirectory(_opt.RecordDir);
                RecordedReplay = _recorder.Save(_opt.RecordDir, DateTime.Now);
                if (RecordedReplay != null)
                {
                    // 文件名区分同一局的两个客户端
                    string target = Path.Combine(_opt.RecordDir, $"headless_room{_roomId}_gid{_client.MyGameId}{BattleReplayRecorder.Extension}");
                    File.Move(RecordedReplay, target, overwrite: true);
                    RecordedReplay = target;
                }
            }
            catch (Exception e)
            {
                Log($"保存回放失败: {e.Message}");
            }
        }
        if (!_frozen)
        {
            try
            {
                _channel.TickOutgoing();
                _channel.Disconnect();
            }
            catch (Exception)
            {
            }
        }
        Session?.Dispose();
        Done.TrySetResult(error == null);
    }

    private void Log(string msg)
    {
        if (!_opt.Quiet) Console.WriteLine($"[c{_index}] {msg}");
    }
}
