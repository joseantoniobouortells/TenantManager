# TenantManager MCP Server

`TenantManager.Mcp` provides a local **Model Context Protocol (MCP)** server that exposes deterministic queries, such as rental charge explanations, directly from `TenantManager.Core` (zero Avalonia/UI dependency in Core/Mcp, zero LLM dependency). It opens the database read-only, and by default it only allows queries: registering expenses requires enabling a permission in Settings and accepting each proposal in an application window (see section 2).

It supports **two local transports** sharing the exact same read-only SQLite layer and tool set:
1. **Integrated Local Streamable HTTP (`http://127.0.0.1:<port>/mcp`):** Starts automatically when you open `TenantManager.App` (configurable in **Settings**, default port `5189`) and shuts down cleanly on exit. Can also be run standalone via `TenantManager.Mcp --db <path> --http --port 5189`.
2. **Standalone `stdio` (`TenantManager.Mcp --db <path>`):** Standard input/output JSON-RPC transport for clients that spawn local MCP executables directly.

## 1. Dependencies
- **Runtime:** .NET 10 (`net10.0`)
- **MCP SDK:** `ModelContextProtocol` (`2.4.1`), `ModelContextProtocol.AspNetCore` (`2.4.1`), `Microsoft.Extensions.Hosting` (`10.0.0`)

## 2. Security, Privacy & App-Dependent Access Guarantees
- **App-Open-Only Access:** When clients connect to `TenantManager.App`'s embedded loopback server (`http://127.0.0.1:5189/mcp` directly or via `--bridge`), data is **only** accessible while `TenantManager.App` is open. Closing the app stops the listener cleanly and blocks all queries.
- **Persistent OS-Protected Pairing Token (`McpTokenStore`):** Generated once (32-byte random base64url) and stored in your OS user profile (`<LocalApplicationData>/TenantManager/mcp-token`) with owner-only `0600` permissions on macOS/Linux. It persists across app restarts so you **never** have to re-copy or reconfigure a token after one-time setup. Click **Rotate Token** in Settings at any time to revoke the old token immediately.
- **Strict Read-Only SQLite (`ReadOnlyDatabaseFactory`):** Opens the existing SQLite database explicitly with `Mode=ReadOnly`, `PRAGMA query_only = ON`, and EF Core `QueryTrackingBehavior.NoTracking`. Never creates, migrates, repairs, or writes to the database.
- **Loopback-Only Binding & Anti-CSRF:** Binds strictly to `127.0.0.1` (never `0.0.0.0`), requires constant-time Bearer token verification (`401`), validates `Host` (`127.0.0.1`/`localhost`), and rejects any browser `Origin` header (`403`).
- **No Tool Writes to the Database Directly:** There is no arbitrary SQL and no shell access. `save_bank_column_mapping` only writes a local configuration file, outside SQLite.
- **Registering Expenses (Permission Disabled by Default):** **Settings → Local MCP Server → Allow registering expenses via MCP** and its expiry time (1–60 minutes, 15 by default) take effect without restarting the server. `TenantManager.App`, not the MCP server, saves the expenses, and only after the user accepts the proposal in the confirmation window. The tools that create proposals are not available yet, so for now every tool only queries the database.
- **Privacy Notice (External/Cloud Models):** MCP does **not** by itself keep data local. If your MCP client forwards tool outputs to an external/cloud model (such as ChatGPT / OpenAI, Claude, or Gemini), tenant names and financial amounts returned by the tools will leave your machine.

## 3. Recommended App-Dependent Setup (One-Time Configuration, Zero Token Re-Copying)

### Step 1 — Run `TenantManager.App` (normal DB or isolated fictitious DB)
For testing with an isolated fictitious DB (never touching your real DB):
```bash
python3 scripts/create-fictitious-mcp-db.py /tmp/tm_mcp_fictitious.db --force
TENANTMANAGER_DB_PATH=/tmp/tm_mcp_fictitious.db dotnet run --project src/TenantManager.App/TenantManager.App.csproj
```
Check **Settings → Local MCP Server** to verify status `Running on http://127.0.0.1:5189/mcp`.

### Step 2 — One-Time Client Configuration (App-Dependent `--bridge`, Recommended for All Clients)
`TenantManager.Mcp --bridge` is a thin client-only `stdio`-to-HTTP relay that **never** opens SQLite and **never** starts a server. It reads the `0600` pairing token automatically and forwards requests to `http://127.0.0.1:5189/mcp`. If `TenantManager.App` is closed, it returns an explicit error and accesses zero data.

- **Claude Desktop (`claude_desktop_config.json`):**
  ```json
  {
    "mcpServers": {
      "tenantmanager": {
        "command": "dotnet",
        "args": ["/ABSOLUTE/PATH/TO/src/TenantManager.Mcp/bin/Debug/net10.0/TenantManager.Mcp.dll", "--bridge", "--port", "5189"]
      }
    }
  }
  ```
- **Codex / ChatGPT Work (`codex-cli 0.142.2`, one-time command + reload Codex session):**
  ```bash
  codex mcp add tenantmanager -- dotnet /ABSOLUTE/PATH/TO/src/TenantManager.Mcp/bin/Debug/net10.0/TenantManager.Mcp.dll --bridge --port 5189
  ```
  *(Or direct Streamable HTTP if your shell exports `TENANTMANAGER_MCP_TOKEN` once from the persistent pairing token in Settings:)*
  ```bash
  codex mcp add tenantmanager_http --url http://127.0.0.1:5189/mcp --bearer-token-env-var TENANTMANAGER_MCP_TOKEN
  ```
- **Claude Code (one-time command):**
  ```bash
  claude mcp add tenantmanager -- dotnet /ABSOLUTE/PATH/TO/src/TenantManager.Mcp/bin/Debug/net10.0/TenantManager.Mcp.dll --bridge --port 5189
  ```

## 4. Main Query Tools (Read-Only)

| Tool | Parameters | Description |
|---|---|---|
| `list_properties` | *(none)* | Lists `{ id, name }` for properties (minimal identifiers only). |
| `list_tenants` | `propertyId` (int > 0) | Lists `{ id, propertyId, fullName }` strictly scoped to `propertyId`. |
| `explain_charge` | `propertyId`, `tenantId`, `year` (2000–2100), `month` (1–12), `includeCurrentRecalculation` (bool, default `false`), `language` (`"es"` or `"en"`, default `"es"`) | Returns deterministic structured JSON and formatted explanation from `ChargeExplanationService` and `ChargeExplanationFormatter`. |

## 5. Lifecycle & Troubleshooting Notes
- **App closed:** `127.0.0.1:5189` stops listening; both direct HTTP clients and `--bridge` fail cleanly without accessing any data.
- **App restarted:** Reuses the same `0600` pairing token; `--bridge` and paired HTTP clients reconnect automatically without re-copying tokens.
- **Duplicate instance / busy port:** Second instance reports `PortInUse` in Settings without crashing the app.
- **Revoking / rotating token:** Click **Rotate Token** in Settings; old tokens immediately receive `401 Unauthorized`, while `--bridge` automatically picks up the new `0600` token.
- **Protocol framing (`stdio` / `--bridge`):** Uses NDJSON (not LSP `Content-Length`); keep `stdin` open until responses are read.

## 6. Reproducing Automated Verification
```bash
dotnet test tests/TenantManager.Tests/TenantManager.Tests.csproj --filter "FullyQualifiedName~McpServerTests"
```
