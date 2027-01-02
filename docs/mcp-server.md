# TenantManager MCP Server

`TenantManager.Mcp` provides a local **Model Context Protocol (MCP)** server that exposes deterministic queries, such as rental charge explanations, directly from `TenantManager.Core` (zero Avalonia/UI dependency in Core/Mcp, zero LLM dependency). It opens the database read-only, and by default it only allows queries: registering expenses or payments requires enabling its permission in Settings and accepting each proposal in an application window (see section 2).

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
- **Registering Expenses (Permission Disabled by Default):** **Settings → Local MCP Server → Allow registering expenses via MCP** and its expiry time (1–60 minutes, 15 by default) take effect without restarting the server. `TenantManager.App`, not the MCP server, saves the expenses, and only after the user accepts the proposal in the confirmation window. See section 5.
- **Registering Payments (Separate Permission, Disabled by Default):** **Allow registering payments via MCP** works in the same way and shares the expiry time. Enabling one permission does not enable the other. See section 6.
- **Privacy Notice (External/Cloud Models):** MCP does **not** by itself keep data local. If your MCP client forwards tool outputs to an external/cloud model (such as ChatGPT / OpenAI, Claude, or Gemini), tenant names and financial amounts returned by the tools will leave your machine.

## 3. Recommended App-Dependent Setup (One-Time Configuration, Zero Token Re-Copying)

### Step 1 — Run `TenantManager.App` (normal DB or isolated fictitious DB)
For testing with an isolated fictitious DB (never touching your real DB):
```bash
python3 scripts/create-fictitious-mcp-db.py /tmp/tm_mcp_fictitious.db --force
TENANTMANAGER_DB_PATH=/tmp/tm_mcp_fictitious.db dotnet run --project src/TenantManager.App/TenantManager.App.csproj
```
Check **Settings → Local MCP Server** to verify status `Running on http://127.0.0.1:5189/mcp`.

### Installed Application — Direct Connection by URL
With the installed application, connect the client directly to `http://127.0.0.1:5189/mcp` (Streamable HTTP). It does not need the source code or .NET. The client must send the pairing token shown in **Settings → Local MCP Server** as `Authorization: Bearer <token>`. The token is a secret: do not paste it in a conversation.

**ChatGPT desktop and Codex on macOS.** Both share their configuration, and read the token from `~/.codex/.env`. Run these two commands once, and then quit and reopen ChatGPT:
```bash
(umask 077; printf 'TENANTMANAGER_MCP_TOKEN=%s\n' "$(cat "$HOME/Library/Application Support/TenantManager/mcp-token")" >> ~/.codex/.env)
```
```bash
codex mcp add tenantmanager --url http://127.0.0.1:5189/mcp --bearer-token-env-var TENANTMANAGER_MCP_TOKEN
```
After **Rotate Token**, replace that line in `~/.codex/.env`. The ChatGPT website cannot connect, because the server only accepts connections from your computer.

The next step is an alternative for those who have the source code.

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

## 5. Registering Expenses

| Tool | Parameters | Result |
|---|---|---|
| `propose_statement_expenses` | `propertyId`, `rowsJson`, and the same `filePath` or `fileContentBase64` + `fileName`, `sheetName`, `headerRowIndex` and `mappingOverrideJson` as `preview_bank_statement_import` | A proposal with the selected rows |
| `propose_single_expense` | `propertyId`, `categoryId`, `year`, `month`, `concept`, `amount` (EUR), `notes`, `acceptDuplicate` | A proposal with one expense |
| `request_expense_registration` | `proposalId`, `digest`, `userConfirmed` (must be `true`) | `awaiting_confirmation` at once; the application opens its window |
| `get_expense_registration_status` | `proposalId` | State and result of each row, with `expenseInvoiceId` |

`rowsJson` is an array such as `[{"rowFingerprint": "…", "categoryId": 1, "year": 2026, "month": 12, "concept": "Optional", "acceptDuplicate": false}]`. Amounts are always read from the file: a row with `amount` is refused.

