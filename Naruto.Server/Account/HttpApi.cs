using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Naruto.Server.Battle;
using Naruto.Server.Infra;

namespace Naruto.Server.Account;

/// <summary>
/// HTTP 登录服 (POST JSON，响应 {code, msg, data})：/api/register、/api/login、/api/update_email、/api/update_password、/api/check_version。
/// 管理接口 (只允许本机访问)：GET /api/admin/stats、GET /api/admin/room?id=
/// </summary>
public sealed class HttpApi
{
    private readonly AccountStore _accounts;
    private readonly string _appVersion;

    /// <summary>运行统计 (管理接口)</summary>
    public Func<object> Stats { get; set; } = () => new { };

    public HttpApi(AccountStore accounts, string appVersion)
    {
        _accounts = accounts;
        _appVersion = appVersion ?? "";
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        string path = ctx.Request.Path.Value ?? "";
        try
        {
            if (path.StartsWith("/api/admin/"))
            {
                await HandleAdminAsync(ctx, path);
                return;
            }
            if (!HttpMethods.IsPost(ctx.Request.Method))
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            JsonObject body = await ReadBodyAsync(ctx);
            if (body == null)
            {
                await WriteAsync(ctx, new { code = HttpErr.BadReq, msg = "bad json" });
                return;
            }
            switch (path)
            {
                case "/api/register":
                {
                    string username = Str(body, "username");
                    string password = Str(body, "password");
                    int code = _accounts.Register(username, password, Str(body, "email"));
                    Log.Info("http", $"注册 {username}: {code}");
                    if (code == HttpErr.Ok && _accounts.Login(username, password, out string token) == HttpErr.Ok)
                        await WriteAsync(ctx, new { code, msg = "ok", data = new { token } });
                    else
                        await WriteAsync(ctx, new { code, msg = Msg(code) });
                    break;
                }
                case "/api/login":
                {
                    int code = _accounts.Login(Str(body, "username"), Str(body, "password"), out string token);
                    Log.Info("http", $"登录 {Str(body, "username")}: {code}");
                    if (code == HttpErr.Ok) await WriteAsync(ctx, new { code, msg = "ok", data = new { token } });
                    else await WriteAsync(ctx, new { code, msg = Msg(code) });
                    break;
                }
                case "/api/update_email":
                {
                    int code = _accounts.UpdateEmail(Str(body, "token"), Str(body, "email"));
                    await WriteAsync(ctx, new { code, msg = Msg(code) });
                    break;
                }
                case "/api/update_password":
                {
                    int code = _accounts.UpdatePassword(Str(body, "token"), Str(body, "password"));
                    await WriteAsync(ctx, new { code, msg = Msg(code) });
                    break;
                }
                case "/api/check_version":
                {
                    string v = Str(body, "version");
                    int code = string.IsNullOrEmpty(_appVersion) || v == _appVersion ? HttpErr.Ok : HttpErr.InvalidVersion;
                    await WriteAsync(ctx, new { code, msg = Msg(code), version = _appVersion });
                    break;
                }
                default:
                    ctx.Response.StatusCode = 404;
                    break;
            }
        }
        catch (Exception e)
        {
            Log.Error("http", $"{path} 异常: {e}");
            if (!ctx.Response.HasStarted) await WriteAsync(ctx, new { code = HttpErr.Internal, msg = "internal error" });
        }
    }

    private async Task HandleAdminAsync(HttpContext ctx, string path)
    {
        IPAddress remote = ctx.Connection.RemoteIpAddress;
        if (remote == null || !IPAddress.IsLoopback(remote))
        {
            ctx.Response.StatusCode = 403;
            return;
        }
        switch (path)
        {
            case "/api/admin/stats":
                await WriteAsync(ctx, Stats());
                break;
            case "/api/admin/room":
                if (!int.TryParse(ctx.Request.Query["id"], out int id))
                {
                    ctx.Response.StatusCode = 400;
                    return;
                }
                RoomSummary s = RoomSummaries.Get(id);
                if (s == null)
                {
                    ctx.Response.StatusCode = 404;
                    return;
                }
                await WriteAsync(ctx, s);
                break;
            default:
                ctx.Response.StatusCode = 404;
                break;
        }
    }

    private static async Task<JsonObject> ReadBodyAsync(HttpContext ctx)
    {
        try
        {
            return await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Str(JsonObject o, string key)
    {
        JsonNode n = o[key];
        return n is JsonValue v && v.TryGetValue(out string s) ? s : null;
    }

    private static string Msg(int code) => code switch
    {
        HttpErr.Ok => "ok",
        HttpErr.BadReq => "bad request",
        HttpErr.BadPassword => "bad password",
        HttpErr.BadToken => "bad token",
        HttpErr.Exists => "already exists",
        HttpErr.NotExists => "not exists",
        HttpErr.InvalidVersion => "invalid version",
        _ => "error",
    };

    private static Task WriteAsync(HttpContext ctx, object value)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsync(JsonSerializer.Serialize(value, JsonText.Compact));
    }
}
