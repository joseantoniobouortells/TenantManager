<div align="center">

<img src="assets/app-icon.png" alt="" width="96">

# Tenant Manager

**Free, open-source desktop app for landlords who rent by the room or by the property.**<br>
Tenants, contracts, shared bills and rent payments in one place, stored on your own computer.

[![Latest release](https://img.shields.io/github/v/release/joseantoniobouortells/TenantManager)](https://github.com/joseantoniobouortells/TenantManager/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platforms: Windows, macOS, Linux](https://img.shields.io/badge/platform-Windows%20%7C%20macOS%20%7C%20Linux-lightgrey)

**[Download for Windows, macOS or Linux](https://github.com/joseantoniobouortells/TenantManager/releases/latest)**

</div>

![Dashboard with occupancy, payment status, estimated income, income and expenses per month, and pending payments](docs/images/dashboard.png)

## Why Tenant Manager

- **Free.** MIT licensed, with no subscription and no limit on properties or tenants.
- **Local.** Your data lives in a single database file on your computer. There is no account, no cloud and no telemetry.
- **Made for shared homes.** Rent out rooms and garage spots separately, and split each bill between tenants by percentage.
- **Every charge can be explained.** See which bills make up an amount, and what share of each one the tenant pays.

## Features

### Know who owes what

Pending rent is worked out from your active contracts, so you don't have to create charges each month. Record full or partial payments, and credit carries over to the next one. The app can also show a desktop notification when rent is pending.

![Payments screen with one pending payment and the payment history](docs/images/payments.png)

### Explain any charge

Each amount breaks down into rent and the tenant's share of every bill. This helps when someone asks why this month costs more.

<img src="docs/images/charge-explanation.png" alt="Breakdown of a monthly charge: base rent plus a percentage of the electricity, internet and water bills" width="720">

### And also

- **Properties, rooms and garage spots**, with occupancy at a glance.
- **Contracts and extensions**, with the PDF stored next to the data.
- **Expenses and invoices** by category, each marked as charged to tenants or paid by you.
- **Fixed or variable expenses** per contract, with a different percentage for specific categories.
- **Income, expenses and net result** over the last months, the current year or since the beginning.
- **English and Spanish**, with light and dark themes.

<details>
<summary>See the dark theme</summary>

![Dashboard in the dark theme](docs/images/dashboard-dark.png)

</details>

### Optional: ask a local AI

Connect a model running on your own computer, for example with [LM Studio](https://lmstudio.ai), and ask questions such as "Which rooms are available?" or "Who has pending payments?". It can also prepare financial reports that you can save as PDF or Markdown. The model only interprets your question: the figures come from the app's own data and calculations.

The assistant is off by default. When you turn it on, your questions and the context of the conversation go to the server address you set, which is your own computer unless you change it.

### Optional: connect an AI client through MCP

Tenant Manager includes a local [MCP](https://modelcontextprotocol.io) server, so clients such as ChatGPT, Claude or Codex can answer questions with your data and prepare entries for you:

- **Ask** about properties, tenants, expenses, or why a charge has that amount.
- **Register expenses**, one by one or from a bank statement in Excel or CSV. Refunds are left out and possible duplicates are flagged.
- **Register rent payments**, complete or partial, with the pending amount worked out by the app.

Registering is off by default, with one permission for expenses and another for payments. Even then, nothing is saved until you accept it in a window of the app.

The server only accepts connections from your own computer, needs a token, and works only while the app is open. You can turn it off in **Settings**. If your client uses a cloud model, the names and amounts it reads leave your computer.

See [how to connect a client](docs/mcp-server.md).

## Install

Get the file for your system from the [latest release](https://github.com/joseantoniobouortells/TenantManager/releases/latest). You don't need to install .NET.

| System | File |
|---|---|
| Windows (64-bit) | `TenantManager-Windows-x64.msi` |
| macOS, Apple Silicon | `TenantManager-macOS-ARM64.pkg` |
| macOS, Intel | `TenantManager-macOS-Intel.pkg` |
| Linux (64-bit) | `TenantManager-Linux-x64.tar.gz` |

**Windows:** open the `.msi` and follow the steps. The installer is not signed, so Windows may show a warning.

**macOS:** open the `.pkg` and follow the steps. The installer is not signed with an Apple certificate, so macOS may block it the first time. If so, go to **System Settings > Privacy & Security** and click **Open Anyway**.

**Linux:**

```bash
mkdir TenantManager
tar -xzf TenantManager-Linux-x64.tar.gz -C TenantManager
cd TenantManager
chmod +x TenantManager.App
./TenantManager.App
```

## Your data

Everything is stored in one SQLite file, including the PDFs you attach:

| System | Location |
|---|---|
| Windows | `%LOCALAPPDATA%\TenantManager\tenantmanager.db` |
| macOS | `~/Library/Application Support/TenantManager/tenantmanager.db` |
| Linux | `~/.local/share/TenantManager/tenantmanager.db` |

To make a backup, close the app and copy that file. The app does not make backups for you, and the file is not encrypted, so keep it on a computer and disk you trust.

## What it does not do

Tenant Manager does not collect rent online, connect to your bank, sign contracts, sync between computers or run on phones.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```bash
git clone https://github.com/joseantoniobouortells/TenantManager.git
cd TenantManager
dotnet run --project src/TenantManager.App
```

Run the tests with `dotnet test`.

The app is written in C# with [Avalonia](https://avaloniaui.net), Entity Framework Core and SQLite. `src/TenantManager.Core` holds the data and business rules, `src/TenantManager.App` the interface, and `docs/specs` the specifications.

## Roadmap

See what is planned for the next versions in the [roadmap](https://github.com/joseantoniobouortells/TenantManager/issues/18).

## Contributing

Bug reports and ideas are welcome in [Issues](https://github.com/joseantoniobouortells/TenantManager/issues/new/choose). Read the [contributing guide](.github/CONTRIBUTING.md) before you send code, and report security problems as described in the [security policy](.github/SECURITY.md).

Never include real tenant data, databases or contracts in an issue or pull request. All names and amounts in the screenshots above are made up.

## License

[MIT](LICENSE)
