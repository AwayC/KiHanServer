using System.Net;
using kcp2k;
using System.Buffers;

namespace Naruto.Server.Core;

public class Session
{
    public enum SessionState
    {
        Connected,
        Roomed, 
        Gaming, 
    }
    public int ConnId { get; }      // KCP 内部连接 ID
    public int Uid { get; set; }    // 客户端自报的 UID, 不能为 0
    public string Nick = "";
    private Action<Session>? OnAttach;
    public int RoomId { get; set; }

    public SessionState State { get; set; } = SessionState.Connected;

    public Session(int connId) => ConnId = connId;

    public void Attach(int uid, string nick)
    {
        Uid = uid; 
        Nick = nick;
        OnAttach?.Invoke(this);
    }

    public void SetOnAttach(Action<Session> action) => OnAttach = action;

    // 发送可靠数据给客户端
    public void Send(ArraySegment<byte> data)
    {
        Network.KcpListener.Instance.Server.Send(ConnId, data, KcpChannel.Reliable);
    }

    public void SendPacket(Action<BinaryWriter> writerAction)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1024);
        
        try
        {
            using MemoryStream ms = new MemoryStream(buffer);
            using BinaryWriter writer = new BinaryWriter(ms);


            writerAction.Invoke(writer);
            
            int totalLength = (int)ms.Position;

            // string hex = BitConverter.ToString(buffer, 0, totalLength);
            // Console.WriteLine($"[HEX OUT] {hex}");

            var segment = new ArraySegment<byte>(buffer, 0, totalLength);
            Network.KcpListener.Instance.Server.Send(this.ConnId, segment, kcp2k.KcpChannel.Reliable);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Net] SendPacket Error: {ex.Message}");
        }
        finally
        {
            // 归还缓冲区
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}