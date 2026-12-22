using System.Text.Json;
using KiHan.Config;
using KiHan.Logic;
using KiHan.Logic.Data;
using KiHan.Network;
using KiHan.Network.Battle;
using Naruto.Server.Infra;
using Naruto.Server.Validation;

namespace Naruto.Server.Battle;

/// <summary>
/// 一个战斗房间 (只在战斗网络线程上访问)：
/// 准备 (2001 进房 → 2010 阵容 + 2002 准备 → 双方阵容齐后广播 2011 → 全员准备后 2003) → 对局 (2004 合成确认帧，2005 下发，校验器逐帧重放) → 结算 (2007 + 上报大厅 + 落盘回放) → 关闭
/// </summary>
public sealed class BattleRoom
{
    public enum RoomState { Preparing, Playing, Ending, Closed }

    private enum EndRequest { None, Disconnect, Timeout }

    /// <summary>单次下发的最多 2005 包数：不超过客户端乱序接收窗口 (ConfirmedFrameReceiver.Window)</summary>
    private const int MaxFramePacketsPerSend = ConfirmedFrameReceiver.Window / BattleNetConfig.MaxFramesPerPacket;

    /// <summary>结算后保持连接的时间 (让 2007 送达)</summary>
    private const int CloseDelayMs = 3000;

    private const int MaxPendingHashes = 256;

    private sealed class Player
    {
        public int Index;
        public int GameId => Index + 1;
        public RoomPlayerInfo Info;
        public Conn Conn;
        public bool Entered;
        public bool Left;
        public List<LineupMember> Lineup;
        public bool Ready;

        // 2005 下发状态
        public uint ClientAck;
        public uint PushedFrame;
        public long LastFrameSendMs;
        public int FramePacketsSent;

        public int RttMs = -1;

        // 2006
        public GameOverReq Report;
        public bool ReportMismatch;

        // 2014
        public readonly Dictionary<uint, ulong> PendingHashes = new Dictionary<uint, ulong>();
        public int HashReports;
        public int HashMatches;
        public int HashMismatches;
        public bool Desynced;
        public uint DesyncFrame;
    }

    private readonly BattleServer _server;
    private readonly Player[] _players;
    private readonly long _createdAtMs;
    private long _startedAtMs;

    private FrameComposer _composer;
    private ConfirmedFrameLog _log;
    private uint _validatedUpTo;
    private readonly Action<uint, byte[], int> _onFrame;

    private readonly InputPacket _inputPacket = new InputPacket();
    private readonly FramePacket _framePacket = new FramePacket();
    private readonly PingReqPacket _pingReq = new PingReqPacket();
    private readonly PingNtfPacket _pingNtf = new PingNtfPacket();
    private readonly byte[] _buffer = new byte[FramePacket.SizeOf(FramePacket.MaxCount, BattleNetConfig.MaxPlayers)];

    private bool _lineupsBroadcast;
    private byte[] _lineupNtf;
    private string _playerListJson;

    // 校验器
    private bool _validatorCreated;
    private bool _validatorBroken;
    private FinishedEvent _serverFinished;
    private readonly SortedDictionary<uint, ulong> _serverHashes = new SortedDictionary<uint, ulong>();
    private ulong _finalHash;
    private uint _finalHashFrame;

    // 结算
    private EndRequest _pendingEnd;
    private int _barrierToken;
    private long _resultDeadlineMs;
    private long _closeAtMs;
    private GameResult _result;

    public int Id { get; }
    public RoomState State { get; private set; } = RoomState.Preparing;
    public bool IsClosed => State == RoomState.Closed;

    public BattleRoom(BattleServer server, int id, RoomPlayerInfo[] players, long nowMs)
    {
        _server = server;
        Id = id;
        _createdAtMs = nowMs;
        _players = new Player[players.Length];
        for (int i = 0; i < players.Length; i++) _players[i] = new Player { Index = i, Info = players[i] };
        _onFrame = OnFrameConfirmed;
        _playerListJson = JsonSerializer.Serialize(players.Select((p, i) => new { game_id = i + 1, uid = p.Uid, nickname = p.Nickname }), JsonText.Compact);
    }

    // ======================= 进房 / 断开 =======================

