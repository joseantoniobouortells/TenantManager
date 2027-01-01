# Confirmed expense registration via local MCP

Rules in `mcp-expense-registration.hard-spec.md`.

```gherkin
Feature: Register expenses from an MCP client with confirmation in the application

  Background:
    Given a fictitious property with expense categories
    And writing through MCP is enabled in Settings

  Scenario: Register selected statement rows
    Given a proposal with two valid rows of a statement
    When the client requests registration with the user's confirmation
    And the user accepts it in the application window
    Then both expenses are created with the amounts read from the file
    And the status returns their identifiers

  Scenario: Register one expense described in the conversation
    Given a proposal for 45.00 EUR of electricity for December 2026
    When it is confirmed in the conversation and in the application
    Then one expense is created with that category, period and amount

  Scenario: Writing is disabled
    Given writing through MCP is disabled, as it is by default
    When the client proposes or requests a registration
    Then it receives write_disabled and nothing is written

  Scenario: The user does not accept
    When the user cancels or closes the window
    Then the proposal is rejected and nothing is written

  Scenario: The client skips the conversation or changes the content
    When registration is requested without the user's confirmation or with another digest
    Then no window opens and nothing is written

  Scenario: The proposal expires
    Given the expiry time in Settings is 15 minutes
    When 15 minutes have passed, even with the window open
    Then it can no longer be accepted and nothing is written

  Scenario: One row fails
    Given a confirmed proposal with one row that fails while saving
    Then no row is saved
    And the result states which row failed

  Scenario: Data changed after the proposal
    Given a category was deleted or an equal expense was added after the proposal
    When the user accepts
    Then the result is a conflict and nothing is written

  Scenario: Probable duplicates
    Given a row with a strong or moderate duplicate
    Then the proposal is refused unless that duplicate is explicitly accepted
    And two equal charges can be registered when both are accepted

  Scenario: Repeated requests
    Given a registered proposal
    When the client repeats the request
    Then it receives the same identifiers and no expense is added

  Scenario: Rows that cannot be registered
    Then income, internal transfers, refunds, other currencies and rows without category or period are refused

  Scenario: The column mapping contradicts the file
    Given a statement in USD with a currency column
    When the client proposes its rows with a mapping that omits that column
    Then it receives invalid_rows and no proposal is created

  Scenario: The mapping uses a balance column with a longer header
    Given a statement with a column "Saldo contable"
    When the client proposes its rows with that column as the amount
    Then it receives invalid_rows and no proposal is created

  Scenario Outline: Other ways to write a transfer, a refund or a currency
    When the client proposes a row with the text "<text>"
    Then it receives invalid_rows and no proposal is created

    Examples:
      | text                         |
      | Transferencia  entre cuentas |
      | Traspasos                    |
      | Devoluciones                 |
      | 49,07 dólares                |
      | 49,07 US $                   |

  Scenario: An unmapped cell reveals what the movement is
    Given a row whose unmapped cells show a transfer, a refund or an amount in another currency
    When the client proposes that row
    Then it receives invalid_rows and no proposal is created

  Scenario: A EUR charge that shows its original amount in another currency
    Then the statement row is refused
    And the charge can be proposed as a single expense

  Scenario: Another property
    Then categories, duplicates and rows are checked only for the proposal's property

  Scenario: The application closes
    Given a proposal awaiting confirmation
    When the application closes
    Then the proposal is discarded and nothing is written

  Scenario: Audit record
    When a registration finishes
    Then the audit file records identifiers, counts and outcome
    And it contains no concepts, amounts, account numbers or personal names
```
