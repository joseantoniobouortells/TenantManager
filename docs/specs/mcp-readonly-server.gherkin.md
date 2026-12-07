Feature: Read-only local MCP server pilot for deterministic rental charge explanation (Issue #8)
  As a property owner using compatible MCP clients or agents
  I want to connect to a local read-only MCP server over stdio
  So that agents can obtain deterministic rental charge explanations from TenantManager.Core without duplicating rules or risking database mutations

  Scenario: Server initializes over stdio and exposes only read-only tools
    Given a valid temporary SQLite database with fictitious property, tenant, contract, and invoice data
    When an MCP client starts TenantManager.Mcp over stdio and completes initialization
    Then stdout carries only valid MCP JSON-RPC frames and diagnostics go to stderr
    And tools/list returns only list_properties, list_tenants, and explain_charge
    And every exposed tool is marked read-only and non-destructive with no write, SQL, or shell tools

  Scenario: explain_charge returns deterministic operational-month breakdown matching Core
    Given a fictitious property with a Variable contract (310.00 rent, 30% base, Internet 33.33% override)
    And operational-month December invoices (Electricity 174.77, Internet 10.00, non-chargeable IBI 200.00) plus a November invoice (159.54)
    When the MCP client calls explain_charge for December
    Then the structured response returns rent 310.00, expenses 55.76 (52.43 + 3.33), subtotal 365.76, excludes IBI and November's 159.54 invoice
    And the formatted explanation matches ChargeExplanationFormatter exactly

  Scenario: Historical payment returns stored totals by default and recalculates only on opt-in
    Given a persisted historical MonthlyPayment for the requested tenant and period
    When the MCP client calls explain_charge with includeCurrentRecalculation omitted or false
    Then mode is "historical_stored_only", persistedPayment contains the stored totals, and recalculated is null
    When the MCP client calls explain_charge with includeCurrentRecalculation true
    Then mode is "historical_with_opt_in_recalculation" and recalculated is returned clearly separated from persistedPayment

  Scenario: Validation, isolation, partial coverage, and missing data return explicit responses
    Given invalid IDs, out-of-range year or month, a tenant from another property, partial M-1 coverage, or missing invoices/contract
    When the MCP client calls list_tenants or explain_charge
    Then invalid inputs and cross-property requests return explicit structured errors without guessing
    And partial coverage, missing invoices, and missing contract surface explicit notices and epistemic boundaries

  Scenario: Strict read-only enforcement and failure on missing or incompatible database
    Given a non-existent database path or an empty incompatible SQLite file
    When TenantManager.Mcp is started
    Then startup fails clearly on stderr without creating, migrating, or modifying any database file
    And any write attempt on a connection opened by ReadOnlyDatabaseFactory is rejected by SQLite
    And the temporary SQLite database file hash remains byte-for-byte identical after an end-to-end MCP session

  Scenario: Embedded Streamable HTTP MCP server starts on 127.0.0.1 with Bearer token and Host/Origin protection
    Given TenantManager.App or LocalMcpHttpServer is started against a fictitious SQLite database on 127.0.0.1
    When a client sends a request without a Bearer token or with an invalid token
    Then the server rejects the request with HTTP 401 Unauthorized
    When a request includes a browser Origin header or an untrusted Host header
    Then the server rejects the request with HTTP 403 Forbidden
    When an MCP Streamable HTTP client connects with the valid Bearer token
    Then it discovers only list_properties, list_tenants, and explain_charge and receives deterministic results with zero database mutations

  Scenario: Duplicate instance or busy port is handled gracefully without crashing
    Given a first LocalMcpHttpServer instance is already listening on a loopback port
    When a second LocalMcpHttpServer instance attempts to start on the same port
    Then the second instance transitions cleanly to PortInUse with a clear error message instead of throwing an unhandled crash
    And after the first instance stops cleanly, the port is released and a new start succeeds

  Scenario: App-dependent MCP connection fails when app is closed, reconnects on restart without re-copying token, and revokes old token on rotation
    Given TenantManager.App starts LocalMcpHttpServer using a persistent 0600 OS-protected pairing token
    And a client connects through TenantManager.Mcp --bridge without ever receiving a database path
    When TenantManager.App is open
    Then the bridge discovers list_properties, list_tenants, and explain_charge and returns deterministic results
    When TenantManager.App is closed
    Then subsequent MCP calls fail cleanly indicating TenantManager is not running and access zero data
    When TenantManager.App restarts without changing client configuration
    Then the bridge reconnects automatically with the persistent token and returns deterministic results
    When the user clicks Rotate Token
    Then requests using the previous token receive HTTP 401 Unauthorized while the bridge seamlessly uses the new 0600 token

  Scenario: Closing TenantManager never deadlocks the UI thread and releases the port even with an active client or startup race
    Given LocalMcpHttpServer is running inside TenantManager.App with an active keep-alive or --bridge client
    When the desktop UI thread initiates application shutdown on a single-threaded SynchronizationContext
    Then ShutdownAsync completes promptly without deadlocking the UI thread
    And the loopback TCP port is released immediately so subsequent --bridge queries fail with -32001
    And any concurrent or late StartAsync call during shutdown is cancelled and never binds the port
