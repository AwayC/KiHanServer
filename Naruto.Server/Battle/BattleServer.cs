using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using kcp2k;
using KiHan.Network;
using KiHan.Network.Battle;
using Naruto.Server.Config;
using Naruto.Server.Infra;
using Naruto.Server.Validation;
using Log = Naruto.Server.Infra.Log;

namespace Naruto.Server.Battle;

/// <summary>
/// 战斗服：kcp2k KcpServer 监听战斗 UDP 端口，所有房间与连接状态只在一个网络线程 ("battle-net") 上访问。
/// 循环：处理收件箱 (大厅建房、校验器事件) → TickIncoming (收包回调) → 各房间 Update (合成确认帧、下发、超时) → TickOutgoing → 休眠 1ms。
/// 封包为 [CmdID u16 大端][Payload]，通道由命令号决定 (BattleCmd.IsUnreliable)，通道不符的包计为非法
/// </summary>
public sealed class BattleServer : IDisposable
{
    internal readonly ServerConfig Config;
    internal readonly ValidationPool Validator;
    internal readonly string DataHash;
    private readonly Action<GameResult> _reportResult;

    private readonly PollableKcpServer _kcp;
    private readonly ConcurrentQueue<object> _inbox = new ConcurrentQueue<object>();
    private readonly Dictionary<int, Conn> _conns = new Dictionary<int, Conn>();
    private readonly Dictionary<int, BattleRoom> _rooms = new Dictionary<int, BattleRoom>();
    private readonly List<int> _closedRooms = new List<int>();
    private readonly List<Conn> _kickList = new List<Conn>();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly byte[] _sendBuffer = new byte[64 * 1024];
    private Thread _thread;
    private volatile bool _running;
    private readonly RoomIdAllocator _roomIds;

    // ---- 统计 (网络线程写，其他线程读) ----
    private int _roomCount;
    private int _connCount;
    private long _framesConfirmed;
    private long _illegalPackets;
    public int RoomCount => Volatile.Read(ref _roomCount);
    public int ConnCount => Volatile.Read(ref _connCount);
    public long FramesConfirmed => Interlocked.Read(ref _framesConfirmed);
    public long IllegalPackets => Interlocked.Read(ref _illegalPackets);
    public long RoomsCreated => _roomIds.Allocated;

    internal long NowMs => _clock.ElapsedMilliseconds;

    /// <summary>1007 game_udp_addr (配置为空时由客户端回退为网关 IP + udp_port)</summary>
    public string PublicAddress => Config.PublicBattleAddr ?? "";

    public ushort Port { get; }

    public BattleServer(ServerConfig config, string dataHash, Action<GameResult> reportResult)
    {
        Config = config;
        DataHash = dataHash;
        _reportResult = reportResult;
        _roomIds = new RoomIdAllocator(config.DataDir);
        Validator = new ValidationPool(config.EffectiveValidatorThreads, e => _inbox.Enqueue(e));
        _kcp = new PollableKcpServer(OnConnected, OnData, OnDisconnected, OnError, config.Kcp.ToKcpConfig());
        Port = (ushort)config.BattlePort;
    }

