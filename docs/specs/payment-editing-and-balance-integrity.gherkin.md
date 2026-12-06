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
