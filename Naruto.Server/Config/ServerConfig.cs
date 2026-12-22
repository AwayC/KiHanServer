using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using KiHan.Network.Battle;
using kcp2k;

namespace Naruto.Server.Config;

/// <summary>
/// 服务端配置 (集中在这里)：server.json + 命令行覆盖 (--Key value，键名与字段名相同，大小写不敏感，嵌套用点号如 --Kcp.TimeoutMs 8000)
/// </summary>
public sealed class ServerConfig
{
    // ---------------- 端口与地址 ----------------
    /// <summary>HTTP 登录服务端口 (/api/login 等)</summary>
    public int HttpPort { get; set; } = 8080;

    /// <summary>WebSocket 网关端口 (/ws?token=)</summary>
    public int GatewayPort { get; set; } = 9000;

    /// <summary>战斗服 kcp2k UDP 端口 (也作为网关鉴权 JSON 的 udp_port)</summary>
    public int BattlePort { get; set; } = 8888;

    /// <summary>1007 MatchGameNtf.game_udp_addr (客户端连战斗服的 "ip:port")；为空时客户端回退为网关 IP + udp_port</summary>
    public string PublicBattleAddr { get; set; } = "";

    // ---------------- 帧同步 ----------------
    /// <summary>同一帧缺失输入的最长等待 (毫秒，从该帧第一份输入到达起计)；超时复制缺失玩家上一帧输入填充</summary>
    public int FrameWaitTimeoutMs { get; set; } = BattleNetConfig.DefaultFrameWaitTimeoutMs;

    /// <summary>接受的输入最多领先已确认帧多少帧</summary>
    public int MaxInputLead { get; set; } = BattleNetConfig.DefaultMaxInputLead;

    /// <summary>整场确认帧上限 (默认 10 分钟 × 30 帧)，超过后按校验器当前状态强制结束 (reason 2)</summary>
    public int MaxMatchFrames { get; set; } = 10 * 60 * 30;

    /// <summary>ack 落后时重发确认帧的最小间隔 (毫秒)</summary>
    public int FrameResendIntervalMs { get; set; } = BattleNetConfig.FrameResendIntervalMs;

    /// <summary>单个连接累计非法包超过该值即断开</summary>
    public int IllegalPacketLimit { get; set; } = 200;

    /// <summary>kcp2k 连上后必须在该时间内发 2001 进房，否则断开</summary>
    public int EnterRoomTimeoutMs { get; set; } = 15000;

    /// <summary>房间创建后全员进房、提交阵容并准备的最长时间，超时按未就绪方判负 (reason 1)</summary>
    public int PrepareTimeoutMs { get; set; } = 120000;

    /// <summary>校验器得出结果后等待各方 2006 的最长时间 (避免 2007 先于客户端本地结算到达)</summary>
    public int ResultGraceMs { get; set; } = 3000;

    /// <summary>每个连接每秒最多处理的 2012 / 2008 (超出计为非法包)</summary>
    public int MaxPingPerSecond { get; set; } = 10;
    public int MaxEmojiPerSecond { get; set; } = 3;

    // ---------------- kcp2k ----------------
    public KcpSettings Kcp { get; set; } = new KcpSettings();

    // ---------------- 校验器 ----------------
    /// <summary>校验线程数 (0 = CPU 核数 - 1，至少 1)；每个房间固定在一个线程上串行执行</summary>
    public int ValidatorThreads { get; set; } = 0;

    /// <summary>
    /// 是否以服务器校验结果覆盖客户端 (权威模式)。只有当 LiveClientTag 与编译时的镜像 vendor tag 相同才真正生效；
    /// 否则只记录不同步日志，结果取双方一致的 2006 (不一致或缺失时才用服务器结果)
    /// </summary>
    public bool Authoritative { get; set; } = true;

    /// <summary>线上客户端包对应的客户端 tag (由客户端侧告知)；为空表示与镜像相同 (开发环境)</summary>
    public string LiveClientTag { get; set; } = "";

    // ---------------- 数据与目录 ----------------
    /// <summary>逻辑数据包 (P2 导出的 logic_data.json，或开发用 DevRoster 包)</summary>
    public string LogicDataPath { get; set; } = "data/logic_data.json";

    /// <summary>回放目录：每局一个 .khrp；首次不同步时另存一份</summary>
    public string ReplayDir { get; set; } = "replays";

    /// <summary>账号、角色与结算数据目录</summary>
    public string DataDir { get; set; } = "data";

    /// <summary>/api/check_version 接受的客户端版本 (空 = 不检查)</summary>
    public string AppVersion { get; set; } = "1.0.0";

    /// <summary>周期性统计日志间隔 (秒，0 关闭)</summary>
    public int StatsLogIntervalSec { get; set; } = 30;

    /// <summary>日志文件 (空 = 只输出到控制台)</summary>
    public string LogFile { get; set; } = "";

