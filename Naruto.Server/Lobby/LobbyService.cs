using System.Text;
using System.Text.Json;
using KiHan.Network;
using Naruto.Server.Account;
using Naruto.Server.Battle;
using Naruto.Server.Gateway;
using Naruto.Server.Infra;

namespace Naruto.Server.Lobby;

/// <summary>
/// 大厅 (1001~1009)：登录 / 建角 / 匹配 (先到先配，两两成房) / 玩家数据 / 在线人数；接收战斗服结算 (ReportGameResult) 更新战绩并追加结算日志。
/// 线程安全 (单锁)，网关各连接的接收任务与战斗网络线程都会调用
/// </summary>
public sealed class LobbyService
{
    private sealed class QueueEntry
    {
        public GatewaySession Session;
        public int CharacterId;
        public DateTime EnqueuedAt;
    }

    private readonly object _lock = new object();
    private readonly AccountStore _accounts;
    private readonly Dictionary<uint, GatewaySession> _online = new Dictionary<uint, GatewaySession>();
    private readonly List<QueueEntry> _queue = new List<QueueEntry>();
    private readonly Dictionary<uint, int> _inRoom = new Dictionary<uint, int>();
    private readonly string _resultLog;
    private readonly object _resultLogLock = new object();
    private long _resultsReported;

    /// <summary>建房 (战斗服 CreateRoom)：返回房间号</summary>
    public Func<RoomPlayerInfo[], int> CreateRoom { get; set; }

    /// <summary>1007 game_udp_addr</summary>
    public string GameUdpAddr { get; set; } = "";

    /// <summary>玩家在大厅房间期间断开网关通知 (用于中止未进房的准备房间)</summary>
    public Action<uint> OnPlayerGatewayDisconnected { get; set; }

    public long ResultsReported => Interlocked.Read(ref _resultsReported);

    public int OnlineCount { get { lock (_lock) return _online.Count; } }
    public int QueueCount { get { lock (_lock) return _queue.Count; } }

    public LobbyService(AccountStore accounts, string dataDir)
    {
        _accounts = accounts;
        Directory.CreateDirectory(dataDir);
        _resultLog = Path.Combine(dataDir, "game_results.jsonl");
    }

    public void Handle(GatewaySession s, ushort cmd, byte[] payload)
    {
        switch (cmd)
        {
            case LobbyCmd.Login:
                OnLogin(s);
                break;
            case LobbyCmd.Logout:
                LoggedOut(s);
                s.Send(LobbyCmd.Logout, new LogoutRsp { err_code = 0 }.Serialize());
                break;
            case LobbyCmd.CreateRole:
            {
                CreateRoleReq req = CreateRoleReq.Deserialize(payload);
                int err = _accounts.CreateRole(s.Uid, req.nickname);
                Log.Info("lobby", $"uid {s.Uid} 建角 \"{req.nickname}\": {err}");
                s.Send(LobbyCmd.CreateRole, new CreateRoleRsp { err_code = err }.Serialize());
                break;
            }
            case LobbyCmd.MatchGame:
                OnMatch(s, MatchGameReq.Deserialize(payload));
                break;
            case LobbyCmd.MatchStop:
            {
                bool removed;
                lock (_lock) removed = _queue.RemoveAll(e => e.Session == s) > 0;
                s.Send(LobbyCmd.MatchStop, new MatchStopRsp { err_code = 0, success = removed }.Serialize());
                break;
            }
            case LobbyCmd.GetPlayerData:
            {
                PlayerInfo info = PlayerOf(s.Uid);
                s.Send(LobbyCmd.GetPlayerData, new GetPlayerDataRsp { err_code = info != null ? 0 : LobbyErr.PlayerNotExists, player = info }.Serialize());
                break;
            }
            case LobbyCmd.GetOnlineCount:
                s.Send(LobbyCmd.GetOnlineCount, new GetOnlineCountRsp { err_code = 0, online_count = OnlineCount }.Serialize());
                break;
            default:
                Log.Debug("lobby", $"连接 {s.ConnId} 未知命令 {cmd}");
                break;
        }
    }

    private void OnLogin(GatewaySession s)
    {
        PlayerInfo info = PlayerOf(s.Uid);
        if (info == null)
        {
            s.Send(LobbyCmd.Login, new LoginRsp { err_code = LobbyErr.PlayerNotExists }.Serialize());
            return;
        }
        if (string.IsNullOrEmpty(info.nickname))
        {
            // 没有角色：下发 1004 让客户端建角 (建角成功后客户端重发 1001)
            s.Send(LobbyCmd.CreateRoleNtf, new CreateRoleNtf().Serialize());
            return;
        }
        GatewaySession old = null;
        lock (_lock)
        {
            if (_online.TryGetValue(s.Uid, out GatewaySession existing) && existing != s) old = existing;
            _online[s.Uid] = s;
            if (old != null) _queue.RemoveAll(e => e.Session == old);
        }
        if (old != null) Log.Info("lobby", $"uid {s.Uid} 在新连接 {s.ConnId} 登录，旧连接 {old.ConnId} 不再接收大厅推送");
        s.LoggedIn = true;
        s.Send(LobbyCmd.Login, new LoginRsp { err_code = 0, player = info }.Serialize());
        Log.Info("lobby", $"uid {s.Uid} \"{info.nickname}\" 登录大厅");
    }

