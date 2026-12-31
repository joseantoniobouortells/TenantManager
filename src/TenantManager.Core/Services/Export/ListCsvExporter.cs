using System.Globalization;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Export;

/// <summary>A saved payment and the tenant name shown in the list (empty if unknown).</summary>
public sealed record PaymentCsvRow(string TenantName, MonthlyPayment Payment);

/// <summary>
/// Defines the CSV columns of the payment and expense lists. Rows are written in the order received.
/// Internal ids, notes and file paths are never exported.
/// </summary>
public static class ListCsvExporter
{
    private sealed record Column<T>(string Spanish, string English, Func<T, bool, object?> Value);

    private static readonly Column<PaymentCsvRow>[] PaymentColumns =
    [
        new("Inquilino", "Tenant", (row, _) => row.TenantName),
        new("Año", "Year", (row, _) => row.Payment.Year),
        new("Mes", "Month", (row, _) => row.Payment.Month),
        new("Alquiler Esperado", "Expected Rent", (row, _) => row.Payment.ExpectedRentAmount),
        new("Gastos Esperados", "Expected Expenses", (row, _) => row.Payment.ExpectedExpenseAmount),
        new("Pagado", "Paid", (row, _) => row.Payment.PaidAmount),
        new("Estado", "Status", (row, isSpanish) => StatusText(row.Payment.Status, isSpanish)),
        new("Fecha Pago", "Paid Date", (row, _) => row.Payment.PaidDate)
    ];

    private static readonly Column<ExpenseInvoice>[] ExpenseColumns =
    [
        new("Concepto", "Concept", (invoice, _) => invoice.Concept),
        new("Categoría", "Category", (invoice, _) => invoice.CategoryName),
        new("Repercutible", "Chargeable", (invoice, isSpanish) => YesNo(invoice.IsChargeableToTenant, isSpanish)),
        new("Año", "Year", (invoice, _) => invoice.Year),
        new("Mes", "Month", (invoice, _) => invoice.Month),
        new("Importe", "Amount", (invoice, _) => invoice.Amount),
        new("Factura PDF", "PDF Invoice", (invoice, isSpanish) => YesNo(invoice.HasFile, isSpanish))
    ];

    public static CsvExportFile ExportPayments(IEnumerable<PaymentCsvRow> rows, bool isSpanish, DateTime today) =>
        Export(PaymentColumns, rows, isSpanish, isSpanish ? "pagos" : "payments", today);

    public static CsvExportFile ExportExpenses(IEnumerable<ExpenseInvoice> rows, bool isSpanish, DateTime today) =>
        Export(ExpenseColumns, rows, isSpanish, isSpanish ? "gastos" : "expenses", today);

    private static CsvExportFile Export<T>(
        Column<T>[] columns, IEnumerable<T> rows, bool isSpanish, string name, DateTime today)
    {
        var csv = CsvWriter.Write(
            columns.Select(column => isSpanish ? column.Spanish : column.English),
            rows.Select(row => columns.Select(column => column.Value(row, isSpanish))),
            isSpanish);

        var date = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return new CsvExportFile($"{name}_{date}.csv", CsvWriter.Encode(csv));
    }

    private static string StatusText(PaymentStatus status, bool isSpanish) => status switch
    {
        PaymentStatus.Paid => isSpanish ? "Pagado" : "Paid",
        PaymentStatus.Partial => isSpanish ? "Parcial" : "Partial",
        _ => status.ToString()
    };

    private static string YesNo(bool value, bool isSpanish) =>
        value ? (isSpanish ? "Sí" : "Yes") : "No";
}
