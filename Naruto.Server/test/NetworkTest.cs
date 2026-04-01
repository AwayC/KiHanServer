using System.Buffers;
using Naruto.Server.Core;
using Naruto.Server.Logic;
using Naruto.Server.Network;

namespace Naruto.Server.Test;

public class NetWorkTest
{
    public static void Run()
    {
        Console.WriteLine("Starting Network Test..."); 

        var testSession = new Session(999);

        int fakeUid = 10086;
        string fakeName = "test_user";
        int roomId = 1234;
        byte characterId = 1; 

        Console.WriteLine($"[Test] Sending RoomEnterResp: Uid={fakeUid}, Name={fakeName}");
        
        testSession.SendPacket(w =>
        {
            w.Write((byte)ServerOpCode.RoomEnterResp);
            w.Write((int)roomId);
            w.Write((byte)characterId);
        });

    }
}