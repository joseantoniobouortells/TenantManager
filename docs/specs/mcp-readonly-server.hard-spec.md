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

## 4. Privacy & Compatibility Boundaries
- MCP alone does not guarantee data remains local: if an MCP client forwards tool outputs to an external/cloud model, those data leave the user's machine.
- Client/model compatibility (e.g., ChatGPT Work, Claude Desktop, LM Studio) must be verified per client and transport; this pilot verifies standard MCP `stdio` protocol compliance via automated end-to-end client/server tests.
