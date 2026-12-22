using System.Collections.Concurrent;
using System.Diagnostics;

namespace KiHan.HeadlessClient;

/// <summary>
/// 战斗驱动线程：每个客户端按自己的「渲染帧」节奏 (默认 60Hz) 走 TickIncoming → LockstepClient.Update(真实 dt) → TickOutgoing，
/// 与 Unity 的 KcpNetworkManager.Update / LockstepManager.Update / KcpNetworkManager.LateUpdate 顺序相同。
/// 多个客户端分摊到若干线程上 (每个客户端固定在一个线程)，线程每轮休眠 1ms
/// </summary>
public sealed class BattleLoop : IDisposable
{
    private readonly Worker[] _workers;
    private int _next;

    public BattleLoop(int threads)
    {
        _workers = new Worker[System.Math.Max(1, threads)];
        for (int i = 0; i < _workers.Length; i++) _workers[i] = new Worker(i);
    }

    /// <summary>在驱动线程上启动并驱动该客户端，直到其结束</summary>
    public void Add(BattleRunner runner)
    {
        Worker w = _workers[Interlocked.Increment(ref _next) % _workers.Length];
        w.Inbox.Enqueue(runner);
    }

    public void Dispose()
    {
        foreach (Worker w in _workers) w.Stop();
    }

    private sealed class Worker
    {
        public readonly ConcurrentQueue<BattleRunner> Inbox = new ConcurrentQueue<BattleRunner>();
        private readonly List<BattleRunner> _runners = new List<BattleRunner>();
        private readonly Thread _thread;
        private volatile bool _running = true;

        public Worker(int index)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = $"battle-loop-{index}" };
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            _thread.Join(1000);
        }

        private void Run()
        {
            while (_running)
            {
                while (Inbox.TryDequeue(out BattleRunner r))
                {
                    try
                    {
                        r.Start();
                        _runners.Add(r);
                    }
                    catch (Exception e)
                    {
                        r.Error = $"启动战斗失败: {e.Message}";
                        r.Done.TrySetResult(false);
                    }
                }
                long now = Stopwatch.GetTimestamp();
                for (int i = _runners.Count - 1; i >= 0; i--)
                {
                    BattleRunner r = _runners[i];
                    r.Poll(now);
                    if (r.State == BattleRunner.Phase.Done) _runners.RemoveAt(i);
                }
                Thread.Sleep(1);
            }
        }
    }
}
