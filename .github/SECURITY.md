# Security policy

## Supported versions

Only the [latest release](https://github.com/joseantoniobouortells/TenantManager/releases/latest) receives security fixes.

## Reporting a vulnerability

Do not open a public issue. Write to joseantoniobou@icloud.com with:

- The version and operating system.
- The steps to reproduce the problem and its possible impact.

Do not send real databases, contracts or tenant data. Use made-up data to show the problem.

This is a personal project, so there is no guaranteed response time. Please allow time for a fix before publishing the details.

## Scope

Tenant Manager stores its data locally, in a SQLite database that the application does not encrypt. Anyone with access to your user account on the computer can read it, so protect the account and the disk.