If `concept` is different from the concept that `preview_bank_statement_import` proposes for the row, the text of the bank is saved in one line in the notes of the expense, and the proposal and the confirmation window show it. The text of the bank is the text of the mapped concept, movement and notes columns, in that order, separated by ` | `, without empty or repeated texts. If `concept` is missing or only changes repeated, leading or trailing spaces, the notes stay empty. Thanks to these notes, the same row proposed again in the same or an adjacent month is a probable duplicate. Limitation: a bank text with only numbers, generic words or words of fewer than three letters cannot be compared, so it does not give a probable duplicate by itself. On the other hand, two different charges with the same amount are a probable duplicate if they share another word, such as `Domiciliación` in the movement column.

A column mapping, sent or saved, can complete what the headers do not say, but not contradict them. The proposal is refused with `invalid_rows` if the mapping leaves out or changes the detected currency column, takes the balance or credit column as the charge, takes as the debit column one that is not recognised as debit by its header, or inverts the sign. A longer header with a balance or credit word, such as `Saldo contable` or `Credit amount`, counts as a balance or credit column.

A header that names both the charge and the credit, such as `Cargo/Abono`, `Debe/Haber` or `Debit/Credit`, is not mapped automatically. Use a mapping with that column as `amountColumnIndex` and `debitIsNegative` true, both in the preview and in the proposal. It cannot be the debit or credit column. Only its negative amounts can be registered; positive ones are refused as income. If the column has no negative amount in the whole file, the proposal is refused with `invalid_rows`, because the sign of the charges is unknown. If the header itself has a plus sign, or a minus sign that is not next to the charge, such as `Cargo(+)/Abono(-)` or `Cargo/Abono(-)`, it counts as a credit column and the proposal is refused; `Cargo (-) / Abono` is accepted.

In a column mapped as the debit column, such as `Cargo`, `Debe` or `Debit`, the sign depends on the whole column of the file, not on the selected rows. If all the amounts have the same sign, all are charges. If it has positive and negative amounts, the sign with more rows is the one of the charges, and the rows with the other sign are refused as `refund`. If there are as many of each, no row of the column can be registered, and the message says to use `propose_single_expense` for the charges that the user confirms. Zeros and unreadable cells do not count. The rows are counted in the selected sheet from the header row, so the rows before `headerRowIndex` do not count. A negative charge is registered with its positive amount. If the sheet has more than the 10,000 rows with content that are read, no row of a charge column, mapped as the debit column or as the amount, can be registered, even if all the amounts read have the same sign: use a shorter statement or `propose_single_expense`. The preview applies the same rule: it classifies the refunds as `RefundOrReversal`, with a positive `signedAmount`, and does not count them as expenses. If the sign of the charges is unknown, it classifies the rows as `Ambiguous`. `reviewReasons` gives the reason in both cases. A row without a date is always `Ambiguous`.

If a charge column is mapped as the amount, the rule is the same, but `debitIsNegative` also counts:

- With `debitIsNegative` true, positive amounts are never registered. They are refused as `refund` if most amounts are negative, and as `income` in any other case. If most amounts are positive, no row of the column can be registered. This also applies to longer or less common headers with a charge word and no credit or balance word, such as `Cargo (EUR)`, `Débito` or `Adeudos`, which can only be mapped as the amount.
- With `debitIsNegative` false, which is only accepted for a recognised debit column in a file with a separate credit column, negative amounts are always refused as `income`, even if they are the majority or there are no positive ones. Positive amounts are charges only if they are the majority or the only sign.

All the cells of each selected row are also checked, mapped or not. The row is refused if its text has the keywords of an internal transfer or a refund, or if a cell contains only a currency other than EUR, or an amount with it. Keywords match regardless of case, accents, repeated spaces and plural. The currency can be a code, a symbol (`US $`) or a name (`49,07 dólares`). A currency inside a longer text does not count.

The cells of the mapped amount, charge and currency columns are stricter: the only currency they can contain is the euro (`€`, `EUR`, `euro` or `euros`). A charge with any other word in them, such as `49,07 XYZ` or `local currency`, is refused with `other_currency`, because the currency is not recognised. Internal transfers, refunds and income keep their own reason. Other symbols next to the amount, such as `49,07 %` or `49,07 *`, give `invalid_amount`.

The sign and the euro can only go before or after the complete number. A space (normal or non-breaking) inside the number is only accepted as a thousands separator, as in `1 234,56`. `12 € 50`, `12 euros 50` and `12 50` give `invalid_amount`.

The preview still shows its result. Limitations: a statement with positive charges in a column that is not recognised as a debit column cannot be registered from the file. Neither can a charge in EUR whose row also shows the original amount in another currency. In these cases, use `propose_single_expense`. A currency that appears only in the header, in the text above the table or in the number format of Excel is not detected.