    /// <summary>2001：校验凭证属于本房间 (版本与数据哈希已由 BattleServer 校验)</summary>
    public int TryEnter(Conn conn, EnterRoomReq req, long nowMs)
    {
        Player p = _players.FirstOrDefault(x => x.Info.GatewayConnId == req.conn_id && x.Info.GatewayKey == req.conn_key);
        if (p == null || req.conn_id == 0) return BattleErrorCode.PlayerNotInRoom;
        if (State != RoomState.Preparing) return BattleErrorCode.InvalidState;

        if (p.Conn != null && p.Conn != conn)
        {
            // 准备阶段重连：顶掉旧连接
            Conn old = p.Conn;
            old.Room = null;
            _server.Kick(old, 1);
            Log.Info("room", $"房间 {Id} game_id {p.GameId} 重新进房，断开旧连接 {old.Id}");
        }
        p.Conn = conn;
        p.Entered = true;
        p.Left = false;
        conn.Room = this;
        conn.GameId = p.GameId;
        ResendEnterRsp(conn);
        if (_lineupsBroadcast) _server.SendProto(conn, BattleCmd.LineupNtf, _lineupNtf);
        Log.Info("room", $"房间 {Id} {p.Info.Nickname}({p.Info.Uid}) 进房，game_id {p.GameId}，连接 {conn.Id} ({conn.Endpoint})");
        return BattleErrorCode.Ok;
    }

    public void ResendEnterRsp(Conn conn)
    {
        _server.SendProto(conn, BattleCmd.EnterRoom, new EnterRoomRsp
        {
            err_code = 0,
            snapshot = new RoomSnapshot { room_id = Id, player_list_json = _playerListJson },
            my_game_id = conn.GameId,
        }.Serialize());
    }

    /// <summary>连接断开 (kcp2k 超时、对端断开或被踢)</summary>
    public void OnConnectionClosed(Conn conn, long nowMs)
    {
        Player p = _players.FirstOrDefault(x => x.Conn == conn);
        if (p == null) return;
        p.Conn = null;
        p.Left = true;
        switch (State)
        {
            case RoomState.Preparing:
            {
                Player other = _players.FirstOrDefault(x => x != p && x.Entered && !x.Left);
                Log.Info("room", $"房间 {Id} {p.Info.Nickname}({p.Info.Uid}) 开局前掉线");
                Finalize(GameOverReason.OpponentDisconnected, other?.GameId ?? 0, "rule", nowMs);
                break;
            }
            case RoomState.Playing:
                _composer.Online[p.Index] = false;
                Log.Info("room", $"房间 {Id} {p.Info.Nickname}({p.Info.Uid}) 对局中掉线 (帧 {_log.LastFrame})");
                if (_pendingEnd != EndRequest.None) break;
                if (_serverFinished != null) FinalizeFromServer(nowMs);
                else RequestEnd(EndRequest.Disconnect, nowMs);
                break;
        }
    }

    /// <summary>准备阶段玩家网关断开且尚未进入战斗服：立即中止房间，避免对手卡在准备页</summary>
    public void OnPlayerGatewayDisconnected(uint uid, long nowMs)
    {
        if (State != RoomState.Preparing) return;
        Player p = _players.FirstOrDefault(x => x.Info.Uid == uid);
        if (p == null || p.Entered || p.Left) return;
        p.Left = true;
        Log.Info("room", $"房间 {Id} {p.Info.Nickname}({p.Info.Uid}) 进房前网关断开，中止房间");
        Finalize(GameOverReason.OpponentDisconnected, 0, "rule", nowMs);
    }

    // ======================= 消息 =======================

    public void OnMessage(Conn conn, ushort cmd, ArraySegment<byte> payload, long nowMs)
    {
        Player p = _players[conn.GameId - 1];
        switch (cmd)
        {
            case BattleCmd.Input:
                OnInput(conn, p, payload, nowMs);
                break;
            case BattleCmd.Ping:
                OnPing(conn, p, payload, nowMs);
                break;
            case BattleCmd.Lineup:
                OnLineup(conn, p, LineupReq.Deserialize(ToArray(payload)), nowMs);
                break;
            case BattleCmd.PlayerReady:
                OnReady(conn, p, nowMs);
                break;
            case BattleCmd.GameOver:
                OnGameOverReq(conn, p, GameOverReq.Deserialize(ToArray(payload)), nowMs);
                break;
            case BattleCmd.Emoji:
                OnEmoji(conn, p, EmojiReq.Deserialize(ToArray(payload)), nowMs);
                break;
            case BattleCmd.StateHash:
                OnStateHash(conn, p, StateHashReport.Deserialize(ToArray(payload)));
                break;
        }
    }

