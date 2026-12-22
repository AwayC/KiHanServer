using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Naruto.Server.Account;
using Naruto.Server.Infra;
using Naruto.Server.Lobby;

namespace Naruto.Server.Gateway;

/// <summary>
/// 一个 WebSocket 网关连接：鉴权后签发 conn_id / key (战斗服 2001 校验用)，之后收发 [cmd u16 大端][protobuf] 二进制消息
/// </summary>
public sealed class GatewaySession
{
    private readonly Channel<byte[]> _send = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropWrite });

    public uint ConnId { get; init; }
    public uint Key { get; init; }
    public uint Uid { get; init; }
    public string Remote { get; init; } = "";

    /// <summary>大厅登录成功 (1001) 后为 true</summary>
    public volatile bool LoggedIn;

    public volatile bool Closed;

    internal ChannelReader<byte[]> Outgoing => _send.Reader;

    public void Send(ushort cmd, byte[] payload)
    {
        if (Closed) return;
        var data = new byte[2 + (payload?.Length ?? 0)];
        BinaryPrimitives.WriteUInt16BigEndian(data, cmd);
        payload?.CopyTo(data, 2);
        if (!_send.Writer.TryWrite(data)) Log.Warn("gateway", $"连接 {ConnId} 发送队列已满，丢弃 {cmd}");
    }

    internal void Complete() => _send.Writer.TryComplete();
}

/// <summary>
/// WebSocket 网关 (ws://host:GatewayPort/ws?token=)：token 由 HTTP 登录签发；首条消息为文本 JSON {code, msg, conn_id, key, udp_port}，
/// 之后为二进制大厅消息 (cmd &lt; 2000)。战斗消息不走网关 (直连战斗服 kcp2k)
/// </summary>
public sealed class GatewayService
{
    private const int MaxMessageBytes = 64 * 1024;

    private readonly AccountStore _accounts;
    private readonly LobbyService _lobby;
    private readonly int _udpPort;
    private int _nextConnId;
    private int _online;

    public int OnlineCount => Volatile.Read(ref _online);

    public GatewayService(AccountStore accounts, LobbyService lobby, int udpPort)
    {
        _accounts = accounts;
        _lobby = lobby;
        _udpPort = udpPort;
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = 400;
            return;
        }
        string token = ctx.Request.Query["token"].ToString();
        string remote = $"{ctx.Connection.RemoteIpAddress}:{ctx.Connection.RemotePort}";
        using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();

        if (!_accounts.TryGetUidByToken(token, out uint uid))
        {
            await SendTextAsync(ws, JsonSerializer.Serialize(new { code = HttpErr.BadToken, msg = "invalid token", conn_id = 0u, key = 0u, udp_port = 0 }));
            await CloseAsync(ws, WebSocketCloseStatus.PolicyViolation, "invalid token");
            Log.Info("gateway", $"{remote} token 无效，拒绝");
            return;
        }

        var session = new GatewaySession
        {
            ConnId = (uint)Interlocked.Increment(ref _nextConnId),
            Key = RandomKey(),
            Uid = uid,
            Remote = remote,
        };
        Interlocked.Increment(ref _online);
        Log.Info("gateway", $"连接 {session.ConnId} uid {uid} ({remote}) 鉴权通过");
        await SendTextAsync(ws, JsonSerializer.Serialize(new { code = 0, msg = "ok", conn_id = session.ConnId, key = session.Key, udp_port = _udpPort }));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        Task sender = SendLoopAsync(ws, session, cts.Token);
        try
        {
            await ReceiveLoopAsync(ws, session, cts.Token);
        }
        catch (Exception e) when (e is WebSocketException || e is OperationCanceledException)
        {
            Log.Debug("gateway", $"连接 {session.ConnId} 接收结束: {e.Message}");
        }
        finally
        {
            session.Closed = true;
            session.Complete();
            Interlocked.Decrement(ref _online);
            _lobby.OnDisconnected(session);
            cts.Cancel();
            try { await sender; } catch { }
            await CloseAsync(ws, WebSocketCloseStatus.NormalClosure, "");
            Log.Info("gateway", $"连接 {session.ConnId} uid {uid} 断开");
        }
    }

    private async Task ReceiveLoopAsync(WebSocket ws, GatewaySession session, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) break;
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > MaxMessageBytes)
            {
                Log.Warn("gateway", $"连接 {session.ConnId} 消息超过 {MaxMessageBytes} 字节，断开");
                break;
            }
            if (!r.EndOfMessage) continue;
            byte[] msg = ms.ToArray();
            ms.SetLength(0);
            if (r.MessageType != WebSocketMessageType.Binary || msg.Length < 2) continue;
            ushort cmd = BinaryPrimitives.ReadUInt16BigEndian(msg);
            byte[] payload = msg.AsSpan(2).ToArray();
            if (cmd >= 2000)
            {
                Log.Debug("gateway", $"连接 {session.ConnId} 在网关上发送战斗消息 {cmd}，忽略 (战斗走 kcp2k)");
                continue;
            }
            try
            {
                _lobby.Handle(session, cmd, payload);
            }
            catch (InvalidDataException e)
            {
                Log.Warn("gateway", $"连接 {session.ConnId} 消息 {cmd} 解析失败: {e.Message}");
            }
        }
    }

    private static async Task SendLoopAsync(WebSocket ws, GatewaySession session, CancellationToken ct)
    {
        try
        {
            await foreach (byte[] data in session.Outgoing.ReadAllAsync(ct))
            {
                if (ws.State != WebSocketState.Open) break;
                await ws.SendAsync(data, WebSocketMessageType.Binary, true, ct);
            }
        }
        catch (Exception e) when (e is WebSocketException || e is OperationCanceledException)
        {
        }
    }

    private static Task SendTextAsync(WebSocket ws, string text) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task CloseAsync(WebSocket ws, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(1000);
                await ws.CloseOutputAsync(status, reason, cts.Token);
            }
        }
        catch
        {
        }
    }

    private static uint RandomKey()
    {
        uint k;
        do k = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4)); while (k == 0);
        return k;
    }
}