If `headerRowIndex` does not point to the real header row, the balance column is not recognised, and a negative balance could be taken as the amount of an expense. The user must check the amounts in the confirmation window before accepting.

### Flow
1. The client creates the proposal and shows it complete: rows, total, duplicates and expiry time. Nothing is saved.
2. The user agrees in the conversation, and the client requests the registration with the `proposalId` and `digest` of that proposal.
3. The user accepts in the TenantManager window. Cancelling or closing it rejects the proposal.
4. The client checks the status. Expenses are saved only when the state is `registered`; a batch is saved completely or not at all.

States: `proposed`, `awaiting_confirmation`, `registered`, `rejected`, `expired`, `conflict`, `failed` and `uncertain`. Proposals live in memory: closing the application discards them.

### Error Codes

| Code | Meaning |
|---|---|
| `write_disabled` | The permission is disabled in Settings (the default) |
| `write_unavailable` | The server is not the one of the open application (`--db` or standalone `--http`), or the database cannot be read |
| `confirmation_required` | `userConfirmed` is not `true` |
| `confirmation_in_progress` | Another proposal is waiting in the window |
| `proposal_not_found`, `proposal_expired` | Create a new proposal |
| `digest_mismatch` | The digest is not the one of the proposal |
| `invalid_rows` | Some data is not valid; `rowIssues` gives the reason for each row |
| `duplicate_not_accepted` | Probable duplicates; repeat with `acceptDuplicate` only if the user confirms them |
| `unexpected_error` | Unexpected failure. Do not assume that anything was saved |

For `propose_statement_expenses`, the order of the checks decides the code:
- **First of all:** whether the server is the one of the open application. If not, every call returns `write_unavailable`, even with an invalid `rowsJson`.
- **Before the file and the permission:** an invalid `rowsJson`, that is, one that is not a JSON array of rows with the expected properties, or that includes `amount`. It returns `invalid_rows` even if the permission is disabled, so this code does not mean that the permission is enabled. No proposal is created and nothing is written.
- **Before the permission:** problems loading the file (path, type, size, access, Base64) and an unreadable `mappingOverrideJson`. They return the same codes as the preview, such as `file_not_found` or `invalid_mapping_override`.
- **After the permission:** the sheet, reading the content of the file, a mapping that contradicts the headers, and the data of each row. They return `invalid_rows`. If the only problem is probable duplicates that were not accepted, the code is `duplicate_not_accepted`. If the database cannot be read, it is `write_unavailable`.

With the application closed, `--bridge` returns the JSON-RPC error `-32001`.

### Audit
Each registration adds lines to `expense-registration-audit.jsonl`, next to `settings.json` and readable only by its owner (`0600` on macOS and Linux). It contains the time, property and expense identifiers, digest, source, counts and outcome; never concepts, amounts, notes or file names. `TENANTMANAGER_EXPENSE_AUDIT_FILE` changes its path.

### Manual Test With a Fictitious Database
1. **Close the installed TenantManager.** If it stays open it keeps the port, and the client would reach the real database.
2. Create the database and a statement:
   ```bash
   mkdir -p /tmp/tm-mcp-test
   python3 scripts/create-fictitious-mcp-db.py /tmp/tm-mcp-test/test.db --force
   printf 'Fecha;Concepto;Importe;Divisa\n05/12/2026;Suministro Nimbo;-45,13;EUR\n12/12/2026;Fibra Ficticia;-30,00;EUR\n' > /tmp/tm-mcp-test/statement.csv
   ```
3. Start the application from the repository folder:
   ```bash
   TENANTMANAGER_DB_PATH=/tmp/tm-mcp-test/test.db \
   TENANTMANAGER_EXPENSE_AUDIT_FILE=/tmp/tm-mcp-test/audit.jsonl \
   TENANTMANAGER_BANK_MAPPINGS_FILE=/tmp/tm-mcp-test/mappings.json \
   TENANTMANAGER_BANK_IMPORT_ALLOWED_DIRS=/tmp/tm-mcp-test \
   dotnet run --project src/TenantManager.App/TenantManager.App.csproj
   ```
