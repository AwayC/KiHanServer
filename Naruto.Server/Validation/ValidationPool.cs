using System.Collections.Concurrent;
using System.Diagnostics;
using KiHan.Config;
using KiHan.Logic;
using KiHan.Network.Battle;
using Naruto.Server.Infra;
using TrueSync;

namespace Naruto.Server.Validation;

/// <summary>校验器回传给战斗网络线程的事件</summary>
public abstract class ValidationEvent
{
    public int RoomId;
}

/// <summary>第 Frame 帧 (HashReportInterval 的整数倍) 执行完后的服务器状态哈希</summary>
public sealed class HashEvent : ValidationEvent
{
    public uint Frame;
    public ulong Hash;
}

/// <summary>服务器 BattleMatch 进入 Finished</summary>
public sealed class FinishedEvent : ValidationEvent
{
    public uint Frame;
    public int WinnerGameId;
    public int P1Hp;
    public int P2Hp;
    public ulong Hash;
}

/// <summary>屏障：此前投递的帧全部执行完时的状态与裁决 (掉线 / 超帧结算用)</summary>
public sealed class BarrierEvent : ValidationEvent
{
    public int Token;
    public Judgement Judgement;
}

/// <summary>校验器异常 (逻辑抛出异常)：该房间之后不再校验，不能用于裁决</summary>
public sealed class ValidatorErrorEvent : ValidationEvent
{
    public uint Frame;
    public string Message;
}

/// <summary>校验器对当前状态的裁决</summary>
public sealed class Judgement
{
    /// <summary>已执行的最后一帧</summary>
    public uint LastFrame;
    public ulong LastHash;

    /// <summary>BattleMatch 已结束 (WinnerGameId 为规则结果)</summary>
    public bool Finished;
    public uint FinishedFrame;

    /// <summary>
    /// 胜者：已结束时为规则结果；未结束时为按当前状态的判定 (剩余人数多者胜，相同比当前出战者血量，再相同平局)
    /// </summary>
    public int WinnerGameId;
    public int P1Hp;
    public int P2Hp;
    public int P1Remaining;
    public int P2Remaining;
    public string Phase = "";
    public int Round;
    public bool Broken;
}

/// <summary>
/// 服务器校验线程池：每个房间一个 BattleSession，固定在 roomId % N 号线程上串行执行 (创建、逐帧 Tick、哈希、裁决、释放都在同一线程)。
/// 角色模板在启动时预加载、之后只读；各线程之间不共享可变逻辑状态。
/// 结果以事件回传 (post 回调在校验线程上调用，须线程安全，一般是投递到战斗网络线程的队列)
/// </summary>
public sealed class ValidationPool : IDisposable
{
    private readonly Worker[] _workers;
    private readonly Action<ValidationEvent> _post;
    private int _activeRooms;
    private long _framesTotal;

    public int ThreadCount => _workers.Length;
    public int ActiveRooms => Volatile.Read(ref _activeRooms);
    public long FramesTotal => Interlocked.Read(ref _framesTotal);

    public ValidationPool(int threads, Action<ValidationEvent> post)
    {
        _post = post;
        _workers = new Worker[Math.Max(1, threads)];
        for (int i = 0; i < _workers.Length; i++) _workers[i] = new Worker(this, i);
    }

    private Worker WorkerOf(int roomId) => _workers[(int)((uint)roomId % (uint)_workers.Length)];

    /// <summary>创建房间的校验会话 (阵容与 2011 广播的一致，game_id 1 = P1)</summary>
    public void CreateRoom(int roomId, PlayerLoadout[] p1, PlayerLoadout[] p2)
    {
        Interlocked.Increment(ref _activeRooms);
        WorkerOf(roomId).Enqueue(new Work { Kind = WorkKind.Create, RoomId = roomId, P1 = p1, P2 = p2 });
    }

    /// <summary>投递确认帧 (按广播顺序，从 firstFrame 起 count 帧；data 由调用方转交，不再修改)</summary>
    public void Frames(int roomId, uint firstFrame, int count, int playerCount, byte[] data)
    {
        WorkerOf(roomId).Enqueue(new Work { Kind = WorkKind.Frames, RoomId = roomId, FirstFrame = firstFrame, Count = count, PlayerCount = playerCount, Data = data });
    }

    /// <summary>屏障：此前投递的帧执行完后回传 BarrierEvent (带当前裁决)</summary>
    public void Barrier(int roomId, int token)
    {
        WorkerOf(roomId).Enqueue(new Work { Kind = WorkKind.Barrier, RoomId = roomId, Token = token });
    }

    /// <summary>释放房间的校验会话</summary>
    public void Close(int roomId)
    {
        WorkerOf(roomId).Enqueue(new Work { Kind = WorkKind.Close, RoomId = roomId });
    }

