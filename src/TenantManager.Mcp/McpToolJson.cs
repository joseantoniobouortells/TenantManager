using System.Text.Json;
using System.Text.Json.Serialization;

namespace TenantManager.Mcp;

/// <summary>JSON format shared by all the tools.</summary>
internal static class McpToolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Error(string errorCode, string message) =>
        JsonSerializer.Serialize(new { ok = false, errorCode, message }, Options);
}