    public sealed class KcpSettings
    {
        public int Mtu { get; set; } = BattleNetConfig.Mtu;
        public bool NoDelay { get; set; } = BattleNetConfig.NoDelay;
        public uint Interval { get; set; } = BattleNetConfig.Interval;
        public int FastResend { get; set; } = BattleNetConfig.FastResend;
        public bool CongestionWindow { get; set; } = BattleNetConfig.CongestionWindow;
        public int TimeoutMs { get; set; } = BattleNetConfig.TimeoutMs;
        public uint SendWindowSize { get; set; } = 256;
        public uint ReceiveWindowSize { get; set; } = 256;
        public int SocketBufferSize { get; set; } = 4 * 1024 * 1024;

        public KcpConfig ToKcpConfig()
        {
            return new KcpConfig(
                DualMode: false,
                RecvBufferSize: SocketBufferSize,
                SendBufferSize: SocketBufferSize,
                Mtu: Mtu,
                NoDelay: NoDelay,
                Interval: Interval,
                FastResend: FastResend,
                CongestionWindow: CongestionWindow,
                SendWindowSize: SendWindowSize,
                ReceiveWindowSize: ReceiveWindowSize,
                Timeout: TimeoutMs);
        }

        /// <summary>与客户端共享常量 (BattleNetConfig) 不一致的项：客户端用常量，两端必须一致</summary>
        public IEnumerable<string> DiffFromShared()
        {
            if (Mtu != BattleNetConfig.Mtu) yield return $"Mtu {Mtu} ≠ {BattleNetConfig.Mtu}";
            if (NoDelay != BattleNetConfig.NoDelay) yield return $"NoDelay {NoDelay} ≠ {BattleNetConfig.NoDelay}";
            if (Interval != BattleNetConfig.Interval) yield return $"Interval {Interval} ≠ {BattleNetConfig.Interval}";
            if (FastResend != BattleNetConfig.FastResend) yield return $"FastResend {FastResend} ≠ {BattleNetConfig.FastResend}";
            if (CongestionWindow != BattleNetConfig.CongestionWindow) yield return $"CongestionWindow {CongestionWindow} ≠ {BattleNetConfig.CongestionWindow}";
            if (TimeoutMs != BattleNetConfig.TimeoutMs) yield return $"TimeoutMs {TimeoutMs} ≠ {BattleNetConfig.TimeoutMs}";
        }
    }

    // ======================= 加载 =======================

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public int EffectiveValidatorThreads => ValidatorThreads > 0 ? ValidatorThreads : Math.Max(1, Environment.ProcessorCount - 1);

    /// <summary>编译时镜像的客户端 vendor tag</summary>
    public static string MirrorVendorTag =>
        typeof(ServerConfig).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "MirrorVendorTag")?.Value ?? "";

    /// <summary>权威模式是否真正生效 (配置开启且线上客户端 tag 与镜像相同)</summary>
    public bool AuthorityEffective => Authoritative && (string.IsNullOrEmpty(LiveClientTag) || LiveClientTag == MirrorVendorTag);

    /// <summary>
    /// 读取配置：--config 指定的文件 (默认工作目录下 server.json，不存在则用默认值)，再应用其余 --Key value 覆盖。
    /// 返回未识别的参数 (供子命令使用)
    /// </summary>
    public static ServerConfig Load(string[] args, out List<string> rest)
    {
        rest = new List<string>();
        string path = "server.json";
        var overrides = new List<(string key, string value)>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--config" && i + 1 < args.Length) { path = args[++i]; continue; }
            if (a.StartsWith("--") && i + 1 < args.Length && FindProperty(typeof(ServerConfig), a.Substring(2), out _, out _))
            {
                overrides.Add((a.Substring(2), args[++i]));
                continue;
            }
            rest.Add(a);
        }

        ServerConfig config = File.Exists(path)
            ? JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), JsonOptions) ?? new ServerConfig()
            : new ServerConfig();
        foreach (var (key, value) in overrides) config.Set(key, value);
        return config;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    private void Set(string key, string value)
    {
        object target = this;
        string[] parts = key.Split('.');
        for (int i = 0; i < parts.Length; i++)
        {
            PropertyInfo prop = target.GetType().GetProperty(parts[i], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)
                ?? throw new ArgumentException($"未知配置项 {key}");
            if (i < parts.Length - 1) { target = prop.GetValue(target); continue; }
            Type t = prop.PropertyType;
            object v = t == typeof(string) ? value
                : t == typeof(bool) ? bool.Parse(value)
                : t == typeof(int) ? int.Parse(value)
                : t == typeof(uint) ? uint.Parse(value)
                : throw new ArgumentException($"配置项 {key} 的类型 {t.Name} 不支持命令行覆盖");
            prop.SetValue(target, v);
        }
    }

    private static bool FindProperty(Type type, string key, out PropertyInfo prop, out Type owner)
    {
        prop = null;
        owner = type;
        foreach (string part in key.Split('.'))
        {
            prop = owner.GetProperty(part, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop == null) return false;
            owner = prop.PropertyType;
        }
        return prop != null && prop.CanWrite;
    }
}