4. In **Settings → Local MCP Server**, write down three values to restore them at the end: **Enable local MCP server on startup**, **Allow registering expenses via MCP** and the expiry time. These are your real settings. If the permission is already enabled, disable it now. If the server is disabled, enable it, and check that its status is running.
5. **Before enabling the permission**, call `list_properties` from a client configured as in section 3.
   - If it returns exactly `Demo Property A` and `Demo Property B`, enable **Allow registering expenses via MCP** and continue.
   - If it returns anything else, **do not enable anything**. Restore the values of step 4, but leave the permission disabled until you know which database was open. Close the application, check the variables of step 3 (above all `TENANTMANAGER_DB_PATH`) and that no other TenantManager is open, and start again from step 3.
6. Ask for a 25.00 EUR electricity expense for December 2026 in property 1. Agree in the conversation, accept in the window, and check that the state is `registered` and the expense appears in **Expenses**.
7. Ask for a preview of `/tmp/tm-mcp-test/statement.csv` and register its two rows in the same way.
8. Check that nothing is saved when you cancel the window, when you let the proposal expire (set 1 minute in Settings) and when the permission is disabled.
9. In **Settings → Local MCP Server**, restore the three values of step 4: the permission (disabled by default), the expiry time (15 minutes by default) and, if you had to enable the server, disable it again. Each change is saved at once.
10. Close the application and delete the test files:
    ```bash
    rm -r /tmp/tm-mcp-test
    ```

These variables do not isolate everything. `settings.json` has no variable: the application uses, and changes, your **real settings**, and the installed application will read them the next time it opens. That is why steps 4 and 9 matter. It also uses the real pairing token (`mcp-token`), so the client needs no changes; `TENANTMANAGER_MCP_TOKEN_FILE` changes it, but then the client needs the same path. Without `TENANTMANAGER_BANK_MAPPINGS_FILE` and `TENANTMANAGER_EXPENSE_AUDIT_FILE`, column mappings and audit lines would go to the real folder.

## 6. Registering Payments

| Tool | Parameters | Result |
|---|---|---|
| `propose_payment` | `propertyId`, `tenantId`, `year`, `month`, `amount` (EUR), `paidDate` (`YYYY-MM-DD`), `notes` (optional), `allowExcess` (default `false`) | A proposal with one payment |
| `request_payment_registration` | `proposalId`, `digest`, `userConfirmed` (must be `true`) | `awaiting_confirmation` at once; the application opens its window |
| `get_payment_registration_status` | `proposalId` | State of the proposal, with `paymentId` when it is `registered` |

The flow and the states are the same as for expenses (section 5). Only one proposal can await confirmation, of expenses or of payments.

The application calculates the expected amounts, and they cannot be sent: `propose_payment` refuses any other field. The proposal shows the same as the window:

- `expectedRentAmount`, `expectedExpenseAmount` and their sum, `expectedAmount`.
- `creditAppliedAmount`: credit from previous months.
- `paidBefore`, `paidAfter`, `pendingBefore`, `pendingAfter`, `statusBefore` and `statusAfter`. Debt from other months is not part of what is pending.
- `excessAmount`: the part above what is pending. It needs `allowExcess`.
- `expenseNotice` and `expenseDifferenceNotice`: see below. Each one is `null` if there is nothing to say.
- `calculatedExpenseAmount`: only for a partially paid month, the expenses calculated now. Otherwise, `null`.
- The property, tenant, dates, notes and `expiresAt`.

A month that is partially paid keeps its stored expected amounts, and the new payment is added to it.

**Different expenses in a partially paid month:** if the expenses calculated now are not the stored ones, for example because invoices were added later, `expenseDifferenceNotice` and the window say so and show both amounts. The stored ones do not change; if they are not correct, review the payment in the application. If the calculated expenses change before accepting, the result is `conflict`, even if they matched in the proposal. If the contract covers only part of the previous month, the expenses cannot be calculated: `calculatedExpenseAmount` is `null` and there is no notice.

**Month without invoices:** if the contract has variable expenses and the month, past, current or future, has no chargeable invoice, `expenseNotice` and the window say that the expenses are 0 € and that the month may become paid without them. If the first invoice is added before accepting, the result is `conflict`. There is no `expenseNotice` in the first month of a contract, with a percentage of 0 (such as garage spots), because an invoice would not change the amount, or in a partially paid month that keeps other expenses.

