# Confirmed payment registration via local MCP

Rules in `mcp-payment-registration.hard-spec.md`.

```gherkin
Feature: Register rent payments from an MCP client with confirmation in the application

  Background:
    Given a fictitious property with a tenant and a contract that covers the month
    And registering payments through MCP is enabled in Settings

  Scenario: Complete payment
    Given a month with 300.00 EUR of rent and 79.77 EUR of expenses
    When a payment of 379.77 EUR is confirmed in the conversation and in the application
    Then the month is paid and nothing is pending

  Scenario: Partial payment and the rest
    Given a month with 365.00 EUR pending
    When a payment of 200.00 EUR is registered
    Then the month is partially paid and 165.00 EUR are pending
    When a payment of 165.00 EUR is registered for the same month
    Then the same record has 365.00 EUR paid and its status is paid

  Scenario: The month is already paid or waived
    When another payment is proposed for that month
    Then it is refused and nothing is written

  Scenario: The amount is greater than what is pending
    When the client does not state that the user confirms the excess
    Then the proposal is refused
    When the client states it
    Then the proposal and the window show the excess

  Scenario: Credit from previous months
    Given a tenant with 10.00 EUR of credit and a month of 300.00 EUR
    Then the proposal shows the credit and 290.00 EUR pending

  Scenario: Month without invoices
    Given a contract with variable expenses and a month without chargeable invoices
    Then the proposal and the window say that the expenses are 0 EUR

  Scenario: Data changed after the proposal
    Given the payment, the contract or the invoices of the month changed after the proposal
    When the user accepts
    Then the result is a conflict and nothing is written

  Scenario: The permission is disabled
    Given only the permission for expenses is enabled
    When the client proposes a payment
    Then it receives write_disabled

  Scenario: The user does not accept
    When the user cancels or closes the window
    Then the proposal is rejected and nothing is written

  Scenario: The client sends the expected amounts
    When the proposal includes a field that is not accepted
    Then it is refused
```
