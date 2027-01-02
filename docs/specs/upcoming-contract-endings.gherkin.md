# Upcoming contract endings

The Dashboard lists contracts of the active property that end within the next 60 days.

```gherkin
Feature: Upcoming contract endings on the Dashboard

  Scenario: Contracts ending within 60 calendar days
    Given active contracts ending today, in 60 days and in 61 days
    When the Dashboard loads
    Then the contracts ending today and in 60 days are listed, soonest first
    And each row shows tenant, room or garage spot, end date and days left

  Scenario: An extension moves the end date
    Given a contract whose extension ends after the 60-day window
    Then the contract is not listed

  Scenario: The tenant already has a later contract for the same unit
    Given another contract for the same tenant and unit starts by the day after the end date
    And it ends later or has no end date
    Then the ending contract is not listed

  Scenario: Contracts that are not relevant
    Then expired contracts, contracts without an end date and other properties are not listed

  Scenario: Nothing ends soon
    Then a short message says that no contracts end in the next 60 days
```