    private void OnLineup(Conn conn, Player p, LineupReq req, long nowMs)
    {
        if (State != RoomState.Preparing || _lineupsBroadcast)
        {
            Log.Debug("room", $"房间 {Id} game_id {p.GameId} 阵容已确定，忽略 2010");
            return;
        }
        string error = ValidateLineup(req.members);
        if (error != null)
        {
            _server.Illegal(conn, $"阵容非法: {error}");
            return;
        }
        p.Lineup = req.members.Select(m => new LineupMember { character_id = m.character_id, secret = m.secret ?? "" }).ToList();
        Log.Info("room", $"房间 {Id} game_id {p.GameId} 阵容: {string.Join(", ", p.Lineup.Select(m => string.IsNullOrEmpty(m.secret) ? $"{m.character_id}" : $"{m.character_id}+{m.secret}"))}");

        if (_players.All(x => x.Lineup != null))
        {
            var ntf = new LineupNtf();
            foreach (Player x in _players) ntf.lineups.Add(new PlayerLineup { game_id = x.GameId, members = x.Lineup });
            _lineupNtf = ntf.Serialize();
            _lineupsBroadcast = true;
            foreach (Player x in _players) _server.SendProto(x.Conn, BattleCmd.LineupNtf, _lineupNtf);
        }
        TryStart(nowMs);
    }

    private static string ValidateLineup(List<LineupMember> members)
    {
        if (members == null || members.Count < 1 || members.Count > 3) return $"人数 {members?.Count ?? 0} 不在 1..3";
        foreach (LineupMember m in members)
        {
            if (!CharacterFactory.IsKnown(m.character_id)) return $"未知角色 {m.character_id}";
            if (!string.IsNullOrEmpty(m.secret) && SecretScrollRegistry.Find(m.secret) == null) return $"未知秘卷 {m.secret}";
        }
        return null;
    }

    private void OnReady(Conn conn, Player p, long nowMs)
    {
        if (State != RoomState.Preparing)
        {
            _server.SendProto(conn, BattleCmd.PlayerReady, new PlayerReadyRsp { err_code = BattleErrorCode.InvalidState }.Serialize());
            return;
        }
        p.Ready = true;
        _server.SendProto(conn, BattleCmd.PlayerReady, new PlayerReadyRsp { err_code = 0 }.Serialize());
        TryStart(nowMs);
    }

    private void TryStart(long nowMs)
    {
        if (State != RoomState.Preparing || !_lineupsBroadcast) return;
        if (!_players.All(x => x.Conn != null && x.Ready && x.Lineup != null)) return;

        var cfg = Cfg;
        State = RoomState.Playing;
        _startedAtMs = nowMs;
        _composer = new FrameComposer(_players.Length, cfg.MaxInputLead, cfg.FrameWaitTimeoutMs, (uint)cfg.MaxMatchFrames);
        for (int i = 0; i < _players.Length; i++) _composer.Online[i] = true;
        _log = new ConfirmedFrameLog(_players.Length, 2048);
        _server.Validator.CreateRoom(Id, LoadoutsOf(_players[0]), LoadoutsOf(_players[1]));
        _validatorCreated = true;
        byte[] start = new GameStartNtf { room_id = Id }.Serialize();
        foreach (Player x in _players) _server.SendProto(x.Conn, BattleCmd.GameStart, start);
        Log.Info("room", $"房间 {Id} 开局 (准备耗时 {nowMs - _createdAtMs}ms)");
    }

    private static PlayerLoadout[] LoadoutsOf(Player p)
    {
        return p.Lineup.Select(m => new PlayerLoadout { characterId = m.character_id, secret = m.secret ?? "" }).ToArray();
    }

    private void OnInput(Conn conn, Player p, ArraySegment<byte> payload, long nowMs)
    {
        if (State != RoomState.Playing) return;
        if (!_inputPacket.TryRead(payload.Array, payload.Offset, payload.Count))
        {
            _server.Illegal(conn, $"2004 格式错误 ({payload.Count} 字节)");
            return;
        }
        if (_composer.OnInput(p.Index, _inputPacket, nowMs) == FrameComposer.InputResult.Illegal)
        {
            _server.Illegal(conn, $"2004 非法: 帧 {_inputPacket.FirstFrame}..{_inputPacket.LastFrame}，已确认 {_composer.Confirmed}，窗口 {_composer.MaxLead}");
            return;
        }
        uint ack = Math.Min(_inputPacket.AckFrame, _log.LastFrame);
        if (ack > p.ClientAck) p.ClientAck = ack;
    }

    private bool RateLimit(Conn conn, long nowMs, bool emoji)
    {
        if (nowMs - conn.RateWindowStartMs >= 1000)
        {
            conn.RateWindowStartMs = nowMs;
            conn.PingsInWindow = 0;
            conn.EmojisInWindow = 0;
        }
        if (emoji) return ++conn.EmojisInWindow <= Cfg.MaxEmojiPerSecond;
        return ++conn.PingsInWindow <= Cfg.MaxPingPerSecond;
    }

