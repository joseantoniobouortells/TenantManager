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

  Scenario: The month is stated without a year
    Given today is in January 2027
    When the user asks for the charge of December
    Then December 2026 is used, whatever year the model returns
    And without a year the latest occurrence of the month is used, up to the next calendar month

  Scenario Outline: A follow-up keeps the tenant of the previous explanation
    Given the previous answer explained a charge of Laura Gomez
    When the user asks "<question>" and the model returns no tenant
    Then the requested month of Laura Gomez is explained without asking who it is for

    Examples:
      | question                |
      | ¿Y la del mes pasado?   |
      | ¿Y la de noviembre?     |
      | And last month's?       |

  Scenario: A follow-up states a month without a year
    Given the previous answer explained March 2025
    When the user asks for April in a follow-up
    Then the April closest to the explained month is used

  Scenario Outline: The previous or next charge after an explanation
    Given the previous answer explained the December 2026 charge of Laura Gomez
    When the user asks "<question>"
    Then the charge of <month> of Laura Gomez is explained

    Examples:
      | question                    | month         |
      | ¿Y la cuota anterior?       | November 2026 |
      | ¿Y la siguiente?            | January 2027  |
      | ¿Y la cuota pasada?         | November 2026 |
      | ¿Y la cuota que viene?      | January 2027  |
      | And the last charge?        | November 2026 |
      | Explícame la cuota anterior | November 2026 |
      | Explain the next charge     | January 2027  |

  Scenario Outline: The previous or next charge without an earlier explanation
    Given today is in January 2027 and no charge was explained before
    When the user asks "<question>"
    Then the charge of <month> of Laura Gomez is explained

    Examples:
      | question                                   | month         |
      | Explícame la cuota anterior de Laura Gomez | December 2026 |
      | Explain Laura Gomez's next charge          | February 2027 |

  Scenario: The last month always counts from today
    Given today is in January 2027 and the previous answer explained March 2025
    When the user asks "¿Y la del mes pasado?"
    Then December 2026 is explained

  Scenario: A follow-up names another tenant
    Then the named tenant is used, never the previous one
    And an unknown or ambiguous name asks for clarification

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
