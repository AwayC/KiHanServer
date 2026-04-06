using System.Diagnostics;
using System.Security.Cryptography;
using Naruto.Server.Core;
using Naruto.Server.Network;

namespace Naruto.Server.Logic;

public class RoomManager
{
    public static readonly RoomManager Instance = new();
    private readonly Dictionary<int, Room> _rooms = new();

    RoomManager()
    {
        EventCenter.On("logout", HandleSessionClosed);
    }

    public void Bind(SessionManager listener)
    {
        listener.OnLogicDataAction = HandleNetData;
    }

    private static void BroadcastEvent(Room room, int senderUid, Action<BinaryWriter> writerAction)
    {
        foreach (var uid in room.Players)
        {
            if (uid == senderUid) continue;
            var session = SessionManager.Instance.GetSessionByUid(uid);
            session?.SendPacket(writerAction);
        }
    }

    private void HandleNetData(Session ss, BinaryReader reader)
    {
        if(reader.BaseStream.Length - reader.BaseStream.Position < 1) return ; 

        ClientOpCode opCode = (ClientOpCode)reader.ReadByte();

        switch (opCode)
        {
            case ClientOpCode.RoomEnterReq: RoomEnterReq(ss, reader); break;
            case ClientOpCode.PlayerFrameInput: PlayerFrameInput(ss, reader); break;
            case ClientOpCode.PlayerListReq: PlayerListReq(ss, reader); break;
            case ClientOpCode.PlayerReadyReq: PlayerReadyReq(ss, reader); break;
            default: Console.WriteLine($"[Logic] Unknown OpCode {opCode} from {ss.Uid}"); break;
        }
    }

    private void RoomEnterReq(Session ss, BinaryReader reader)
    {
        Console.WriteLine("[Logic] EnterRoomReq");
        var sendInvalid = new Action<ErrCode>((ErrCode code) => {
            ss.SendPacket(w => {
                w.Write((byte)ServerOpCode.RoomEnterResp);
                w.Write((byte)code);
                w.Write((int)0); // roomId
                w.Write((byte)0); // gameId
            });
        });

        // 长度校验
        if(reader.BaseStream.Length - reader.BaseStream.Position < 9)
        {
            Console.WriteLine($"[Logic] Invalid RoomEnterReq from {ss.Uid}, insufficient data");
            sendInvalid.Invoke(ErrCode.RoomInvalid);
            return;
        }

        if(ss.State > Session.SessionState.Connected)
        {
            Console.WriteLine($"[Logic] Session {ss.Uid} already in state {ss.State}, cannot enter room");
            sendInvalid.Invoke(ErrCode.RoomInvalid);
            return;
        }

        // [4:uid][4:roomId][1:characterId][nick]
        var uid = reader.ReadInt32();
        int roomId = reader.ReadInt32();

        Console.WriteLine($"[Logic] UID: {uid}, Room ID: {roomId}");
        
        Room room = GetOrCreate(roomId);
        if (room.Players.Contains(uid) || room.CurrPlayers >= Room.MaxPlayers)
        {
            sendInvalid.Invoke(ErrCode.RoomFull);
            Console.WriteLine($"[Logic] Room {roomId} is full, cannot add player");
            return ;
        }

        byte characterId = reader.ReadByte();
        Console.WriteLine($"[Logic] Character ID: {characterId}");
        string nick = "player" + uid; // 默认昵称
        byte gameId = room.GetGameId(); // 简单分配 gameId，1 或 2
        Console.WriteLine($"[Logic] Character ID: {characterId}, Nick: {nick}, Assigned Game ID: {gameId}");

        room.Players.Add(uid);
        room.PlayerMap[uid] = new Player(gameId, characterId, nick);
        room.CurrPlayers ++;
        

        ss.RoomId = roomId;
        ss.State = Session.SessionState.Roomed;
        ss.Attach(uid, nick);

        ss.SendPacket(w => {
            w.Write((byte)ServerOpCode.RoomEnterResp);
            w.Write((byte)ErrCode.ok);
            w.Write((int)roomId);
            w.Write((byte)gameId);
        });

        BroadcastEvent(room, ss.Uid, (w) => {
            w.Write((byte)ServerOpCode.PlayerJoinNtf);
            w.Write((byte)gameId);
            w.Write(characterId);
            w.Write(nick);
        });
        
        Console.WriteLine($"[Logic] Player {ss.Uid} joined Room {roomId}");

    }

    private void PlayerFrameInput(Session ss, BinaryReader reader)
    {
        // 校验
        if (ss.State != Session.SessionState.Gaming)
        {
            Console.WriteLine($"[Logic] Received PlayerFrameInput from UID{ss.Uid} but not in Gaming state");
            return;
        }

        // 长度不对直接丢掉
        if(reader.BaseStream.Length - reader.BaseStream.Position != InputFrame.DataLength) return;
        
        Room? room = Get(ss.RoomId);
        if (room == null) return;

        uint frameId = reader.ReadUInt32();
        if(frameId < room.CurrentFrame.FrameId) return; // 丢弃过时帧
        Console.WriteLine($"[Logic] Received input for Room {room.Id} from UID{ss.Uid}, FrameId: {frameId}");

        byte[] payload = reader.ReadBytes(InputFrame.RawDataLength);
        room.PushInput(ss, payload);
    }

