using System.Diagnostics;
using Naruto.Server.Network;
using Naruto.Server.Logic;

namespace Naruto.Server.Core;

public class NarutoServer
{
    private readonly ushort _port;
    private bool _running;

    public NarutoServer(ushort port)
    {
        _port = port;
        SessionManager.Instance.Bind(KcpListener.Instance);
        RoomManager.Instance.Bind(SessionManager.Instance);

    }

    public void Start()
    {
        KcpListener.Instance.Start(_port);

        _running = true;
        RunLoop();
    }

    private void RunLoop()
    {
        Stopwatch sw = Stopwatch.StartNew();
        long lastKcp = 0;
        long lastFrame = 0;

        while (_running)
        {
            long now = sw.ElapsedMilliseconds;

            // 优先逻辑帧 (66ms)
            if (now - lastFrame >= 66)
            {
                RoomManager.Instance.UpdateAllRooms();
                lastFrame = now;
            }

            // --- 物理层 KCP(10ms) ---
            if (now - lastKcp >= 10)
            {
                KcpListener.Instance.Server?.Tick();
                lastKcp = now;
            }

            Thread.Sleep(1);
        }
    }
}