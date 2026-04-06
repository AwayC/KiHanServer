using System.Text;
using System.Xml;
using Naruto.Server.Core;
using System.Buffers;

namespace Naruto.Server.Logic;

public class  Player
{
    public string Nick;
    public byte CaracterId = 0;
    public bool Ready = false; 
    public bool Offline = false;

    public byte GameId; // 游戏内 ID

    public Player(byte gameId, byte caracterId, string nick = "")
    {
        this.GameId = (byte)gameId;
        this.CaracterId = caracterId;
        this.Nick = nick;
    }
}

public class Room
{
    public enum RoomState {
        Idle, // 等待玩家加入
        Gaming // 游戏中
    }

    public int Id { get; }
    public List<int> Players = []; // 玩家列表 UID
    public Dictionary<int, Player> PlayerMap = []; // <UID, Player>
    // public uint CurrentFrameId { get; private set; } = 0; // 当前帧编号

    // 暂存本帧收集到的所有操作: <gameId, InputData>
    public RoomFrame CurrentFrame = new();

    // todo: 历史帧记录，回放

    public RoomState State = RoomState.Idle;
    public const int MaxPlayers = 2;  // 房间最大人数

    public int CurrPlayers = 0; // 当前人数


    public Room(int id) => Id = id;

    public byte GetGameId()
    {
        if(CurrPlayers == 0) return (byte)1;
        
        if(PlayerMap[Players[0]].GameId == 1) return (byte)2;
        return (byte)1;
    }

    public void PushInput(Session ss, byte[] data)
    {
        // 校验
        if(data.Length != InputFrame.RawDataLength)
        {
            Console.WriteLine($"[Room] Invalid input length");
            return ; 
        }
        if(ss.State != Session.SessionState.Gaming)
        {
            Console.WriteLine($"[Room] Session {ss.ConnId} is not in gaming state");
            return ;    
        }
        if(ss.RoomId != this.Id)
        {
            Console.WriteLine($"[Room] Session {ss.ConnId} is not in this room");
            return ; 
        }
        
        var player = PlayerMap.GetValueOrDefault(ss.Uid);
        if(player == null) return ;
        Console.WriteLine($"[Room] Received input from player {player.Nick}, gameId {player.GameId}");
        byte gameId = player.GameId;
        if(CurrentFrame.InputFrames.ContainsKey(gameId)) return ; // 已经有输入了, 本帧只接受一次输入
        Console.WriteLine($"[Room] inputFrame: {BitConverter.ToString(data)}");
        CurrentFrame.InputFrames[gameId] = data;
    }

    public void Tick()
    {
        byte[] sharedBuffer = ArrayPool<byte>.Shared.Rent(512);

        try
        {
            Console.WriteLine($"[Room] Tick Room {Id}, Frame {CurrentFrame.FrameId}");
            int totalLength = CurrentFrame.Serialize(sharedBuffer);
            var segment = new ArraySegment<byte>(sharedBuffer, 0, totalLength);

            // 广播给所有人
            foreach (var uid in Players)
            {
                var session = SessionManager.Instance.GetSessionByUid(uid);
                session?.Send(segment);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Room] Tick Error: {ex.Message}");
        }
        finally
        {
            // 归还缓冲区
            ArrayPool<byte>.Shared.Return(sharedBuffer);
        }

        // 准备下一帧
        CurrentFrame.InputFrames.Clear();
        CurrentFrame.FrameId++;
    }
}