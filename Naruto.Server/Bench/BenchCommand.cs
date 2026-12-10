using System.Collections.Concurrent;
using System.Diagnostics;
using KiHan.Config;
using KiHan.Logic;
using KiHan.Logic.AI;
using KiHan.Logic.Data;
using KiHan.Network.Battle;
using Naruto.Server.Config;
using Naruto.Server.Infra;
using Naruto.Server.Validation;

namespace Naruto.Server.Bench;

/// <summary>
/// bench：校验器性能与并发一致性。
/// 1. 用人机 (MeleeBotBrain，双方各自控制) 在本地生成 K 局完整对局 (确认帧 + 每帧哈希)；
/// 2. 单房间基准：ReplayVerifier 单线程逐局重放，记录逐帧哈希与每帧耗时 (P50 / P99)，得出单核每秒可校验帧数与可承载房间数 (每房间 30 帧/秒)；
/// 3. 并发：ValidationPool 起 N 个线程、R 个房间 (第 i 个房间重放第 i % K 局)，交错投递确认帧，
///    比对每个房间每 30 帧的哈希、结束帧与胜者、最终哈希与单房间基准完全一致 (证明模板在对局中没有被改写、线程之间互不影响)
/// </summary>
public static class BenchCommand
{
    public static int Run(ServerConfig config, List<string> args)
    {
        int rooms = IntArg(args, "--rooms", 100);
        int games = IntArg(args, "--games", 8);
        int threads = IntArg(args, "--threads", config.EffectiveValidatorThreads);
        string saveDir = StrArg(args, "--save-replays", null);

        LogicDataSet data = LogicBootstrap.Load(config.LogicDataPath);
        if (data.CharacterIds.Count == 0)
        {
            Log.Error("bench", "数据包没有角色");
            return 1;
        }

        // ---------- 1. 生成对局 ----------
        var sw = Stopwatch.StartNew();
        var replays = new List<BattleReplay>();
        for (int g = 0; g < games; g++)
        {
            BattleReplay r = Generate(data, g, config.MaxMatchFrames);
            replays.Add(r);
            if (saveDir != null)
            {
                Directory.CreateDirectory(saveDir);
                r.Save(Path.Combine(saveDir, $"bench-game{g}.khrp"));
            }
        }
        Log.Info("bench", $"生成 {games} 局 (人机 vs 人机)：帧数 {string.Join(" / ", replays.Select(r => r.FrameCount))}，胜者 {string.Join(" / ", replays.Select(r => r.WinnerGameId))}，用时 {sw.ElapsedMilliseconds}ms");

        // ---------- 2. 单房间基准 ----------
        var reference = new List<ulong[]>();
        var single = new LatencyHistogram();
        long singleFrames = 0;
        long singleTicks = 0;
        var results = new List<ReplayVerifier.Result>();
        foreach (BattleReplay r in replays)
        {
            var hashes = new ulong[r.FrameCount + 1];
            long last = Stopwatch.GetTimestamp();
            long start = last;
            ReplayVerifier.Result res = ReplayVerifier.Run(r, (f, h) =>
            {
                long now = Stopwatch.GetTimestamp();
                single.RecordTicks(now - last);
                hashes[f] = h;
                last = Stopwatch.GetTimestamp();
            });
            singleTicks += Stopwatch.GetTimestamp() - start;
            singleFrames += r.FrameCount;
            if (!res.Ok)
            {
                Log.Error("bench", $"单房间重放与生成时的哈希不一致: 帧 {res.FirstMismatchFrame}");
                return 1;
            }
            reference.Add(hashes);
            results.Add(res);
        }
        var singleSnap = new LatencyHistogram.Snapshot();
        single.MergeInto(singleSnap);
        double singleFps = singleFrames / (singleTicks / (double)Stopwatch.Frequency);
        Log.Info("bench", $"单房间 (单线程，每帧 Tick + 状态哈希): {singleFrames} 帧，每帧 P50 {singleSnap.PercentileMicros(500):F1}us P99 {singleSnap.PercentileMicros(990):F1}us " +
                          $"max {singleSnap.MaxMicros:F1}us 平均 {singleSnap.MeanMicros:F1}us；吞吐 {singleFps:F0} 帧/秒 ≈ 单核 {singleFps / GameConfig.LOGIC_FPS:F0} 房间 (每房间 {GameConfig.LOGIC_FPS} 帧/秒)");

        // ---------- 3. 并发 ----------
        var events = new ConcurrentQueue<ValidationEvent>();
        using var pool = new ValidationPool(threads, e => events.Enqueue(e));
        sw.Restart();
        for (int i = 1; i <= rooms; i++)
        {
            BattleReplay r = replays[(i - 1) % games];
            pool.CreateRoom(i, r.LineupOf(1), r.LineupOf(2));
        }
        // 交错投递：每轮给每个房间投 1~3 帧 (与线上按批投递相同)
        var next = new uint[rooms + 1];
        for (int i = 1; i <= rooms; i++) next[i] = 1;
        var rng = new Random(12345);
        bool any = true;
        while (any)
        {
            any = false;
            for (int i = 1; i <= rooms; i++)
            {
                BattleReplay r = replays[(i - 1) % games];
                if (next[i] > r.FrameCount) continue;
                any = true;
                int count = (int)Math.Min((uint)rng.Next(1, 4), r.FrameCount - next[i] + 1);
                int size = r.PlayerCount * 2;
                var chunk = new byte[count * size];
                Buffer.BlockCopy(r.Frames, (int)(next[i] - 1) * size, chunk, 0, chunk.Length);
                pool.Frames(i, next[i], count, r.PlayerCount, chunk);
                next[i] += (uint)count;
            }
        }
        for (int i = 1; i <= rooms; i++) pool.Barrier(i, 1);

        var hashEvents = new Dictionary<int, List<HashEvent>>();
        var finished = new Dictionary<int, FinishedEvent>();
        var barriers = new Dictionary<int, Judgement>();
        while (barriers.Count < rooms)
        {
            if (!events.TryDequeue(out ValidationEvent e))
            {
                Thread.Sleep(1);
                if (sw.Elapsed > TimeSpan.FromMinutes(10))
                {
                    Log.Error("bench", "并发校验超时");
                    return 1;
                }
                continue;
            }
            switch (e)
            {
                case HashEvent h:
                    if (!hashEvents.TryGetValue(h.RoomId, out List<HashEvent> list)) hashEvents[h.RoomId] = list = new List<HashEvent>();
                    list.Add(h);
                    break;
                case FinishedEvent f:
                    finished[f.RoomId] = f;
                    break;
                case BarrierEvent b:
                    barriers[b.RoomId] = b.Judgement;
                    break;
                case ValidatorErrorEvent err:
                    Log.Error("bench", $"房间 {err.RoomId} 校验器异常: {err.Message}");
                    return 1;
            }
        }
        double wall = sw.Elapsed.TotalSeconds;
        for (int i = 1; i <= rooms; i++) pool.Close(i);

        int bad = 0;
        long totalFrames = 0;
        int hashesCompared = 0;
        for (int i = 1; i <= rooms; i++)
        {
            int g = (i - 1) % games;
            BattleReplay r = replays[g];
            ulong[] refHashes = reference[g];
            ReplayVerifier.Result refResult = results[g];
            totalFrames += r.FrameCount;
            string problem = null;
            List<HashEvent> got = hashEvents.TryGetValue(i, out List<HashEvent> l) ? l : new List<HashEvent>();
            int expectedCount = (int)(r.FrameCount / BattleNetConfig.HashReportInterval);
            if (got.Count != expectedCount) problem = $"哈希数 {got.Count} ≠ {expectedCount}";
            foreach (HashEvent h in got)
            {
                hashesCompared++;
                if (refHashes[h.Frame] != h.Hash && problem == null) problem = $"帧 {h.Frame} 哈希 {BattleIdentity.FormatHash(h.Hash)} ≠ 单房间 {BattleIdentity.FormatHash(refHashes[h.Frame])}";
            }
            finished.TryGetValue(i, out FinishedEvent fe);
            if (refResult.Finished != (fe != null)) problem ??= $"结束状态不同 (单房间 {refResult.Finished})";
            else if (fe != null && (fe.Frame != refResult.FinishedFrame || fe.WinnerGameId != refResult.WinnerGameId || fe.Hash != refHashes[fe.Frame]))
                problem ??= $"结束帧 / 胜者不同: {fe.Frame}/{fe.WinnerGameId} vs {refResult.FinishedFrame}/{refResult.WinnerGameId}";
            Judgement j = barriers[i];
            if (j.LastFrame != r.FrameCount || j.LastHash != refHashes[r.FrameCount]) problem ??= $"最终哈希不同 (帧 {j.LastFrame})";
            if (problem != null)
            {
                bad++;
                Log.Error("bench", $"房间 {i} (第 {g} 局) 与单房间不一致: {problem}");
            }
        }
        LatencyHistogram.Snapshot lat = pool.FrameLatency();
        Log.Info("bench", $"并发: {rooms} 房间 / {threads} 线程，{totalFrames} 帧，比对哈希 {hashesCompared} 个 + 结束帧 / 胜者 / 最终哈希，不一致房间 {bad} 个；" +
                          $"墙钟 {wall:F2}s ({totalFrames / wall:F0} 帧/秒)，每帧 P50 {lat.PercentileMicros(500):F1}us P99 {lat.PercentileMicros(990):F1}us max {lat.MaxMicros:F1}us");
        Console.WriteLine(bad == 0
            ? $"BENCH OK: {rooms} 房间并发与单房间重放哈希完全一致；单核约 {singleFps / GameConfig.LOGIC_FPS:F0} 房间 (P50 {singleSnap.PercentileMicros(500):F1}us / P99 {singleSnap.PercentileMicros(990):F1}us 每帧)"
            : $"BENCH FAIL: {bad} 个房间与单房间重放不一致");
        return bad == 0 ? 0 : 1;
    }

