# Technical Specification (Hard-Spec): Read-Only Local MCP Server Pilot (Issue #8)

## 1. Objective & Scope
Provide an independent, locally executable Model Context Protocol (MCP) server (`TenantManager.Mcp`) over `stdio` transport that allows compatible MCP clients and agents to inspect minimal property/tenant identifiers and obtain deterministic rental charge explanations by directly reusing `TenantManager.Core`.

- **Project:** `src/TenantManager.Mcp/TenantManager.Mcp.csproj` (.NET 10 console executable).
- **Dependencies:** `TenantManager.Core` (zero Avalonia/UI dependency), `ModelContextProtocol` (`2.4.1`), `Microsoft.Extensions.Hosting` (`10.0.0`).
- **Transport:** MCP `stdio` (`stdin`/`stdout` reserved exclusively for MCP JSON-RPC frames; all logs and diagnostics routed strictly to `stderr`).
- **Strictly Out of Scope (Phase 1 Pilot):** Write/mutation tools, arbitrary SQL execution, shell execution, HTTP API/daemon, LM Studio coupling, automatic modification of user client configurations, or migrations/repairs of the database.

## 2. Strict Read-Only Database Access (`ReadOnlyDatabaseFactory`)
- **Explicit Database Path:** Resolved strictly from `--db <path>` CLI argument or `TENANTMANAGER_DB_PATH` environment variable. No silent fallback to a personal path and no automatic creation of a new database file.
- **Existence Check:** Fails cleanly on startup (message to `stderr`, non-zero exit code) if the path is missing, empty, or does not point to an existing file.
- **SQLite Engine Enforcement:** Opens the database with `SqliteOpenMode.ReadOnly` (`Mode=ReadOnly`) and executes `PRAGMA query_only = ON;` on every opened connection. EF Core contexts use `QueryTrackingBehavior.NoTracking`.
- **Schema Compatibility Validation:** Verifies on startup via `sqlite_master` that required tables (`Properties`, `Tenants`, `RentalContracts`, `RentalContractExtensions`, `MonthlyPayments`, `ExpenseInvoices`, `ExpenseCategories`, `ContractExpensePercentageOverrides`) exist. Never runs `EnsureCreated()`, `Migrate()`, or any repair/write operation.

## 3. MCP Tool Surface (Read-Only, English Names)
All exposed tools carry MCP read-only metadata (`ReadOnly = true`, `Destructive = false`, `Idempotent = true`, `OpenWorld = false`). No mutating, SQL, or shell tools may be registered.

1. **`list_properties()`**
   - Returns minimal property identifiers (`[{ id, name }]`) ordered by `id` for unambiguous `propertyId` resolution. Does not expose street addresses, postal codes, or notes.
2. **`list_tenants(int propertyId)`**
   - Validates `propertyId > 0` and verifies that the property exists.
   - Returns minimal tenant identifiers (`[{ id, propertyId, fullName }]`) strictly scoped to `propertyId`. Does not expose phone, email, or other unnecessary fields.
   - Returns an explicit structured error (`ok: false`, `errorCode: "invalid_property_id"` or `"property_not_found"`) without silent fallback.
3. **`explain_charge(int propertyId, int tenantId, int year, int month, bool includeCurrentRecalculation = false, string language = "es")`**
   - Validates `propertyId > 0`, `tenantId > 0`, `year` in `[2000, 2100]`, `month` in `[1, 12]`, and `language` in `{"es", "en"}` (defaults to `"es"` if null/whitespace).
   - Verifies that `propertyId` exists, then delegates exclusively to `ChargeExplanationService.ExplainFromDb(db, propertyId, tenantId, year, month, includeCurrentRecalculation)` and `ChargeExplanationFormatter.Format(result, isSpanish)`.
   - **Zero Duplicated Rules:** Inherits operational-month (`M`) expense selection, `M`/`M-1` contractual coverage rules, category percentage overrides, symmetric per-line rounding (`MidpointRounding.AwayFromZero`), point-in-time accrual prior balance (`< (year, month)`), credit/debt breakdown, and epistemic notices directly from `TenantManager.Core`.
   - **Property Isolation:** If `tenantId` does not belong to `propertyId`, returns `ok: false`, `errorCode: "tenant_not_in_property"` without leaking cross-property records.
   - **Historical Protection:** For persisted `MonthlyPayment` records, `includeCurrentRecalculation = false` (default) returns stored figures only (`mode: "historical_stored_only"`, `recalculated: null`) and states that per-invoice historical breakdown is not stored. Only when `includeCurrentRecalculation = true` is the current recalculation included (`mode: "historical_with_opt_in_recalculation"`), clearly separated and labeled as reference-only.

