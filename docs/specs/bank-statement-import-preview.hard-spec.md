# Hard Specification — Adaptive Bank Statement Import Preview (Read-Only, Issue #10)

## 1. Purpose & Strict Read-Only Boundary
- **Goal:** Allow MCP clients (Codex, Claude Desktop, Claude Code) and `TenantManager.Core` callers to inspect heterogeneous bank statement exports (`.xlsx`, `.csv`, `.tsv`) and produce a deterministic, reviewable preview of candidate expenses, exclusions, ambiguities, and probable duplicates against a single `PropertyId`.
- **Zero Writes:** Preview and read-only MCP tools (`list_expense_categories`, `list_expenses`, `preview_bank_statement_import`) **never** create, modify, or delete SQLite rows (`Mode=ReadOnly`, `PRAGMA query_only = ON`, `AsNoTracking`) and **never** auto-write local mapping files.
- **Core-First Architecture:** All parsing, header detection, column mapping, classification, duplicate detection, file access validation, and mapping persistence live in `TenantManager.Core.Services.BankImport` with zero Avalonia/UI dependencies.

## 2. Safe File Input Mechanism (Client-Server Agnostic)
`preview_bank_statement_import` accepts **exactly one** of two strictly validated input modes via `BankImportFileAccessGuard`:
1. **`fileContentBase64` + `fileName`** (portable when client and server do not share a filesystem path): allowlisted extension (`.xlsx`, `.csv`, `.tsv`), valid Base64, max 10 MiB decoded.
2. **`filePath`** (convenient for local clients on the same machine): **explicit absolute canonical path** (tilde `~` is NOT expanded; e.g., `/Users/<user>/Downloads/statement.xlsx` on macOS or `C:\Users\<user>\Downloads\statement.xlsx` on Windows), allowlisted extension (`.xlsx`, `.csv`, `.tsv`), symlink target verified (including macOS `/var` → `/private/var` expansion), max 10 MiB, strictly restricted to allowlisted user directories (`Downloads`, `Desktop`, `Documents`, system temp, or `TENANTMANAGER_BANK_IMPORT_ALLOWED_DIRS`) and explicitly blocking `<LocalApplicationData>/TenantManager`, `~/.ssh`, `~/.gnupg`, `~/.aws`, `~/.kube`, `/etc`, `/private/etc`, `/System`, `/var/root`. Distinguishes OS/macOS TCC permission denials (`os_permission_denied`) from missing files (`file_not_found`), and declares macOS folder usage descriptions in `assets/Info.plist`.

## 3. Adaptive Spreadsheet Parsing & Dynamic Column Mapping
- **No Fixed Bank Template (`BankSpreadsheetReader` + `BankColumnMappingDetector`):**
  - Dependency-free `.xlsx` (OpenXML `ZipArchive` + `XDocument` with `DtdProcessing.Prohibit`, 40 MiB uncompressed XML cap, 20 sheets / 10,000 rows max, Excel 1900 serial date decoding) and `.csv`/`.tsv` (auto-detecting `;`, `,`, `\t` and RFC-4180 quoting).
  - Scans rows 1..25 to locate non-initial header rows (e.g., row 5) and supports explicit `headerRowIndex` and `mappingOverrideJson` overrides.
  - Handles duplicate column names (e.g., two `Divisa` columns — preferring the one adjacent to `Importe`), missing optional columns, single signed `Amount` vs. split `Debit`/`Credit` columns, and European/US numeric and date formats.
- **Explicit Local Mapping Persistence (`BankColumnMappingStore`):**
  - Stored in `<LocalApplicationData>/TenantManager/bank-import-mappings.json` (overridable via `TENANTMANAGER_BANK_MAPPINGS_FILE`), strictly separate from SQLite, with `0600` permissions on macOS/Linux.
  - Saved **only** via explicit `SaveMapping(...)` / `save_bank_column_mapping(..., confirmSave: true)`; validates column index bounds and essential columns, and rejects IBANs, raw account numbers, and personal email addresses (stores only profile name, header signature, normalized header names, and column indices).
  - Matching `HeaderSignature` reuses a unique saved mapping cleanly; drifted/unrecognized/conflicting headers always set `MappingNeedsReview = true`.

