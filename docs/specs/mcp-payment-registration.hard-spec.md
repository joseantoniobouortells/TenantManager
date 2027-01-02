# Hard Specification — Confirmed Payment Registration via Local MCP (Issue #12)

## 1. Goal and boundaries
Register a rent payment in `MonthlyPayments` from a local MCP client. Nothing is written until the user accepts the proposal in a window of `TenantManager.App`.

Out of scope: editing or deleting payments, several payments in one proposal, payments read from a bank statement, schema changes and new packages.

The flow, the states, the expiry, the single use and the audit are those of `mcp-expense-registration.hard-spec.md`. This document describes only what is specific to payments.

## 2. Owner decisions (2027-01-01)
1. A new payment of a partially paid month is added to what was already paid. A paid month is refused.
2. An amount greater than what is pending is refused, unless the client states that the user confirms it.
3. Payments have their own permission in Settings, separate from expenses and disabled by default. Both share the expiry time.
4. Credit from previous months counts for the month. Debt from other months does not: the payment is for the month that the user indicates.
5. If the expenses of the month need a manual review, the payment is refused and has to be registered in the application.

## 3. Architecture
- **`TenantManager.Core/Services/PaymentRegistration`** holds validation, proposals, commit and audit. The expected amounts come from the services in `Services/Payments`, the same ones that the application uses.
- **`TenantManager.App`** owns the writable database access, the setting and the confirmation window.
- **`TenantManager.Mcp`** is a thin adapter. Its tools receive only `IPaymentProposalCoordinator`, which cannot accept a proposal. Without the open application they return `write_unavailable`.

## 4. Proposals
- The client sends property, tenant, year, month, amount, payment date, optional notes and `allowExcess`. Any other field is refused, so the client can never send the expected amounts.
- **Validation:** existing active property; tenant of that property; year from 2000 to 2100; month from 1 to 12; EUR amount greater than zero, with at most two decimals; payment date not in the future; a contract that covers the month.
- **Stored payment of the same tenant and month:**

| Stored payment | Result |
|---|---|
| None, or pending | The month is completed, without creating a second record |
| Partial | The amount is added. The stored expected amounts do not change |
| Paid or waived | Refused |
| More than one, in another property or with an unsupported status | Refused; it has to be reviewed in the application |

- **Status after the payment:** the same as when it is registered by hand.
- **Notes:** new notes are added to the stored ones. The payment date becomes the new one.
- **Month without invoices:** if the contract has variable expenses and no chargeable invoice exists for the month, the proposal and the window say that the expenses are 0 EUR and that the month may become paid without them. There is no notice when an invoice would not change the amount.
- The proposal shows the same as the window: expected rent and expenses, credit applied, paid, pending and status before and after, excess, notices and expiry time. All of it is part of the digest.

## 5. Commit
1. The user presses the accept button in the window before expiry.
2. Inside one transaction, the service repeats the checks of the permission, expiry, digest and data.
3. If the stored payment, the contract, the expected amounts or the invoices changed since the proposal, the state is `conflict` and nothing is written.
4. Only one proposal can await confirmation at a time, of expenses or of payments.

## 6. Audit file
`payment-registration-audit.jsonl`, in the same folder as the audit of expenses. It contains time, identifiers, digest and outcome. Never names, amounts or notes.

## 7. Application
- **Settings, MCP section:** switch "Allow registering payments via MCP", disabled by default. It takes effect without restarting the server.
- **Confirmation window:** closing it rejects the proposal. The excess and the notices are highlighted.
- After registering, Payments and the Dashboard refresh. An open payment form updates the balance it shows and keeps what was written.
- Spanish and English texts.

## 8. MCP tools
`propose_payment`, `request_payment_registration` and `get_payment_registration_status`. Parameters, results and error codes are in `docs/mcp-server.md`, section 6.

## 9. Tests
Only temporary fictitious databases, audit files and settings. They cover each rule, isolation between properties, two simultaneous confirmations and a failure while saving. A payment registered this way leaves the same data and balance as one entered by hand.
