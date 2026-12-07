# Hard-Spec: Payment Historical Editing Integrity & Non-Self-Including Balance (Issue #1)

## 1. Scope & Problem Statement
This specification defines the required behavior for **GitHub Issue #1** (`joseantoniobouortells/TenantManager#1`):

1. **Silent overwrite on opening an existing payment:** Because `PaymentStatus` defines `Paid = 1` and `Partial = 2`, the private backing field `_editStatus` in `MonthlyPaymentListViewModel` defaults to `0`. Calling `EditStatus = _editingPayment.Status` inside `EditPayment()` triggers the `EditStatus` property setter whenever `_editStatus` differs from the opened payment's status (always on first open, and whenever switching between `Partial` and `Paid`), silently overwriting `EditPaidAmount` (and `EditPaidDate` if `null`).
2. **Self-inclusion in balance calculation:** `GetTenantBalance(int tenantId)` sums every `MonthlyPayment` row for the tenant in the current property, including the payment currently being edited. This causes double-counting on `Partial → Paid` transitions and self-subtraction when reopening an overpaid `Paid` record.
3. **Destructive status transitions:** Changing `EditStatus` on an existing historical payment or after the user manually entered `EditPaidAmount` silently overwrites the actual received amount.

### Out of Scope for This Spec
- Issues `#2`–`#6` (variable expense category overrides in pending payments, consecutive extension first-month expense calculation, automatic rent/expense proposal and balance UI breakdown in New Payment / Collect Pending, Dashboard auto-repair removal, Core variable expense centralization & rounding, and saving overrides on new contracts).
- Automatic migration or recalculation of existing `MonthlyPayments` rows in the database.

---

## 2. Architecture (Core vs. App)
Per `AGENTS.md` Rule 9, reusable balance calculation logic must reside in `TenantManager.Core` with **no Avalonia or UI dependencies**.

### 2.1. `TenantBalanceCalculator` (`TenantManager.Core`)
Location: `src/TenantManager.Core/Services/Payments/TenantBalanceCalculator.cs`

Pure, deterministic service exposing:
- `decimal CalculateBalance(IEnumerable<MonthlyPayment> payments, int tenantId, int propertyId, int? excludePaymentId = null)`
  - Filters `payments` to `p.TenantId == tenantId && p.PropertyId == propertyId`.
  - When `excludePaymentId.HasValue`, excludes `p.Id == excludePaymentId.Value`.
  - Returns `SUM(p.PaidAmount) - SUM(p.ExpectedRentAmount + p.ExpectedExpenseAmount)`.
  - Sign convention (preserved from existing behavior):
    - Positive (`> 0`): credit in the tenant's favor (prior overpayment).
    - Negative (`< 0`): debt owed by the tenant (prior underpayment).
    - Zero (`0`): settled balance.
- `decimal CalculateSuggestedPaidAmount(decimal expectedRentAmount, decimal expectedExpenseAmount, decimal priorBalance)`
  - Returns `(expectedRentAmount + expectedExpenseAmount) - priorBalance`.

---

## 3. ViewModel Behavior (`MonthlyPaymentListViewModel`)

### 3.1. Form Loading Guard & Direct Backing-Field Assignment
- `MonthlyPaymentListViewModel` must maintain form-lifecycle flags:
  - `_isLoadingForm`: set to `true` while populating fields in `EditPayment()`, `StartRegisterPending()`, `StartNewPayment()`, and `CancelEdit()`, and restored to `false` in a `finally` block.
  - `_isAutoUpdatingPaidAmount`: set to `true` only while programmatic auto-suggestion assigns `EditPaidAmount`.
  - `_isPaidAmountManuallyEdited`: reset to `false` on loading a form; set to `true` whenever `EditPaidAmount` is changed while `!_isLoadingForm && !_isAutoUpdatingPaidAmount`.
