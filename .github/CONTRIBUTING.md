# Contributing to Tenant Manager

Thank you for your interest. This is a personal project maintained in spare time, so replies may take a while.

## Never share real data

This repository is public and the application handles personal data. Do not include any of the following in issues, pull requests, commits, tests or screenshots:

- Names, phone numbers, email addresses or bank details of real people.
- Database files (`*.db`, `*.sqlite`), contracts, invoices or bank statements.

Use made-up names and amounts instead.

## Reporting bugs and suggesting changes

Open an [issue](https://github.com/joseantoniobouortells/TenantManager/issues/new/choose) and check first that it has not been reported. Report security problems as described in the [security policy](SECURITY.md), not in a public issue.

## Proposing code

1. For anything larger than a small fix, open an issue first so that we can agree on the approach.
2. Create a branch from `development` and open the pull request against `development`.
3. Install the .NET 10 SDK, then build and test:

   ```bash
   dotnet build TenantManager.sln
   dotnet test
   ```

4. Add or update tests when behavior changes.

## Project rules

- Business logic goes in `TenantManager.Core`, which must not depend on Avalonia. The interface goes in `TenantManager.App`.
- Database changes need an EF Core migration.
- Tests use fictitious data and temporary or in-memory databases.
- Text shown to the user must exist in English and Spanish.
- Specifications live in `docs/specs/`. Update them together with the behavior they describe.
- Write commit messages in English and explain what changes and why.

By taking part, you agree to follow the [code of conduct](CODE_OF_CONDUCT.md). Contributions are published under the [MIT License](../LICENSE).
