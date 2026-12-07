Feature: Historical Payment Editing Integrity and Non-Self-Including Balance (Issue #1)
  As a property owner
  I want opening or editing existing payments to preserve recorded amounts and dates, and balance calculations to exclude the payment being edited
  So that actual received payments and historical records are never silently overwritten or double-counted

  Background:
    Given an in-memory SQLite database with a fictitious property "Property A" and tenant "Tenant One"

  Scenario: First open of a Paid payment with a prior credit balance preserves stored PaidAmount
    Given a saved payment for 2026-11 with Rent 320.00, Expense 0.00, Paid 330.00, Status Paid
    And a saved payment for 2026-12 with Rent 320.00, Expense 55.76, Paid 375.76, Status Paid
    When a fresh MonthlyPaymentListViewModel loads payments and opens 2026-12 for editing
    Then EditExpectedRentAmount is 320.00
    And EditExpectedExpenseAmount is 55.76
    And EditPaidAmount remains 375.76
    And EditStatus is Paid

  Scenario: First open of a Paid payment with its own overpayment preserves stored PaidAmount
    Given a saved payment for 2026-12 with Rent 320.00, Expense 55.76, Paid 385.76, Status Paid
    When a fresh MonthlyPaymentListViewModel loads payments and opens 2026-12 for editing
    Then EditPaidAmount remains 385.76

  Scenario: Opening a Paid payment after viewing a Partial payment preserves stored PaidAmount
    Given a saved payment for 2026-11 with Rent 320.00, Expense 0.00, Paid 200.00, Status Partial
    And a saved payment for 2026-12 with Rent 320.00, Expense 55.76, Paid 375.76, Status Paid
    When the user opens 2026-11 and then opens 2026-12 for editing
    Then EditPaidAmount for 2026-12 remains 375.76

  Scenario: Opening an existing payment with null PaidDate preserves null PaidDate
    Given a saved payment for 2026-12 with Rent 320.00, Expense 0.00, Paid 320.00, Status Paid and PaidDate null
    When a fresh MonthlyPaymentListViewModel loads payments and opens 2026-12 for editing
    Then EditPaidDate remains null

  Scenario: Balance calculation excludes the payment currently being edited
    Given a saved payment P1 for 2026-11 with Rent 320.00, Expense 0.00, Paid 330.00, Status Paid
    And a saved payment P2 for 2026-12 with Rent 320.00, Expense 55.76, Paid 320.00, Status Partial
    When calculating tenant balance excluding P2
    Then the prior balance is +10.00
    And the suggested paid amount for 320.00 + 55.76 is 365.76
    And calculating tenant balance with only P2 present and excluding P2 returns 0.00

  Scenario: Switching an existing Partial payment to Paid does not double-count shortfall or silently overwrite received amount
    Given a saved payment for 2026-12 with Rent 320.00, Expense 55.76, Paid 320.00, Status Partial
    When the user opens 2026-12 for editing and changes EditStatus from Partial to Paid
    Then EditPaidAmount remains 320.00 and is not overwritten to 431.52
    And the user can explicitly edit EditPaidAmount to 375.76 and save

  Scenario: Switching status on a pending or new payment respects a manually entered PaidAmount
    Given an active contract with Rent 320.00 and a pending payment for 2026-12
    When the user opens Collect Pending for 2026-12
    And manually changes EditPaidAmount to 300.00
    And switches EditStatus to Partial and back to Paid
    Then EditPaidAmount remains 300.00

  Scenario: Registering a pending payment applies credit and debt balances accurately
    Given a tenant with a prior credit balance of +10.00 in Property A
    When the user opens Collect Pending for a 320.00 + 55.76 month
    Then EditPaidAmount is suggested as 365.76
    Given another tenant with a prior debt balance of -20.00 in Property A
    When the user opens Collect Pending for a 320.00 + 55.76 month
    Then EditPaidAmount is suggested as 395.76

  Scenario: New manual payment proposes rent, expenses, and non-negative suggested total without overwriting manual edits
    Given a tenant with an active Variable 50% contract (rent 320.00) and a chargeable previous-month invoice of 111.52
    When the user opens New Payment and selects that tenant for the current month
    Then EditExpectedRentAmount is proposed as 320.00, EditExpectedExpenseAmount as 55.76, EditSubtotal as 375.76, and EditPaidAmount as 375.76
    When the user manually edits EditPaidAmount to 300.00 and then changes EditExpectedExpenseAmount to 70.00
    Then EditSubtotal updates to 390.00 and EditSuggestedPaidAmount to 390.00
    And EditPaidAmount remains 300.00

  Scenario: Excess credit never proposes a negative payable amount and explicit actions work on historical payments
    Given a tenant with a prior credit balance of +500.00
    When the user opens New Payment for a 320.00 month
    Then EditSuggestedPaidAmount is 0.00 (never negative)
    And when editing a historical payment saved with Expense 0.00 the user can invoke ProposeExpenses and ApplySuggestedPaidAmount explicitly

  Scenario: Duplicate payment conflict shows a visible error instead of closing silently
    Given a payment already exists for Tenant A in the current month
    When the user attempts to save another New Payment for Tenant A in the same month
    Then the form stays open and SaveErrorMessage is non-empty

  Scenario: Excess credit 400 covers 320 charge with 0 suggested and carries 80 to the next month
    Given a tenant with a +400.00 credit from month M-1
    When the user registers month M with ExpectedRent 320.00 and ExpectedExpense 0.00
    Then EditSuggestedPaidAmount is 0.00, EditCreditAppliedAmount is 320.00, and EditRemainingCreditAmount is 80.00
    When month M is saved with PaidAmount 0.00 and Status Paid
    And the user opens month M+1 with ExpectedRent 320.00
    Then EditPriorBalance is +80.00, EditCreditAppliedAmount is 80.00, EditRemainingCreditAmount is 0.00, and EditSuggestedPaidAmount is 240.00

  Scenario: Point-in-time historical balance for March excludes March and April accrual periods
    Given a tenant with payments in February (+50.00 credit), March (0.00), and April (+100.00 credit paid early in March)
    When the user opens or evaluates March
    Then EditPriorBalance is +50.00 (including only periods strictly before March, ordered by accrual Year/Month)
