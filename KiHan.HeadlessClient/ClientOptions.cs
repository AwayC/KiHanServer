using System.Globalization;
using KiHan.Network;

namespace KiHan.HeadlessClient;

/// <summary>命令行参数</summary>
public sealed class ClientOptions
{
    public const string Usage = @"KiHan.HeadlessClient — 无头客户端 (与 Unity 客户端同一份帧同步与逻辑代码)

联机 (默认)：
  KiHan.HeadlessClient [run] [选项]
    --http URL             登录服 (默认 http://127.0.0.1:8080)
    --gateway HOST:PORT    WS 网关 (默认 127.0.0.1:9000)
    --data FILE            逻辑数据包，须与服务器相同 (默认 data/logic_data.json)
    --clients N            本进程的客户端数 (默认 2，两两匹配)
    --rooms N              压测：起 2N 个客户端 (自动注册账号、两两匹配)
    --input MODE           输入：bot (MeleeBotBrain，默认) | random | idle | replay
    --seed N               random 的种子 (默认 1)
    --replay-file FILE     replay 输入的回放文件
    --lineup IDS           出战阵容，逗号分隔，秘卷用 + 连接 (如 99001+dev_scroll,99002,99003)；默认数据包前 3 个角色
    --user-prefix S        账号名前缀 (默认按时间生成)；账号不存在自动注册
    --loss P --delay MS --jitter MS --reorder P --dup P   网络损伤 (两个方向各自施加)
    --impair-dir both|up|down   损伤方向 (默认 both)
    --net-seed N           损伤随机数种子 (默认 1)
    --update-hz N          「渲染帧」频率 (默认 60，与 Unity 的 Update 节奏相当)
    --time-scale X         时间倍率 (默认 1)
    --timeout-sec N        单个客户端的总超时 (默认 900)
    --loop-threads N       战斗驱动线程数 (默认按客户端数)
    --record DIR           每个客户端录制一份逐帧哈希回放 (.khrp)
    --quiet                只输出汇总
  验收与篡改：
    --tamper-result        第 --tamper-client 个客户端 (默认 1) 在 2006 中谎报胜者
    --tamper-hash          第 --tamper-client 个客户端在 2014 中上报假哈希
    --no-report            全部客户端都不发 2006 (服务器应在 ResultGraceMs 后按校验器结果结算)
    --fake-version V / --fake-data-hash H   进房时冒充不同的逻辑版本 / 数据包 (应收到 -3005 并被断开)
    --freeze-at-frame N    第 --freeze-client 个客户端 (默认 1) 执行到第 N 帧后不再收发 (模拟进程被杀)

离线：
  KiHan.HeadlessClient --verify-replay FILE|DIR [--data FILE]   不联网重放回放 (目录则递归重放其中全部 .khrp)，逐帧比对哈希与结果
  KiHan.HeadlessClient export-dev-pack OUT                 导出开发用逻辑数据包 (DevRoster：代码构造的 3 个角色)
";

    public string Command = "run";
    public string CommandArg;

    public string Http = "http://127.0.0.1:8080";
    public string Gateway = "127.0.0.1:9000";
    public string DataPath = "data/logic_data.json";
    public string UserPrefix;
    public string Password = "headless-pass";
    public int Clients = 2;

    public string Input = "bot";
    public long Seed = 1;
    public string ReplayFile;
    public string LineupText;

    public NetImpairment Net = new NetImpairment();
    public long NetSeed = 1;

    public int UpdateHz = 60;
    public double TimeScale = 1.0;
    public int TimeoutSec = 900;
    public int LoopThreads;
    public string RecordDir;
    public bool Quiet;

    public bool TamperResult;
    public bool TamperHash;
    public bool NoReport;
    public int TamperClient = 1;
    public string FakeVersion;
    public string FakeDataHash;
    public int FreezeAtFrame;
    public int FreezeClient = 1;

    public static ClientOptions Parse(string[] args)
    {
        var o = new ClientOptions();
        int i = 0;
        if (args.Length > 0 && !args[0].StartsWith("-"))
        {
            o.Command = args[0];
            i = 1;
            if (o.Command != "run" && args.Length > 1 && !args[1].StartsWith("-"))
            {
                o.CommandArg = args[1];
                i = 2;
            }
        }
        for (; i < args.Length; i++)
        {
            string a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{a} 缺少参数");
            switch (a)
            {
                case "--http": o.Http = Next().TrimEnd('/'); break;
                case "--gateway": o.Gateway = Next(); break;
                case "--data": o.DataPath = Next(); break;
                case "--clients": o.Clients = int.Parse(Next()); break;
                case "--rooms": o.Clients = 2 * int.Parse(Next()); break;
                case "--input": o.Input = Next(); break;
                case "--seed": o.Seed = long.Parse(Next()); break;
                case "--replay-file": o.ReplayFile = Next(); break;
                case "--lineup": o.LineupText = Next(); break;
                case "--user-prefix": o.UserPrefix = Next(); break;
                case "--password": o.Password = Next(); break;
                case "--loss": o.Net.Loss = Dbl(Next()); break;
                case "--delay": o.Net.DelayMs = int.Parse(Next()); break;
                case "--jitter": o.Net.JitterMs = int.Parse(Next()); break;
                case "--reorder": o.Net.Reorder = Dbl(Next()); break;
                case "--dup": o.Net.Duplicate = Dbl(Next()); break;
                case "--impair-dir": o.Net.Direction = Next(); break;
                case "--net-seed": o.NetSeed = long.Parse(Next()); break;
                case "--update-hz": o.UpdateHz = int.Parse(Next()); break;
                case "--time-scale": o.TimeScale = Dbl(Next()); break;
                case "--timeout-sec": o.TimeoutSec = int.Parse(Next()); break;
                case "--loop-threads": o.LoopThreads = int.Parse(Next()); break;
                case "--record": o.RecordDir = Next(); break;
                case "--quiet": o.Quiet = true; break;
                case "--tamper-result": o.TamperResult = true; break;
                case "--tamper-hash": o.TamperHash = true; break;
                case "--no-report": o.NoReport = true; break;
                case "--tamper-client": o.TamperClient = int.Parse(Next()); break;
                case "--fake-version": o.FakeVersion = Next(); break;
                case "--fake-data-hash": o.FakeDataHash = Next(); break;
                case "--freeze-at-frame": o.FreezeAtFrame = int.Parse(Next()); break;
                case "--freeze-client": o.FreezeClient = int.Parse(Next()); break;
                case "--verify-replay": o.Command = "verify-replay"; o.CommandArg = Next(); break;
                case "-h":
                case "--help": o.Command = "help"; break;
                default: throw new ArgumentException($"未知参数 {a}");
            }
        }
        if (o.Net.Direction != "both" && o.Net.Direction != "up" && o.Net.Direction != "down") throw new ArgumentException("--impair-dir 只能是 both / up / down");
        if (o.Input != "bot" && o.Input != "random" && o.Input != "idle" && o.Input != "replay") throw new ArgumentException($"未知输入模式 {o.Input}");
        if (o.Input == "replay" && o.ReplayFile == null) throw new ArgumentException("--input replay 需要 --replay-file");
        o.UserPrefix ??= $"h{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 1000000:x}{Environment.ProcessId % 1000}";
        return o;
    }

    /// <summary>解析阵容 (未指定时取数据包前 3 个角色)</summary>
    public List<LineupMember> BuildLineup(IReadOnlyList<int> characterIds)
    {
        var list = new List<LineupMember>();
        if (string.IsNullOrWhiteSpace(LineupText))
        {
            foreach (int id in characterIds.Take(3)) list.Add(new LineupMember { character_id = id, secret = "" });
            return list;
        }
        foreach (string part in LineupText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] kv = part.Split('+', 2);
            list.Add(new LineupMember { character_id = int.Parse(kv[0]), secret = kv.Length > 1 ? kv[1] : "" });
        }
        return list;
    }

    private static double Dbl(string s) => double.Parse(s, CultureInfo.InvariantCulture);
}
