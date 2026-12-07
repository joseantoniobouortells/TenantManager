# TenantManager MCP Server (Read-Only Pilot)

`TenantManager.Mcp` is an independent, locally executable **Model Context Protocol (MCP)** server over **`stdio`** transport that exposes deterministic, read-only rental charge explanations directly from `TenantManager.Core` (zero Avalonia/UI dependencies, zero LLM dependency, zero HTTP server).

## 1. Dependencies & Transport
- **Runtime:** .NET 10 (`net10.0`)
- **MCP SDK:** `ModelContextProtocol` (`2.4.1`) + `Microsoft.Extensions.Hosting` (`10.0.0`)
- **Transport:** Standard I/O (`stdio`). `stdout` is strictly reserved for MCP JSON-RPC frames; all logs and diagnostics are written to `stderr`.

## 2. Security, Privacy & Read-Only Guarantees
- **Strict Read-Only SQLite:** Opens an existing SQLite database explicitly with `Mode=ReadOnly` and executes `PRAGMA query_only = ON;` on every connection. It **never** creates, migrates, repairs, or writes to the database.
- **No Mutating Tools:** Exposes only `list_properties`, `list_tenants`, and `explain_charge` (no write tools, no arbitrary SQL, no shell access).
- **Privacy Notice (External/Cloud Models):** MCP is a local tool-integration protocol and **does not** by itself guarantee that data stays on your machine. If your MCP client sends tool responses to a cloud/external model (for example, OpenAI/ChatGPT, Anthropic/Claude, or Google/Gemini), the tenant names and financial figures returned by the tool will be transmitted to that external provider. Only a fully local client + local model (e.g., LM Studio running locally with network disabled) keeps tool outputs local.
- **Client & Model Compatibility:** Not all MCP clients support `stdio` transport or tool calling equally, and local models vary widely in tool-calling reliability. Verify compatibility separately for each client/model before relying on it in production.

## 3. Running Locally

Build the server:
```bash
dotnet build src/TenantManager.Mcp/TenantManager.Mcp.csproj
```

Start the server pointing to an existing SQLite database (via `--db` or `TENANTMANAGER_DB_PATH`):
```bash
dotnet run --project src/TenantManager.Mcp/TenantManager.Mcp.csproj -- --db /path/to/tenantmanager.db
```
Or using the compiled binary:
```bash
./src/TenantManager.Mcp/bin/Debug/net10.0/TenantManager.Mcp --db /path/to/tenantmanager.db
```
Or via environment variable:
```bash
TENANTMANAGER_DB_PATH=/path/to/tenantmanager.db ./src/TenantManager.Mcp/bin/Debug/net10.0/TenantManager.Mcp
```

## 4. Exposed Tools

| Tool | Parameters | Description |
|---|---|---|
| `list_properties` | *(none)* | Lists `{ id, name }` for properties in the database (minimal identifiers only). |
| `list_tenants` | `propertyId` (int > 0) | Lists `{ id, propertyId, fullName }` for tenants belonging to `propertyId`. |
| `explain_charge` | `propertyId` (int > 0), `tenantId` (int > 0), `year` (2000–2100), `month` (1–12), `includeCurrentRecalculation` (bool, default `false`), `language` (`"es"` or `"en"`, default `"es"`) | Returns deterministic structured JSON and a formatted explanation from `ChargeExplanationService` and `ChargeExplanationFormatter`. |

### Fictitious Example Call (`explain_charge`)
Request arguments:
```json
{
  "propertyId": 1,
  "tenantId": 2,
  "year": 2026,
  "month": 12,
  "includeCurrentRecalculation": false,
  "language": "es"
}
```
Response (abbreviated fictitious example):
```json
{
  "ok": true,
  "mode": "pending_proposal",
  "propertyId": 1,
  "tenantId": 2,
  "tenantName": "Demo Tenant A",
  "year": 2026,
  "month": 12,
  "hasPersistedPayment": false,
  "hasActiveContract": true,
  "priorBalanceBeforePeriod": 0.00,
  "isRecalculationIncluded": true,
  "recalculated": {
    "expectedRentAmount": 310.00,
    "expectedExpenseAmount": 55.76,
    "subtotal": 365.76,
    "suggestedPaidAmount": 365.76
  }
}
```

## 5. Sample MCP Client Configuration (Reference Only)
> Do **not** commit personal paths or real database paths to Git. Replace placeholders locally in your own client configuration if your client supports `stdio` MCP servers.

```json
{
  "mcpServers": {
    "tenantmanager-readonly": {
      "command": "/ABSOLUTE/PATH/TO/TenantManager.Mcp",
      "args": ["--db", "/ABSOLUTE/PATH/TO/tenantmanager.db"]
    }
  }
}
```

## 6. Reproducing End-to-End Verification
Run the automated unit and real `stdio` end-to-end MCP client-server tests (using temporary fictitious SQLite databases):
```bash
dotnet test tests/TenantManager.Tests/TenantManager.Tests.csproj --filter "FullyQualifiedName~McpServerTests"
```