### Error Codes
`write_disabled`, `write_unavailable`, `confirmation_required`, `confirmation_in_progress`, `proposal_not_found`, `proposal_expired`, `digest_mismatch` and `unexpected_error` mean the same as for expenses. The others are:

| Code | Meaning |
|---|---|
| `unknown_field` | A field that is not accepted, such as an expected amount |
| `invalid_year`, `invalid_month`, `invalid_amount`, `invalid_date`, `future_date` | That value is not valid |
| `property_not_found`, `property_inactive`, `tenant_not_found`, `no_contract` | There is nothing to charge with those data |
| `already_paid`, `waived` | The month does not admit more payments |
| `exceeds_pending` | The amount is greater than what is pending; repeat with `allowExcess` only if the user confirms it |
| `expense_review_required` | The contract covers only part of the previous month. Register the payment in the application |
| `payment_in_another_property`, `ambiguous_payment`, `unsupported_status` | Review the stored payment in the application |

Without the open application, the answer is always `write_unavailable`. Unknown fields and a `paidDate` in another format are refused before checking the permission; the rest, after it.

### Audit
The lines go to `payment-registration-audit.jsonl`, in the same folder as the audit of expenses, also when `TENANTMANAGER_EXPENSE_AUDIT_FILE` changes it. They contain the time, identifiers, digest and outcome; never names, amounts or notes.

### Manual Test With a Fictitious Database
1. Follow steps 1 to 5 of the manual test of section 5 with a new database; its expenses would change the amounts below. In step 4, write down also **Allow registering payments via MCP** and disable it. In step 5, enable that permission instead of the one for expenses.
2. **Complete payment.** Ask for a payment of 379.77 EUR from `Demo Tenant Historical` for November 2026, in property 1, with date 2026-12-28. The proposal shows 300.00 of rent, 79.77 of expenses and 0.00 pending after. Agree, accept in the window, and check that the state is `registered` and **Payments** shows the month as paid.
3. **Partial payment, and the rest.** Ask for 200.00 EUR from `Demo Tenant Pending` for December 2026. The proposal shows 365.76 expected, 0.76 of credit, 365.00 pending before and 165.00 after, with status `partial`. Accept it. Then ask for 165.00 EUR for the same month: 200.00 paid before, 365.00 after, and status `paid`. Accept it.
4. **Month already paid.** Ask again for 10.00 EUR for that tenant and month. The answer is `already_paid`, without a proposal.
5. **Excess.** Ask for 310.00 EUR from `Demo Tenant Historical` for October 2026. The answer is `exceeds_pending`. Confirm the excess: the new proposal and the window show an excess of 10.00. There is no notice about invoices, because it is the first month of the contract. Accept it.
6. **Month without invoices.** The database has no month like this, so create it: in **Contracts**, add an extension to the contract of `Demo Tenant Historical` from 2027-01-01 to 2027-03-31, with a rent of 300 and variable expenses of 50 %. Ask for 290.00 EUR for January 2027. The proposal shows 300.00 expected, 10.00 of credit, `expenseNotice` and status `paid` after. Request the registration, and check that the window shows the notice.
7. **Invoice added before accepting.** With that window open, add in **Expenses** an electricity expense of 20.00 for January 2027. Accept in the window: the result is a conflict and nothing is saved.
8. Check that nothing is saved when you cancel the window and when the permission is disabled.
9. Follow steps 9 and 10 of section 5, and restore also the permission of payments (disabled by default).

## 7. Lifecycle & Troubleshooting Notes
- **App closed:** `127.0.0.1:5189` stops listening; both direct HTTP clients and `--bridge` fail cleanly without accessing any data.
- **App restarted:** Reuses the same `0600` pairing token; `--bridge` and paired HTTP clients reconnect automatically without re-copying tokens.
- **Duplicate instance / busy port:** Second instance reports `PortInUse` in Settings without crashing the app.
- **Revoking / rotating token:** Click **Rotate Token** in Settings; old tokens immediately receive `401 Unauthorized`, while `--bridge` automatically picks up the new `0600` token.
- **Protocol framing (`stdio` / `--bridge`):** Uses NDJSON (not LSP `Content-Length`); keep `stdin` open until responses are read.

## 8. Reproducing Automated Verification
```bash
dotnet test tests/TenantManager.Tests/TenantManager.Tests.csproj --filter "FullyQualifiedName~McpServerTests"
```
