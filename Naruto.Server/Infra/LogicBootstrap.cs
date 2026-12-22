using KiHan.Logic.Data;
using KiHan.Network.Battle;

namespace Naruto.Server.Infra;

/// <summary>
/// 逻辑层启动：加载逻辑数据包 → 安装注册表 → 预加载全部角色模板 (之后只读、永不清理) → 接上逻辑层与 kcp2k 的日志
/// </summary>
public static class LogicBootstrap
{
    public static LogicDataSet Load(string path)
    {
        UnityEngine.Debug.Sink = (level, msg) =>
        {
            if (level == "error") Log.Error("logic", msg);
            else if (level == "warning") Log.Warn("logic", msg);
            else Log.Debug("logic", msg);
        };
        kcp2k.Log.Info = msg => Log.Debug("kcp2k", msg);
        kcp2k.Log.Warning = msg => Log.Warn("kcp2k", msg);
        kcp2k.Log.Error = msg => Log.Error("kcp2k", msg);

        if (!File.Exists(path)) throw new FileNotFoundException($"逻辑数据包不存在: {Path.GetFullPath(path)} (开发环境可用无头客户端 export-dev-pack 生成)");
        LogicDataSet set = LogicDataSet.LoadFile(path);
        set.Install();
        int templates = set.PreloadTemplates();
        Log.Info("logic", $"逻辑数据包 {Path.GetFullPath(path)}: 来源 {set.Pack.source}，logic_version {BattleIdentity.LogicVersion}，data_hash {set.DataHash}，" +
                          $"角色 {set.CharacterIds.Count} 个 ({string.Join(",", set.CharacterIds)})，预加载模板 {templates} 个");
        foreach (string p in set.Problems) Log.Error("logic", $"数据包问题: {p}");
        if (templates != set.CharacterIds.Count) set.Problems.Add($"预加载模板 {templates} 个，少于已启用角色 {set.CharacterIds.Count} 个");
        return set;
    }
}
