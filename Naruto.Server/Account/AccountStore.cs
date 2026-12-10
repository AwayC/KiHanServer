using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Naruto.Server.Infra;

namespace Naruto.Server.Account;

/// <summary>HTTP 登录服错误码 (与客户端 HttpErrCode 一致)</summary>
public static class HttpErr
{
    public const int Ok = 0;
    public const int BadReq = -1000;
    public const int Internal = -1001;
    public const int BadPassword = -1100;
    public const int BadToken = -1101;
    public const int DbError = -1200;
    public const int Exists = -1201;
    public const int NotExists = -1202;
    public const int InvalidVersion = -1300;
}

/// <summary>大厅错误码 (lobby-api.md)</summary>
public static class LobbyErr
{
    public const int Ok = 0;
    public const int BadReq = -2000;
    public const int Internal = -2001;
    public const int DbError = -2200;
    public const int PlayerExists = -2201;
    public const int PlayerNotExists = -2202;
    public const int MatchFailed = -2300;
}

public sealed class AccountRecord
{
    public uint Uid { get; set; }
    public string Username { get; set; } = "";
    public string Salt { get; set; } = "";

    /// <summary>SHA256(salt + 客户端上报的 MD5 十六进制)</summary>
    public string PasswordHash { get; set; } = "";
    public string Email { get; set; } = "";

    /// <summary>角色昵称 (空 = 尚未建角，1001 返回 1004)</summary>
    public string Nickname { get; set; } = "";

    /// <summary>玩家数据 (战绩统计 JSON，1001 / 1008 下发)</summary>
    public string DataJson { get; set; } = "{}";
    public long CreatedAtUnix { get; set; }
}

/// <summary>
/// 账号与角色存储：JSON 文件 (data/accounts.json)，内存为准，修改后防抖落盘 (临时文件 + 替换)。线程安全 (单锁)。
/// token 只在内存 (重启后需重新登录)，每个账号同时只有一个有效 token
/// </summary>
public sealed class AccountStore : IDisposable
{
    private sealed class FileModel
    {
        public uint NextUid { get; set; } = 10001;
        public List<AccountRecord> Accounts { get; set; } = new List<AccountRecord>();
    }

    private readonly object _lock = new object();
    private readonly string _path;
    private readonly FileModel _model;
    private readonly Dictionary<string, AccountRecord> _byName = new Dictionary<string, AccountRecord>(StringComparer.Ordinal);
    private readonly Dictionary<uint, AccountRecord> _byUid = new Dictionary<uint, AccountRecord>();
    private readonly Dictionary<string, AccountRecord> _byNickname = new Dictionary<string, AccountRecord>(StringComparer.Ordinal);
    private readonly Dictionary<string, uint> _tokens = new Dictionary<string, uint>(StringComparer.Ordinal);
    private readonly Dictionary<uint, string> _tokenOf = new Dictionary<uint, string>();
    private readonly Timer _flushTimer;
    private bool _dirty;

    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

    public int Count { get { lock (_lock) return _model.Accounts.Count; } }