- `EditPayment()` must assign `_editStatus = _editingPayment.Status` directly (not through the `EditStatus` setter) and raise `OnPropertyChanged(nameof(EditStatus))` and `OnPropertyChanged(nameof(IsPaidAmountEnabled))`.
- Opening any existing payment (`EditPayment()`) **must preserve verbatim**:
  - `EditExpectedRentAmount == _editingPayment.ExpectedRentAmount`
  - `EditExpectedExpenseAmount == _editingPayment.ExpectedExpenseAmount`
  - `EditPaidAmount == _editingPayment.PaidAmount`
  - `EditStatus == _editingPayment.Status`
  - `EditPaidDate == (_editingPayment.PaidDate is DateTime pd ? new DateTimeOffset(pd) : null)` (preserving `null` when stored as `null`)
  - `EditNotes == _editingPayment.Notes`

### 3.2. Balance Calculation Exclusion (`GetTenantBalance`)
- `MonthlyPaymentListViewModel` must delegate balance computation to `TenantBalanceCalculator.CalculateBalance`, passing `excludePaymentId: _editingPayment?.Id` whenever a payment is being edited (or an explicit `excludePaymentId` parameter in `GetTenantBalance(int tenantId, int? excludePaymentId = null)`).
- Registering a pending payment (`StartRegisterPending`, where `_editingPayment == null`) passes `excludePaymentId: null` and computes `EditPaidAmount` using `TenantBalanceCalculator.CalculateSuggestedPaidAmount`.

### 3.3. Safe Status Transitions (`EditStatus` setter)
When `EditStatus` changes interactively (`!_isLoadingForm`):
1. **Editing an existing historical payment (`_editingPayment != null`):**
   - Must **never** silently overwrite `EditPaidAmount` (neither on `Partial → Paid` nor on `Paid → Partial`). The stored actual received amount (or any manual edit made by the user) is preserved.
   - Must **never** silently overwrite an existing `EditPaidDate`, and must not fabricate a `PaidDate` on load.
   - The user can explicitly edit `EditPaidAmount` and `EditPaidDate` before saving.
2. **Creating a new or registering a pending payment (`_editingPayment == null`):**
   - If `_isPaidAmountManuallyEdited` is `true`, changing `EditStatus` must **preserve** the user's manually entered `EditPaidAmount`.
   - If `_isPaidAmountManuallyEdited` is `false`:
     - On `PaymentStatus.Paid`: suggests `TenantBalanceCalculator.CalculateSuggestedPaidAmount(EditExpectedRentAmount, EditExpectedExpenseAmount, balance)` (setting `EditPaidDate = DateTimeOffset.Now` only if `null`).
     - On `PaymentStatus.Partial`: updates `EditPaidAmount` only if `EditPaidAmount == 0 || EditPaidAmount == expectedTotal` (setting `EditPaidDate = DateTimeOffset.Now` only if `null`).
3. Always notifies `IsPaidAmountEnabled`.

### 3.4. Historical Database Integrity
- No existing `MonthlyPayment` row is modified unless the user explicitly clicks Save (`SavePaymentCommand`).
- No EF Core migration or background data repair is executed.

---

## 4. Approved Balance Rules (07-12-2026) and Remaining Open Nuances
1. **Point-in-time historical balance by accrual period (APPROVED 07-12-2026):**
   - When computing the prior balance reference for a billing period `(targetYear, targetMonth)` (e.g., March `2026-03`), `TenantBalanceCalculator.CalculateBalance(..., beforeYear, beforeMonth)` includes **only** persisted payments of the same `(tenantId, propertyId)` with strictly earlier accrual periods: `p.Year < beforeYear || (p.Year == beforeYear && p.Month < beforeMonth)`.
   - The target month itself (`== (beforeYear, beforeMonth)`) and any chronologically later months (`> (beforeYear, beforeMonth)`) are strictly excluded.
   - **Accrual period vs. payment date convention:** ordering uses `(Year, Month)` (the accrual/billing month of the obligation), **not** `PaidDate` (effective date cash was received). Thus a late payment for February paid on March 2nd still counts toward March's prior balance, while an advance payment for April paid on March 28th does not distort March's prior balance.
