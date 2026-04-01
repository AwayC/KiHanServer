using kcp2k;

namespace Naruto.Server.Network;

public class KcpListener
{
    public static readonly KcpListener Instance = new();
    public KcpServer? Server { get; private set; }

    // 定义委托钩子
    public Action<int>? OnConnectedAction;
    public Action<int>? OnDisconnectedAction;
    public Action<int, BinaryReader>? OnDataAction;

    KcpListener()
    {
        Server = new KcpServer(
            OnKcpConnected,
            OnKcpData,
            OnKcpDisconnected,
            OnKcpError,
            NetworkConfig.GetDefault()
        );
    }

    public void Start(ushort port)
    {
        // 显式绑定具名方法，不使用 Lambda
        if(Server == null)
        {
            Console.WriteLine("[Net] Failed to create KCP Server.");
            return;
        }
        
        Server.Start(port);
        Console.WriteLine($"[Net] KCP Server listening on {port}");
    }

    // --- 底层 KCP 回调处理 ---

    private void OnKcpConnected(int connId)
    {
        OnConnectedAction?.Invoke(connId);
    }

    private void OnKcpDisconnected(int connId)
    {
        OnDisconnectedAction?.Invoke(connId);
    }

    private void OnKcpData(int connId, ArraySegment<byte> data, KcpChannel channel)
    {
        if (data.Array == null || OnDataAction == null) return;

        using MemoryStream ms = new MemoryStream(data.Array, data.Offset, data.Count);
        using BinaryReader reader = new BinaryReader(ms);
        
        try 
        {
            OnDataAction.Invoke(connId, reader);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Net] Data error from {connId}: {ex.Message}");
        }
    }

    private void OnKcpError(int connId, ErrorCode error, string reason)
    {
        Console.WriteLine($"[Net] KCP Error {connId}: {error} - {reason}");
    }
}