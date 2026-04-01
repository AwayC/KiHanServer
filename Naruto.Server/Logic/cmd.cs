using System;

namespace Naruto.Server.Logic;

public enum ErrCode
{
    ok = 0, 
    RoomFull = 1, 
    RoomInvalid = 2, 
    UnknownError = 100,
}

public enum ClientOpCode : byte
{
    RoomEnterReq = 1, // + [4:uid][4:roomId][1:characterId][nick]
    PlayerFrameInput = 2, // + [6:playerInput]
    PlayerReadyReq = 3, // + null
    PlayerListReq = 4, // + null
}

public enum ServerOpCode : byte
{
    RoomEnterResp = 1, // + [1:ErrCode][4:roomId][1:gameId]
    PlayerListResp = 2, // + [1:ErrCode][userInfo]
    GameFrameUpdate = 3, // + [GameFrame]
    GameStartNtf = 4, // + [4:roomId]
    GameOveNtf = 5, // + [1:roomId]
    PlayerReadyResp = 6, // [1:ErrCode]
    PlayerJoinNtf = 7, // + [4:uid][1:gameId][1:characterId][nick]
    PlayerLeftNtf = 8, // + [4:uid]
}