    private void OnPing(Conn conn, Player p, ArraySegment<byte> payload, long nowMs)
    {
        if (!_pingReq.TryRead(payload.Array, payload.Offset, payload.Count))
        {
            _server.Illegal(conn, "2012 格式错误");
            return;
        }
        if (!RateLimit(conn, nowMs, emoji: false))
        {
            _server.Illegal(conn, "2012 过于频繁");
            return;
        }
        if (_pingReq.MyRttMs > 0 || _pingReq.Seq > 1) p.RttMs = _pingReq.MyRttMs;
        _pingNtf.Seq = _pingReq.Seq;
        _pingNtf.ClientTimeMs = _pingReq.ClientTimeMs;
        _pingNtf.PlayerCount = _players.Length;
        for (int i = 0; i < _players.Length; i++)
        {
            _pingNtf.GameIds[i] = (byte)_players[i].GameId;
            _pingNtf.RttMs[i] = (ushort)Math.Max(0, _players[i].RttMs);
        }
        int size = _pingNtf.Write(_buffer, 0);
        _server.Send(conn, BattleCmd.PingNtf, _buffer, 0, size);
    }

    private void OnEmoji(Conn conn, Player p, EmojiReq req, long nowMs)
    {
        if (!RateLimit(conn, nowMs, emoji: true))
        {
            _server.Illegal(conn, "2008 过于频繁");
            return;
        }
        byte[] ntf = new EmojiNtf { game_id = p.GameId, emoji_id = req.emoji_id }.Serialize();
        foreach (Player x in _players) _server.SendProto(x.Conn, BattleCmd.EmojiNtf, ntf);
    }

    private void OnGameOverReq(Conn conn, Player p, GameOverReq req, long nowMs)
    {
        _server.SendProto(conn, BattleCmd.GameOver, new GameOverRsp { err_code = 0 }.Serialize());
        if (p.Report != null) return;
        p.Report = req;
        Log.Info("room", $"房间 {Id} {p.Info.Nickname}({p.Info.Uid}) 上报 2006: 胜者 game_id {req.winner_game_id}，血量 {req.p1_hp} / {req.p2_hp}");
        if (_result != null)
        {
            // 结算后才到的 2006：只比对、记录
            CompareReport(p, _result);
            RoomSummaries.Put(BuildSummary());
        }
    }

    private void OnStateHash(Conn conn, Player p, StateHashReport rep)
    {
        if (State == RoomState.Preparing || _log == null)
        {
            _server.Illegal(conn, "开局前上报 2014");
            return;
        }
        if (rep.frame_id == 0 || rep.frame_id % BattleNetConfig.HashReportInterval != 0 || rep.frame_id > _log.LastFrame)
        {
            _server.Illegal(conn, $"2014 帧号非法 {rep.frame_id} (已确认 {_log.LastFrame})");
            return;
        }
        p.HashReports++;
        if (_serverHashes.TryGetValue(rep.frame_id, out ulong serverHash))
        {
            CompareHash(p, rep.frame_id, rep.hash, serverHash);
        }
        else if (!_validatorBroken)
        {
            if (p.PendingHashes.Count >= MaxPendingHashes) p.PendingHashes.Remove(p.PendingHashes.Keys.Min());
            p.PendingHashes[rep.frame_id] = rep.hash;
        }
    }

    private void CompareHash(Player p, uint frame, ulong clientHash, ulong serverHash)
    {
        if (clientHash == serverHash)
        {
            p.HashMatches++;
            return;
        }
        p.HashMismatches++;
        if (p.Desynced) return;
        p.Desynced = true;
        p.DesyncFrame = frame;
        string note = $"desync room={Id} uid={p.Info.Uid} game_id={p.GameId} frame={frame} client={BattleIdentity.FormatHash(clientHash)} server={BattleIdentity.FormatHash(serverHash)}";
        string path = SaveReplay(note, Path.Combine("desync", $"room{Id}-uid{p.Info.Uid}-f{frame}.khrp"), -1, 0, 0, 0, 0);
        Log.Warn("desync", $"[Desync] 房间 {Id} {p.Info.Nickname}({p.Info.Uid}) game_id {p.GameId} 帧 {frame} 哈希不一致: 客户端 {BattleIdentity.FormatHash(clientHash)}，服务器 {BattleIdentity.FormatHash(serverHash)}，回放 {path}");
    }

    // ======================= 校验器事件 =======================