    public AccountStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _path = Path.Combine(dataDir, "accounts.json");
        _model = File.Exists(_path) ? JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_path)) ?? new FileModel() : new FileModel();
        foreach (AccountRecord a in _model.Accounts)
        {
            _byName[a.Username] = a;
            _byUid[a.Uid] = a;
            if (!string.IsNullOrEmpty(a.Nickname)) _byNickname[a.Nickname] = a;
        }
        _flushTimer = new Timer(_ => Flush(), null, 1000, 1000);
        Log.Info("account", $"账号 {_model.Accounts.Count} 个 ({_path})");
    }

    public int Register(string username, string passwordMd5, string email)
    {
        if (!ValidUsername(username) || !ValidMd5(passwordMd5)) return HttpErr.BadReq;
        lock (_lock)
        {
            if (_byName.ContainsKey(username)) return HttpErr.Exists;
            string salt = RandomHex(16);
            var a = new AccountRecord
            {
                Uid = _model.NextUid++,
                Username = username,
                Salt = salt,
                PasswordHash = HashPassword(salt, passwordMd5),
                Email = email ?? "",
                CreatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            _model.Accounts.Add(a);
            _byName[username] = a;
            _byUid[a.Uid] = a;
            _dirty = true;
            return HttpErr.Ok;
        }
    }

    public int Login(string username, string passwordMd5, out string token)
    {
        token = null;
        if (string.IsNullOrEmpty(username) || !ValidMd5(passwordMd5)) return HttpErr.BadReq;
        lock (_lock)
        {
            if (!_byName.TryGetValue(username, out AccountRecord a)) return HttpErr.NotExists;
            if (!FixedEquals(a.PasswordHash, HashPassword(a.Salt, passwordMd5))) return HttpErr.BadPassword;
            if (_tokenOf.TryGetValue(a.Uid, out string old)) _tokens.Remove(old);
            token = RandomHex(32);
            _tokens[token] = a.Uid;
            _tokenOf[a.Uid] = token;
            return HttpErr.Ok;
        }
    }

    public bool TryGetUidByToken(string token, out uint uid)
    {
        uid = 0;
        if (string.IsNullOrEmpty(token)) return false;
        lock (_lock) return _tokens.TryGetValue(token, out uid);
    }

    public int UpdateEmail(string token, string email)
    {
        lock (_lock)
        {
            if (!_tokens.TryGetValue(token ?? "", out uint uid)) return HttpErr.BadToken;
            _byUid[uid].Email = email ?? "";
            _dirty = true;
            return HttpErr.Ok;
        }
    }

    public int UpdatePassword(string token, string passwordMd5)
    {
        if (!ValidMd5(passwordMd5)) return HttpErr.BadReq;
        lock (_lock)
        {
            if (!_tokens.TryGetValue(token ?? "", out uint uid)) return HttpErr.BadToken;
            AccountRecord a = _byUid[uid];
            a.Salt = RandomHex(16);
            a.PasswordHash = HashPassword(a.Salt, passwordMd5);
            _dirty = true;
            return HttpErr.Ok;
        }
    }

    /// <summary>玩家信息快照 (未建角时 nickname 为空)</summary>
    public bool TryGetPlayer(uint uid, out uint outUid, out string nickname, out string dataJson)
    {
        lock (_lock)
        {
            if (!_byUid.TryGetValue(uid, out AccountRecord a))
            {
                outUid = 0;
                nickname = dataJson = null;
                return false;
            }
            outUid = a.Uid;
            nickname = a.Nickname;
            dataJson = a.DataJson;
            return true;
        }
    }

    public int CreateRole(uint uid, string nickname)
    {
        nickname = nickname?.Trim() ?? "";
        if (nickname.Length < 1 || nickname.Length > 16) return LobbyErr.BadReq;
        lock (_lock)
        {
            if (!_byUid.TryGetValue(uid, out AccountRecord a)) return LobbyErr.PlayerNotExists;
            if (!string.IsNullOrEmpty(a.Nickname)) return LobbyErr.PlayerExists;
            if (_byNickname.ContainsKey(nickname)) return LobbyErr.PlayerExists;
            a.Nickname = nickname;
            _byNickname[nickname] = a;
            _dirty = true;
            return LobbyErr.Ok;
        }
    }

    /// <summary>结算：更新玩家战绩统计 (data_json)</summary>
    public void ApplyResult(uint uid, string outcome, int roomId, int reason)
    {
        lock (_lock)
        {
            if (!_byUid.TryGetValue(uid, out AccountRecord a)) return;
            JsonObject data;
            try { data = JsonNode.Parse(string.IsNullOrEmpty(a.DataJson) ? "{}" : a.DataJson) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { data = new JsonObject(); }
            data["games"] = (data["games"]?.GetValue<int>() ?? 0) + 1;
            string key = outcome == "win" ? "wins" : outcome == "loss" ? "losses" : "draws";
            data[key] = (data[key]?.GetValue<int>() ?? 0) + 1;
            data["last_room"] = roomId;
            data["last_result"] = outcome;
            data["last_reason"] = reason;
            a.DataJson = data.ToJsonString();
            _dirty = true;
        }
    }

    public void Flush()
    {
        string json;
        lock (_lock)
        {
            if (!_dirty) return;
            _dirty = false;
            json = JsonSerializer.Serialize(_model, JsonOptions);
        }
        try
        {
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Error("account", $"保存账号失败: {e.Message}");
            lock (_lock) _dirty = true;
        }
    }

    public void Dispose()
    {
        _flushTimer.Dispose();
        Flush();
    }

    // ======================= 工具 =======================

    private static bool ValidUsername(string s) => !string.IsNullOrEmpty(s) && s.Length <= 32 && s.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.');

    private static bool ValidMd5(string s) => s != null && s.Length == 32 && s.All(Uri.IsHexDigit);

    private static string HashPassword(string salt, string md5) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(salt + ":" + md5.ToLowerInvariant()))).ToLowerInvariant();

    private static string RandomHex(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));
}
