Feature: Adaptive bank statement import preview (read-only)
  As a property owner using TenantManager with an MCP client
  I want to preview bank statement exports from different banks without writing to the database
  So that I can review column mappings, classifications, currencies, operational months, and probable duplicates before any future registration

  Scenario: Multi-sheet Excel export with non-initial headers, duplicate currency columns, and mixed movement types
    Given a fictitious TenantManager database with Property A, Property B, and expense categories
    And a synthetic .xlsx statement with a summary sheet and a movements sheet whose headers start on row 5 with duplicate Divisa columns
    When preview_bank_statement_import is invoked for Property A with a per-row operational period override
    Then the movements sheet and row 5 header are detected automatically
    And operation date is used by default while value date is preserved as additional metadata
    And the overridden row reflects the requested operational year and month
    And expenses, incomes, internal transfers, and refunds are classified distinctly
    And non-EUR movements are kept in their original currency and flagged for review without conversion
    And probable duplicates against Property A expenses and within the same file are flagged without discarding any row
    And expenses belonging to Property B are never matched or leaked
    And the SQLite database SHA-256 remains unchanged

  Scenario: Alternative bank CSV format with split debit/credit columns, multiple accounts, and explicit saved mapping reuse
    Given a synthetic CSV export using semicolon delimiters, separate Debit and Credit columns, and two distinct account labels
    When preview_bank_statement_import runs before any mapping is saved
    Then debit and credit amounts are parsed with the correct signs and all rows are flagged for multi-account property review
    And no local mapping file is created automatically during preview
    When the user explicitly saves the confirmed column mapping without IBANs or account numbers
    Then the mapping is stored in local configuration with 0600 permissions outside SQLite
    And a subsequent preview with identical headers reuses the saved mapping cleanly
    And a subsequent preview with drifted or missing headers requests explicit mapping review

  Scenario: File access guard and app-open-only MCP enforcement
    Given LocalMcpHttpServer is running with a persistent pairing token and a --bridge client is connected
    When preview_bank_statement_import is called with a relative path, disallowed extension (.db), or blocked sensitive directory
    Then the tool rejects the request with a clear error code without reading the file
    When preview_bank_statement_import is called with valid portable fileContentBase64 and fileName
    Then it returns a complete read-only preview without requiring a shared filesystem path
    When TenantManager.App closes
    Then subsequent --bridge calls fail with JSON-RPC error -32001 and access zero data

  Scenario: Explicit MCP saving, reuse, and drift detection for bank column mapping profiles
    Given LocalMcpHttpServer is running and a --bridge client previews a statement with duplicate headers
    When save_bank_column_mapping is called with confirmSave=false or with an IBAN in profileName
    Then the request is rejected and no local mapping file is written
    When save_bank_column_mapping is called with confirmSave=true and valid structural headers and indices
    Then the profile is saved to the 0600 local configuration file outside SQLite
    And list_bank_column_mappings returns the saved profile
    And a subsequent preview of a second compatible file reuses the saved profile without requiring review
    And a subsequent preview of a file with drifted headers ignores the saved profile and requests review
    And the SQLite database SHA-256 remains unchanged throughout the entire workflow

  Scenario: Mixed personal and property statement prevents weak category false positives, flags reversal pairs and future dates, and grades duplicate strength
    Given a fictitious property with categories including "Gastos de escalera" and "Electricity"
    And a statement generated on 06/12/2026 containing hospitality charges, a card fee, a community staircase charge, an opposite-sign merchant pair, an unrelated matching-amount charge, and a row dated 07/12/2026
    When preview_bank_statement_import runs with default relevanceFilter=All
    Then hospitality and card fee rows are not assigned "Gastos de escalera" and are marked UncertainRequiresReview
    And the opposite-sign pair is flagged via PotentialReversalPairs on both rows without forcing reclassification
    And amount-only coincidences with different concepts are graded WeakAmountOnly while matching-concept duplicates are graded Strong
    And the 07/12/2026 row keeps its unaltered date while flagging a warning against StatementGeneratedDate 2026-12-06
    And all rows are returned unless the user explicitly passes relevanceFilter=LikelyPropertyExpense

  Scenario: OS permission denial is distinguished from missing files and non-generation dates are never treated as generation dates
    Given a file or parent directory whose OS permissions deny read access
    When BankImportFileAccessGuard loads the local path
    Then it returns os_permission_denied with actionable guidance instead of file_not_found
    Given a statement whose filename or pre-header filter range contains a date without an explicit generation cue
    When preview_bank_statement_import runs
    Then StatementGeneratedDate remains null and no false future-date warning is emitted
