using System.Text.Json.Nodes;
using KiHan.Logic;
using KiHan.Logic.Data;
using KiHan.Network;
using KiHan.Network.Battle;

namespace KiHan.HeadlessClient;

public static class Program
{
    public static int Main(string[] args)
    {
        ClientOptions opt;
        try
        {
            opt = ClientOptions.Parse(args);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"参数错误: {e.Message}\n\n{ClientOptions.Usage}");
            return 2;
        }
        UnityEngine.Debug.Sink = (level, msg) =>
        {
            if (level == "error") Console.Error.WriteLine($"[logic] {msg}");
        };
        kcp2k.Log.Info = _ => { };
        kcp2k.Log.Warning = msg => { if (!opt.Quiet) Console.WriteLine($"[kcp2k] {msg}"); };
        kcp2k.Log.Error = msg => Console.Error.WriteLine($"[kcp2k] {msg}");

        try
        {
            switch (opt.Command)
            {
                case "run": return RunOnline(opt);
                case "verify-replay": return VerifyReplay(opt);
                case "export-dev-pack": return ExportDevPack(opt);
                case "help":
                    Console.WriteLine(ClientOptions.Usage);
                    return 0;
                default:
                    Console.Error.WriteLine($"未知命令 {opt.Command}\n\n{ClientOptions.Usage}");
                    return 2;
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"错误: {e}");
            return 1;
        }
    }

    // ======================= 联机 =======================

    private static int RunOnline(ClientOptions opt)
    {
        LogicDataSet data = LoadData(opt.DataPath);
        List<LineupMember> lineup = opt.BuildLineup(data.CharacterIds);
        BattleReplay replayInput = opt.Input == "replay" ? BattleReplay.Load(opt.ReplayFile) : null;

        int threads = opt.LoopThreads > 0 ? opt.LoopThreads : System.Math.Clamp(opt.Clients / 40 + 1, 1, System.Math.Max(1, Environment.ProcessorCount / 2));
        Console.WriteLine($"无头客户端: {opt.Clients} 个，输入 {opt.Input}{(opt.Input == "random" ? $" (seed {opt.Seed})" : "")}，阵容 {FormatLineup(lineup)}，" +
                          $"网络损伤 {opt.Net}，渲染帧 {opt.UpdateHz}Hz，驱动线程 {threads}，logic_version {BattleIdentity.LogicVersion}，data_hash {BattleIdentity.DataHash}");

        using var loop = new BattleLoop(threads);
        var match = new MatchCoordinator(opt.Clients);
        var tasks = new List<Task<PlayerReport>>();
        for (int i = 1; i <= opt.Clients; i++)
        {
            int index = i;
            Func<IInputSource> input = opt.Input switch
            {
                "bot" => () => new BotInput(),
                "random" => () => new RandomInput(opt.Seed, index),
                "replay" => () => new ReplayInput(replayInput),
                _ => () => new IdleInput(),
            };
            var player = new HeadlessPlayer(opt, index, loop, lineup, input, match);
            tasks.Add(Task.Run(player.RunAsync));
            // 按顺序进入匹配队列 (两两成房)
            if (opt.Clients > 2) Thread.Sleep(5);
        }
        Task.WaitAll(tasks.ToArray());
        List<PlayerReport> reports = tasks.Select(t => t.Result).ToList();
        return Summarize(opt, reports);
    }

    /// <summary>核对每个客户端的结果并按房间输出汇总；有错误返回 1</summary>
    private static int Summarize(ClientOptions opt, List<PlayerReport> reports)
    {
        int errors = 0;
        foreach (PlayerReport r in reports) Verify(opt, r);
        foreach (IGrouping<int, PlayerReport> room in reports.GroupBy(r => r.RoomId).OrderBy(g => g.Key))
        {
            List<PlayerReport> list = room.OrderBy(r => r.GameId).ToList();
            BattleRunner any = list.Select(r => r.Runner).FirstOrDefault(r => r?.GameOver != null) ?? list[0].Runner;
            GameOverNtf over = any?.GameOver;
            JsonObject summary = list.Select(r => r.ServerSummary).FirstOrDefault(s => s != null);
            string result = over == null ? "无结果" : $"{(over.winner_game_id == 0 ? "平局" : $"{over.winner_game_id}P 胜")} reason {over.reason}";
            uint endFrame = summary?["EndFrame"]?.GetValue<uint>() ?? 0;
            string finalHash = "-";
            if (any != null && any.LocalFinished && any.Hashes.TryGetValue(any.LocalFinishedFrame, out ulong fh)) finalHash = $"{BattleIdentity.FormatHash(fh)}@{any.LocalFinishedFrame}";
            else if (any != null && any.LastFrame > 0) finalHash = $"{BattleIdentity.FormatHash(any.LastHash)}@{any.LastFrame}";
            uint hashFrame = any == null ? 0 : any.LocalFinished ? any.LocalFinishedFrame : any.LastFrame;
            string serverHash = ServerHashAt(summary, hashFrame) ?? "-";
            var parts = new List<string>
            {
                $"房间 {room.Key}",
                $"确认帧 {summary?["ConfirmedFrames"]?.GetValue<uint>().ToString() ?? "-"}",
                $"结果 {result}" + (endFrame > 0 ? $" (结束帧 {endFrame})" : ""),
                $"最终哈希 {finalHash} 服务器 {serverHash}",
            };
            foreach (PlayerReport r in list)
            {
                BattleRunner b = r.Runner;
                JsonObject ps = PlayerSummaryOf(summary, r.GameId);
                string fills = ps?["Fills"]?.GetValue<int>().ToString() ?? "-";
                string s = $"c{r.Index}({r.GameId}P uid {r.Uid})" + (b != null && b.EnterError != 0 ? $" 进房 {b.EnterError}{(r.ExpectedOutcome ? " (符合预期，已被断开)" : "")}" : "") + $" 帧 {b?.LastFrame ?? 0} 停等 {b?.Client.Core.StalledSteps ?? 0} " +
                           $"追帧 {b?.Client.Core.CatchUpSteps ?? 0}次/{b?.Client.Core.CatchUpFrames ?? 0}帧 丢时 {b?.Client.Core.DroppedTimeCount ?? 0} " +
                           $"填充 {fills} RTT {b?.MyRttMs ?? -1}ms 哈希 {r.HashCompared - r.HashMismatched}/{r.HashCompared}" +
                           (b != null && b.LocalFinished ? $" 本地 {(b.LocalWinner == 0 ? "平局" : $"{b.LocalWinner}P 胜")}" : "") +
                           (r.LobbySettled ? " 大厅已结算" : "") +
                           (b != null && b.NetStats.UpPackets + b.NetStats.DownPackets > 0
                               ? $" 损伤 上行丢 {b.NetStats.UpDropped}/{b.NetStats.UpPackets} 下行丢 {b.NetStats.DownDropped}/{b.NetStats.DownPackets} 乱序 {b.NetStats.UpReordered + b.NetStats.DownReordered} 重复 {b.NetStats.UpDuplicated + b.NetStats.DownDuplicated}"
                               : "") +
                           (r.Error != null ? $" 错误: {r.Error}" : "");
                parts.Add(s);
            }
            bool ok = list.All(r => r.Error == null);
            if (!ok) errors++;
            Console.WriteLine($"[{(ok ? "OK" : "FAIL")}] " + string.Join(" | ", parts));
            foreach (PlayerReport r in list)
            {
                if (r.Runner?.RecordedReplay != null) Console.WriteLine($"    c{r.Index} 回放: {r.Runner.RecordedReplay}");
            }
        }
        int rooms = reports.Select(r => r.RoomId).Distinct().Count();
        Console.WriteLine($"汇总: {reports.Count} 个客户端，{rooms} 个房间，失败房间 {errors}，用时 {reports.Max(r => r.ElapsedMs) / 1000.0:F1}s");
        return errors == 0 ? 0 : 1;
    }

    /// <summary>逐项核对：2007 与本地结果一致、与服务器哈希一致、大厅已结算</summary>
    private static void Verify(ClientOptions opt, PlayerReport r)
    {
        BattleRunner b = r.Runner;
        if (r.Error != null || b == null || r.ExpectedOutcome) return;
        if (b.GameOver == null)
        {
            r.Error = "没有收到 2007";
            return;
        }
        GameOverNtf over = b.GameOver;
        if (over.reason == (int)GameOverReason.Normal)
        {
            if (!b.LocalFinished) r.Error = "2007 reason 0 但本地对局未结束";
            else if (b.LocalWinner != over.winner_game_id) r.Error = $"2007 胜者 {over.winner_game_id} 与本地 {b.LocalWinner} 不一致";
        }
        if (!r.LobbySettled) r.Error ??= $"大厅没有这一局的结算 (data_json {r.LobbyData})";

        JsonObject summary = r.ServerSummary;
        if (summary == null)
        {
            r.Error ??= "取不到服务器房间摘要 (/api/admin/room 只允许本机访问)";
            return;
        }
        // 本端哈希 vs 服务器哈希
        if (summary["ServerHashes"] is JsonArray hashes)
        {
            foreach (JsonNode n in hashes)
            {
                uint frame = n["Frame"].GetValue<uint>();
                string hash = n["Hash"].GetValue<string>();
                if (!b.Hashes.TryGetValue(frame, out ulong mine)) continue;
                r.HashCompared++;
                if (BattleIdentity.FormatHash(mine) != hash)
                {
                    r.HashMismatched++;
                    r.Error ??= $"帧 {frame} 哈希 {BattleIdentity.FormatHash(mine)} 与服务器 {hash} 不一致";
                }
            }
        }
        if ((summary["WinnerGameId"]?.GetValue<int>() ?? -99) != over.winner_game_id) r.Error ??= "服务器摘要的胜者与 2007 不一致";
        JsonObject ps = PlayerSummaryOf(summary, r.GameId);
        bool tampered = (opt.TamperHash || opt.TamperResult) && r.Index == opt.TamperClient;
        if (ps != null && !tampered && (ps["HashMismatches"]?.GetValue<int>() ?? 0) > 0) r.Error ??= $"服务器记录本端哈希不一致 {ps["HashMismatches"]} 次 (首次帧 {ps["DesyncFrame"]})";
        if (ps != null && !tampered && (ps["ReportMismatch"]?.GetValue<bool>() ?? false)) r.Error ??= "服务器记录本端 2006 与结果不一致";
    }

    private static JsonObject PlayerSummaryOf(JsonObject summary, int gameId)
    {
        if (summary?["Players"] is not JsonArray players) return null;
        return players.OfType<JsonObject>().FirstOrDefault(p => p["GameId"]?.GetValue<int>() == gameId);
    }

    private static string ServerHashAt(JsonObject summary, uint frame)
    {
        if (frame == 0 || summary?["ServerHashes"] is not JsonArray hashes) return null;
        return hashes.OfType<JsonObject>().FirstOrDefault(h => h["Frame"]?.GetValue<uint>() == frame)?["Hash"]?.GetValue<string>();
    }

    // ======================= 离线 =======================

    private static int VerifyReplay(ClientOptions opt)
    {
        if (opt.CommandArg == null) throw new ArgumentException("--verify-replay 需要回放文件或目录");
        LogicDataSet data = LoadData(opt.DataPath);
        if (!Directory.Exists(opt.CommandArg)) return VerifyOne(opt.CommandArg, data, verbose: true) ? 0 : 1;

        // 目录：递归重放其中全部 .khrp (每个文件一行)，最后汇总
        string[] files = Directory.GetFiles(opt.CommandArg, "*.khrp", SearchOption.AllDirectories);
        Array.Sort(files, StringComparer.Ordinal);
        if (files.Length == 0) throw new FileNotFoundException($"目录中没有 .khrp 回放: {opt.CommandArg}");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int failed = 0;
        foreach (string f in files)
        {
            if (!VerifyOne(f, data, verbose: false)) failed++;
        }
        Console.WriteLine($"{(failed == 0 ? "VERIFY OK" : "VERIFY FAIL")}: 回放 {files.Length} 个，不一致 {failed} 个，用时 {sw.ElapsedMilliseconds}ms");
        return failed == 0 ? 0 : 1;
    }

    private static bool VerifyOne(string path, LogicDataSet data, bool verbose)
    {
        BattleReplay replay;
        try
        {
            replay = BattleReplay.Load(path);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[FAIL] {path}: 无法读取 ({e.Message})");
            return false;
        }
        if (verbose)
        {
            Console.WriteLine($"回放 {path}: 来源 {replay.Source}，房间 {replay.RoomId}，logic_version {replay.LogicVersion}，data_hash {replay.DataHash}，" +
                          $"玩家 {string.Join(" vs ", replay.Players.Select((p, i) => $"{i + 1}P uid {p.Uid} [{string.Join(",", p.Lineup.Select(m => m.characterId))}]"))}，" +
                          $"帧 {replay.FrameCount}，哈希 {replay.Hashes.Count} 个，记录结果 胜者 {replay.WinnerGameId} reason {replay.Reason} 结束帧 {replay.EndFrame}" +
                          (string.IsNullOrEmpty(replay.Note) ? "" : $"，备注 {replay.Note}"));
        }
        var problems = new List<string>();
        if (replay.LogicVersion != BattleIdentity.LogicVersion) problems.Add($"logic_version 不同 (本端 {BattleIdentity.LogicVersion})");
        if (replay.DataHash != data.DataHash) problems.Add($"data_hash 不同 (本端 {data.DataHash})");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        ReplayVerifier.Result res = ReplayVerifier.Run(replay);
        if (verbose)
            Console.WriteLine($"重放 {res.FramesRun} 帧 ({sw.ElapsedMilliseconds}ms)，比对哈希 {res.HashesChecked} 个，" +
                          (res.Ok ? "全部一致" : $"第一个不一致: 帧 {res.FirstMismatchFrame} 回放 {BattleIdentity.FormatHash(res.ExpectedHash)} 重放 {BattleIdentity.FormatHash(res.ActualHash)}") +
                          $"；重放结果 {(res.Finished ? $"帧 {res.FinishedFrame} 结束，胜者 {res.WinnerGameId}，血量 {res.P1Hp}/{res.P2Hp}" : "未结束")}，最终哈希 {BattleIdentity.FormatHash(res.FinalHash)}");
        if (!res.Ok) problems.Add($"帧 {res.FirstMismatchFrame} 哈希不一致");
        if (replay.Reason == (int)GameOverReason.Normal && replay.WinnerGameId >= 0)
        {
            if (!res.Finished) problems.Add("回放记录正常结束，但重放未结束");
            else if (res.WinnerGameId != replay.WinnerGameId || (replay.EndFrame != 0 && res.FinishedFrame != replay.EndFrame))
                problems.Add($"结果不同: 记录 胜者 {replay.WinnerGameId} 帧 {replay.EndFrame}，重放 胜者 {res.WinnerGameId} 帧 {res.FinishedFrame}");
        }
        if (verbose)
            Console.WriteLine(problems.Count == 0 ? "VERIFY OK" : $"VERIFY FAIL: {string.Join("；", problems)}");
        else
            Console.WriteLine($"[{(problems.Count == 0 ? "OK" : "FAIL")}] {path}: 房间 {replay.RoomId} 帧 {res.FramesRun} 哈希 {res.HashesChecked} 个" +
                              $" 结果 {(res.Finished ? $"胜者 {res.WinnerGameId}@{res.FinishedFrame}" : "未结束")} (记录 胜者 {replay.WinnerGameId} reason {replay.Reason})" +
                              $" 最终哈希 {BattleIdentity.FormatHash(res.FinalHash)}" + (problems.Count == 0 ? "" : $" | {string.Join("；", problems)}"));
        return problems.Count == 0;
    }

    private static int ExportDevPack(ClientOptions opt)
    {
        string path = opt.CommandArg ?? throw new ArgumentException("export-dev-pack 需要输出路径");
        LogicDataPack pack = LogicDataPackBuilder.Build(DevRoster.BuildRegistry(), DevRoster.BuildScrolls(), LogicDataSource.DevRoster);
        byte[] bytes = LogicDataPackBuilder.ToBytes(pack);
        string dir = Path.GetDirectoryName(Path.GetFullPath(path));
        Directory.CreateDirectory(dir!);
        File.WriteAllBytes(path, bytes);
        LogicDataSet check = LogicDataSet.Load(bytes);
        Console.WriteLine($"已导出开发数据包 {Path.GetFullPath(path)}: {bytes.Length} 字节，角色 {string.Join(",", check.CharacterIds)}，data_hash {check.DataHash}" +
                          (check.Problems.Count > 0 ? $"，问题: {string.Join("；", check.Problems)}" : ""));
        return check.Problems.Count == 0 ? 0 : 1;
    }

    private static LogicDataSet LoadData(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"逻辑数据包不存在: {Path.GetFullPath(path)} (开发环境用 export-dev-pack 生成，须与服务器相同)");
        LogicDataSet data = LogicDataSet.LoadFile(path);
        data.Install();
        data.PreloadTemplates();
        foreach (string p in data.Problems) Console.Error.WriteLine($"[data] 数据包问题: {p}");
        return data;
    }

    private static string FormatLineup(List<LineupMember> lineup) =>
        string.Join(",", lineup.Select(m => string.IsNullOrEmpty(m.secret) ? m.character_id.ToString() : $"{m.character_id}+{m.secret}"));
}