    public void OnValidationEvent(ValidationEvent e, long nowMs)
    {
        switch (e)
        {
            case HashEvent h:
                _serverHashes[h.Frame] = h.Hash;
                foreach (Player p in _players)
                {
                    if (p.PendingHashes.Remove(h.Frame, out ulong clientHash)) CompareHash(p, h.Frame, clientHash, h.Hash);
                }
                break;
            case FinishedEvent f:
                if (_serverFinished != null) break;
                _serverFinished = f;
                _finalHash = f.Hash;
                _finalHashFrame = f.Frame;
                Log.Info("room", $"房间 {Id} 校验器结束于帧 {f.Frame}: 胜者 game_id {f.WinnerGameId}，血量 {f.P1Hp} / {f.P2Hp}，哈希 {BattleIdentity.FormatHash(f.Hash)}");
                if (State == RoomState.Playing && _pendingEnd == EndRequest.None) _resultDeadlineMs = nowMs + Cfg.ResultGraceMs;
                break;
            case BarrierEvent b:
                if (b.Token == _barrierToken && _pendingEnd != EndRequest.None) OnBarrier(b.Judgement, nowMs);
                break;
            case ValidatorErrorEvent err:
                _validatorBroken = true;
                foreach (Player p in _players) p.PendingHashes.Clear();
                Log.Error("room", $"房间 {Id} 校验器失效 (帧 {err.Frame}): {err.Message}；本局不能由服务器裁决");
                break;
        }
    }

    // ======================= 每轮更新 =======================

    public void Update(long nowMs)
    {
        switch (State)
        {
            case RoomState.Preparing:
                if (!_players.All(x => x.Entered) && nowMs - _createdAtMs > Cfg.EnterRoomTimeoutMs) EnterTimeout(nowMs);
                else if (nowMs - _createdAtMs > Cfg.PrepareTimeoutMs) PrepareTimeout(nowMs);
                break;
            case RoomState.Playing:
                UpdatePlaying(nowMs);
                break;
            case RoomState.Ending:
                if (nowMs >= _closeAtMs) Close();
                break;
        }
    }

    private void UpdatePlaying(long nowMs)
    {
        if (_pendingEnd == EndRequest.None)
        {
            uint before = _log.LastFrame;
            int n = _composer.Compose(nowMs, _onFrame);
            if (n > 0)
            {
                _server.AddConfirmedFrames(n);
                PostFramesToValidator();
            }
            else if (before == 0 && nowMs - _startedAtMs > Cfg.PrepareTimeoutMs)
            {
                // 开局后迟迟没有任何输入 (双方都卡在加载)：按未开局处理
                Log.Warn("room", $"房间 {Id} 开局 {Cfg.PrepareTimeoutMs}ms 内没有任何确认帧");
                RequestEnd(EndRequest.Timeout, nowMs);
            }
            if (_composer.ReachedLimit && _serverFinished == null && _pendingEnd == EndRequest.None)
            {
                Log.Warn("room", $"房间 {Id} 确认帧达到上限 {_composer.MaxFrames}，强制结束");
                RequestEnd(EndRequest.Timeout, nowMs);
            }
        }

        foreach (Player p in _players) PushFrames(p, nowMs);

        if (State != RoomState.Playing || _pendingEnd != EndRequest.None) return;
        if (_serverFinished != null)
        {
            if (AllReported() || nowMs >= _resultDeadlineMs) FinalizeFromServer(nowMs);
        }
        else if (_validatorBroken && AllReported())
        {
            // 校验器失效：只能取双方一致的 2006
            int w = ConsensusWinner(out bool agree);
            Finalize(GameOverReason.Normal, agree ? w : 0, agree ? "clients" : "none", nowMs);
        }
    }

    private void OnFrameConfirmed(uint frame, byte[] inputs, int filledMask)
    {
        _log.Append(inputs, 0);
    }

    private void PostFramesToValidator()
    {
        uint first = _validatedUpTo + 1;
        uint last = _log.LastFrame;
        if (first > last || !_validatorCreated) return;
        int frameSize = _log.FrameSize;
        int count = (int)(last - first + 1);
        var data = new byte[count * frameSize];
        ArraySegment<byte> raw = _log.Raw;
        Buffer.BlockCopy(raw.Array, raw.Offset + (int)(first - 1) * frameSize, data, 0, data.Length);
        _server.Validator.Frames(Id, first, count, _players.Length, data);
        _validatedUpTo = last;
    }