    /// <summary>合并各线程的每帧校验耗时</summary>
    public LatencyHistogram.Snapshot FrameLatency()
    {
        var s = new LatencyHistogram.Snapshot();
        foreach (Worker w in _workers) w.Latency.MergeInto(s);
        return s;
    }

    /// <summary>各线程的忙碌时间占比 (自上次调用起，0~1，观测用)</summary>
    public double[] BusyRatios()
    {
        var r = new double[_workers.Length];
        for (int i = 0; i < _workers.Length; i++) r[i] = _workers[i].TakeBusyRatio();
        return r;
    }

    public int QueueLength()
    {
        int n = 0;
        foreach (Worker w in _workers) n += w.QueueLength;
        return n;
    }

    public void Dispose()
    {
        foreach (Worker w in _workers) w.Stop();
    }

    // ======================= 内部 =======================

    private enum WorkKind { Create, Frames, Barrier, Close }

    private sealed class Work
    {
        public WorkKind Kind;
        public int RoomId;
        public PlayerLoadout[] P1;
        public PlayerLoadout[] P2;
        public uint FirstFrame;
        public int Count;
        public int PlayerCount;
        public byte[] Data;
        public int Token;
    }

    /// <summary>一个房间的校验状态 (只在所属线程上访问)</summary>
    private sealed class RoomValidator
    {
        public BattleSession Session;
        public RoomFrame Frame;
        public uint LastFrame;
        public ulong LastHash;
        public bool Finished;
        public uint FinishedFrame;
        public int WinnerGameId;
        public bool Broken;
    }

    private sealed class Worker
    {
        private readonly ValidationPool _pool;
        private readonly BlockingCollection<Work> _queue = new BlockingCollection<Work>(new ConcurrentQueue<Work>());
        private readonly Dictionary<int, RoomValidator> _rooms = new Dictionary<int, RoomValidator>();
        private readonly Thread _thread;
        public readonly LatencyHistogram Latency = new LatencyHistogram();
        private long _busyTicks;
        private long _lastBusySample;
        private long _lastSampleAt = Stopwatch.GetTimestamp();

        public int QueueLength => _queue.Count;

        public Worker(ValidationPool pool, int index)
        {
            _pool = pool;
            _thread = new Thread(Run) { IsBackground = true, Name = $"validator-{index}" };
            _thread.Start();
        }

        public void Enqueue(Work w) => _queue.Add(w);

        public void Stop()
        {
            _queue.CompleteAdding();
            _thread.Join(2000);
        }

        public double TakeBusyRatio()
        {
            long now = Stopwatch.GetTimestamp();
            long busy = Interlocked.Read(ref _busyTicks);
            double ratio = now > _lastSampleAt ? (double)(busy - _lastBusySample) / (now - _lastSampleAt) : 0;
            _lastBusySample = busy;
            _lastSampleAt = now;
            return ratio;
        }

        private void Run()
        {
            foreach (Work w in _queue.GetConsumingEnumerable())
            {
                long start = Stopwatch.GetTimestamp();
                try
                {
                    Process(w);
                }
                catch (Exception e)
                {
                    Log.Error("validator", $"房间 {w.RoomId} 工作项 {w.Kind} 异常: {e}");
                }
                Interlocked.Add(ref _busyTicks, Stopwatch.GetTimestamp() - start);
            }
        }

        private void Process(Work w)
        {
            switch (w.Kind)
            {
                case WorkKind.Create:
                    Create(w);
                    break;
                case WorkKind.Frames:
                    if (_rooms.TryGetValue(w.RoomId, out RoomValidator v)) RunFrames(w, v);
                    break;
                case WorkKind.Barrier:
                    _rooms.TryGetValue(w.RoomId, out RoomValidator b);
                    _pool._post(new BarrierEvent { RoomId = w.RoomId, Token = w.Token, Judgement = Judge(b) });
                    break;
                case WorkKind.Close:
                    if (_rooms.Remove(w.RoomId, out RoomValidator c))
                    {
                        try { c.Session?.Dispose(); } catch (Exception e) { Log.Warn("validator", $"房间 {w.RoomId} 释放异常: {e.Message}"); }
                    }
                    Interlocked.Decrement(ref _pool._activeRooms);
                    break;
            }
        }

        private void Create(Work w)
        {
            var v = new RoomValidator();
            _rooms[w.RoomId] = v;
            try
            {
                v.Session = BattleSession.CreateMatch(new MapLogic(), w.P1, w.P2, HpMode.Normal);
                v.Frame = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame>() };
                v.LastHash = v.Session.ComputeStateHash();
            }
            catch (Exception e)
            {
                v.Broken = true;
                Log.Error("validator", $"房间 {w.RoomId} 创建校验会话失败: {e}");
                _pool._post(new ValidatorErrorEvent { RoomId = w.RoomId, Frame = 0, Message = e.Message });
            }
        }