    private void LoggedOut(GatewaySession s)
    {
        s.LoggedIn = false;
        bool inRoom;
        lock (_lock)
        {
            if (_online.TryGetValue(s.Uid, out GatewaySession cur) && cur == s) _online.Remove(s.Uid);
            _queue.RemoveAll(e => e.Session == s);
            inRoom = _inRoom.ContainsKey(s.Uid);
        }
        if (inRoom) OnPlayerGatewayDisconnected?.Invoke(s.Uid);
    }

    public void OnDisconnected(GatewaySession s) => LoggedOut(s);

    private void OnMatch(GatewaySession s, MatchGameReq req)
    {
        if (!s.LoggedIn)
        {
            s.Send(LobbyCmd.MatchGame, new MatchGameRsp { err_code = LobbyErr.BadReq }.Serialize());
            return;
        }
        List<(QueueEntry a, QueueEntry b)> pairs = new List<(QueueEntry, QueueEntry)>();
        lock (_lock)
        {
            if (_inRoom.ContainsKey(s.Uid) || _queue.Any(e => e.Session == s || e.Session.Uid == s.Uid))
            {
                s.Send(LobbyCmd.MatchGame, new MatchGameRsp { err_code = LobbyErr.MatchFailed }.Serialize());
                return;
            }
            _queue.Add(new QueueEntry { Session = s, CharacterId = req.character_id, EnqueuedAt = DateTime.UtcNow });
            s.Send(LobbyCmd.MatchGame, new MatchGameRsp { err_code = 0 }.Serialize());
            while (_queue.Count >= 2)
            {
                QueueEntry a = _queue[0], b = _queue[1];
                _queue.RemoveRange(0, 2);
                if (a.Session.Closed || b.Session.Closed)
                {
                    if (!a.Session.Closed) _queue.Insert(0, a);
                    if (!b.Session.Closed) _queue.Insert(0, b);
                    continue;
                }
                pairs.Add((a, b));
                _inRoom[a.Session.Uid] = -1;
                _inRoom[b.Session.Uid] = -1;
            }
        }
        foreach ((QueueEntry a, QueueEntry b) in pairs) StartRoom(a, b);
    }

    private void StartRoom(QueueEntry a, QueueEntry b)
    {
        PlayerInfo pa = PlayerOf(a.Session.Uid), pb = PlayerOf(b.Session.Uid);
        var players = new[]
        {
            new RoomPlayerInfo { Uid = a.Session.Uid, Nickname = pa?.nickname ?? "", GatewayConnId = a.Session.ConnId, GatewayKey = a.Session.Key },
            new RoomPlayerInfo { Uid = b.Session.Uid, Nickname = pb?.nickname ?? "", GatewayConnId = b.Session.ConnId, GatewayKey = b.Session.Key },
        };
        int roomId = CreateRoom(players);
        lock (_lock)
        {
            _inRoom[a.Session.Uid] = roomId;
            _inRoom[b.Session.Uid] = roomId;
        }
        string snapshot = JsonSerializer.Serialize(new
        {
            room_id = roomId,
            players = players.Select((p, i) => new { game_id = i + 1, uid = p.Uid, nickname = p.Nickname }),
        }, JsonText.Compact);
        QueueEntry[] entries = { a, b };
        for (int i = 0; i < 2; i++)
        {
            entries[i].Session.Send(LobbyCmd.MatchGameNtf, new MatchGameNtf
            {
                err_code = 0,
                room_id = roomId.ToString(),
                position = i + 1,
                room_snapshot_json = snapshot,
                game_udp_addr = GameUdpAddr ?? "",
            }.Serialize());
        }
        Log.Info("lobby", $"匹配成功: 房间 {roomId} = {players[0].Nickname}({players[0].Uid}) vs {players[1].Nickname}({players[1].Uid})");
    }

    /// <summary>战斗服结算 (ReportGameResult)：更新双方战绩，追加结算日志</summary>
    public void ReportGameResult(GameResult r)
    {
        for (int i = 0; i < r.Uids.Length; i++)
        {
            uint uid = r.Uids[i];
            string outcome = r.WinnerGameId == 0 ? "draw" : r.WinnerGameId == i + 1 ? "win" : "loss";
            _accounts.ApplyResult(uid, outcome, r.RoomId, r.Reason);
        }
        lock (_lock)
        {
            foreach (uint uid in r.Uids)
            {
                if (_inRoom.TryGetValue(uid, out int room) && room == r.RoomId) _inRoom.Remove(uid);
            }
        }
        Interlocked.Increment(ref _resultsReported);
        string line = JsonSerializer.Serialize(new
        {
            time = DateTimeOffset.Now.ToString("O"),
            room_id = r.RoomId,
            uids = r.Uids,
            winner_game_id = r.WinnerGameId,
            winner_uid = r.WinnerUid,
            reason = r.Reason,
            started = r.Started,
            end_frame = r.EndFrame,
            p1_hp = r.P1Hp,
            p2_hp = r.P2Hp,
            source = r.Source,
            desync_uids = r.DesyncUids,
            replay = r.ReplayPath,
        }, JsonText.Compact);
        lock (_resultLogLock)
        {
            try { File.AppendAllText(_resultLog, line + "\n", new UTF8Encoding(false)); }
            catch (Exception e) { Log.Error("lobby", $"写结算日志失败: {e.Message}"); }
        }
        Log.Info("lobby", $"收到结算: 房间 {r.RoomId} 胜者 uid {r.WinnerUid} (game_id {r.WinnerGameId}) reason {r.Reason}");
    }

    private PlayerInfo PlayerOf(uint uid)
    {
        if (!_accounts.TryGetPlayer(uid, out uint u, out string nickname, out string data)) return null;
        return new PlayerInfo { uid = u, nickname = nickname, data_json = data };
    }
}
