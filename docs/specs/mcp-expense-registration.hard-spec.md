# Hard Specification — Confirmed Expense Registration via Local MCP (Issue #11)

## 1. Goal and boundaries
Register expenses in `ExpenseInvoices` from a local MCP client, either selected from a bank statement or described in the conversation. Nothing is written until the user accepts the proposal in a window of `TenantManager.App`.

Out of scope: attaching files, editing or deleting expenses, payments, free-form SQL, schema changes and new packages.

## 2. Owner decisions (2027-01-01)
1. A batch is all-or-nothing.
2. Confirmation is required in the MCP conversation and in a native application window.
3. Proposals expire. The time is set in Settings: 15 minutes by default, from 1 to 60.
4. Writing through MCP is disabled by default and enabled in Settings, separately from the MCP server.
5. The audit record is a local file, without database changes.
6. Single expenses described in the conversation follow the same rules.

## 3. Architecture
- **`TenantManager.Core/Services/ExpenseRegistration`** holds validation, duplicate detection, proposals, states, commit and audit. No Avalonia dependency.
- **`TenantManager.App`** owns the writable database access, the settings and the confirmation window. It gives the MCP server a coordinator interface defined in Core.
- **`TenantManager.Mcp`** is a thin adapter. `ReadOnlyDatabaseFactory` does not change: MCP tools never open a writable connection.
- Without a coordinator (standalone `--db` or `--http`), write tools return `write_unavailable`. With the application closed, `--bridge` keeps returning `-32001`.
- The HTTP transport is stateless, so proposals live in one in-memory store owned by the application. Closing the application discards them.

## 4. Proposals
- A proposal contains one or more rows for a single property: `categoryId`, `year`, `month`, `concept`, `amount`, optional `notes`, and source (`statement` or `single`).
- **Statement rows:** the client sends the same file input and mapping options as the preview, plus the selected `rowFingerprint` values with their category, period and optional concept. The server reads the file again and takes the amount from it. Amounts sent by the client are not accepted. Any unknown or repeated fingerprint rejects the proposal.
- **Single expense:** all the data comes from the client.
- **Row validation:** existing active property; existing category; year from 2000 to 2100; month from 1 to 12; concept not empty, up to 200 characters; EUR amount greater than zero, with at most two decimals. Statement debits are stored as positive amounts.
- **Rejected rows:** income, internal transfers, refunds, rows in other currencies, and rows without category or period. A statement row classified as ambiguous for another reason is accepted only when the client sends category and period explicitly.
- **Column mapping:** a mapping sent or saved by the client can complete what the file headers do not say, but not contradict them. The proposal is refused if the mapping omits or changes the detected currency column, uses the balance or credit column as the charge, uses as debit a column not recognised as debit, or inverts the sign. A header that contains a balance or credit word together with others, such as `Saldo contable`, counts as that column for this check.
- **Whole row check:** a row is refused if any of its cells, mapped or not, has transfer or refund keywords, or contains only a currency other than EUR or an amount with it. This also refuses a EUR charge that shows its original amount in another currency; it can be registered as a single expense. Keywords match regardless of case, accents, repeated spaces and plural. A currency written with words or with a separated symbol, such as `49,07 dólares` or `49,07 US $`, also counts.
- **Duplicates:** reuse the grading of the bank preview (`Strong`, `Moderate`, `WeakAmountOnly`), against the database and inside the proposal. `Strong` and `Moderate` need `acceptDuplicate = true` on that row. `WeakAmountOnly` only warns. Two equal charges can be registered when both are accepted.
- A proposal has an identifier, a SHA-256 digest of its exact content, a creation time and an expiry time. Changing the setting affects only new proposals.

## 5. States
`proposed`, `awaiting_confirmation`, `registered`, `rejected`, `expired`, `conflict`, `failed`, `uncertain`.

- Each proposal can be registered once. Repeating a request never inserts again: it returns the current state and, when registered, the same expense identifiers.
- Only one proposal can await confirmation at a time. Another request returns `confirmation_in_progress`.
- Final states stay available until the application closes, up to the latest 100.

## 6. Commit
1. The user presses the accept button in the window before expiry.
2. Writes are serialized. Inside one transaction, the service checks again the setting, expiry, digest, property, categories and duplicates.
3. If anything relevant changed since the proposal, the state is `conflict`, nothing is written and a new proposal is needed.
4. If any row fails, the whole batch is rolled back.
5. A row is `created` only after the SQLite commit succeeds. If that cannot be verified, the state is `uncertain`.

Per-row outcomes: `created` with `expenseInvoiceId`, `skipped`, `conflict` or `error`, each with its reason.

## 7. Audit file
- JSON Lines file `expense-registration-audit.jsonl` next to `settings.json`, with `0600` permissions on macOS and Linux. The path can be injected, and overridden with `TENANTMANAGER_EXPENSE_AUDIT_FILE`.
- A `started` entry is written before the transaction. If it cannot be written, nothing is registered.
- A final entry records the outcome. If it fails after the commit, the result is still `registered`, with a warning.
- Content: UTC time, property identifier, expense identifiers, digest, source and counts. Never concepts, amounts, notes, file names, account numbers, tokens or personal names.

## 8. Application
- **Settings, MCP section:** switch "Allow registering expenses via MCP", disabled by default, and expiry in minutes. They take effect without restarting the server. Texts that describe the server as read-only are adjusted.
- **Confirmation window:** shows property, every row with category, period, concept and amount, total, duplicate warnings and time left. The cancel button has the initial focus, and Enter never accepts. Closing the window rejects the proposal. After expiry, accepting is disabled.
- After registering, an open Expenses view and the Dashboard refresh.
- Spanish and English texts.

## 9. MCP tools
| Tool | Result |
|---|---|
| `propose_statement_expenses` | Validates the selected rows and returns the proposal. No database write |
| `propose_single_expense` | Same for one expense |
| `request_expense_registration(proposalId, digest, userConfirmed)` | Requires `userConfirmed = true`. Opens the window and returns `awaiting_confirmation` at once |
| `get_expense_registration_status(proposalId)` | State, per-row outcomes and identifiers |

- All declare `ReadOnly = false`, except the status tool. Existing tools keep their read-only annotations.
- Error codes: `write_disabled`, `write_unavailable`, `confirmation_required`, `confirmation_in_progress`, `proposal_not_found`, `proposal_expired`, `digest_mismatch`, `invalid_rows`, `duplicate_not_accepted`.
- Descriptions tell the client to show the proposal and wait for the user's answer before requesting registration.

## 10. Tests
- Only temporary fictitious databases and temporary audit and settings files.
- Tool methods are tested directly, without starting the HTTP server. End-to-end tests that start it include `LocalMcpHttpServer` or `Bridge` in their name, because they run outside the sandbox.