        private void RunFrames(Work w, RoomValidator v)
        {
            if (v.Broken) return;
            RoomFrame frame = v.Frame;
            if (frame.InputFrames.Count != w.PlayerCount)
            {
                frame.InputFrames.Clear();
                for (int p = 1; p <= w.PlayerCount; p++) frame.InputFrames[(byte)p] = new InputFrame();
            }
            int frameSize = w.PlayerCount * 2;
            for (int i = 0; i < w.Count; i++)
            {
                uint frameId = w.FirstFrame + (uint)i;
                if (frameId != v.LastFrame + 1)
                {
                    v.Broken = true;
                    _pool._post(new ValidatorErrorEvent { RoomId = w.RoomId, Frame = frameId, Message = $"帧号不连续 {v.LastFrame} -> {frameId}" });
                    return;
                }
                int at = i * frameSize;
                frame.FrameId = frameId;
                frame.PlayerCount = w.PlayerCount;
                for (int p = 0; p < w.PlayerCount; p++)
                {
                    InputFrame input = frame.InputFrames[(byte)(p + 1)];
                    input.FrameId = frameId;
                    input.JoyStickDir = w.Data[at + p * 2];
                    input.Buttons = (ButtonMask)w.Data[at + p * 2 + 1];
                }

                long start = Stopwatch.GetTimestamp();
                BattleTickEvents events;
                bool hashFrame = frameId % BattleNetConfig.HashReportInterval == 0;
                try
                {
                    events = v.Session.Tick(frame);
                    if (hashFrame) v.LastHash = v.Session.ComputeStateHash();
                }
                catch (Exception e)
                {
                    v.Broken = true;
                    Log.Error("validator", $"房间 {w.RoomId} 帧 {frameId} 逻辑异常: {e}");
                    _pool._post(new ValidatorErrorEvent { RoomId = w.RoomId, Frame = frameId, Message = e.Message });
                    return;
                }
                Latency.RecordTicks(Stopwatch.GetTimestamp() - start);
                v.LastFrame = frameId;
                Interlocked.Increment(ref _pool._framesTotal);

                if (hashFrame) _pool._post(new HashEvent { RoomId = w.RoomId, Frame = frameId, Hash = v.LastHash });

                if ((events & BattleTickEvents.MatchFinished) != 0 && !v.Finished)
                {
                    v.Finished = true;
                    v.FinishedFrame = frameId;
                    v.WinnerGameId = v.Session.WinnerSlot;
                    ulong hash = hashFrame ? v.LastHash : v.Session.ComputeStateHash();
                    _pool._post(new FinishedEvent
                    {
                        RoomId = w.RoomId,
                        Frame = frameId,
                        WinnerGameId = v.WinnerGameId,
                        P1Hp = v.Session.HpOf(BattleSession.P1Slot),
                        P2Hp = v.Session.HpOf(BattleSession.P2Slot),
                        Hash = hash,
                    });
                }
            }
        }

        /// <summary>按当前状态裁决 (屏障时调用)</summary>
        private static Judgement Judge(RoomValidator v)
        {
            var j = new Judgement();
            if (v == null || v.Session == null || v.Broken)
            {
                j.Broken = true;
                if (v != null) j.LastFrame = v.LastFrame;
                return j;
            }
            BattleSession s = v.Session;
            BattleMatch m = s.Match;
            j.LastFrame = v.LastFrame;
            j.LastHash = s.ComputeStateHash();
            j.Finished = v.Finished;
            j.FinishedFrame = v.FinishedFrame;
            j.P1Hp = s.HpOf(BattleSession.P1Slot);
            j.P2Hp = s.HpOf(BattleSession.P2Slot);
            j.Phase = m.Phase.ToString();
            j.Round = m.Round;
            j.P1Remaining = Remaining(m.LineupSize, m.P1Index, s.P1);
            j.P2Remaining = Remaining(m.LineupSize, m.P2Index, s.P2);
            if (v.Finished)
            {
                j.WinnerGameId = v.WinnerGameId;
                return j;
            }
            // 未结束：剩余人数多者胜；相同比当前出战者血量 (定点数原值比较)；再相同平局
            if (j.P1Remaining != j.P2Remaining)
            {
                j.WinnerGameId = j.P1Remaining > j.P2Remaining ? BattleSession.P1Slot : BattleSession.P2Slot;
                return j;
            }
            FP hp1 = s.P1 != null ? s.P1.Hp : FP.Zero;
            FP hp2 = s.P2 != null ? s.P2.Hp : FP.Zero;
            j.WinnerGameId = hp1 > hp2 ? BattleSession.P1Slot : hp2 > hp1 ? BattleSession.P2Slot : 0;
            return j;
        }

        /// <summary>剩余可出战人数：阵容大小 - 当前下标，当前出战者已死再减 1</summary>
        private static int Remaining(int lineupSize, int index, CharacterObj fighter)
        {
            int n = lineupSize - index;
            if (fighter == null || fighter.IsDead) n--;
            return Math.Max(0, n);
        }
    }
}
