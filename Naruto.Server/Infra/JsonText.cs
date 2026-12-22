using System.Text.Encodings.Web;
using System.Text.Json;

namespace Naruto.Server.Infra;

/// <summary>
/// 服务端输出 JSON (API 返回、data_json、账号与结算日志) 的序列化选项：中文与 + 等字符原样输出，便于人工查看。
/// 这些 JSON 都不嵌入 HTML，不需要默认编码器的 HTML 安全转义
/// </summary>
public static class JsonText
{
    public static readonly JsonSerializerOptions Compact = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public static readonly JsonSerializerOptions Indented = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };
}
