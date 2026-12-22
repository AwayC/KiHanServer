using System.Diagnostics;
using kcp2k;

namespace KiHan.HeadlessClient;

/// <summary>网络损伤参数 (每个方向独立施加)</summary>
public sealed class NetImpairment
{
    /// <summary>丢包率 0~1</summary>
    public double Loss;

    /// <summary>固定单向延迟 (毫秒)</summary>
    public int DelayMs;

    /// <summary>抖动 (毫秒)：每个包的延迟在 [Delay - Jitter, Delay + Jitter] 内均匀分布 (不小于 0)</summary>
    public int JitterMs;

    /// <summary>乱序率 0~1：被选中的包额外滞后 1~2 倍延迟 (+ 至少 20ms)，落到后续包之后</summary>
    public double Reorder;

    /// <summary>重复率 0~1：被选中的包再发一份 (独立的延迟)</summary>
    public double Duplicate;

    /// <summary>施加方向：up (客户端→服务器) / down (服务器→客户端) / both</summary>
    public string Direction = "both";

    public bool Enabled => Loss > 0 || DelayMs > 0 || JitterMs > 0 || Reorder > 0 || Duplicate > 0;
    public bool Up => Enabled && Direction != "down";
    public bool Down => Enabled && Direction != "up";

    public override string ToString() =>
        Enabled ? $"loss {Loss:P0} delay {DelayMs}ms jitter {JitterMs}ms reorder {Reorder:P0} dup {Duplicate:P0} ({Direction})" : "无";
}

/// <summary>损伤统计 (观测用)</summary>
public sealed class ImpairmentStats
{
    public long UpPackets, UpDropped, UpDuplicated, UpReordered;
    public long DownPackets, DownDropped, DownDuplicated, DownReordered;
}

/// <summary>
/// 在 kcp2k 的 UDP socket 外包一层网络损伤：发送 (RawSend) 与接收 (RawReceive) 两个方向分别按配置丢包、延迟、抖动、乱序、重复。
/// 延迟中的数据报按到期时间排队，在 TickIncoming / TickOutgoing 时放行。随机数定种可复现 (时间相关的部分除外)
/// </summary>
public sealed class ImpairedKcpClient : KcpClient
{
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private readonly NetImpairment _net;
    private readonly Random _rng;
    private readonly ImpairmentStats _stats;
    private readonly PriorityQueue<byte[], (long due, long seq)> _up = new PriorityQueue<byte[], (long, long)>();
    private readonly PriorityQueue<byte[], (long due, long seq)> _down = new PriorityQueue<byte[], (long, long)>();
    private long _seq;
    private byte[] _current = Array.Empty<byte>();

    public ImpairedKcpClient(Action onConnected, Action<ArraySegment<byte>, KcpChannel> onData, Action onDisconnected,
        Action<ErrorCode, string> onError, KcpConfig config, NetImpairment net, int seed, ImpairmentStats stats)
        : base(onConnected, onData, onDisconnected, onError, config)
    {
        _net = net;
        _rng = new Random(seed);
        _stats = stats;
    }

    private static long Now => Clock.ElapsedMilliseconds;

    protected override void RawSend(ArraySegment<byte> data)
    {
        if (!_net.Up)
        {
            base.RawSend(data);
            return;
        }
        Interlocked.Increment(ref _stats.UpPackets);
        Schedule(_up, data, ref _stats.UpDropped, ref _stats.UpDuplicated, ref _stats.UpReordered);
        FlushUp();
    }

    protected override bool RawReceive(out ArraySegment<byte> segment)
    {
        if (!_net.Down) return base.RawReceive(out segment);
        // 先把 socket 里的数据报全部取出、按损伤排队
        while (base.RawReceive(out ArraySegment<byte> raw))
        {
            Interlocked.Increment(ref _stats.DownPackets);
            Schedule(_down, raw, ref _stats.DownDropped, ref _stats.DownDuplicated, ref _stats.DownReordered);
        }
        if (_down.TryPeek(out _, out (long due, long seq) key) && key.due <= Now)
        {
            _current = _down.Dequeue();
            segment = new ArraySegment<byte>(_current);
            return true;
        }
        segment = default;
        return false;
    }

    public override void TickOutgoing()
    {
        base.TickOutgoing();
        FlushUp();
    }

    public override void TickIncoming()
    {
        FlushUp();
        base.TickIncoming();
    }

    private void FlushUp()
    {
        long now = Now;
        while (_up.TryPeek(out byte[] data, out (long due, long seq) key) && key.due <= now)
        {
            _up.Dequeue();
            try
            {
                base.RawSend(new ArraySegment<byte>(data));
            }
            catch (Exception)
            {
                // 连接已关闭
            }
        }
    }

    private void Schedule(PriorityQueue<byte[], (long, long)> queue, ArraySegment<byte> data, ref long dropped, ref long duplicated, ref long reordered)
    {
        if (_rng.NextDouble() < _net.Loss)
        {
            Interlocked.Increment(ref dropped);
            return;
        }
        Enqueue(queue, data, ref reordered);
        if (_rng.NextDouble() < _net.Duplicate)
        {
            Interlocked.Increment(ref duplicated);
            Enqueue(queue, data, ref reordered);
        }
    }

    private void Enqueue(PriorityQueue<byte[], (long, long)> queue, ArraySegment<byte> data, ref long reordered)
    {
        long delay = _net.DelayMs;
        if (_net.JitterMs > 0) delay += _rng.Next(-_net.JitterMs, _net.JitterMs + 1);
        if (_net.Reorder > 0 && _rng.NextDouble() < _net.Reorder)
        {
            Interlocked.Increment(ref reordered);
            delay += (long)(System.Math.Max(20, _net.DelayMs) * (1 + _rng.NextDouble()));
        }
        if (delay < 0) delay = 0;
        byte[] copy = data.ToArray();
        queue.Enqueue(copy, (Now + delay, _seq++));
    }
}
