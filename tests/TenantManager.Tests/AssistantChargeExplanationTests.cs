using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.AI;
using TenantManager.Core.Services.Payments;
using Xunit;

namespace TenantManager.Tests;

/// <summary>
/// Pruebas de extremo a extremo de docs/specs/assistant-charge-explanation.gherkin.md (P-035), con las
/// respuestas del modelo simuladas. Cambian SettingsPersistence.SettingsFilePath, que es estática.
/// </summary>
[Collection("SettingsFile")]
public class AssistantChargeExplanationTests : IDisposable
{
    private const string SpanishQuestion = "Explícame la cuota de diciembre de Laura Gomez";
    private const string EnglishQuestion = "Explain Laura Gomez's December charge";

    private static readonly string[] CategoryNames = { "Electricidad", "Agua", "Limpieza comunitaria" };

    private readonly string? _previousSettingsPath;
    private readonly string _tempDir;
    private readonly AppDbContext _db;
    private readonly ModelHandler _model = new();
    private readonly AiQueryService _service;

    private readonly Property _property;
    private readonly Tenant _laura;
    private readonly RentalContract _lauraContract;
    private readonly ExpenseCategory _power;
    private readonly ExpenseCategory _water;
    private DateTimeOffset _now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

    public AssistantChargeExplanationTests()
    {
        _previousSettingsPath = SettingsPersistence.SettingsFilePath;
        _tempDir = Path.Combine(Path.GetTempPath(), "tm-charge-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        SettingsPersistence.SettingsFilePath = Path.Combine(_tempDir, "settings.json");
        SettingsPersistence.SaveSettings(new AppSettings { IsAiEnabled = true, AiEndpoint = "http://mock/v1/chat/completions" });

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options;
        _db = new AppDbContext(options);
        _db.Database.OpenConnection();
        _db.Database.EnsureCreated();

        _property = Save(new Property { Name = "Vivienda de prueba" });
        _power = Save(new ExpenseCategory { Name = CategoryNames[0], IsChargeable = true });
        _water = Save(new ExpenseCategory { Name = CategoryNames[1], IsChargeable = true });
        var cleaning = Save(new ExpenseCategory { Name = CategoryNames[2], IsChargeable = false });

        _laura = AddTenant("Laura Gomez");
        _lauraContract = AddContract(_laura, 420.50m, new DateTime(2025, 6, 1), overrides: (_water.Id, 50m));

        // 100.01 x 33.33 % = 33.333333 -> 33.33; 45.55 x 50 % = 22.775 -> 22.78; limpieza no repercutible
        AddInvoice(_power, 2026, 12, 100.01m);
        AddInvoice(_water, 2026, 12, 45.55m);
        AddInvoice(cleaning, 2026, 12, 60.00m);

        _service = new AiQueryService(_db, new LocalAiClient(new HttpClient(_model)));
    }

    public void Dispose()
    {
        SettingsPersistence.SettingsFilePath = _previousSettingsPath;
        _db.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ---- A. Importes e idioma ----

    // Saldo previo según lo cobrado en noviembre (cuota esperada 420,50): a favor, deuda y crédito mayor que la cuota
    [Theory]
    [InlineData(true, 450.75, 30.25, 446.36)]
    [InlineData(false, 450.75, 30.25, 446.36)]
    [InlineData(true, 400.00, -20.50, 497.11)]
    [InlineData(false, 400.00, -20.50, 497.11)]
    [InlineData(true, 1000.00, 579.50, 0.00)]
    [InlineData(false, 1000.00, 579.50, 0.00)]
    public async Task Explain_ShowsEveryAmountOfTheServiceInTheQuestionLanguage(
        bool spanish, double paidInNovember, double priorBalance, double suggested)
    {
        AddPayment(_laura, 2026, 11, 420.50m, 0m, (decimal)paidInNovember);

        var answer = await Ask(spanish ? SpanishQuestion : EnglishQuestion, language: spanish ? "es" : "en");

        var service = Service(_laura, 2026, 12);
        var recalculated = service.Recalculated!;
        Assert.Equal((decimal)priorBalance, recalculated.Breakdown.PriorBalance);
        Assert.Equal((decimal)suggested, recalculated.Breakdown.SuggestedPaidAmount);

        var lines = answer.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        string M(decimal amount) => Money(amount, spanish);
        string Signed(decimal amount) => (amount > 0 ? "+" : "") + M(amount);
        void AssertLine(string label, string value) =>
            Assert.Contains(lines, l => l.Contains(label) && l.EndsWith(value));

        Assert.Equal(spanish ? "Periodo: diciembre de 2026" : "Period: December 2026", lines[0]);
        AssertLine(spanish ? "Renta base" : "Base rent", M(420.50m));
        Assert.Equal(2, recalculated.ExpenseLines.Count);
        foreach (var line in recalculated.ExpenseLines)
        {
            Assert.Contains(lines, l => l.Contains($"- {line.CategoryName}: {M(line.InvoiceAmount)}") && l.EndsWith(M(line.RoundedShare)));
        }
        AssertLine("Electricidad", M(33.33m));
        AssertLine("Agua", M(22.78m));
        AssertLine(spanish ? "Total gastos variables" : "Total variable expenses", M(recalculated.Charge.ExpectedExpenseAmount));
        AssertLine(spanish ? "Subtotal cuota" : "Charge subtotal", M(476.61m));
        AssertLine(spanish ? "Saldo previo" : "Prior balance", Signed((decimal)priorBalance));
        AssertLine(spanish ? "Cuantía sugerida" : "Suggested payable amount", M((decimal)suggested));

        // Nada añadido ni alterado respecto al servicio
        Assert.EndsWith(ChargeExplanationFormatter.Format(service, spanish), answer);
        if (!spanish) AssertNoSpanishFixedText(answer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explain_UsesTheExtensionAmounts(bool spanish)
    {
        _lauraContract.EndDate = Utc(new DateTime(2026, 6, 30));
        Save(new RentalContractExtension
        {
            RentalContractId = _lauraContract.Id,
            PropertyId = _property.Id,
            StartDate = Utc(new DateTime(2026, 7, 1)),
            MonthlyRent = 455.75m,
            ExpensePaymentType = ExpensePaymentType.Fixed,
            FixedExpenseAmount = 35.15m
        });

        var answer = await Ask(spanish ? SpanishQuestion : EnglishQuestion, language: spanish ? "es" : "en");

        Assert.Contains(Money(455.75m, spanish), answer);
        Assert.Contains(Money(35.15m, spanish), answer);
        Assert.Contains(Money(490.90m, spanish), answer);
        Assert.DoesNotContain(Money(420.50m, spanish), answer);
        Assert.EndsWith(ChargeExplanationFormatter.Format(Service(_laura, 2026, 12), spanish), answer);
        if (!spanish) AssertNoSpanishFixedText(answer);
    }

    // ---- B. Sin mes ----

    [Theory]
    [InlineData("Explícame la cuota de Laura Gomez", "es", "Periodo: octubre de 2026")]
    [InlineData("Explain Laura Gomez's charge", "en", "Period: October 2026")]
    public async Task MissingMonth_UsesClockMonthAndNamesIt_IgnoringModelAndConversation(
        string question, string language, string expectedPeriod)
    {
        var context = new AssistantContext();
        await Ask(SpanishQuestion, context: context);
        Assert.Equal(12, context.LastMonth);

        _now = new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
        var answer = await Ask(question, language: language, year: 2026, month: 12, context: context);

        Assert.StartsWith(expectedPeriod, answer);
        Assert.Contains("(2026-10)", answer);
        Assert.DoesNotContain("(2026-12)", answer);
        Assert.Equal(10, context.LastMonth);
    }

    // ---- C. Inquilino ausente, ambiguo o de otra vivienda ----

    [Theory]
    [InlineData("missing", true)]
    [InlineData("missing", false)]
    [InlineData("ambiguousFirstName", true)]
    [InlineData("ambiguousFirstName", false)]
    [InlineData("sameFullName", true)]
    [InlineData("sameFullName", false)]
    [InlineData("otherProperty", true)]
    [InlineData("otherProperty", false)]
    public async Task TenantNotExactlyOnePerson_AsksForClarificationWithoutAmounts(string scenario, bool spanish)
    {
        var other = Save(new Property { Name = "Vivienda inactiva ficticia", IsActive = false });
        var stranger = AddTenant("Nadia Ferrer", other.Id);
        AddContract(stranger, 999.99m, new DateTime(2025, 1, 1));

        string? name = null;
        string expected;
        switch (scenario)
        {
            case "missing":
                expected = spanish ? "¿De qué inquilino" : "Which tenant";
                break;
            case "ambiguousFirstName":
                AddContract(AddTenant("Laura Sanz"), 777.77m, new DateTime(2025, 1, 1));
                name = "Laura";
                expected = "Laura Sanz";
                break;
            case "sameFullName":
                AddContract(AddTenant("Laura Gomez"), 777.77m, new DateTime(2025, 1, 1));
                name = "Laura Gomez";
                expected = spanish ? "Hay varios inquilinos" : "There are several tenants";
                break;
            default:
                name = "Nadia Ferrer";
                expected = spanish ? "No encuentro ningún inquilino llamado Nadia Ferrer" : "I cannot find a tenant named Nadia Ferrer";
                break;
        }

        var question = spanish
            ? $"Explícame la cuota de diciembre de {name ?? "un inquilino"}"
            : $"Explain the December charge of {name ?? "a tenant"}";
        var answer = await Ask(question, name, language: spanish ? "es" : "en");

        Assert.Contains(expected, answer);
        AssertNoAmounts(answer);
        Assert.DoesNotContain("Vivienda inactiva", answer);
        if (scenario == "otherProperty") Assert.DoesNotContain("999", answer);
    }

    // ---- D. Sin contrato, cobertura parcial y pago guardado ----

    [Theory]
    [InlineData("Explícame la cuota de marzo de 2025 de Laura Gomez", "es", "No existe ningún contrato ni prórroga activa para 2025-03")]
    [InlineData("Explain Laura Gomez's charge for March 2025", "en", "There is no active contract or extension for 2025-03")]
    public async Task NoContractInPeriod_SaysSoAndInventsNoAmount(string question, string language, string expected)
    {
        var answer = await Ask(question, language: language, year: 2025, month: 3);

        Assert.Contains(expected, answer);
        Assert.DoesNotContain("420", answer);
        AssertNoAmounts(answer);
        if (language == "en") AssertNoSpanishFixedText(answer);
    }

    [Theory]
    [InlineData(true, "Cobertura contractual parcial en el mes previo 2026-11 (15/30 días)", "requiere revisión y confirmación manual")]
    [InlineData(false, "Partial contractual coverage in the previous month 2026-11 (15/30 days)", "need a manual review")]
    public async Task PartialPreviousMonth_IncludesTheManualReviewNotice(bool spanish, string coverage, string review)
    {
        _lauraContract.StartDate = Utc(new DateTime(2026, 11, 16));
        _db.SaveChanges();

        var answer = await Ask(spanish ? SpanishQuestion : EnglishQuestion, language: spanish ? "es" : "en");

        Assert.Contains(coverage, answer);
        Assert.Contains(review, answer);
        // Gasto propuesto 0 y la suma del mes completo solo como referencia
        Assert.Contains(Money(56.11m, spanish), answer);
        Assert.Contains((spanish ? "Cuantía sugerida a cobrar: " : "Suggested payable amount: ") + Money(420.50m, spanish), answer);
        Assert.EndsWith(ChargeExplanationFormatter.Format(Service(_laura, 2026, 12), spanish), answer);
        if (!spanish) AssertNoSpanishFixedText(answer);
    }

    [Theory]
    [InlineData(SpanishQuestion, "es", false, PaymentStatus.Partial)]
    [InlineData("Explícame la cuota de diciembre de Laura Gomez y recalcúlala con los datos actuales", "es", true, PaymentStatus.Paid)]
    [InlineData(EnglishQuestion, "en", false, PaymentStatus.Paid)]
    [InlineData("Explain Laura Gomez's December charge and recalculate it", "en", true, PaymentStatus.Partial)]
    public async Task SavedPayment_IsSeparatedFromAnyRecalculation(
        string question, string language, bool recalculate, PaymentStatus status)
    {
        AddPayment(_laura, 2026, 12, 399.99m, 12.34m, 200.02m, status);
        var spanish = language == "es";

        var answer = await Ask(question, language: language);

        Assert.Contains(spanish ? "[Pago histórico guardado" : "[Persisted historical payment]", answer);
        Assert.Contains(Money(399.99m, spanish), answer);
        Assert.Contains(Money(12.34m, spanish), answer);
        Assert.Contains(Money(412.33m, spanish), answer);
        Assert.Contains(Money(200.02m, spanish), answer);
        var expectedStatus = spanish
            ? "Estado: " + (status == PaymentStatus.Paid ? "Pagado" : "Parcial")
            : "Status: " + status;
        Assert.Contains(expectedStatus, answer);

        var header = spanish ? "[Recálculo orientativo" : "[Reference recalculation";
        if (recalculate)
        {
            Assert.True(answer.IndexOf(header, StringComparison.Ordinal) > answer.IndexOf(Money(200.02m, spanish), StringComparison.Ordinal));
            Assert.Contains(Money(420.50m, spanish), answer);
        }
        else
        {
            Assert.DoesNotContain(header, answer);
            Assert.DoesNotContain(Money(420.50m, spanish), answer);
        }
        Assert.EndsWith(ChargeExplanationFormatter.Format(Service(_laura, 2026, 12, recalculate), spanish), answer);
        if (!spanish) AssertNoSpanishFixedText(answer);
    }

    [Theory]
    [InlineData("firstMonth", "No contractual coverage in the previous month")]
    [InlineData("noInvoices", "There are no chargeable invoices registered")]
    public async Task EnglishNotices_ForZeroVariableExpenses(string scenario, string expected)
    {
        if (scenario == "firstMonth")
        {
            _lauraContract.StartDate = Utc(new DateTime(2026, 12, 1));
        }
        else
        {
            _db.ExpenseInvoices.RemoveRange(_db.ExpenseInvoices);
        }
        _db.SaveChanges();

        var answer = await Ask(EnglishQuestion, language: "en");

        Assert.Contains(expected, answer);
        Assert.Contains("Suggested payable amount: 420.50 €", answer);
        AssertNoSpanishFixedText(answer);
    }

    // ---- E. Solo lectura ----

    [Theory]
    [InlineData(SpanishQuestion)]
    [InlineData("Explícame la cuota de diciembre de Laura Gomez y recalcúlala")]
    [InlineData("Explícame la cuota de marzo de 2025 de Laura Gomez")]
    public async Task Explaining_DoesNotCreateOrChangeAnyRecord(string question)
    {
        AddPayment(_laura, 2026, 11, 420.50m, 10.00m, 400.00m, PaymentStatus.Partial);
        if (question.Contains("recalc")) AddPayment(_laura, 2026, 12, 420.50m, 0m, 420.50m);
        var before = DumpTables();

        var answer = await Ask(question);

        Assert.StartsWith("Periodo:", answer);
        Assert.Equal(before, DumpTables());
        Assert.False(_db.ChangeTracker.HasChanges());
    }

    // ---- F. No confusión ----

    [Theory]
    [InlineData("¿Cuánto ha pagado Laura en diciembre?", "es")]
    [InlineData("¿Quién debe la cuota?", "es")]
    [InlineData("How much has Laura paid in December?", "en")]
    [InlineData("Who owes the charge?", "en")]
    public async Task PaymentQuestions_AreNotExplanations_EvenIfTheModelMarksThem(string question, string language)
    {
        AddPayment(_laura, 2026, 12, 420.50m, 0m, 420.50m);
        var name = question.Contains("Laura") ? "Laura" : null;

        var answer = await Ask(question, name, language: language);

        Assert.DoesNotContain("Explicación de cuota", answer);
        Assert.DoesNotContain("Charge Explanation", answer);
        Assert.DoesNotContain("Periodo:", answer);
        // Siguen respondiendo con la lista de pagos de siempre
        Assert.Contains("- Laura Gomez (12/2026)", answer);
    }

    [Theory]
    [InlineData(SpanishQuestion, "es", "Explicación de cuota — Laura Gomez (2026-12)")]
    [InlineData(EnglishQuestion, "en", "Charge Explanation — Laura Gomez (2026-12)")]
    [InlineData("Desglosa la mensualidad de diciembre de Laura Gomez", "es", "Explicación de cuota — Laura Gomez (2026-12)")]
    [InlineData("¿Cómo se calcula la cuota de Laura Gomez de 12/2026?", "es", "Explicación de cuota — Laura Gomez (2026-12)")]
    public async Task ExplanationWording_WorksEvenIfTheModelDoesNotMarkIt(string question, string language, string header)
    {
        var answer = await Ask(question, language: language, marked: false);

        Assert.Contains(header, answer);
        Assert.Contains(Money(476.61m, language == "es"), answer);
    }

    // ---- G. Casos límite ----

    [Theory]
    [InlineData("Explícame la cuota de Julio", "es", "Periodo: diciembre de 2026")]
    [InlineData("Explícame la cuota de agosto de Julio", "es", "Periodo: agosto de 2026")]
    [InlineData("Explícame la cuota de julio de Julio", "es", "Periodo: julio de 2026")]
    [InlineData("Explain Julio's charge", "en", "Period: December 2026")]
    public async Task TenantNamedLikeAMonth_IsNotReadAsThePeriod(string question, string language, string period)
    {
        AddContract(AddTenant("Julio Vega"), 310.10m, new DateTime(2025, 1, 1));

        var answer = await Ask(question, "Julio", language: language);

        Assert.StartsWith(period, answer);
        Assert.Contains("Julio Vega", answer);
    }

    [Theory]
    [InlineData("Explícame la cuota de diciembre del año pasado de Laura Gomez", "es", "Periodo: diciembre de 2026")]
    [InlineData("Explain Laura Gomez's charge for December last year", "en", "Period: December 2026")]
    public async Task DecemberOfLastYear_UsesThePreviousYearEvenIfTheModelDoesNot(string question, string language, string period)
    {
        _now = new DateTimeOffset(2027, 3, 10, 12, 0, 0, TimeSpan.Zero);

        var answer = await Ask(question, language: language, year: 2027, month: 12);

        Assert.StartsWith(period, answer);
        Assert.Contains(Money(476.61m, language == "es"), answer);
    }

    [Theory]
    [InlineData("Explícame las cuotas: la cuota de noviembre y diciembre de Laura Gomez", "es", "un mes cada vez")]
    [InlineData("Explain Laura Gomez's charge for November and December", "en", "one monthly charge at a time")]
    [InlineData("Explícame la cuota de diciembre de 2025 y 2026 de Laura Gomez", "es", "un mes cada vez")]
    public async Task SeveralPeriods_AsksForOneWithoutAmounts(string question, string language, string expected)
    {
        var answer = await Ask(question, language: language);

        Assert.Contains(expected, answer);
        AssertNoAmounts(answer);
    }

    [Fact]
    public async Task EnglishQuestionAfterSpanishConversation_IsAnsweredInEnglish()
    {
        var context = new AssistantContext();
        await Ask(SpanishQuestion, context: context);
        Assert.Equal("es", context.LastLanguage);

        // El modelo arrastra el idioma de la conversación
        var answer = await Ask(EnglishQuestion, language: "es", context: context);

        Assert.StartsWith("Period: December 2026", answer);
        Assert.Contains("Charge Explanation", answer);
        AssertNoSpanishFixedText(answer);
    }

    [Fact]
    public async Task FollowUpForAnotherTenant_KeepsThePeriodOfTheExplanation()
    {
        var marco = AddTenant("Marco Rinaldi");
        AddContract(marco, 333.33m, new DateTime(2025, 1, 1));
        var context = new AssistantContext();
        _now = new DateTimeOffset(2027, 2, 10, 12, 0, 0, TimeSpan.Zero);
        await Ask("Explícame la cuota de diciembre de 2026 de Laura Gomez", context: context);

        var answer = await Ask("¿Y la de Marco?", "Marco", year: null, month: null, context: context);

        Assert.StartsWith("Periodo: diciembre de 2026", answer);
        Assert.Contains("Marco Rinaldi", answer);
        Assert.DoesNotContain("Laura", answer);
        Assert.EndsWith(ChargeExplanationFormatter.Format(Service(marco, 2026, 12), true), answer);
        Assert.Equal(marco.Id, context.LastTenantId);
    }

    // ---- H. Seguimientos tras una explicación (reloj en diciembre de 2026) ----

    // Mes de la primera pregunta, seguimiento, inquilino que devuelve el modelo, mes esperado, mes del modelo e intención
    [Theory]
    [InlineData(12, "¿Y la del mes pasado?", "Laura Gomez", 11, 11, "data_query")]
    [InlineData(12, "¿Y la del mes pasado?", "Laura Gomez", 11, 12, "data_query")]
    [InlineData(12, "¿Y la del mes pasado?", "Laura Gomez", 11, null, "data_query")]
    [InlineData(12, "¿Y la del mes pasado?", "Laura Gomez", 11, 12, "previous_result_query")]
    [InlineData(12, "¿Y la del mes pasado?", "Laura Gomez", 11, null, "previous_result_query")]
    [InlineData(10, "¿Y la del mes pasado?", "Laura Gomez", 11, 10, "previous_result_query")]
    [InlineData(12, "¿Y la de Marco este mes?", "Marco Rinaldi", 12, 12, "data_query")]
    [InlineData(12, "¿Y la de Marco este mes?", "Marco Rinaldi", 12, null, "previous_result_query")]
    [InlineData(10, "¿Y la de Marco este mes?", "Marco Rinaldi", 12, 10, "data_query")]
    [InlineData(10, "¿Y la de Marco este mes?", "Marco Rinaldi", 12, 10, "previous_result_query")]
    public async Task FollowUpForAnotherCharge_ExplainsTheRequestedOne(
        int explainedMonth, string followUp, string modelTenant, int expectedMonth, int? modelMonth, string intent)
    {
        var marco = AddTenant("Marco Rinaldi");
        AddContract(marco, 333.33m, new DateTime(2025, 1, 1));
        var tenant = modelTenant == _laura.FullName ? _laura : marco;
        var context = new AssistantContext();
        var first = explainedMonth == 12 ? SpanishQuestion : "Explícame la cuota de octubre de Laura Gomez";
        await Ask(first, month: explainedMonth, context: context);
        Assert.Equal(explainedMonth, context.LastMonth);

        var answer = await Ask(followUp, modelTenant, month: modelMonth, context: context, intent: intent);

        var monthName = CultureInfo.GetCultureInfo("es-ES").DateTimeFormat.GetMonthName(expectedMonth);
        Assert.StartsWith($"Periodo: {monthName} de 2026", answer);
        Assert.EndsWith(ChargeExplanationFormatter.Format(Service(tenant, 2026, expectedMonth), true), answer);
        Assert.Contains(tenant.FullName, answer);
        Assert.Equal(tenant.Id, context.LastTenantId);
        Assert.Equal(expectedMonth, context.LastMonth);
    }

    [Theory]
    [InlineData("¿A qué mes corresponde?", "La consulta anterior correspondía a diciembre de 2026.")]
    [InlineData("¿Es de este mes?", "La consulta anterior correspondía a diciembre de 2026.")]
    [InlineData("Which month does it correspond to?", "The previous query corresponded to December 2026.")]
    public async Task QuestionAboutTheExplanation_KeepsUsingTheShortcut(string question, string expected)
    {
        var context = new AssistantContext();
        await Ask(SpanishQuestion, context: context);

        // Sin respuestas del modelo: el atajo contesta sin llamarlo
        _model.Respond();
        var (answer, _) = await _service.ResolveIntentAndGetDataAsync(question, context, _property.Id, clock: () => _now);

        Assert.Equal(expected, answer);
    }

    [Theory]
    [InlineData("¿A qué mes corresponde?")]
    [InlineData("¿Y la del mes pasado?")]
    [InlineData("¿Y la de Marco este mes?")]
    public async Task WithoutPreviousExplanation_TheKeywordShortcutIsUnchanged(string question)
    {
        AddPayment(_laura, 2026, 12, 420.50m, 0m, 420.50m);
        var context = new AssistantContext();
        await Ask("¿Cuánto ha pagado Laura en diciembre?", "Laura", context: context, marked: false);

        _model.Respond();
        var (answer, _) = await _service.ResolveIntentAndGetDataAsync(question, context, _property.Id, clock: () => _now);

        Assert.Equal("La consulta anterior correspondía a diciembre de 2026.", answer);
    }

    [Theory]
    [InlineData("¿Y la de Marco?")]
    [InlineData("¿Y la de noviembre?")]
    public async Task WithoutPreviousExplanation_TheModelShortcutIsUnchanged(string question)
    {
        AddPayment(_laura, 2026, 12, 420.50m, 0m, 420.50m);
        var context = new AssistantContext();
        var previous = await Ask("¿Cuánto ha pagado Laura en diciembre?", "Laura", context: context, marked: false);

        var answer = await Ask(question, null, context: context, marked: false, intent: "previous_result_query");

        Assert.Equal($"Según mi última consulta: {previous}", answer);
    }

    // ---- I. Inquilino llamado como un mes ----

    [Theory]
    [InlineData("Explícame la cuota de Julio", "es", 12, 12)]
    [InlineData("Explícame la cuota de Julio", "es", 12, 7)]
    [InlineData("Explícame la cuota de diciembre de Julio", "es", 12, 12)]
    [InlineData("Explain Julio's December charge", "en", 12, 12)]
    [InlineData("Explícame la cuota de julio de Julio", "es", 7, 7)]
    [InlineData("Explícame la cuota de julio de Julio", "es", 7, 12)]
    public async Task TenantNamedJulio_WithFullOrShortModelName_ReadsTheRightMonth(
        string question, string language, int expectedMonth, int modelMonth)
    {
        var julio = AddTenant("Julio Vega");
        AddContract(julio, 310.10m, new DateTime(2025, 1, 1));
        var spanish = language == "es";
        var monthName = CultureInfo.GetCultureInfo(spanish ? "es-ES" : "en-US").DateTimeFormat.GetMonthName(expectedMonth);
        var period = spanish ? $"Periodo: {monthName} de 2026" : $"Period: {monthName} 2026";

        foreach (var modelName in new[] { "Julio Vega", "Julio" })
        {
            var answer = await Ask(question, modelName, language: language, month: modelMonth);

            Assert.StartsWith(period, answer);
            Assert.EndsWith(ChargeExplanationFormatter.Format(Service(julio, 2026, expectedMonth), spanish), answer);
        }
    }

    // ---- Apoyo ----

    private async Task<string> Ask(
        string question,
        string? tenantName = "Laura Gomez",
        string language = "es",
        int? year = 2026,
        int? month = 12,
        AssistantContext? context = null,
        bool marked = true,
        string intent = "data_query")
    {
        var request = new
        {
            language,
            intent,
            resource = "payments",
            operation = "list",
            requested_outputs = marked ? new[] { new { field = "chargeExplanation", label = "Explicación" } } : [],
            confidence = 0.95
        };
        var filters = new List<object>();
        if (tenantName != null) filters.Add(new { field = "tenantName", @operator = "equals", value = tenantName });
        if (year != null) filters.Add(new { field = "year", @operator = "equals", value = year });
        if (month != null) filters.Add(new { field = "month", @operator = "equals", value = month });
        var plan = new
        {
            language,
            resource = "payments",
            operation = "list",
            filters,
            projection = marked ? new[] { "chargeExplanation" } : [],
            sort = Array.Empty<object>(),
            limit = 20,
            confidence = 0.95
        };
        _model.Respond(JsonSerializer.Serialize(request), JsonSerializer.Serialize(plan));

        var (answer, isSpanish) = await _service.ResolveIntentAndGetDataAsync(question, context, _property.Id, clock: () => _now);

        Assert.NotNull(answer);
        if (question == SpanishQuestion) Assert.True(isSpanish);
        if (question == EnglishQuestion) Assert.False(isSpanish);
        return answer!;
    }

    private ChargeExplanationResult Service(Tenant tenant, int year, int month, bool recalculate = false) =>
        ChargeExplanationService.ExplainFromDb(_db, _property.Id, tenant.Id, year, month, recalculate);

    private static string Money(decimal amount, bool spanish) =>
        amount.ToString("0.00", spanish ? CultureInfo.GetCultureInfo("es-ES") : CultureInfo.InvariantCulture) + " €";

    private static void AssertNoAmounts(string answer)
    {
        Assert.DoesNotContain("€", answer);
        Assert.DoesNotMatch(@"\d+[.,]\d{2}\b", answer);
    }

    private static void AssertNoSpanishFixedText(string answer)
    {
        var text = CategoryNames.Aggregate(answer, (current, name) => current.Replace(name, ""));
        Assert.DoesNotMatch("[áéíóúñÁÉÍÓÚÑ¿¡]", text);
        Assert.DoesNotMatch(
            @"(?i)\b(cuota|renta|gastos?|saldo|periodo|pago|pagado|parcial|fecha|estado|inquilino|contrato|factura\w*|mes|de|el|la|sin|no existe)\b",
            text);
    }

    private string DumpTables()
    {
        var connection = _db.Database.GetDbConnection();
        var tables = new List<string>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name";
            using var reader = command.ExecuteReader();
            while (reader.Read()) tables.Add(reader.GetString(0));
        }

        var dump = new StringBuilder();
        foreach (var table in tables)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY rowid";
            using var reader = command.ExecuteReader();
            dump.AppendLine($"== {table}");
            while (reader.Read())
            {
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                dump.AppendLine(string.Join("|", values.Select(v => v is byte[] b ? Convert.ToBase64String(b) : Convert.ToString(v, CultureInfo.InvariantCulture))));
            }
        }
        return dump.ToString();
    }

    private T Save<T>(T entity) where T : class
    {
        _db.Add(entity);
        _db.SaveChanges();
        return entity;
    }

    private Tenant AddTenant(string name, int? propertyId = null) =>
        Save(new Tenant { FullName = name, PropertyId = propertyId ?? _property.Id });

    private static DateTimeOffset Utc(DateTime date) => new(date, TimeSpan.Zero);

    private RentalContract AddContract(Tenant tenant, decimal rent, DateTime start, params (int CategoryId, decimal Percentage)[] overrides) =>
        Save(new RentalContract
        {
            PropertyId = tenant.PropertyId,
            TenantId = tenant.Id,
            StartDate = Utc(start),
            MonthlyRent = rent,
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 33.33m,
            ExpenseOverrides = overrides
                .Select(o => new ContractExpensePercentageOverride { CategoryId = o.CategoryId, Percentage = o.Percentage })
                .ToList()
        });

    private void AddInvoice(ExpenseCategory category, int year, int month, decimal amount) =>
        Save(new ExpenseInvoice
        {
            PropertyId = _property.Id,
            CategoryId = category.Id,
            Concept = "Factura ficticia",
            Year = year,
            Month = month,
            Amount = amount
        });

    private void AddPayment(Tenant tenant, int year, int month, decimal rent, decimal expenses, decimal paid,
        PaymentStatus status = PaymentStatus.Paid) =>
        Save(new MonthlyPayment
        {
            PropertyId = _property.Id,
            TenantId = tenant.Id,
            Year = year,
            Month = month,
            ExpectedRentAmount = rent,
            ExpectedExpenseAmount = expenses,
            PaidAmount = paid,
            Status = status,
            PaidDate = new DateTime(year, month, 5)
        });

    private class ModelHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new();

        public void Respond(params string[] contents)
        {
            _responses.Clear();
            foreach (var content in contents)
            {
                _responses.Enqueue(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { message = new { role = "assistant", content } } }
                }));
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responses.TryDequeue(out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