    private void HandleSessionClosed(object []args)
    {
        Console.WriteLine($"[Logic] Handling session closed event, args length: {args.Length}");
        Session ss = (Session)args[0];

        int roomId = ss.RoomId;
        Room? room = Get(roomId);
        if(room == null) return ; 

        for(int i = 0;i < room.Players.Count; i++)
        {
            if(room.Players[i] == ss.Uid)
            {
                room.Players.RemoveAt(i);
                room.PlayerMap.Remove(ss.Uid);
                room.CurrPlayers --;
                if(room.State == Room.RoomState.Gaming)
                {
                    StopGame(room);
                }
                break;
            }
        }

        if(room.CurrPlayers == 0)
        {
            _rooms.Remove(roomId);
            Console.WriteLine($"[Logic] Room {roomId} is empty and removed");
        }
        else
        {
            BroadcastEvent(room, 0, (w) =>
            {
                w.Write((byte)ServerOpCode.PlayerLeftNtf);
                w.Write((int)ss.Uid);
            });
            Console.WriteLine($"[Logic] Player {ss.Uid} left Room {roomId}");
        }



    }

    private void StopGame(Room room)
    {
        room.State = Room.RoomState.Idle;
        for(int i = 0;i < room.Players.Count; i++)
        {
            var ss = SessionManager.Instance.GetSessionByUid(room.Players[i]);
            if(ss == null) continue;
            ss.State = Session.SessionState.Roomed;
            room.PlayerMap[ss.Uid].Ready = false; // 重置准备状态
        }

        BroadcastEvent(room, 0, (w) =>
        {
            w.Write((byte)ServerOpCode.GameOveNtf);
            w.Write((byte)room.Id);
        }); 
    }

    public Room GetOrCreate(int id)
    {
        if (!_rooms.TryGetValue(id, out Room? room))
        {
            room = new Room(id);
            _rooms[id] = room;
            room.State = Room.RoomState.Idle;
        }
        return room;
    }

    public Room? Get(int id)
    {
        _rooms.TryGetValue(id, out Room? room);
        return room;
    }

    private void PlayerListReq(Session ss, BinaryReader reader)
    {
        Room? room = Get(ss.RoomId);
        if (room == null)
        {
            ss.SendPacket(w =>
            {
                w.Write((byte)ServerOpCode.PlayerListResp);
                w.Write((byte)ErrCode.RoomInvalid);
            });
            return;
        }

        ss.SendPacket(w =>
        {
            w.Write((byte)ServerOpCode.PlayerListResp);
            w.Write((byte)ErrCode.ok);
            w.Write((byte)room.CurrPlayers);
            foreach (var uid in room.Players)
            {
                var player = room.PlayerMap[uid];
                w.Write((int)uid);
                w.Write(player.GameId);
                w.Write(player.CaracterId);
                w.Write(player.Nick);
            }
        });
    }

    private void PlayerReadyReq(Session ss, BinaryReader reader)
    {
        Console.WriteLine($"[Logic] PlayerReadyReq from UID{ss.Uid}");
        Room? room = Get(ss.RoomId);
        if (room == null)
        {
            ss.SendPacket(w =>
            {
                w.Write((byte)ServerOpCode.PlayerReadyResp);
                w.Write((byte)ErrCode.RoomInvalid);
            });
            return;
        }

        var player = room.PlayerMap.GetValueOrDefault(ss.Uid);
        if(player == null)
        {
            ss.SendPacket(w =>
            {
                w.Write((byte)ServerOpCode.PlayerReadyResp);
                w.Write((byte)ErrCode.RoomInvalid);
            });
            return;
        }

        player.Ready = true;

        ss.SendPacket(w =>
        {
            w.Write((byte)ServerOpCode.PlayerReadyResp);
            w.Write((byte)ErrCode.ok);
        });
    }

    public void UpdateAllRooms()
    {
        foreach (Room room in _rooms.Values)
        {
            if(room.State == Room.RoomState.Gaming)
            {
                room.Tick();
            } else if(room.State == Room.RoomState.Idle)
            {
                if(room.CurrPlayers != Room.MaxPlayers)
                {
                    return ;
                }
                
                bool allReady = true;
                foreach (var uid in room.Players)
                {
                    if (!room.PlayerMap[uid].Ready)
                    {
                        allReady = false;
                        break;
                    }
                }

                if (allReady)
                {
                    room.State = Room.RoomState.Gaming;
                    for(int i = 0;i < room.Players.Count; i++)
                    {
                        var ss = SessionManager.Instance.GetSessionByUid(room.Players[i]);
                        if(ss == null) continue;
                        ss.State = Session.SessionState.Gaming;
                    }

                    Console.WriteLine($"[Logic] Room {room.Id} started the game");

                    BroadcastEvent(room, 0, (w) =>
                    {
                        w.Write((byte)ServerOpCode.GameStartNtf);
                        w.Write((int)room.Id);
                    });
                }
            }
        }
    }
}