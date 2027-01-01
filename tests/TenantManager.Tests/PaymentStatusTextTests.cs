using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using Xunit;

namespace TenantManager.Tests;

/// <summary>
/// Texto del estado en la lista de Pagos (P-039). El texto se resuelve desde la propia vista: celda
/// visible de la fila, clave del DynamicResource y valor en el archivo de idioma.
/// </summary>
public class PaymentStatusTextTests
{
    // Un valor nuevo de PaymentStatus sin texto aquí, o sin celda en la vista, hace fallar la prueba.
    private static readonly Dictionary<(PaymentStatus, string), string> ExpectedTexts = new()
    {
        [(PaymentStatus.Paid, "es")] = "Pagado",
        [(PaymentStatus.Paid, "en")] = "Paid",
        [(PaymentStatus.Partial, "es")] = "Parcial",
        [(PaymentStatus.Partial, "en")] = "Partial"
    };

    public static IEnumerable<object[]> EveryStatusInBothLanguages() =>
        from status in Enum.GetValues<PaymentStatus>()
        from language in new[] { "es", "en" }
        select new object[] { status, language };

    [Theory]
    [MemberData(nameof(EveryStatusInBothLanguages))]
    public void PaymentsList_ShowsOneStatusTextPerRow(PaymentStatus status, string language)
    {
        var item = new PaymentDisplayItem
        {
            Payment = new MonthlyPayment { Status = status },
            TenantName = "Persona Ficticia"
        };

        var visible = StatusCells().Where(cell => IsShownFor(cell, item)).ToList();

        var cell = Assert.Single(visible);
        // DynamicResource: el texto cambia al cambiar de idioma con la lista abierta.
        var resource = Regex.Match((string?)cell.Attribute("Text") ?? "", @"^\{DynamicResource (\w+)\}$");
        Assert.True(resource.Success, "El estado debe usar un DynamicResource");

        Assert.True(ExpectedTexts.TryGetValue((status, language), out var expected), $"Sin texto esperado: {status} ({language})");
        Assert.Equal(expected, Texts(language)[resource.Groups[1].Value]);
    }

    [Theory]
    [InlineData("es", "Pagados", "Parciales")]
    [InlineData("en", "Paid", "Partial")]
    public void Dashboard_KeepsItsStatusTexts(string language, string paid, string partial)
    {
        var texts = Texts(language);

        Assert.Equal(paid, texts["PaidStatus"]);
        Assert.Equal(partial, texts["PartialStatus"]);
    }

    [Fact]
    public void DashboardView_StillUsesItsStatusTexts()
    {
        var used = View("DashboardView").Descendants()
            .Select(e => (string?)e.Attribute("Text"))
            .ToList();

        Assert.Contains("{DynamicResource PaidStatus}", used);
        Assert.Contains("{DynamicResource PartialStatus}", used);
    }

    /// <summary>Celdas de la columna de estado (6) en la fila de la lista de pagos.</summary>
    private static List<XElement> StatusCells()
    {
        var row = Assert.Single(View("PaymentsView").Descendants(), e =>
            e.Name.LocalName == "Grid" &&
            e.Elements().Any(c => ((string?)c.Attribute("Text"))?.StartsWith("{Binding Payment.PaidAmount,") == true));

        return row.Elements().Where(e => (string?)e.Attribute("Grid.Column") == "6").ToList();
    }

    private static bool IsShownFor(XElement cell, PaymentDisplayItem item)
    {
        var visibility = (string?)cell.Attribute("IsVisible");
        if (visibility == null) return true;

        var binding = Regex.Match(visibility, @"^\{Binding (\w+)\}$");
        Assert.True(binding.Success, $"IsVisible no reconocido: {visibility}");
        var property = typeof(PaymentDisplayItem).GetProperty(binding.Groups[1].Value);
        Assert.NotNull(property);
        return (bool)property!.GetValue(item)!;
    }

    private static Dictionary<string, string> Texts(string language)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(AppFile("Assets", "i18n", language + ".axaml")).Root!.Elements()
            .Where(e => e.Attribute(x + "Key") != null)
            .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Value);
    }

    private static XDocument View(string name) => XDocument.Load(AppFile("Views", name + ".axaml"));

    private static string AppFile(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(new[] { dir.FullName, "src", "TenantManager.App" }.Concat(parts).ToArray());
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException($"App file not found: {string.Join('/', parts)}");
    }
}