    public void Start()
    {
        _kcp.Start(Port);
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "battle-net" };
        _thread.Start();
        Log.Info("battle", $"kcp2k 监听 UDP {Port} (Mtu {Config.Kcp.Mtu}, Interval {Config.Kcp.Interval}, Timeout {Config.Kcp.TimeoutMs}ms)，校验线程 {Validator.ThreadCount}");
    }

    public void Dispose()
    {
        _running = false;
        _thread?.Join(2000);
        try { _kcp.Stop(); } catch { }
        Validator.Dispose();
    }

    /// <summary>
    /// 大厅撮合成功后建房 (任意线程)：返回房间号。房间在网络线程处理下一轮收件箱时创建，早于客户端收到 1007 后的 2001
    /// </summary>
    public int CreateRoom(RoomPlayerInfo[] players)
    {
        int id = _roomIds.Next();
        _inbox.Enqueue(new CreateRoomCmd { RoomId = id, Players = players });
        return id;
    }

    /// <summary>大厅玩家网关断开 (任意线程)：准备阶段尚未进房时立即中止对应房间</summary>
    public void OnGatewayDisconnected(uint uid)
    {
        Post(() =>
        {
            long now = NowMs;
            foreach (BattleRoom room in _rooms.Values) room.OnPlayerGatewayDisconnected(uid, now);
        });
    }

    /// <summary>在网络线程上执行 (测试与管理用)</summary>
    public void Post(Action action) => _inbox.Enqueue(action);

    private sealed class CreateRoomCmd
    {
        public int RoomId;
        public RoomPlayerInfo[] Players;
    }

    // ======================= 主循环 =======================

    private void Loop()
    {
        bool highResTimer = OperatingSystem.IsWindows() && timeBeginPeriod(1) == 0;
        long lastStats = NowMs;
        try
        {
            while (_running)
            {
                try
                {
                    DrainInbox();
                    _kcp.TickIncoming();
                    long now = NowMs;
                    foreach (BattleRoom room in _rooms.Values)
                    {
                        room.Update(now);
                        if (room.IsClosed) _closedRooms.Add(room.Id);
                    }
                    foreach (int id in _closedRooms) _rooms.Remove(id);
                    _closedRooms.Clear();
                    CheckConnections(now);
                    _kcp.TickOutgoing();
                    Volatile.Write(ref _roomCount, _rooms.Count);
                    Volatile.Write(ref _connCount, _conns.Count);

                    if (Config.StatsLogIntervalSec > 0 && now - lastStats >= Config.StatsLogIntervalSec * 1000L)
                    {
                        lastStats = now;
                        LogStats();
                    }
                }
                catch (Exception e)
                {
                    Log.Error("battle", $"网络线程异常: {e}");
                }
                if (_inbox.IsEmpty) _kcp.WaitIncoming(1000);
            }
        }
        finally
        {
            if (highResTimer) timeEndPeriod(1);
        }
    }

    private sealed class PollableKcpServer : KcpServer
    {
        public PollableKcpServer(Action<int> onConnected, Action<int, ArraySegment<byte>, KcpChannel> onData,
            Action<int> onDisconnected, Action<int, ErrorCode, string> onError, KcpConfig config)
            : base(onConnected, onData, onDisconnected, onError, config)
        {
        }

        public void WaitIncoming(int microSeconds)
        {
            Socket s = socket;
            if (s == null)
            {
                Thread.Sleep(1);
                return;
            }
            try
            {
                s.Poll(microSeconds, SelectMode.SelectRead);
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private void DrainInbox()
    {
        while (_inbox.TryDequeue(out object item))
        {
            switch (item)
            {
                case CreateRoomCmd c:
                    _rooms[c.RoomId] = new BattleRoom(this, c.RoomId, c.Players, NowMs);
                    Log.Info("room", $"房间 {c.RoomId} 创建: {string.Join(" vs ", c.Players.Select(p => $"{p.Nickname}({p.Uid})"))}");
                    break;
                case ValidationEvent e:
                    if (_rooms.TryGetValue(e.RoomId, out BattleRoom room)) room.OnValidationEvent(e, NowMs);
                    break;
                case Action a:
                    a();
                    break;
            }
        }
    }

    private void CheckConnections(long now)
    {
        foreach (Conn conn in _conns.Values)
        {
            if (conn.KickAtMs > 0 && now >= conn.KickAtMs) _kickList.Add(conn);
            else if (conn.Room == null && conn.KickAtMs == 0 && now - conn.ConnectedAtMs > Config.EnterRoomTimeoutMs)
            {
                Log.Info("battle", $"连接 {conn.Id} ({conn.Endpoint}) {Config.EnterRoomTimeoutMs}ms 内未进房，断开");
                _kickList.Add(conn);
            }
        }
        foreach (Conn conn in _kickList) _kcp.Disconnect(conn.Id);
        _kickList.Clear();
    }

    private void LogStats()
    {
        LatencyHistogram.Snapshot lat = Validator.FrameLatency();
        double[] busy = Validator.BusyRatios();
        int playing = _rooms.Values.Count(r => r.State == BattleRoom.RoomState.Playing);
        Log.Info("stats", $"房间 {_rooms.Count} (对局中 {playing})，连接 {_conns.Count}，已确认帧 {FramesConfirmed}，校验帧 {Validator.FramesTotal}，" +
                          $"校验耗时 P50 {lat.PercentileMicros(500):F1}us P99 {lat.PercentileMicros(990):F1}us max {lat.MaxMicros:F1}us，" +
                          $"校验线程忙 {string.Join("/", busy.Select(b => $"{b * 100:F0}%"))}，队列 {Validator.QueueLength()}，非法包 {IllegalPackets}");
    }

    // ======================= kcp2k 回调 (网络线程) =======================

    private void OnConnected(int connId)
    {
        var conn = new Conn { Id = connId, ConnectedAtMs = NowMs, Endpoint = _kcp.GetClientEndPoint(connId)?.ToString() ?? "?" };
        _conns[connId] = conn;
        Log.Debug("battle", $"连接 {connId} 建立 ({conn.Endpoint})");
    }

    private void OnDisconnected(int connId)
    {
        if (!_conns.Remove(connId, out Conn conn)) return;
        conn.Closed = true;
        Log.Info("battle", $"连接 {connId} 断开 ({conn.Endpoint})" + (conn.Room != null ? $"，房间 {conn.Room.Id} game_id {conn.GameId}" : ""));
        conn.Room?.OnConnectionClosed(conn, NowMs);
    }

    private void OnError(int connId, ErrorCode error, string reason)
    {
        // 超时 / 对端断开等都会随后触发 OnDisconnected；这里只记录
        if (error == ErrorCode.Timeout) Log.Info("battle", $"连接 {connId} kcp2k 超时: {reason}");
        else Log.Debug("battle", $"连接 {connId} kcp2k {error}: {reason}");
    }

    private void OnData(int connId, ArraySegment<byte> message, KcpChannel channel)
    {
        if (!_conns.TryGetValue(connId, out Conn conn) || conn.KickAtMs > 0) return;
        if (!BattleEnvelope.TryUnpack(message, out ushort cmd, out ArraySegment<byte> payload) || !IsClientCmd(cmd))
        {
            Illegal(conn, $"未知命令 {(message.Count >= 2 ? cmd : -1)}");
            return;
        }
        KcpChannel expected = BattleCmd.IsUnreliable(cmd) ? KcpChannel.Unreliable : KcpChannel.Reliable;
        if (channel != expected)
        {
            Illegal(conn, $"命令 {cmd} 走错通道 {channel}");
            return;
        }

        if (conn.Room == null)
        {
            if (cmd == BattleCmd.EnterRoom) HandleEnterRoom(conn, payload);
            else Illegal(conn, $"未进房发送 {cmd}");
            return;
        }
        try
        {
            if (cmd == BattleCmd.EnterRoom) HandleEnterRoom(conn, payload);
            else conn.Room.OnMessage(conn, cmd, payload, NowMs);
        }
        catch (InvalidDataException e)
        {
            Illegal(conn, $"命令 {cmd} 解析失败: {e.Message}");
        }
    }

    /// <summary>客户端可以发送的命令</summary>
    private static bool IsClientCmd(ushort cmd)
    {
        switch (cmd)
        {
            case BattleCmd.EnterRoom:
            case BattleCmd.PlayerReady:
            case BattleCmd.Input:
            case BattleCmd.GameOver:
            case BattleCmd.Emoji:
            case BattleCmd.Lineup:
            case BattleCmd.Ping:
            case BattleCmd.StateHash:
                return true;
            default:
                return false;
        }
    }

    private void HandleEnterRoom(Conn conn, ArraySegment<byte> payload)
    {
        EnterRoomReq req;
        try
        {
            req = EnterRoomReq.Deserialize(ToArray(payload));
        }
        catch (InvalidDataException e)
        {
            Illegal(conn, $"2001 解析失败: {e.Message}");
            return;
        }

        if (conn.Room != null)
        {
            // 重复 2001：同一房间幂等回复，其他房间拒绝
            if (conn.Room.Id == req.room_id) conn.Room.ResendEnterRsp(conn);
            else SendEnterRsp(conn, BattleErrorCode.InvalidState);
            return;
        }

        if (req.logic_version != BattleIdentity.LogicVersion || req.data_hash != DataHash)
        {
            Log.Warn("battle", $"连接 {conn.Id} ({conn.Endpoint}) 进房 {req.room_id} 逻辑不一致: logic_version {req.logic_version} / data_hash {req.data_hash}，" +
                               $"服务器 {BattleIdentity.LogicVersion} / {DataHash}，返回 -3005 并断开");
            SendEnterRsp(conn, BattleErrorCode.VersionMismatch);
            Kick(conn, 500);
            return;
        }
        if (!_rooms.TryGetValue(req.room_id, out BattleRoom room))
        {
            Log.Info("battle", $"连接 {conn.Id} 进房 {req.room_id}: 房间不存在");
            SendEnterRsp(conn, BattleErrorCode.RoomNotExist);
            return;
        }
        int err = room.TryEnter(conn, req, NowMs);
        if (err != BattleErrorCode.Ok)
        {
            Log.Info("battle", $"连接 {conn.Id} 进房 {req.room_id} 被拒: {err}");
            SendEnterRsp(conn, err);
        }
    }

    private void SendEnterRsp(Conn conn, int err)
    {
        SendProto(conn, BattleCmd.EnterRoom, new EnterRoomRsp { err_code = err }.Serialize());
    }

    // ======================= 发送与连接管理 (网络线程) =======================

    internal void SendProto(Conn conn, ushort cmd, byte[] payload)
    {
        Send(conn, cmd, payload, 0, payload.Length);
    }

    internal void Send(Conn conn, ushort cmd, byte[] payload, int offset, int count)
    {
        if (conn == null || conn.Closed) return;
        BigEndian.WriteU16(_sendBuffer, 0, cmd);
        Buffer.BlockCopy(payload, offset, _sendBuffer, BattleEnvelope.HeaderSize, count);
        KcpChannel channel = BattleCmd.IsUnreliable(cmd) ? KcpChannel.Unreliable : KcpChannel.Reliable;
        _kcp.Send(conn.Id, new ArraySegment<byte>(_sendBuffer, 0, BattleEnvelope.HeaderSize + count), channel);
    }

    /// <summary>延迟断开 (让已排队的可靠消息先发出)</summary>
    internal void Kick(Conn conn, int delayMs)
    {
        if (conn == null || conn.Closed) return;
        long at = NowMs + Math.Max(1, delayMs);
        if (conn.KickAtMs == 0 || at < conn.KickAtMs) conn.KickAtMs = at;
    }

    internal void Illegal(Conn conn, string what)
    {
        conn.IllegalCount++;
        Interlocked.Increment(ref _illegalPackets);
        if (conn.IllegalCount <= 5 || conn.IllegalCount % 100 == 0)
            Log.Warn("battle", $"连接 {conn.Id} ({conn.Endpoint}{(conn.Room != null ? $"，房间 {conn.Room.Id} game_id {conn.GameId}" : "")}) 非法包 #{conn.IllegalCount}: {what}");
        if (conn.IllegalCount > Config.IllegalPacketLimit && conn.KickAtMs == 0)
        {
            Log.Warn("battle", $"连接 {conn.Id} 非法包超过 {Config.IllegalPacketLimit}，断开");
            Kick(conn, 1);
        }
    }

    internal void AddConfirmedFrames(int n) => Interlocked.Add(ref _framesConfirmed, n);

    internal void ReportResult(GameResult result)
    {
        try { _reportResult?.Invoke(result); }
        catch (Exception e) { Log.Error("battle", $"上报大厅结算失败: {e}"); }
    }

    private static byte[] ToArray(ArraySegment<byte> segment)
    {
        if (segment.Array == null || segment.Count == 0) return Array.Empty<byte>();
        var data = new byte[segment.Count];
        Buffer.BlockCopy(segment.Array, segment.Offset, data, 0, segment.Count);
        return data;
    }
}

/// <summary>一个 kcp2k 连接 (只在网络线程上访问)</summary>
public sealed class Conn
{
    public int Id;
    public string Endpoint = "";
    public long ConnectedAtMs;
    public BattleRoom Room;
    public int GameId;
    public int IllegalCount;
    public long KickAtMs;
    public bool Closed;

    // 限速 (每秒窗口)
    public long RateWindowStartMs;
    public int PingsInWindow;
    public int EmojisInWindow;
}