    /// <summary>本地生成一局：双方各由一个 MeleeBotBrain 控制 (与 Unity 人机相同)，直到对局结束或帧上限</summary>
    public static BattleReplay Generate(LogicDataSet data, int index, int maxFrames)
    {
        // 阵容：角色排列 (允许重复) 与人数 (3 / 2 / 1) 随局号变化，让各局的对局过程不同
        List<int> ids = data.CharacterIds;
        int size = Math.Min(ids.Count, 3) - (index / 7) % Math.Min(ids.Count, 3);
        PlayerLoadout[] Lineup(int salt)
        {
            var l = new PlayerLoadout[Math.Max(1, size)];
            ulong h = (ulong)(index * 2654435761L + salt * 40503L + 12345);
            for (int k = 0; k < l.Length; k++)
            {
                h = h * 6364136223846793005UL + 1442695040888963407UL;
                l[k] = new PlayerLoadout { characterId = ids[(int)((h >> 33) % (ulong)ids.Count)], secret = "" };
            }
            return l;
        }
        var replay = new BattleReplay
        {
            LogicVersion = BattleIdentity.LogicVersion,
            DataHash = data.DataHash,
            RoomId = index,
            Source = ReplaySource.HeadlessClient,
            Note = $"bench game {index} (bot vs bot)",
        };
        var p1 = new ReplayPlayer { Uid = 1, Nickname = "bot1" };
        p1.Lineup.AddRange(Lineup(0));
        var p2 = new ReplayPlayer { Uid = 2, Nickname = "bot2" };
        p2.Lineup.AddRange(Lineup(1));
        replay.Players.Add(p1);
        replay.Players.Add(p2);

        BattleSession session = BattleSession.CreateMatch(new MapLogic(), replay.LineupOf(1), replay.LineupOf(2), HpMode.Normal);
        IBotBrain bot1 = MeleeBotBrain.Create(), bot2 = MeleeBotBrain.Create();
        bot1.Reset();
        bot2.Reset();
        var in1 = new InputFrame();
        var in2 = new InputFrame();
        var frame = new RoomFrame { InputFrames = new Dictionary<byte, InputFrame> { [1] = in1, [2] = in2 }, PlayerCount = 2 };
        for (uint f = 1; f <= maxFrames; f++)
        {
            in1.FrameId = in2.FrameId = f;
            in1.JoyStickDir = in2.JoyStickDir = JoystickDir.None;
            in1.Buttons = in2.Buttons = ButtonMask.None;
            if (session.P1 != null && session.P2 != null)
            {
                bot1.Think(session.P1, session.P2, f, in1);
                bot2.Think(session.P2, session.P1, f, in2);
            }
            if (!InputPacket.IsValidJoystick(in1.JoyStickDir)) in1.JoyStickDir = JoystickDir.None;
            if (!InputPacket.IsValidJoystick(in2.JoyStickDir)) in2.JoyStickDir = JoystickDir.None;
            frame.FrameId = f;
            replay.AppendFrame(frame);
            BattleTickEvents ev = session.Tick(frame);
            if ((ev & BattleTickEvents.FightersSwapped) != 0)
            {
                bot1.Reset();
                bot2.Reset();
            }
            replay.Hashes.Add(new ReplayHash(f, session.ComputeStateHash()));
            if ((ev & BattleTickEvents.MatchFinished) != 0)
            {
                replay.WinnerGameId = session.WinnerSlot;
                replay.P1Hp = session.HpOf(BattleSession.P1Slot);
                replay.P2Hp = session.HpOf(BattleSession.P2Slot);
                replay.EndFrame = f;
                break;
            }
        }
        session.Dispose();
        return replay;
    }

    private static int IntArg(List<string> args, string name, int def)
    {
        int i = args.IndexOf(name);
        return i >= 0 && i + 1 < args.Count && int.TryParse(args[i + 1], out int v) ? v : def;
    }

    private static string StrArg(List<string> args, string name, string def)
    {
        int i = args.IndexOf(name);
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : def;
    }
}
