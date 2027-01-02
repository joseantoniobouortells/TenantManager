# CSV export of payments and expenses

The Payments and Expenses views can save their visible list as a CSV file.

```gherkin
Feature: Export visible lists to CSV

  Scenario: Export the visible rows
    Given a list with filters applied
    When the user exports it and chooses a location
    Then the file contains only the visible rows, in the same order
    And headers use the language of the application

  Scenario: Pending charges in Payments
    Then only saved payments are exported
    And calculated pending charges are not included

  Scenario: Format for spreadsheets
    Then the file is UTF-8 with a byte order mark
    And the delimiter is a semicolon with a decimal comma in Spanish
    And the delimiter is a comma with a decimal point in English
    And dates use yyyy-MM-dd

  Scenario: Values with special characters
    Then delimiters, quotes and line breaks are escaped
    And text starting with =, +, - or @ cannot run as a spreadsheet formula
    And negative amounts remain numeric

  Scenario: Empty list
    Then the export button is disabled

  Scenario: The user cancels or the file cannot be written
    Then no data changes and a write error is shown in the view
```
