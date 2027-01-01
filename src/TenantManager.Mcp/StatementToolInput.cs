using System.Text.Json;
using TenantManager.Core.Services.BankImport;

namespace TenantManager.Mcp;

/// <summary>File and column mapping of a bank statement, as received by the preview and the proposal tools.</summary>
internal sealed record StatementToolInput(string FileName, byte[] Content, BankColumnMapping? MappingOverride)
{
    /// <summary>Returns either the input or the JSON error for the client.</summary>
    public static (StatementToolInput? Input, string? Error) Load(
        string? filePath,
        string? fileContentBase64,
        string? fileName,
        string? mappingOverrideJson)
    {
        bool hasPath = !string.IsNullOrWhiteSpace(filePath);
        bool hasBase64 = !string.IsNullOrWhiteSpace(fileContentBase64);

        if (hasPath == hasBase64)
        {
            return (null, McpToolJson.Error(
                "invalid_file_input",
                "Provide exactly one of 'filePath' OR 'fileContentBase64' (with 'fileName')."));
        }

        var loadResult = hasPath
            ? BankImportFileAccessGuard.LoadFromLocalPath(filePath!)
            : BankImportFileAccessGuard.LoadFromBase64(fileName ?? string.Empty, fileContentBase64!);

        if (!loadResult.Ok || loadResult.ContentBytes == null)
        {
            return (null, McpToolJson.Error(
                loadResult.ErrorCode ?? "file_load_failed",
                loadResult.ErrorMessage ?? "Could not load bank statement file."));
        }

        BankColumnMapping? mappingOverride = null;
        if (!string.IsNullOrWhiteSpace(mappingOverrideJson))
        {
            try
            {
                mappingOverride = JsonSerializer.Deserialize<BankColumnMapping>(mappingOverrideJson, McpToolJson.Options);
            }
            catch (JsonException)
            {
                return (null, McpToolJson.Error(
                    "invalid_mapping_override",
                    "mappingOverrideJson is not valid. Send a JSON object like the appliedMapping returned by the preview."));
            }
        }

        return (new StatementToolInput(loadResult.FileName, loadResult.ContentBytes, mappingOverride), null);
    }
}