    /// <summary>
    /// 2005：有新确认帧时立即发「客户端 ack + 1」到最新帧；客户端 ack 落后且距上次发送 ≥ FrameResendIntervalMs 时重发
    /// </summary>
    private void PushFrames(Player p, long nowMs)
    {
        if (p.Conn == null || _log.LastFrame == 0) return;
        uint last = _log.LastFrame;
        bool hasNew = last > p.PushedFrame;
        bool lagging = p.ClientAck < last && nowMs - p.LastFrameSendMs >= Cfg.FrameResendIntervalMs;
        if (!hasNew && !lagging) return;

        uint from = p.ClientAck + 1;
        uint inputAck = _composer.InputAckOf(p.Index);
        for (int i = 0; i < MaxFramePacketsPerSend && from <= last; i++)
        {
            int n = _log.FillPacket(_framePacket, inputAck, from);
            if (n == 0) break;
            int size = _framePacket.Write(_buffer, 0);
            _server.Send(p.Conn, BattleCmd.Frames, _buffer, 0, size);
            p.FramePacketsSent++;
            from += (uint)n;
        }
        p.PushedFrame = last;
        p.LastFrameSendMs = nowMs;
    }

    private bool AllReported()
    {
        foreach (Player p in _players)
        {
            if (p.Conn != null && p.Report == null) return false;
        }
        return true;
    }

    /// <summary>双方 (全部玩家) 2006 的胜者是否一致</summary>
    private int ConsensusWinner(out bool agree)
    {
        agree = _players.All(p => p.Report != null);
        if (!agree) return 0;
        int w = _players[0].Report.winner_game_id;
        agree = _players.All(p => p.Report.winner_game_id == w);
        return w;
    }

    // ======================= 结算 =======================

    private void EnterTimeout(long nowMs)
    {
        List<Player> entered = _players.Where(p => p.Entered && !p.Left).ToList();
        Log.Warn("room", $"房间 {Id} 进房超时 ({Cfg.EnterRoomTimeoutMs}ms)，已进房: {string.Join(",", entered.Select(p => $"{p.Info.Nickname}({p.GameId})"))}");
        foreach (Player p in _players.Where(p => !p.Entered)) p.Left = true;
        Finalize(GameOverReason.OpponentDisconnected, 0, "rule", nowMs);
    }

    private void PrepareTimeout(long nowMs)
    {
        List<Player> ready = _players.Where(p => p.Conn != null && p.Ready && p.Lineup != null).ToList();
        int winner = ready.Count == 1 ? ready[0].GameId : 0;
        Log.Warn("room", $"房间 {Id} 准备超时 ({Cfg.PrepareTimeoutMs}ms)，就绪: {string.Join(",", ready.Select(p => p.GameId))}");
        foreach (Player p in _players.Where(p => !ready.Contains(p))) p.Left = true;
        Finalize(GameOverReason.OpponentDisconnected, winner, "rule", nowMs);
    }

    private void RequestEnd(EndRequest kind, long nowMs)
    {
        _pendingEnd = kind;
        _barrierToken++;
        if (_validatorCreated && !_validatorBroken)
        {
            _server.Validator.Barrier(Id, _barrierToken);
            return;
        }
        OnBarrier(null, nowMs);
    }

    private void OnBarrier(Judgement j, long nowMs)
    {
        EndRequest kind = _pendingEnd;
        if (j != null && !j.Broken)
        {
            _finalHash = j.LastHash;
            _finalHashFrame = j.LastFrame;
        }
        if (j != null && j.Finished)
        {
            // 对局在已确认的帧内已按规则结束
            Finalize(GameOverReason.Normal, j.WinnerGameId, "server", nowMs, j.FinishedFrame, j.P1Hp, j.P2Hp);
            return;
        }
        if (kind == EndRequest.Disconnect)
        {
            Player remain = _players.FirstOrDefault(p => !p.Left);
            Finalize(GameOverReason.OpponentDisconnected, remain?.GameId ?? 0, "rule", nowMs, _log.LastFrame, j?.P1Hp ?? 0, j?.P2Hp ?? 0);
            return;
        }
        bool usable = j != null && !j.Broken;
        if (usable)
        {
            Log.Info("room", $"房间 {Id} 超帧裁决: 阶段 {j.Phase} 回合 {j.Round}，剩余 {j.P1Remaining} / {j.P2Remaining}，血量 {j.P1Hp} / {j.P2Hp}");
        }
        Finalize(GameOverReason.Timeout, usable ? j.WinnerGameId : 0, usable ? "server" : "none", nowMs, _log?.LastFrame ?? 0, j?.P1Hp ?? 0, j?.P2Hp ?? 0);
    }