2. **Credit balance exceeding the monthly charge (APPROVED 07-12-2026):**
   - Example: `priorBalance = +400.00 €`, `subtotal = 320.00 €` → `SuggestedPaidAmount = 0.00 €`, `CreditAppliedAmount = 320.00 €`, `RemainingCreditAmount = 80.00 €`.
   - `TenantBalanceCalculator.CalculateBreakdown` and `MonthlyPaymentListViewModel` expose `EditCreditAppliedAmount` and `EditRemainingCreditAmount` alongside `EditSubtotal`, `EditPriorBalance`, and `EditSuggestedPaidAmount` without altering actually received amounts.
   - When the fully covered month is saved with `ExpectedAmount = 320.00 €` and `PaidAmount = 0.00 €` (preserving `0.00 €` received, protected by Issue `#4`), the cumulative formula over prior periods (`+400.00 - 320.00 = +80.00 €`) carries over the exact `80.00 €` remaining credit to the next month with zero double-consumption (including across partial payments, advance payments, edits, or deletions of earlier payments).
   - **Representation nuance (Open):** Saving a 100% credit-covered month currently uses existing `PaymentStatus.Paid` with `PaidAmount = 0.00` (no new enum status invented without explicit approval).
3. **Per-invoice symmetric rounding (APPROVED 07-12-2026):** Per-invoice rounding with `MidpointRounding.AwayFromZero` (`10.345 -> 10.35`, `-10.345 -> -10.35`, so opposite charges and refunds cancel to `0.00`) is approved in `ExpectedChargeCalculator` (see `expense-overrides.hard-spec.md`). UI entry of negative invoices and full refund workflow remain outside scope.

## 5. Assisted Proposal, Breakdown Visibility, and Explicit Actions (Issue #3)
- **New Manual Payment (`StartNewPayment`):** initializes `EditYear` and `EditMonth` **before** calling `LoadAvailableTenants(null)`. Changing `EditYear` or `EditMonth` in New Payment mode reloads `AvailableTenants`, recalculates point-in-time `EditPriorBalance` for `(EditYear, EditMonth)`, and refreshes the contract proposal when a tenant is selected.
- **Contract-driven proposal:** selecting a tenant/period in New Payment mode delegates to `ExpectedChargeCalculator` (respecting `Fixed`/`Variable`, `ExpenseOverrides`, per-invoice rounding, `PropertyId`, and `M - 1` `Full`/`Partial`/`None` coverage including the P-008 manual review confirmation guard). If no contract covers that period, no rent/expense obligation is invented (`0.00`). If the period is a future month with a `Variable` contract and no previous-month invoices exist yet, expenses stay at `0.00` with a non-blocking informational notice.
- **Visible read-only breakdown:** the payment form exposes `EditSubtotal`, `EditPriorBalance` (point-in-time strictly before `(EditYear, EditMonth)` and excluding `_editingPayment?.Id`), `EditCreditAppliedAmount`, `EditRemainingCreditAmount`, and `EditSuggestedPaidAmount` (`Math.Max(0m, EditSubtotal - EditPriorBalance)`).
- **Assisted update without silent overwrite:** changing `EditExpectedRentAmount` or `EditExpectedExpenseAmount` always refreshes the breakdown. In new/pending payments (`_editingPayment == null`), `EditPaidAmount` updates automatically only while `!_isPaidAmountManuallyEdited`; once manually edited — or in historical edit mode (`_editingPayment != null`) — `EditPaidAmount` is never silently overwritten.
- **Explicit on-demand actions:** `ProposeExpensesCommand` recalculates `EditExpectedExpenseAmount` (and partial-coverage warning if applicable) from `ExpectedChargeCalculator` on demand; `ApplySuggestedPaidAmountCommand` applies `EditSuggestedPaidAmount` to `EditPaidAmount` on demand.
- **Mode-specific form title and duplicate-save warning:** the form displays distinct titles for New Payment, Collect Pending, and Edit Payment, and displays a visible `SaveErrorMessage` instead of silently closing when `SavePayment` hits a `DbUpdateException` unique-key conflict.
