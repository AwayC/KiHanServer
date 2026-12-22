using KiHan.Logic.Data;
using KiHan.Network.Battle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Naruto.Server.Account;
using Naruto.Server.Battle;
using Naruto.Server.Bench;
using Naruto.Server.Config;
using Naruto.Server.Gateway;
using Naruto.Server.Infra;
using Naruto.Server.Lobby;
using Naruto.Server.Validation;

namespace Naruto.Server;

public static class Program
{
    private const string Usage = @"Naruto.Server — KiHan 服务端 (HTTP 登录 + WS 网关 + 大厅 + kcp2k 战斗服 + 服务器权威校验)

用法:
  Naruto.Server [serve] [--config server.json] [--Key value ...]   启动服务 (默认)
  Naruto.Server bench [--rooms 100] [--games 8] [--threads N] [--save-replays dir] [--config ...]
                                                                  校验器性能 + 单房间 vs 多房间并发哈希一致性
  Naruto.Server print-config [--config ...]                       打印生效的配置

配置项见 README (命令行 --Key value 覆盖 server.json，嵌套如 --Kcp.TimeoutMs 8000)";

    public static int Main(string[] args)
    {
        ServerConfig config;
        List<string> rest;
        try
        {
            config = ServerConfig.Load(args, out rest);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"配置错误: {e.Message}");
            return 2;
        }
        string command = rest.Count > 0 && !rest[0].StartsWith("-") ? rest[0] : "serve";
        if (rest.Count > 0 && rest[0] == command) rest.RemoveAt(0);

        switch (command)
        {
            case "serve":
                return Serve(config);
            case "bench":
                Log.Start(config.LogFile);
                try { return BenchCommand.Run(config, rest); }
                finally { Log.Flush(); }
            case "print-config":
                Console.WriteLine(config.ToJson());
                return 0;
            case "help":
            case "--help":
            case "-h":
                Console.WriteLine(Usage);
                return 0;
            default:
                Console.Error.WriteLine($"未知命令 {command}\n\n{Usage}");
                return 2;
        }
    }

    private static int Serve(ServerConfig config)
    {
        Log.Start(config.LogFile);
        LogicDataSet data;
        try
        {
            data = LogicBootstrap.Load(config.LogicDataPath);
        }
        catch (Exception e)
        {
            Log.Error("main", $"加载逻辑数据失败: {e.Message}");
            Log.Flush();
            return 1;
        }
        if (data.Problems.Count > 0 && config.Authoritative)
        {
            Log.Error("main", "逻辑数据包存在问题，校验器结果不可信：关闭权威模式 (只记录不同步日志)");
            config.Authoritative = false;
        }
        foreach (string diff in config.Kcp.DiffFromShared()) Log.Warn("main", $"kcp2k 参数与客户端共享常量不一致: {diff}");

        string mirrorTag = ServerConfig.MirrorVendorTag;
        Log.Info("main", $"镜像 vendor tag {mirrorTag}，线上客户端 tag {(string.IsNullOrEmpty(config.LiveClientTag) ? "(同镜像)" : config.LiveClientTag)}，" +
                         $"权威模式 {(config.AuthorityEffective ? "开启" : "关闭 (只记录不同步)")}");

        var accounts = new AccountStore(config.DataDir);
        var lobby = new LobbyService(accounts, config.DataDir);
        var battle = new BattleServer(config, data.DataHash, lobby.ReportGameResult);
        lobby.CreateRoom = battle.CreateRoom;
        lobby.OnPlayerGatewayDisconnected = battle.OnGatewayDisconnected;
        lobby.GameUdpAddr = config.PublicBattleAddr;
        var gateway = new GatewayService(accounts, lobby, config.BattlePort);
        var http = new HttpApi(accounts, config.AppVersion);
        http.Stats = () => StatsOf(config, data, battle, lobby, gateway, accounts);

        battle.Start();

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = Array.Empty<string>() });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(config.HttpPort);
            if (config.GatewayPort != config.HttpPort) k.ListenAnyIP(config.GatewayPort);
        });
        WebApplication app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.Run(ctx =>
        {
            bool gatewayPort = ctx.Connection.LocalPort == config.GatewayPort;
            if (ctx.Request.Path == "/ws" && gatewayPort) return gateway.HandleAsync(ctx);
            if (gatewayPort && config.GatewayPort != config.HttpPort)
            {
                ctx.Response.StatusCode = 404;
                return Task.CompletedTask;
            }
            return http.HandleAsync(ctx);
        });

        // Ctrl+C / SIGTERM 由宿主 (ConsoleLifetime) 接管并触发 ApplicationStopping
        var stop = new ManualResetEventSlim();
        app.Lifetime.ApplicationStopping.Register(stop.Set);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.Set();

        try
        {
            app.StartAsync().GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Log.Error("main", $"HTTP / 网关启动失败: {e.Message}");
            battle.Dispose();
            Log.Flush();
            return 1;
        }
        Log.Info("main", $"HTTP :{config.HttpPort}，网关 ws://*:{config.GatewayPort}/ws，战斗 UDP :{config.BattlePort}" +
                         (string.IsNullOrEmpty(config.PublicBattleAddr) ? "" : $" (公布地址 {config.PublicBattleAddr})") + "，Ctrl+C 退出");

        stop.Wait();
        Log.Info("main", "正在退出");
        try { app.StopAsync().Wait(3000); } catch { }
        battle.Dispose();
        accounts.Dispose();
        Log.Flush();
        return 0;
    }

    private static object StatsOf(ServerConfig config, LogicDataSet data, BattleServer battle, LobbyService lobby, GatewayService gateway, AccountStore accounts)
    {
        LatencyHistogram.Snapshot lat = battle.Validator.FrameLatency();
        return new
        {
            logic_version = BattleIdentity.LogicVersion,
            data_hash = data.DataHash,
            mirror_tag = ServerConfig.MirrorVendorTag,
            authority = config.AuthorityEffective,
            accounts = accounts.Count,
            gateway_online = gateway.OnlineCount,
            lobby_online = lobby.OnlineCount,
            match_queue = lobby.QueueCount,
            rooms_created = battle.RoomsCreated,
            rooms_active = battle.RoomCount,
            battle_conns = battle.ConnCount,
            frames_confirmed = battle.FramesConfirmed,
            frames_validated = battle.Validator.FramesTotal,
            validator_threads = battle.Validator.ThreadCount,
            validator_rooms = battle.Validator.ActiveRooms,
            validator_queue = battle.Validator.QueueLength(),
            validate_us_p50 = lat.PercentileMicros(500),
            validate_us_p99 = lat.PercentileMicros(990),
            validate_us_max = lat.MaxMicros,
            illegal_packets = battle.IllegalPackets,
            results_reported = lobby.ResultsReported,
        };
    }
}