## 4. Local Streamable HTTP Transport, Persistent Pairing & Thin Bridge (`LocalMcpHttpServer`, `McpTokenStore`, `LocalMcpHttpBridge`, Issue #9 / P-023)
In addition to the standalone `stdio` transport (`TenantManager.Mcp --db <path>`), `TenantManager.Mcp` provides a reusable `LocalMcpHttpServer` using `ModelContextProtocol.AspNetCore` (`2.4.1`) with Streamable HTTP (`WithHttpTransport(o => o.Stateless = true)` mapped at `/mcp`):
- **Loopback-Only Binding:** Binds strictly to `IPAddress.Loopback` (`127.0.0.1:<port>`, default port `5189`, configurable via settings or `--port`). Never binds to `0.0.0.0`, `::`, or external network interfaces.
- **Persistent OS-Protected Pairing Token (`McpTokenStore`):**
  - Stored outside the repository at `<LocalApplicationData>/TenantManager/mcp-token` (overrideable via `TENANTMANAGER_MCP_TOKEN_FILE` for isolated tests) with strict `0600` owner-only permissions on macOS/Linux (user-profile ACL on Windows).
  - Reused automatically across `TenantManager.App` restarts so clients never need to re-copy or reconfigure a token after one-time setup.
  - Supports explicit revocation/rotation (`McpTokenStore.RotateToken()` / **Rotate Token** button in Settings), which atomically replaces the `0600` token and restarts `LocalMcpHttpServer` so any client holding the previous token immediately receives `401 Unauthorized`.
  - Every request to `/mcp` must present `Authorization: Bearer <token>` verified in constant time (`CryptographicOperations.FixedTimeEquals`); missing or invalid tokens return `401 Unauthorized`. Tokens are never committed to Git or persisted to `settings.json`.
- **Host & Origin Protection:**
  - `Host` header must match `127.0.0.1`, `127.0.0.1:<port>`, `localhost`, or `localhost:<port>`; otherwise rejected with `403 Forbidden` (DNS rebinding protection).
  - Any request containing a browser `Origin` header is rejected with `403 Forbidden` (blocks local web-page CSRF against `127.0.0.1`).
- **App-Open-Only Thin Bridge (`TenantManager.Mcp --bridge [--port 5189]` via `LocalMcpHttpBridge`):**
  - Designed for `stdio`-based MCP clients (Claude Desktop, Claude Code, Codex) so they connect **only** to the server started and stopped by `TenantManager.App` without ever re-copying tokens.
  - `--bridge` **never** opens SQLite, **never** accepts `--db`, and **never** starts a standalone MCP server.
  - When `TenantManager.App` is closed, `--bridge` returns an explicit JSON-RPC error (`-32001`: *"TenantManager is not running on 127.0.0.1:<port>. Open TenantManager to enable read-only MCP access."*) and accesses zero data.
  - When `TenantManager.App` is reopened or its token is rotated, `--bridge` reads the `0600` token file dynamically and reconnects seamlessly on the next request without restarting the client.
- **Duplicate Instance / Busy Port Handling:** If the configured port is already bound by another `TenantManager` instance or local process, `LocalMcpHttpServer` catches the bind error cleanly, transitions to `McpServerStatus.PortInUse` with an explicit diagnostic message, and never crashes the desktop application.
- **Same Read-Only Tool Surface:** Exposes only `list_properties`, `list_tenants`, and `explain_charge` over `ReadOnlyDatabaseFactory` (`Mode=ReadOnly` + `PRAGMA query_only = ON` + `NoTracking`).

## 5. Integrated Desktop App Lifecycle (`TenantManager.App`, Issue #9 / P-023 / P-024)
- **Auto-Start & Non-Deadlocking Bounded Shutdown:** `App.OnFrameworkInitializationCompleted()` starts `LocalMcpHttpServer` automatically using `McpTokenStore.GetOrCreateToken()` when `AppSettings.IsMcpEnabled` is `true` (default `true`) after EF Core migrations finish.
- **Zero UI-Thread Deadlocks & Race Protection (P-024):**
  - All async lifecycle operations inside `LocalMcpHttpServer` use `.ConfigureAwait(false)` and replace the default ASP.NET Core `ConsoleLifetime` with a no-op `IHostLifetime` so the embedded Kestrel host never captures Avalonia's `SynchronizationContext` or hijacks desktop process signals (`SIGTERM`/`SIGINT`/`ProcessExit`).
  - `App.axaml.cs` hooks `desktop.ShutdownRequested`, `desktop.Exit`, and `AppDomain.CurrentDomain.ProcessExit` via an idempotent off-UI-thread `Task.Run(() => McpServer.ShutdownAsync(2s))` with a bounded exit wait cap (`2.5s`) and immediate cancellation of any in-progress startup.
  - `LocalMcpHttpServer.ShutdownAsync` permanently blocks late/raced `StartAsync` binds, triggers `IHostApplicationLifetime.StopApplication()` to abort lingering keep-alive/in-flight requests, bounds both Kestrel stop and disposal, and releases the TCP loopback port immediately so `--bridge` returns `-32001` as soon as the app closes.
- **Safe Fictitious-DB Testing:** `DatabasePath.FullPath` honors an explicit `TENANTMANAGER_DB_PATH` environment variable when set, allowing `TenantManager.App` to run against an isolated fictitious SQLite database without touching the real production database.
- **Settings UI Visibility:** `SettingsView` / `SettingsViewModel` displays live server status (`Running`, `PortInUse`, `Stopped`, `Error`), endpoint URL (`http://127.0.0.1:<port>/mcp`), persistent pairing token (read-only) with a **Rotate Token** button, configurable port, enable/disable toggle, and restart button.

## 6. Privacy & Compatibility Boundaries
- MCP alone does not guarantee data remains local: if an MCP client forwards tool outputs to an external/cloud model, those data leave the user's machine.
- Client/model compatibility (e.g., Codex / ChatGPT Work, Claude Desktop, Claude Code, LM Studio) must be verified per client and transport; automated tests verify `stdio`, Streamable HTTP (`127.0.0.1`), and `--bridge` lifecycle compliance, while live Codex and Claude Desktop verification is tracked in Issue #9.
