using System.Collections.Concurrent;

namespace Naruto.Server.Battle;

/// <summary>
/// 已结算房间的摘要 (管理接口 /api/admin/room 用于联调与无头客户端核对：服务器哈希、填充数、不同步记录)
/// </summary>
public sealed class RoomSummary
{
    public int RoomId { get; set; }
    public int WinnerGameId { get; set; }
    public uint WinnerUid { get; set; }
    public int Reason { get; set; }
    public string Source { get; set; } = "";
    public bool Started { get; set; }
    public uint EndFrame { get; set; }
    public uint ConfirmedFrames { get; set; }
    public int TimeoutFrames { get; set; }
    public uint ServerFinishedFrame { get; set; }
    public bool ValidatorBroken { get; set; }
    public long DurationMs { get; set; }
    public string ReplayPath { get; set; } = "";
    public List<FrameHash> ServerHashes { get; set; } = new List<FrameHash>();
    public List<PlayerSummary> Players { get; set; } = new List<PlayerSummary>();

    public sealed class FrameHash
    {
        public uint Frame { get; set; }
        public string Hash { get; set; } = "";
    }

    public sealed class PlayerSummary
    {
        public int GameId { get; set; }
        public uint Uid { get; set; }
        public string Nickname { get; set; } = "";
        public int Fills { get; set; }
        public int LateInputs { get; set; }
        public int DuplicateInputs { get; set; }
        public int IllegalInputs { get; set; }
        public int HashReports { get; set; }
        public int HashMatches { get; set; }
        public int HashMismatches { get; set; }
        public uint DesyncFrame { get; set; }
        public int ReportedWinner { get; set; }
        public bool ReportMismatch { get; set; }
        public int RttMs { get; set; }
        public bool Left { get; set; }
    }
}

/// <summary>最近结算的房间摘要 (线程安全，保留最近 MaxEntries 个)</summary>
public static class RoomSummaries
{
    public const int MaxEntries = 20000;
    private static readonly ConcurrentDictionary<int, RoomSummary> Map = new ConcurrentDictionary<int, RoomSummary>();
    private static readonly ConcurrentQueue<int> Order = new ConcurrentQueue<int>();

    public static void Put(RoomSummary s)
    {
        if (Map.TryAdd(s.RoomId, s)) Order.Enqueue(s.RoomId);
        else Map[s.RoomId] = s;
        while (Order.Count > MaxEntries && Order.TryDequeue(out int old)) Map.TryRemove(old, out _);
    }

    public static RoomSummary Get(int roomId) => Map.TryGetValue(roomId, out RoomSummary s) ? s : null;
}
