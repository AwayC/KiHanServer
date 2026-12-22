namespace Naruto.Server.Battle;

/// <summary>大厅建房时给出的玩家 (下标 + 1 即 game_id)</summary>
public sealed class RoomPlayerInfo
{
    public uint Uid;
    public string Nickname = "";

    /// <summary>网关签发的连接凭证 (2001 中携带，校验属于该房间)</summary>
    public uint GatewayConnId;
    public uint GatewayKey;
}

/// <summary>对局结算 (战斗服 → 大厅 ReportGameResult)</summary>
public sealed class GameResult
{
    public int RoomId;
    public uint[] Uids = Array.Empty<uint>();
    public string[] Nicknames = Array.Empty<string>();

    /// <summary>胜者 game_id (0 平局)</summary>
    public int WinnerGameId;
    public uint WinnerUid;

    /// <summary>KiHan.Network.Battle.GameOverReason</summary>
    public int Reason;

    /// <summary>对局是否已开始 (2003 已下发)</summary>
    public bool Started;
    public uint EndFrame;
    public int P1Hp;
    public int P2Hp;

    /// <summary>结果来源：server (校验器) / clients (观察模式下双方一致的 2006) / rule (掉线、未开局等)</summary>
    public string Source = "server";

    /// <summary>不同步的玩家 uid (哈希不一致或 2006 与服务器结果不同)</summary>
    public List<uint> DesyncUids = new List<uint>();

    public string ReplayPath = "";
}
