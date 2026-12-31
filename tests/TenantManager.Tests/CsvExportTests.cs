using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Export;
using Xunit;

namespace TenantManager.Tests;

// Contenido del CSV según docs/specs/csv-export.gherkin.md (P-037).
public class CsvExportTests
{
    private static readonly DateTime Today = new(2026, 3, 7);

    private static PaymentCsvRow[] PaymentRows() =>
    [
        new("Brisa Ejemplar Ñúñez", new MonthlyPayment
        {
            Id = 901, TenantId = 902, PropertyId = 903, Year = 2026, Month = 2,
            ExpectedRentAmount = 1234.5m, ExpectedExpenseAmount = 55.76m, PaidAmount = 1300m,
            Status = PaymentStatus.Paid, PaidDate = new DateTime(2026, 2, 5, 23, 59, 0),
            Notes = "nota-privada"
        }),
        new("Nilo Inventado", new MonthlyPayment
        {
            Year = 2026, Month = 1,
            ExpectedRentAmount = 320m, ExpectedExpenseAmount = 0m, PaidAmount = -10.05m,
            Status = PaymentStatus.Partial, PaidDate = null
        })
    ];

    private static ExpenseInvoice[] ExpenseRows() =>
    [
        new()
        {
            Id = 911, CategoryId = 912, PropertyId = 913, Concept = "Electricidad señal 5 €",
            CategoryName = "Energía", IsChargeableToTenant = true, Year = 2026, Month = 2, Amount = 80.4m,
            FilePath = "/ficticio/factura-reservada.pdf", Notes = "nota-privada"
        },
        new()
        {
            Concept = "Abono", CategoryName = "", IsChargeableToTenant = false,
            Year = 2025, Month = 12, Amount = -12.5m
        }
    ];

    private static string Decode(byte[] content) => new UTF8Encoding(false).GetString(content, 3, content.Length - 3);

    private static string Lines(params string[] lines) => string.Concat(lines.Select(line => line + "\r\n"));

    private static void WithCulture(string culture, Action action)
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            CultureInfo.CurrentUICulture = new CultureInfo(culture);
            action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    // ─── Contenido exacto y formato ─────────────────────────────────────────

    [Theory]
    [InlineData(true, "es-ES")]
    [InlineData(true, "en-US")]
    [InlineData(true, "th-TH")]
    [InlineData(false, "de-DE")]
    [InlineData(false, "en-US")]
    [InlineData(false, "th-TH")]
    public void Payments_ExactContent_DependsOnAppLanguageAndNotOnThreadCulture(bool isSpanish, string culture)
    {
        var expected = isSpanish
            ? Lines(
                "Inquilino;Año;Mes;Alquiler Esperado;Gastos Esperados;Pagado;Estado;Fecha Pago",
                "Brisa Ejemplar Ñúñez;2026;2;1234,50;55,76;1300,00;Pagado;2026-02-05",
                "Nilo Inventado;2026;1;320,00;0,00;-10,05;Parcial;")
            : Lines(
                "Tenant,Year,Month,Expected Rent,Expected Expenses,Paid,Status,Paid Date",
                "Brisa Ejemplar Ñúñez,2026,2,1234.50,55.76,1300.00,Paid,2026-02-05",
                "Nilo Inventado,2026,1,320.00,0.00,-10.05,Partial,");

        WithCulture(culture, () =>
        {
            var file = ListCsvExporter.ExportPayments(PaymentRows(), isSpanish, Today);

            Assert.Equal(expected, Decode(file.Content));
            Assert.Equal(isSpanish ? "pagos_2026-03-07.csv" : "payments_2026-03-07.csv", file.SuggestedFileName);
        });
    }

