using System.Text.Encodings.Web;
using System.Text.Json;
using ModelContextProtocol;

namespace LitSSHmcp.McpServer.Services;

/// <summary>
/// MCP 工具入参/出参的序列化选项。SDK 默认选项（<see cref="McpJsonUtilities.DefaultOptions"/>）
/// 不带宽松编码器，中文/特殊字符会被转义成 ……（模型与人类都难读、浪费 token）；
/// 这里基于 SDK 默认选项拷贝一份、仅替换 Encoder，保留其源生成解析链 / AllowReadingFromString /
/// WhenWritingNull 等行为，作为参数传给每个 WithTools&lt;T&gt;(serializerOptions)。
/// </summary>
internal static class McpJsonOptions
{
    internal static readonly JsonSerializerOptions Relaxed = new(McpJsonUtilities.DefaultOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
