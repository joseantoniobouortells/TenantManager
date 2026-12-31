# Assistant charge explanation

The local assistant explains how a tenant's monthly charge is calculated. The model only interprets the question; `ChargeExplanationService` provides every amount and Core formats the answer.

```gherkin
Feature: Explain a monthly charge in the assistant

  Background:
    Given an active property with fictitious tenants, contracts and expenses

  Scenario Outline: Explain a charge in the language of the question
    When the user asks "<question>"
    Then the answer shows rent, each expense line, prior balance and suggested payment
    And every amount matches ChargeExplanationService
    And the answer is in <language>

    Examples:
      | question                                       | language |
      | Explícame la cuota de diciembre de Laura Gomez | Spanish  |
      | Explain Laura Gomez's December charge          | English  |

  Scenario: The period is missing
    When the user asks to explain a tenant's charge without a month
    Then the current month is used and the answer names it

  Scenario: The tenant is missing or ambiguous
    When the tenant cannot be identified as exactly one person
    Then the assistant asks for clarification and shows no amounts

  Scenario: The tenant belongs to another property
    When the user asks about a tenant of an inactive property
    Then the tenant is reported as not found and no data from that property is shown

  Scenario: There is no active contract in the period
    Then the assistant says so and does not invent an amount

  Scenario: Partial coverage in the previous month
    Then the answer includes the notice that expenses need a manual review

  Scenario: A payment is already saved for the period
    Then the answer separates the saved payment from any recalculation

  Scenario: Read-only behavior
    When any charge is explained
    Then no record is created or changed
```