    private void FinalizeFromServer(long nowMs)
    {
        FinishedEvent f = _serverFinished;
        int winner = f.WinnerGameId;
        string source = "server";
        if (!_server.Config.AuthorityEffective)
        {
            // 观察模式：线上客户端与镜像版本不同，双方一致的 2006 优先
            int clients = ConsensusWinner(out bool agree);
            if (agree)
            {
                if (clients != winner) Log.Warn("room", $"房间 {Id} [观察模式] 客户端一致结果 game_id {clients} 与服务器 {winner} 不同，按客户端结算");
                winner = clients;
                source = "clients";
            }
        }
        Finalize(GameOverReason.Normal, winner, source, nowMs, f.Frame, f.P1Hp, f.P2Hp);
    }

    private void Finalize(GameOverReason reason, int winnerGameId, string source, long nowMs, uint endFrame = 0, int p1Hp = 0, int p2Hp = 0)
    {
        if (State == RoomState.Ending || State == RoomState.Closed) return;
        bool started = State == RoomState.Playing;
        State = RoomState.Ending;
        _pendingEnd = EndRequest.None;

        uint winnerUid = winnerGameId > 0 && winnerGameId <= _players.Length ? _players[winnerGameId - 1].Info.Uid : 0;
        _result = new GameResult
        {
            RoomId = Id,
            Uids = _players.Select(p => p.Info.Uid).ToArray(),
            Nicknames = _players.Select(p => p.Info.Nickname).ToArray(),
            WinnerGameId = winnerGameId,
            WinnerUid = winnerUid,
            Reason = (int)reason,
            Started = started,
            EndFrame = endFrame,
            P1Hp = p1Hp,
            P2Hp = p2Hp,
            Source = source,
        };

        foreach (Player p in _players)
        {
            if (p.Report != null) CompareReport(p, _result);
        }
        foreach (Player p in _players)
        {
            if (p.Desynced || p.ReportMismatch) _result.DesyncUids.Add(p.Info.Uid);
        }

        if (started)
        {
            if (_finalHashFrame > 0) _serverHashes[_finalHashFrame] = _finalHash;
            _result.ReplayPath = SaveReplay(source, $"room{Id}.khrp", winnerGameId, (int)reason, p1Hp, p2Hp, endFrame);
            if (_validatorCreated) _server.Validator.Close(Id);
        }

        RoomSummaries.Put(BuildSummary());

        byte[] ntf = new GameOverNtf { room_id = Id, winner_uid = winnerUid, winner_game_id = winnerGameId, reason = (int)reason }.Serialize();
        foreach (Player p in _players) _server.SendProto(p.Conn, BattleCmd.GameOverNtf, ntf);

        Log.Info("room", $"房间 {Id} 结算: reason {reason}，胜者 game_id {winnerGameId} (uid {winnerUid})，来源 {source}，结束帧 {endFrame}，" +
                         $"确认帧 {_log?.LastFrame ?? 0}，用时 {(started ? nowMs - _startedAtMs : 0)}ms，" +
                         string.Join("；", _players.Select(PlayerStats)) +
                         (_result.DesyncUids.Count > 0 ? $"，不同步 uid: {string.Join(",", _result.DesyncUids)}" : ""));

        _server.ReportResult(_result);
        _closeAtMs = nowMs + CloseDelayMs;
    }

    private string PlayerStats(Player p)
    {
        string s = $"game_id {p.GameId} uid {p.Info.Uid}";
        if (_composer != null)
        {
            int i = p.Index;
            s += $" 填充 {_composer.Fills[i]} 迟到 {_composer.LateInputs[i]} 重复 {_composer.DuplicateInputs[i]} 非法 {_composer.IllegalPackets[i]}";
        }
        s += $" 哈希 {p.HashMatches}/{p.HashReports}" + (p.Desynced ? $" (首次不一致帧 {p.DesyncFrame})" : "");
        s += $" RTT {p.RttMs}ms 2005包 {p.FramePacketsSent}";
        if (p.Report != null) s += $" 2006 胜者 {p.Report.winner_game_id}" + (p.ReportMismatch ? " (与服务器不同)" : "");
        return s;
    }

    /// <summary>2006 与最终结果比对 (只比胜者；血量只记录)</summary>
    private void CompareReport(Player p, GameResult result)
    {
        if (result.Reason != (int)GameOverReason.Normal || p.ReportMismatch) return;
        if (p.Report.winner_game_id == result.WinnerGameId) return;
        p.ReportMismatch = true;
        Log.Warn("desync", $"[ResultMismatch] 房间 {Id} {p.Info.Nickname}({p.Info.Uid}) game_id {p.GameId} 上报胜者 {p.Report.winner_game_id} (血量 {p.Report.p1_hp} / {p.Report.p2_hp})，" +
                           $"最终结果 {result.WinnerGameId} (来源 {result.Source}，血量 {result.P1Hp} / {result.P2Hp})");
    }

