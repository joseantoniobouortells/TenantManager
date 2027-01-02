namespace TenantManager.App.Data;

public class AppSettings
{
    public string Theme { get; set; } = "Default";
    public string Language { get; set; } = "en";
    
    // AI Settings
    public bool IsAiEnabled { get; set; } = false;
    public string AiEndpoint { get; set; } = "http://localhost:1234/v1/chat/completions";
    public string AiModelName { get; set; } = "qwen3.5-4b";

    // Local MCP Server
    public bool IsMcpEnabled { get; set; } = true;
    public int McpPort { get; set; } = 5189;

    // Registering through MCP: a permission for expenses and another for payments, and minutes until a proposal
    // of either expires (1-60). The name of the expiry is kept to read the settings already saved.
    public bool IsMcpExpenseWriteEnabled { get; set; } = false;
    public bool IsMcpPaymentWriteEnabled { get; set; } = false;
    public int McpExpenseExpiryMinutes { get; set; } = 15;
}
