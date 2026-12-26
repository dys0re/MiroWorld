using System.Text.Json;
using System.Text.Json.Serialization;

namespace MiroWorld.Core;

public sealed record McpBridgeRequest([property: JsonRequired] int Version, [property: JsonRequired] string Id,
    [property: JsonRequired] string Operation, JsonElement? Arguments = null);

public sealed record McpBridgeResponse([property: JsonRequired] int Version, [property: JsonRequired] string Id,
    [property: JsonRequired] bool Ok, string? ErrorCode = null, string? ErrorMessage = null, bool Retryable = false,
    JsonElement? Data = null, string? ImagePngBase64 = null, string? ImageMimeType = null);

public static class McpBridgeProtocol
{
    public const int Version = 1;
    public const int MaxResponseBytes = 16 * 1024 * 1024;
    public static string PipeNameForSession(int sessionId) => $"MiroWorld-Host-Mcp-v1-S{sessionId}";
}