## 4. Owner Decisions & Domain Rules (`BankImportPreviewService`)
1. **Operation Date Default & Date Consistency Check:** Uses operation date by default; preserves value date and raw cell strings (`RawOperationDate`, `RawValueDate`) as metadata; supports both Excel 1900 and 1904 date systems; never invents utility consumption periods or invoice issue dates and **never alters dates automatically**. Only pre-header rows with explicit generation/report-date cues (never filenames or arbitrary filter ranges) populate `StatementGeneratedDate` and `StatementGeneratedDateSource`; rows whose operation date exceeds it are flagged with an explicit review warning including provenance.
2. **Editable Operational Period:** Proposes the calendar `(Year, Month)` of the operation date (falling back to value date with a review warning if operation date is absent), overridable globally (`targetOperationalYear`/`targetOperationalMonth`) or per row (`rowPeriodOverridesJson`) in preview.
3. **Non-EUR Preservation:** Non-EUR movements are preserved with exact amount and original currency (`IsNonEur = true`, `NeedsReview = true`, classified as `Ambiguous`) and are **never** converted or treated as EUR automatically.
4. **Movement Classification & Opposite-Sign Reversal Pairs:** Distinguishes `CandidateExpense`, `IncomeOrCredit`, `InternalTransfer`, `RefundOrReversal`, and `Ambiguous`. Opposite-sign movements with matching amount, currency, overlapping merchant/concept tokens, and dates within ±5 days are flagged via `PotentialReversalPairs` (`NeedsReview = true`) without forcing automatic reclassification.
5. **Whole-Word Evidence-Based Category Matching & Property Relevance:** Strictly scoped to `propertyId`. Categories are matched strictly by whole-word tokens (excluding generic stop-words like `gasto`/`gastos`/`comision`/`tarjeta` so `"gas"` never matches `"Gastos de escalera"`) and include `CategoryMatchReason`. Every row carries `PropertyRelevance` (`LikelyPropertyExpense`, `UncertainRequiresReview`, `NotAnExpense`) and `PropertyRelevanceReason` so mixed personal/property statements never assume all debits belong to the property. Optional `relevanceFilter` (`All` default — never hides rows silently) allows explicit view filtering while preserving `TotalDataRows`.
6. **Evidence-Graded Probable Duplicates (Never Silent Discard):** Grades matches as `Strong` (same month/date + concept overlap), `Moderate` (adjacent month or different date + concept overlap), or `WeakAmountOnly` (same month/date, concepts differ — explicitly labeled as weak coincidence, not certainty). Unrelated concepts in adjacent months are not flagged as DB duplicates. All rows are always preserved.
7. **Traceability:** Every row exposes `SourceSheet`, 1-based `SourceRowIndex`, and a deterministic `RowFingerprint` (SHA-256 prefix) without exposing raw account numbers.

## 5. MCP Tool Surface (`TenantManager.Mcp`)
- **Strictly Read-Only Tools (`ReadOnly = true`, `Destructive = false`, `OpenWorld = false`):**
  - `list_expense_categories`: returns `(id, name, isChargeable)`.
  - `list_expenses(propertyId, year?, month?)`: returns property-scoped expenses with category metadata.
  - `preview_bank_statement_import(...)`: returns full structured `BankImportPreviewResult` (zero SQLite writes, zero mapping file writes).
  - `list_bank_column_mappings`: lists confirmed local column mapping profiles from local configuration outside SQLite.
- **Explicit Local-Config Save Tool (`ReadOnly = false`, `Destructive = false`, `OpenWorld = false`):**
  - `save_bank_column_mapping(profileName, normalizedHeadersJson, mappingJson, confirmSave)`: explicitly saves a user-confirmed column mapping profile to the `0600` local configuration file outside SQLite. Requires `confirmSave = true`, validates index bounds/essential columns, rejects IBANs/account numbers/emails, **never** opens or writes SQLite, and remains strictly bound to the running `TenantManager.App` lifecycle (`--bridge` returns `-32001` when closed).