    private void Close()
    {
        State = RoomState.Closed;
        foreach (Player p in _players)
        {
            if (p.Conn == null) continue;
            p.Conn.Room = null;
            _server.Kick(p.Conn, 1);
            p.Conn = null;
        }
    }

    // ======================= 回放与摘要 =======================

    /// <summary>落盘回放 (构造在网络线程，写文件在线程池)；返回路径，未开局返回空</summary>
    private string SaveReplay(string note, string relativePath, int winnerGameId, int reason, int p1Hp, int p2Hp, uint endFrame)
    {
        if (_log == null || _players.Any(p => p.Lineup == null)) return "";
        var replay = new BattleReplay
        {
            LogicVersion = BattleIdentity.LogicVersion,
            DataHash = _server.DataHash,
            RoomId = Id,
            Source = ReplaySource.Server,
            WinnerGameId = winnerGameId,
            Reason = reason,
            P1Hp = p1Hp,
            P2Hp = p2Hp,
            EndFrame = endFrame,
            Note = note ?? "",
        };
        foreach (Player p in _players)
        {
            var rp = new ReplayPlayer { Uid = p.Info.Uid, Nickname = p.Info.Nickname ?? "" };
            rp.Lineup.AddRange(LoadoutsOf(p));
            replay.Players.Add(rp);
        }
        replay.SetFrames(_log);
        foreach (KeyValuePair<uint, ulong> h in _serverHashes)
        {
            if (h.Key <= replay.FrameCount) replay.Hashes.Add(new ReplayHash(h.Key, h.Value));
        }
        string path = Path.GetFullPath(Path.Combine(_server.Config.ReplayDir, DateTime.Now.ToString("yyyyMMdd"), relativePath));
        if (File.Exists(path))
        {
            // 不覆盖已有回放 (房间号由 RoomIdAllocator 保证不重复，这里只是兜底)
            path = Path.ChangeExtension(path, null) + $"-{DateTime.Now:HHmmssfff}.khrp";
        }
        Task.Run(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                replay.Save(path);
            }
            catch (Exception e)
            {
                Log.Error("replay", $"保存回放失败 {path}: {e.Message}");
            }
        });
        return path;
    }

    private RoomSummary BuildSummary()
    {
        return new RoomSummary
        {
            RoomId = Id,
            WinnerGameId = _result.WinnerGameId,
            WinnerUid = _result.WinnerUid,
            Reason = _result.Reason,
            Source = _result.Source,
            Started = _result.Started,
            EndFrame = _result.EndFrame,
            ConfirmedFrames = _log?.LastFrame ?? 0,
            TimeoutFrames = _composer?.TimeoutFrames ?? 0,
            ServerFinishedFrame = _serverFinished?.Frame ?? 0,
            ValidatorBroken = _validatorBroken,
            ServerHashes = _serverHashes.Select(h => new RoomSummary.FrameHash { Frame = h.Key, Hash = BattleIdentity.FormatHash(h.Value) }).ToList(),
            ReplayPath = _result.ReplayPath,
            DurationMs = _composer != null ? _server.NowMs - _startedAtMs : 0,
            Players = _players.Select(p => new RoomSummary.PlayerSummary
            {
                GameId = p.GameId,
                Uid = p.Info.Uid,
                Nickname = p.Info.Nickname,
                Fills = _composer?.Fills[p.Index] ?? 0,
                LateInputs = _composer?.LateInputs[p.Index] ?? 0,
                DuplicateInputs = _composer?.DuplicateInputs[p.Index] ?? 0,
                IllegalInputs = _composer?.IllegalPackets[p.Index] ?? 0,
                HashReports = p.HashReports,
                HashMatches = p.HashMatches,
                HashMismatches = p.HashMismatches,
                DesyncFrame = p.DesyncFrame,
                ReportedWinner = p.Report?.winner_game_id ?? -1,
                ReportMismatch = p.ReportMismatch,
                RttMs = p.RttMs,
                Left = p.Left,
            }).ToList(),
        };
    }

    // ======================= 工具 =======================

    private Naruto.Server.Config.ServerConfig Cfg => _server.Config;

    private static byte[] ToArray(ArraySegment<byte> segment)
    {
        if (segment.Array == null || segment.Count == 0) return Array.Empty<byte>();
        var data = new byte[segment.Count];
        Buffer.BlockCopy(segment.Array, segment.Offset, data, 0, segment.Count);
        return data;
    }
}