    [Theory]
    [InlineData(true, "es-ES")]
    [InlineData(true, "en-US")]
    [InlineData(false, "de-DE")]
    [InlineData(false, "th-TH")]
    public void Expenses_ExactContent_DependsOnAppLanguageAndNotOnThreadCulture(bool isSpanish, string culture)
    {
        var expected = isSpanish
            ? Lines(
                "Concepto;Categoría;Repercutible;Año;Mes;Importe;Factura PDF",
                "Electricidad señal 5 €;Energía;Sí;2026;2;80,40;Sí",
                "Abono;;No;2025;12;-12,50;No")
            : Lines(
                "Concept,Category,Chargeable,Year,Month,Amount,PDF Invoice",
                "Electricidad señal 5 €,Energía,Yes,2026,2,80.40,Yes",
                "Abono,,No,2025,12,-12.50,No");

        WithCulture(culture, () =>
        {
            var file = ListCsvExporter.ExportExpenses(ExpenseRows(), isSpanish, Today);

            Assert.Equal(expected, Decode(file.Content));
            Assert.Equal(isSpanish ? "gastos_2026-03-07.csv" : "expenses_2026-03-07.csv", file.SuggestedFileName);
        });
    }

    // ─── Codificación ───────────────────────────────────────────────────────

    [Fact]
    public void Content_StartsWithASingleUtf8Bom_AndSpecialLettersSurvive()
    {
        var content = ListCsvExporter.ExportExpenses(ExpenseRows(), isSpanish: true, Today).Content;

        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, content.Take(3).ToArray());
        var text = Decode(content);
        Assert.DoesNotContain('\uFEFF', text);
        Assert.StartsWith("Concepto;", text);
        Assert.Contains("señal 5 €", text);
        Assert.Contains("Energía", text);
    }

    // ─── Escape ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("uno;dos")]
    [InlineData("uno,dos")]
    [InlineData("dice \"hola\"")]
    [InlineData("\"")]
    [InlineData("línea uno\nlínea dos")]
    [InlineData("línea uno\r\nlínea dos")]
    [InlineData("línea uno\rlínea dos")]
    [InlineData("a;\"b\",c\r\nd")]
    [InlineData("")]
    [InlineData("  con espacios  ")]
    public void SpecialCharacters_AreRecoveredByACsvReader(string value)
    {
        foreach (var isSpanish in new[] { true, false })
        {
            var invoice = new ExpenseInvoice { Concept = value, CategoryName = value, Amount = 1.25m };

            var records = ReadCsv(
                Decode(ListCsvExporter.ExportExpenses([invoice], isSpanish, Today).Content),
                isSpanish ? ';' : ',');

            Assert.Equal(2, records.Count);
            Assert.All(records, record => Assert.Equal(7, record.Count));
            Assert.Equal(value, records[1][0]);
            Assert.Equal(value, records[1][1]);
            Assert.Equal(isSpanish ? "1,25" : "1.25", records[1][5]);
        }
    }

    // ─── Fórmulas ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+34 ejemplo")]
    [InlineData("-2+3")]
    [InlineData("@SUMA(A1)")]
    [InlineData("   =1+1")]
    [InlineData("\t@cmd")]
    [InlineData("\n=1+1")]
    [InlineData("\r\n-1")]
    [InlineData("\u00A0+1")]
    [InlineData("\u200B=1+1")]
    [InlineData("\uFF1D1+1")]
    [InlineData("=HYPERLINK(\"http://ejemplo.invalid\";\"ver\"),x")]
    public void TextThatCouldBeAFormula_IsPrefixedWithAnApostrophe(string value)
    {
        foreach (var isSpanish in new[] { true, false })
        {
            var delimiter = isSpanish ? ';' : ',';
            var row = new PaymentCsvRow(value, new MonthlyPayment { Status = PaymentStatus.Paid });
            var invoice = new ExpenseInvoice { Concept = value, CategoryName = value };

            var payment = ReadCsv(Decode(ListCsvExporter.ExportPayments([row], isSpanish, Today).Content), delimiter)[1];
            var expense = ReadCsv(Decode(ListCsvExporter.ExportExpenses([invoice], isSpanish, Today).Content), delimiter)[1];

            Assert.Equal("'" + value, payment[0]);
            Assert.Equal("'" + value, expense[0]);
            Assert.Equal("'" + value, expense[1]);
        }
    }

    [Theory]
    [InlineData("Alta-Baja")]
    [InlineData("Luz - enero")]
    [InlineData("correo@ejemplo.invalid")]
    [InlineData("2+2=4")]
    [InlineData("   ")]
    public void OrdinaryText_IsNotModified(string value)
    {
        var invoice = new ExpenseInvoice { Concept = value };

        var records = ReadCsv(Decode(ListCsvExporter.ExportExpenses([invoice], true, Today).Content), ';');

        Assert.Equal(value, records[1][0]);
    }

    [Theory]
    [InlineData(true, "-0,01", "-1234567,89")]
    [InlineData(false, "-0.01", "-1234567.89")]
    public void NegativeAmounts_StayNumeric_WithoutApostrophe(bool isSpanish, string cents, string large)
    {
        ExpenseInvoice[] invoices = [new() { Amount = -0.01m }, new() { Amount = -1234567.89m }];

        var records = ReadCsv(
            Decode(ListCsvExporter.ExportExpenses(invoices, isSpanish, Today).Content),
            isSpanish ? ';' : ',');

        Assert.Equal(cents, records[1][5]);
        Assert.Equal(large, records[2][5]);
    }

    // ─── Escritura del archivo ──────────────────────────────────────────────

    [Fact]
    public async Task WriteToAsync_OverALongerFile_LeavesNoRemains()
    {
        var path = Path.Combine(Path.GetTempPath(), "tm-csv-" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            File.WriteAllText(path, new string('x', 5000));
            var export = ListCsvExporter.ExportExpenses(ExpenseRows(), true, Today);

            await using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write))
                await export.WriteToAsync(stream);

            Assert.Equal(export.Content, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task WriteToAsync_ReadOnlyStream_PropagatesTheErrorAndKeepsTheContent()
    {
        var original = Encoding.UTF8.GetBytes("contenido previo");
        using var stream = new MemoryStream((byte[])original.Clone(), writable: false);
        var export = ListCsvExporter.ExportExpenses(ExpenseRows(), true, Today);

        await Assert.ThrowsAsync<NotSupportedException>(() => export.WriteToAsync(stream));

        Assert.Equal(original, stream.ToArray());
    }

    // ─── Textos de la interfaz ──────────────────────────────────────────────

    [Theory]
    [InlineData("ExportCsvButton")]
    [InlineData("ExportPaymentsCsvTooltip")]
    [InlineData("ExportExpensesCsvTooltip")]
    [InlineData("ExportCsvDialogTitle")]
    [InlineData("CsvFileTypeName")]
    [InlineData("ExportCsvError")]
    public void UiTexts_ExistInBothLanguages(string key)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder != null && !Directory.Exists(Path.Combine(folder.FullName, "src", "TenantManager.App")))
            folder = folder.Parent;
        Assert.NotNull(folder);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        var texts = new[] { "es.axaml", "en.axaml" }
            .Select(name => XDocument
                .Load(Path.Combine(folder.FullName, "src", "TenantManager.App", "Assets", "i18n", name))
                .Descendants()
                .Single(element => (string?)element.Attribute(x + "Key") == key)
                .Value)
            .ToList();

        Assert.All(texts, text => Assert.False(string.IsNullOrWhiteSpace(text)));
        if (key != "CsvFileTypeName")
            Assert.NotEqual(texts[0], texts[1]);
    }

    // Lector mínimo de CSV (RFC 4180) para comprobar que los valores se recuperan.
    private static List<List<string>> ReadCsv(string csv, char delimiter)
    {
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"')
            {
                Assert.Equal(0, field.Length);
                quoted = true;
            }
            else if (c == delimiter)
            {
                record.Add(field.ToString());
                field.Clear();
            }
            else if (c == '\r')
            {
                Assert.Equal('\n', csv[++i]);
                record.Add(field.ToString());
                field.Clear();
                records.Add(record);
                record = new List<string>();
            }
            else
            {
                Assert.NotEqual('\n', c);
                field.Append(c);
            }
        }

        Assert.False(quoted);
        Assert.Empty(record);
        Assert.Equal(0, field.Length);
        return records;
    }
}
