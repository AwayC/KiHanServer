using Naruto.Server.Infra;

namespace Naruto.Server.Battle;

/// <summary>
/// 房间号分配：跨进程重启单调递增，避免回放文件、结算日志与大厅 last_room 在重启后重号。
/// 在 DataDir/room_seq 记录已预留的上限，每次预留 Block 个；进程异常退出最多跳过一段号，不会重复
/// </summary>
public sealed class RoomIdAllocator
{
    private const int Block = 1000;
    private readonly object _lock = new object();
    private readonly string _path;
    private int _next;
    private int _reservedUpTo;

    public int Allocated { get; private set; }

    public RoomIdAllocator(string dataDir)
    {
        _path = Path.Combine(dataDir, "room_seq");
        int start = 1;
        try
        {
            if (File.Exists(_path) && int.TryParse(File.ReadAllText(_path).Trim(), out int saved) && saved > 0) start = saved;
        }
        catch (Exception e)
        {
            Log.Warn("battle", $"读取房间号记录 {_path} 失败: {e.Message}，从 1 开始");
        }
        _next = start;
        Reserve();
        Log.Info("battle", $"房间号从 {start} 开始 (记录 {_path})");
    }

    public int Next()
    {
        lock (_lock)
        {
            if (_next > _reservedUpTo) Reserve();
            Allocated++;
            return _next++;
        }
    }

    private void Reserve()
    {
        _reservedUpTo = _next + Block - 1;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, (_reservedUpTo + 1).ToString());
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Error("battle", $"写房间号记录 {_path} 失败: {e.Message} (重启后房间号可能重复)");
        }
    }
}
