#!/usr/bin/env python3
"""
Creates a standalone, 100% fictitious TenantManager SQLite database for reproducible
read-only MCP verification (never touches the real production database).

Usage:
  python3 scripts/create-fictitious-mcp-db.py /tmp/tm_mcp_fictitious.db [--force]
"""
import argparse
import hashlib
import os
import sqlite3
import sys


# Migrations whose result is already in the schema below. TenantManager.App migrates the database when it starts:
# without this list it would try to create the tables again and fail. Newer migrations are applied by the application.
INCLUDED_MIGRATIONS = (
    "20260624184441_InitialCreate",
    "20260624185247_AddMultiProperty",
    "20260624185920_AddPropertyAddressFields",
    "20260624191312_UpdateFinancialModel",
    "20260625041419_AddExpenseInvoiceFileSupport",
    "20260626053308_MoveRoomAndDepositToContract",
    "20260628164516_AddPaymentDayToContract",
    "20260630090400_AddIsChargeableToExpense",
    "20260630095231_RemoveTenantIsActive",
    "20260701070615_RemovePendingPayments",
    "20260706174934_AddExpenseCategories",
    "20260706175436_FixExpenseConceptAndCategory",
    "20260803042203_AddVariableExpensePercentage",
    "20260806044138_AddContractExpenseOverrides",
    "20260807044726_AddGarageSpots",
)


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def create_fictitious_db(db_path: str, force: bool) -> None:
    full_path = os.path.abspath(db_path)
    if os.path.exists(full_path):
        if not force:
            print(f"Error: File already exists: {full_path}. Pass --force to overwrite.", file=sys.stderr)
            sys.exit(1)
        os.remove(full_path)

    parent = os.path.dirname(full_path)
    if parent:
        os.makedirs(parent, exist_ok=True)

    conn = sqlite3.connect(full_path)
    cur = conn.cursor()

    # Create minimal EF Core-compatible schema matching TenantManager entities
    cur.executescript("""
    CREATE TABLE Properties (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        Name TEXT NOT NULL,
        Address TEXT NULL,
        City TEXT NULL,
        PostalCode TEXT NULL,
        Notes TEXT NULL,
        IsActive INTEGER NOT NULL DEFAULT 1
    );

    CREATE TABLE Rooms (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        PropertyId INTEGER NOT NULL,
        Name TEXT NOT NULL,
        BaseRent TEXT NOT NULL,
        IsActive INTEGER NOT NULL DEFAULT 1,
        Notes TEXT NULL
    );

    CREATE TABLE GarageSpots (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        PropertyId INTEGER NOT NULL,
        Name TEXT NOT NULL,
        BaseRent TEXT NOT NULL,
        IsActive INTEGER NOT NULL DEFAULT 1,
        Notes TEXT NULL
    );

    CREATE TABLE Tenants (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        PropertyId INTEGER NOT NULL,
        FullName TEXT NOT NULL,
        Phone TEXT NULL,
        Email TEXT NULL,
        Notes TEXT NULL
    );

    CREATE TABLE ExpenseCategories (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        Name TEXT NOT NULL,
        IsChargeable INTEGER NOT NULL DEFAULT 1
    );

    CREATE TABLE RentalContracts (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        PropertyId INTEGER NOT NULL,
        TenantId INTEGER NOT NULL,
        RoomId INTEGER NULL,
        GarageSpotId INTEGER NULL,
        IsGarageContract INTEGER NOT NULL DEFAULT 0,
        StartDate TEXT NOT NULL,
        EndDate TEXT NULL,
        MonthlyRent TEXT NOT NULL,
        DepositAmount TEXT NOT NULL DEFAULT '0',
        PaymentDay INTEGER NOT NULL DEFAULT 1,
        ExpensePaymentType INTEGER NOT NULL DEFAULT 0,
        FixedExpenseAmount TEXT NOT NULL DEFAULT '0',
        VariableExpensePercentage TEXT NOT NULL DEFAULT '0',
        FilePath TEXT NOT NULL DEFAULT '',
        FileContent BLOB NULL,
        Notes TEXT NULL
    );

    CREATE TABLE RentalContractExtensions (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        PropertyId INTEGER NOT NULL DEFAULT 1,
        RentalContractId INTEGER NOT NULL,
        StartDate TEXT NOT NULL,
        EndDate TEXT NULL,
        MonthlyRent TEXT NOT NULL,
        ExpensePaymentType INTEGER NOT NULL DEFAULT 0,
        FixedExpenseAmount TEXT NOT NULL DEFAULT '0',
        VariableExpensePercentage TEXT NOT NULL DEFAULT '0',
        FilePath TEXT NOT NULL DEFAULT '',
        FileContent BLOB NULL,
        Notes TEXT NULL
    );

    CREATE TABLE ContractExpensePercentageOverrides (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        RentalContractId INTEGER NOT NULL,
        CategoryId INTEGER NOT NULL,
        Percentage TEXT NOT NULL
    );

    CREATE TABLE MonthlyPayments (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        PropertyId INTEGER NOT NULL,
        TenantId INTEGER NOT NULL,
        Year INTEGER NOT NULL,
        Month INTEGER NOT NULL,
        ExpectedRentAmount TEXT NOT NULL,
        ExpectedExpenseAmount TEXT NOT NULL,
        PaidAmount TEXT NOT NULL,
        Status INTEGER NOT NULL,
        PaidDate TEXT NULL,
        Notes TEXT NULL
    );
    CREATE UNIQUE INDEX IX_MonthlyPayments_TenantId_Year_Month ON MonthlyPayments (TenantId, Year, Month);

    CREATE TABLE ExpenseInvoices (
        Id INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
        PropertyId INTEGER NOT NULL,
        CategoryId INTEGER NOT NULL,
        Year INTEGER NOT NULL,
        Month INTEGER NOT NULL,
        Amount TEXT NOT NULL,
        Concept TEXT NOT NULL DEFAULT '',
        FilePath TEXT NULL,
        FileContent BLOB NULL,
        Notes TEXT NULL
    );

    CREATE TABLE __EFMigrationsHistory (
        MigrationId TEXT NOT NULL CONSTRAINT PK___EFMigrationsHistory PRIMARY KEY,
        ProductVersion TEXT NOT NULL
    );
    """)
    cur.executemany(
        "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES (?, '10.0.9')",
        [(migration,) for migration in INCLUDED_MIGRATIONS])

    # Seed strictly fictitious data
    cur.execute("INSERT INTO Properties (Id, Name, Notes, IsActive) VALUES (1, 'Demo Property A', 'Fictitious', 1)")
    cur.execute("INSERT INTO Properties (Id, Name, Notes, IsActive) VALUES (2, 'Demo Property B', 'Fictitious', 1)")

    cur.execute("INSERT INTO Rooms (Id, PropertyId, Name, BaseRent, IsActive) VALUES (1, 1, 'Room A1', '310', 1)")
    cur.execute("INSERT INTO Rooms (Id, PropertyId, Name, BaseRent, IsActive) VALUES (2, 1, 'Room A2', '300', 1)")
    cur.execute("INSERT INTO Rooms (Id, PropertyId, Name, BaseRent, IsActive) VALUES (3, 1, 'Room A3', '350', 1)")
    cur.execute("INSERT INTO Rooms (Id, PropertyId, Name, BaseRent, IsActive) VALUES (4, 2, 'Room B1', '400', 1)")

    cur.execute("INSERT INTO Tenants (Id, PropertyId, FullName, Email) VALUES (1, 1, 'Demo Tenant Pending', 'demo1@example.test')")
    cur.execute("INSERT INTO Tenants (Id, PropertyId, FullName, Email) VALUES (2, 1, 'Demo Tenant Historical', 'demo2@example.test')")
    cur.execute("INSERT INTO Tenants (Id, PropertyId, FullName, Email) VALUES (3, 1, 'Demo Tenant Partial', 'demo3@example.test')")
    cur.execute("INSERT INTO Tenants (Id, PropertyId, FullName, Email) VALUES (4, 2, 'Demo Tenant OtherProp', 'demo4@example.test')")

    cur.execute("INSERT INTO ExpenseCategories (Id, Name, IsChargeable) VALUES (1, 'Electricity', 1)")
    cur.execute("INSERT INTO ExpenseCategories (Id, Name, IsChargeable) VALUES (2, 'Internet', 1)")
    cur.execute("INSERT INTO ExpenseCategories (Id, Name, IsChargeable) VALUES (3, 'IBI', 0)")

    # ExpensePaymentType: Variable = 0, Fixed = 1
    # Tenant 1: Variable 30% base, Internet 33.33% override, Rent 310, Oct-Dec 2026
    cur.execute("""
        INSERT INTO RentalContracts (Id, PropertyId, TenantId, RoomId, IsGarageContract, StartDate, EndDate, MonthlyRent, ExpensePaymentType, VariableExpensePercentage)
        VALUES (1, 1, 1, 1, 0, '2026-10-01 00:00:00+00:00', '2026-12-31 00:00:00+00:00', '310', 0, '30')
    """)
    cur.execute("INSERT INTO ContractExpensePercentageOverrides (Id, RentalContractId, CategoryId, Percentage) VALUES (1, 1, 2, '33.33')")

    # Tenant 1 prior payments: Oct +0.76 credit (375 expected, 375.76 paid), Nov exact 310
    # PaymentStatus: Paid = 1
    cur.execute("""
        INSERT INTO MonthlyPayments (Id, PropertyId, TenantId, Year, Month, ExpectedRentAmount, ExpectedExpenseAmount, PaidAmount, Status, PaidDate)
        VALUES (1, 1, 1, 2026, 10, '310', '65', '375.76', 1, '2026-10-04 00:00:00')
    """)
    cur.execute("""
        INSERT INTO MonthlyPayments (Id, PropertyId, TenantId, Year, Month, ExpectedRentAmount, ExpectedExpenseAmount, PaidAmount, Status, PaidDate)
        VALUES (2, 1, 1, 2026, 11, '310', '0', '310', 1, '2026-11-04 00:00:00')
    """)

    # Tenant 2: Historical December payment (300 rent + 42 stored expense = 342 paid)
    cur.execute("""
        INSERT INTO RentalContracts (Id, PropertyId, TenantId, RoomId, IsGarageContract, StartDate, EndDate, MonthlyRent, ExpensePaymentType, VariableExpensePercentage)
        VALUES (2, 1, 2, 2, 0, '2026-10-01 00:00:00+00:00', '2026-12-31 00:00:00+00:00', '300', 0, '50')
    """)
    cur.execute("""
        INSERT INTO MonthlyPayments (Id, PropertyId, TenantId, Year, Month, ExpectedRentAmount, ExpectedExpenseAmount, PaidAmount, Status, PaidDate, Notes)
        VALUES (3, 1, 2, 2026, 12, '300', '42', '342', 1, '2026-12-05 00:00:00', 'Historical manual')
    """)

    # Tenant 3: Partial M-1 coverage (entered 2026-11-16 -> 15/30 days in Nov)
    cur.execute("""
        INSERT INTO RentalContracts (Id, PropertyId, TenantId, RoomId, IsGarageContract, StartDate, EndDate, MonthlyRent, ExpensePaymentType, VariableExpensePercentage)
        VALUES (3, 1, 3, 3, 0, '2026-11-16 00:00:00+00:00', '2026-12-31 00:00:00+00:00', '350', 0, '50')
    """)

    # Operational month Dec 2026 invoices + Nov 159.54 (must be excluded in Dec) + Prop B 999 (isolated)
    cur.execute("INSERT INTO ExpenseInvoices (Id, PropertyId, CategoryId, Year, Month, Amount, Concept) VALUES (1, 1, 1, 2026, 12, '174.77', 'Electricity Dec')")
    cur.execute("INSERT INTO ExpenseInvoices (Id, PropertyId, CategoryId, Year, Month, Amount, Concept) VALUES (2, 1, 2, 2026, 12, '10.00', 'Internet Dec')")
    cur.execute("INSERT INTO ExpenseInvoices (Id, PropertyId, CategoryId, Year, Month, Amount, Concept) VALUES (3, 1, 3, 2026, 12, '200.00', 'IBI Non-Chargeable')")
    cur.execute("INSERT INTO ExpenseInvoices (Id, PropertyId, CategoryId, Year, Month, Amount, Concept) VALUES (4, 1, 1, 2026, 11, '159.54', 'Electricity Nov (excluded)')")
    cur.execute("INSERT INTO ExpenseInvoices (Id, PropertyId, CategoryId, Year, Month, Amount, Concept) VALUES (5, 2, 1, 2026, 12, '999.00', 'Property B Invoice')")

    conn.commit()
    conn.close()

    digest = sha256_file(full_path)
    print(f"Fictitious database created: {full_path}")
    print(f"SHA-256: {digest}")
    print("Expected deterministic check for explain_charge(propertyId=1, tenantId=1, year=2026, month=12):")
    print("  Rent=310.00, Expenses=55.76 (52.43 + 3.33), Subtotal=365.76, PriorBalance=+0.76, Suggested=365.00 (Nov 159.54 & IBI excluded)")


def main() -> None:
    parser = argparse.ArgumentParser(description="Create a fictitious TenantManager SQLite database for MCP testing.")
    parser.add_argument("path", help="Destination path for the fictitious SQLite database file.")
    parser.add_argument("--force", action="store_true", help="Overwrite destination file if it already exists.")
    args = parser.parse_args()
    create_fictitious_db(args.path, args.force)


if __name__ == "__main__":
    main()
