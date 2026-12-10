using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using KiHan.Network;
using KiHan.Network.Battle;

namespace KiHan.HeadlessClient;

/// <summary>一个无头客户端的结果</summary>
public sealed class PlayerReport
{
    public int Index;
    public string User = "";
    public uint Uid;
    public int RoomId;
    public int GameId;
    public BattleRunner Runner;
    public string Error;
    public bool LobbySettled;
    public string LobbyData = "";
    public JsonObject ServerSummary;
    public int HashCompared;
    public int HashMismatched;
    public long ElapsedMs;
    public bool ExpectedOutcome;
}

/// <summary>
/// 无头客户端的完整联机流程 (与真实客户端一致)：
/// HTTP /api/login (密码 MD5，不存在则 /api/register) → ws://gateway/ws?token= 等 JSON 鉴权 (conn_id / key / udp_port) →
/// 1001 登录 (收到 1004 则 1003 建角后重发 1001) → 1005 匹配 → 1007 → 战斗 (BattleRunner) → 2007 →
/// 1008 核对大厅结算 → (本机) /api/admin/room 取服务器哈希与填充统计
/// </summary>
public sealed class HeadlessPlayer
{
    private static readonly System.Net.Http.HttpClient Http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };

    private readonly ClientOptions _opt;
    private readonly int _index;
    private readonly BattleLoop _loop;
    private readonly List<LineupMember> _lineup;
    private readonly Func<IInputSource> _inputFactory;
    private readonly Channel<(ushort cmd, byte[] payload)> _inbox = Channel.CreateUnbounded<(ushort, byte[])>();
    private ClientWebSocket _ws;

    public HeadlessPlayer(ClientOptions opt, int index, BattleLoop loop, List<LineupMember> lineup, Func<IInputSource> inputFactory)
    {
        _opt = opt;
        _index = index;
        _loop = loop;
        _lineup = lineup;
        _inputFactory = inputFactory;
    }

    private string User => $"{_opt.UserPrefix}_{_index}";

    public async Task<PlayerReport> RunAsync()
    {
        var report = new PlayerReport { Index = _index, User = User };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await RunCoreAsync(report);
        }
        catch (Exception e)
        {
            report.Error ??= $"{e.GetType().Name}: {e.Message}";
        }
        finally
        {
            try
            {
                if (_ws != null && _ws.State == WebSocketState.Open)
                {
                    using var cts = new CancellationTokenSource(1000);
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", cts.Token);
                }
            }
            catch
            {
            }
            _ws?.Dispose();
        }
        report.ElapsedMs = sw.ElapsedMilliseconds;
        return report;
    }

    private async Task RunCoreAsync(PlayerReport report)
    {
        // ---------- HTTP 登录 ----------
        string pwd = Md5Hex(_opt.Password);
        JsonObject login = await PostAsync("/api/login", new { username = User, password = pwd });
        int code = login["code"]?.GetValue<int>() ?? -1;
        if (code == -1202)
        {
            JsonObject reg = await PostAsync("/api/register", new { username = User, password = pwd, email = $"{User}@headless.local" });
            if ((reg["code"]?.GetValue<int>() ?? -1) != 0) throw new Exception($"注册失败: {reg.ToJsonString()}");
            login = await PostAsync("/api/login", new { username = User, password = pwd });
            code = login["code"]?.GetValue<int>() ?? -1;
        }
        if (code != 0) throw new Exception($"登录失败: {login.ToJsonString()}");
        string token = login["data"]?["token"]?.GetValue<string>();

        // ---------- WS 网关鉴权 ----------
        _ws = new ClientWebSocket();
        await _ws.ConnectAsync(new Uri($"ws://{_opt.Gateway}/ws?token={Uri.EscapeDataString(token)}"), CancellationToken.None);
        string authText = await ReceiveTextAsync();
        JsonObject auth = JsonNode.Parse(authText) as JsonObject;
        if ((auth?["code"]?.GetValue<int>() ?? -1) != 0) throw new Exception($"网关鉴权失败: {authText}");
        uint connId = auth["conn_id"].GetValue<uint>();
        uint connKey = auth["key"].GetValue<uint>();
        int udpPort = auth["udp_port"].GetValue<int>();
        _ = Task.Run(ReceiveLoopAsync);

        // ---------- 大厅登录 / 建角 ----------
        Send(LobbyCmd.Login, new LoginReq().Serialize());
        var (cmd, payload) = await ExpectAsync(30, LobbyCmd.Login, LobbyCmd.CreateRoleNtf);
        if (cmd == LobbyCmd.CreateRoleNtf)
        {
            string nickname = User;
            for (int attempt = 0; ; attempt++)
            {
                Send(LobbyCmd.CreateRole, new CreateRoleReq { nickname = nickname }.Serialize());
                CreateRoleRsp cr = CreateRoleRsp.Deserialize((await ExpectAsync(30, LobbyCmd.CreateRole)).payload);
                if (cr.err_code == 0) break;
                if (cr.err_code != -2201 || attempt >= 3) throw new Exception($"建角失败 {cr.err_code}");
                nickname = $"{User}_{RandomNumberGenerator.GetInt32(1000)}";
            }
            Send(LobbyCmd.Login, new LoginReq().Serialize());
            (cmd, payload) = await ExpectAsync(30, LobbyCmd.Login);
        }
        LoginRsp lr = LoginRsp.Deserialize(payload);
        if (lr.err_code != 0) throw new Exception($"大厅登录失败 {lr.err_code}");
        report.Uid = lr.player?.uid ?? 0;

        // ---------- 匹配 ----------
        Send(LobbyCmd.MatchGame, new MatchGameReq { character_id = _lineup[0].character_id }.Serialize());
        MatchGameRsp mr = MatchGameRsp.Deserialize((await ExpectAsync(30, LobbyCmd.MatchGame)).payload);
        if (mr.err_code != 0) throw new Exception($"匹配请求失败 {mr.err_code}");
        MatchGameNtf ntf = MatchGameNtf.Deserialize((await ExpectAsync(_opt.TimeoutSec, LobbyCmd.MatchGameNtf)).payload);
        if (ntf.err_code != 0) throw new Exception($"匹配失败 {ntf.err_code}");
        if (!int.TryParse(ntf.room_id, out int roomId)) throw new Exception($"房间号无效 {ntf.room_id}");
        report.RoomId = roomId;

        string gatewayHost = _opt.Gateway.Contains(':') ? _opt.Gateway[.._opt.Gateway.LastIndexOf(':')] : _opt.Gateway;
        BattleEndpoint.Resolve(ntf.game_udp_addr, gatewayHost, udpPort, out string host, out ushort port, out string error);
        if (error != null) Console.WriteLine($"[c{_index}] {error}");

        // ---------- 战斗 ----------
        var runner = new BattleRunner(_opt, _index, host, port, roomId, connId, connKey, _lineup, _inputFactory());
        report.Runner = runner;
        _loop.Add(runner);
        await runner.Done.Task;
        report.GameId = runner.MyGameId;
        report.Error = runner.Error;

        bool expectEnterFail = _opt.FakeVersion != null || _opt.FakeDataHash != null;
        if (expectEnterFail)
        {
            report.ExpectedOutcome = runner.EnterError == BattleErrorCode.VersionMismatch && runner.Error == null;
            if (!report.ExpectedOutcome) report.Error ??= $"期望 -3005 并被断开，实际进房结果 {runner.EnterError}";
            return;
        }
        if (runner.Error == "frozen")
        {
            report.Error = null;
            report.ExpectedOutcome = true;
            return;
        }
        if (runner.GameOver == null) return;

        // ---------- 大厅结算核对 (1008) ----------
        for (int i = 0; i < 20 && !report.LobbySettled; i++)
        {
            Send(LobbyCmd.GetPlayerData, new GetPlayerDataReq().Serialize());
            GetPlayerDataRsp pd = GetPlayerDataRsp.Deserialize((await ExpectAsync(10, LobbyCmd.GetPlayerData)).payload);
            report.LobbyData = pd.player?.data_json ?? "";
            try
            {
                JsonObject data = JsonNode.Parse(string.IsNullOrEmpty(report.LobbyData) ? "{}" : report.LobbyData) as JsonObject;
                report.LobbySettled = data?["last_room"]?.GetValue<int>() == roomId;
            }
            catch (JsonException)
            {
            }
            if (!report.LobbySettled) await Task.Delay(100);
        }

        // ---------- 服务器摘要 (本机管理接口)：服务器哈希与填充统计 ----------
        for (int i = 0; i < 30 && report.ServerSummary == null; i++)
        {
            try
            {
                using var resp = await Http.GetAsync($"{_opt.Http}/api/admin/room?id={roomId}");
                if (resp.IsSuccessStatusCode) report.ServerSummary = JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonObject;
                else if (resp.StatusCode == System.Net.HttpStatusCode.Forbidden) break;
            }
            catch (Exception)
            {
            }
            if (report.ServerSummary == null) await Task.Delay(100);
        }
    }

    // ======================= WS 收发 =======================

    private void Send(ushort cmd, byte[] payload)
    {
        var data = new byte[2 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(data, cmd);
        payload.CopyTo(data, 2);
        lock (_ws) _ws.SendAsync(data, WebSocketMessageType.Binary, true, CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task<string> ReceiveTextAsync()
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            WebSocketReceiveResult r = await _ws.ReceiveAsync(buffer, cts.Token);
            if (r.MessageType == WebSocketMessageType.Close) throw new Exception("网关关闭连接");
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16384];
        using var ms = new MemoryStream();
        try
        {
            while (_ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult r = await _ws.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                ms.Write(buffer, 0, r.Count);
                if (!r.EndOfMessage) continue;
                byte[] msg = ms.ToArray();
                ms.SetLength(0);
                if (r.MessageType != WebSocketMessageType.Binary || msg.Length < 2) continue;
                _inbox.Writer.TryWrite((BinaryPrimitives.ReadUInt16BigEndian(msg), msg.AsSpan(2).ToArray()));
            }
        }
        catch (Exception)
        {
        }
        _inbox.Writer.TryComplete();
    }

    private async Task<(ushort cmd, byte[] payload)> ExpectAsync(int timeoutSec, params ushort[] cmds)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        try
        {
            while (true)
            {
                (ushort cmd, byte[] payload) m = await _inbox.Reader.ReadAsync(cts.Token);
                if (cmds.Contains(m.cmd)) return m;
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"等待大厅消息 {string.Join("/", cmds)} 超时 ({timeoutSec}s)");
        }
        catch (ChannelClosedException)
        {
            throw new Exception($"等待大厅消息 {string.Join("/", cmds)} 时网关断开");
        }
    }

    private async Task<JsonObject> PostAsync(string path, object body)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(_opt.Http + path, content);
        return JsonNode.Parse(await resp.Content.ReadAsStringAsync()) as JsonObject ?? new JsonObject();
    }

    private static string Md5Hex(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}
