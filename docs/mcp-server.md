# TenantManager MCP Server (Read-Only)

`TenantManager.Mcp` provides a **strictly read-only Model Context Protocol (MCP)** server that exposes deterministic rental charge explanations directly from `TenantManager.Core` (zero Avalonia/UI dependency in Core/Mcp, zero LLM dependency).

It supports **two local transports** sharing the exact same read-only SQLite layer and tool set:
1. **Integrated Local Streamable HTTP (`http://127.0.0.1:<port>/mcp`):** Starts automatically when you open `TenantManager.App` (configurable in **Settings**, default port `5189`) and shuts down cleanly on exit. Can also be run standalone via `TenantManager.Mcp --db <path> --http --port 5189`.
2. **Standalone `stdio` (`TenantManager.Mcp --db <path>`):** Standard input/output JSON-RPC transport for clients that spawn local MCP executables directly.

## 1. Dependencies
- **Runtime:** .NET 10 (`net10.0`)
- **MCP SDK:** `ModelContextProtocol` (`2.4.1`), `ModelContextProtocol.AspNetCore` (`2.4.1`), `Microsoft.Extensions.Hosting` (`10.0.0`)

## 2. Security, Privacy & Read-Only Guarantees
- **Strict Read-Only SQLite (`ReadOnlyDatabaseFactory`):** Opens an existing SQLite database explicitly with `Mode=ReadOnly` and executes `PRAGMA query_only = ON;` on every connection, with EF Core `QueryTrackingBehavior.NoTracking`. It **never** creates, migrates, repairs, or writes to the database.
- **Loopback-Only Binding:** Streamable HTTP binds strictly to `127.0.0.1` (never `0.0.0.0`, never external interfaces).
- **Per-Session Bearer Token:** Every HTTP server start generates a cryptographically random 32-byte base64url token in memory (shown read-only in **Settings**; never saved to Git or `settings.json`). Requests without `Authorization: Bearer <token>` receive `401 Unauthorized`.
- **Host & Origin Protection:** Requests with a browser `Origin` header or untrusted `Host` header receive `403 Forbidden` (protecting against local browser CSRF and DNS rebinding).
- **No Mutating Tools:** Exposes only `list_properties`, `list_tenants`, and `explain_charge` (no write tools, no arbitrary SQL, no shell access).
- **Privacy Notice (External/Cloud Models):** MCP does **not** by itself keep data local. If your MCP client forwards tool outputs to an external/cloud model (such as ChatGPT / OpenAI, Claude, or Gemini), tenant names and financial amounts returned by the tools will leave your machine. Only a fully local client + local model keeps tool outputs on-device.
- **Client & Model Compatibility:** Verify transport and tool-calling compatibility separately for each client/model; `127.0.0.1` is only reachable by clients running on the **same machine** (cloud-hosted remote connectors cannot reach `127.0.0.1`).

## 3. Running Locally

### Option A — Automatic with `TenantManager.App` (Installed or Dev)
1. Launch `TenantManager.App` normally (or against a fictitious DB without touching your real DB by setting `TENANTMANAGER_DB_PATH`):
   ```bash
   TENANTMANAGER_DB_PATH=/tmp/fictitious.db dotnet run --project src/TenantManager.App/TenantManager.App.csproj
   ```
2. Open **Settings → Local MCP Server (Read-Only)** to view:
   - Status (`Running`, `Port in use`, `Stopped`, or error)
   - Endpoint (`http://127.0.0.1:5189/mcp`)
   - Current session Bearer token (copyable, rotated on each restart)

### Option B — Standalone Streamable HTTP (`--http`)
```bash
dotnet run --project src/TenantManager.Mcp/TenantManager.Mcp.csproj -- --db /path/to/fictitious.db --http --port 5189
```
*(Optional: pass `--token <secret>` or set `TENANTMANAGER_MCP_TOKEN` for a deterministic test token; otherwise a random token is generated and printed to `stderr`.)*

### Option C — Standalone `stdio`
```bash
dotnet run --project src/TenantManager.Mcp/TenantManager.Mcp.csproj -- --db /path/to/fictitious.db
```

## 4. Exposed Tools (Read-Only)

| Tool | Parameters | Description |
|---|---|---|
| `list_properties` | *(none)* | Lists `{ id, name }` for properties (minimal identifiers only). |
| `list_tenants` | `propertyId` (int > 0) | Lists `{ id, propertyId, fullName }` strictly scoped to `propertyId`. |
| `explain_charge` | `propertyId`, `tenantId`, `year` (2000–2100), `month` (1–12), `includeCurrentRecalculation` (bool, default `false`), `language` (`"es"` or `"en"`, default `"es"`) | Returns deterministic structured JSON and formatted explanation from `ChargeExplanationService` and `ChargeExplanationFormatter`. |

## 5. Client Configuration Examples (Reference Only)
> Do **not** commit personal paths, tokens, or real database paths to Git. Replace placeholders locally in your client configuration.

### Codex / ChatGPT Work (`~/.codex/config.toml`) — Streamable HTTP (with TenantManager open)
```toml
[mcp_servers.tenantmanager_readonly]
url = "http://127.0.0.1:5189/mcp"
bearer_token_env_var = "TENANTMANAGER_MCP_TOKEN"
```
*(Export `TENANTMANAGER_MCP_TOKEN` with the session token shown in Settings before starting Codex, or use `stdio` below when launching against a specific DB file.)*

### Codex / ChatGPT Work (`~/.codex/config.toml`) — `stdio`
```toml
[mcp_servers.tenantmanager_readonly_stdio]
command = "dotnet"
args = ["/ABSOLUTE/PATH/TO/TenantManager.Mcp.dll", "--db", "/ABSOLUTE/PATH/TO/fictitious.db"]
```

### Generic JSON MCP Client (`stdio` — e.g., LM Studio / Claude Desktop if supported)
```json
{
  "mcpServers": {
    "tenantmanager-readonly": {
      "command": "/ABSOLUTE/PATH/TO/TenantManager.Mcp",
      "args": ["--db", "/ABSOLUTE/PATH/TO/fictitious.db"]
    }
  }
}
```

## 6. Reproducing Automated Verification
```bash
dotnet test tests/TenantManager.Tests/TenantManager.Tests.csproj --filter "FullyQualifiedName~McpServerTests"
```
