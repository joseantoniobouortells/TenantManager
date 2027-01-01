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
/// P-040, docs/specs/assistant-charge-explanation.gherkin.md: año de un mes sin año y preguntas de seguimiento.
/// El modelo está simulado y el reloj es fijo (enero de 2027 salvo que la prueba lo cambie).
/// </summary>
[Collection("SettingsFile")]
public class AssistantChargeFollowUpTests : IDisposable
{
    private const string NoAnswerPattern =
        "No encuentro|¿De qué inquilino|Which tenant|I cannot find|He encontrado|I found multiple|puede ser|can be the month|Hay varios|There are several";

    private readonly string? _previousSettingsPath;
    private readonly string _tempDir;
    private readonly AppDbContext _db;
    private readonly ModelHandler _model = new();
    private readonly AiQueryService _service;
    private readonly Property _property;
    private readonly Tenant _laura;
    private readonly Tenant _marco;
    private readonly Tenant _julio;
    private DateTimeOffset _now = new(2027, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public AssistantChargeFollowUpTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        _previousSettingsPath = SettingsPersistence.SettingsFilePath;
        _tempDir = Path.Combine(Path.GetTempPath(), "tm-followup-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        SettingsPersistence.SettingsFilePath = Path.Combine(_tempDir, "settings.json");
        SettingsPersistence.SaveSettings(new AppSettings { IsAiEnabled = true, AiEndpoint = "http://mock/v1/chat/completions" });

        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=:memory:").Options;
        _db = new AppDbContext(options);
        _db.Database.OpenConnection();
        _db.Database.EnsureCreated();

        _property = Save(new Property { Name = "Vivienda de prueba" });
        _laura = AddTenant("Laura Gomez", 420.55m);
        _marco = AddTenant("Marco Rinaldi", 333.33m);
        _julio = AddTenant("Julio Vega", 310.10m);

        _service = new AiQueryService(_db, new LocalAiClient(new HttpClient(_model)));
    }

    public void Dispose()
    {
        SettingsPersistence.SettingsFilePath = _previousSettingsPath;
        _db.Dispose();
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // ---- 1. Seguimientos: periodo, inquilino e idioma ----

    [Theory]
    [InlineData("¿Y la del mes pasado?", "laura", 2026, 12)]
    [InlineData("And last month's?", "laura", 2026, 12)]
    [InlineData("¿Y la de hace un mes?", "laura", 2026, 12)]
    [InlineData("¿Y LA DEL MES PASADO?", "laura", 2026, 12)]
    [InlineData("Vale, ¿y la del mes pasado?", "laura", 2026, 12)]
    [InlineData("¿Y la del mes antepasado?", "laura", 2026, 11)]
    [InlineData("And the month before last?", "laura", 2026, 11)]
    [InlineData("¿Y la de hace dos meses?", "laura", 2026, 11)]
    [InlineData("¿Y la de hace 2 meses?", "laura", 2026, 11)]
    [InlineData("And three months ago?", "laura", 2026, 10)]
    [InlineData("¿Y la de hace 13 meses?", "laura", 2025, 12)]
    [InlineData("¿Y la de noviembre?", "laura", 2026, 11)]
    [InlineData("¿Y en noviembre?", "laura", 2026, 11)]
    [InlineData("¿Y la del mes anterior?", "laura", 2026, 11)]
    [InlineData("¿Y la de enero?", "laura", 2027, 1)]
    [InlineData("¿Y la de este mes?", "laura", 2027, 1)]
    [InlineData("¿Y la de junio?", "laura", 2026, 6)]
    [InlineData("¿Y la de noviembre de 2025?", "laura", 2025, 11)]
    [InlineData("¿Y la de Marco?", "marco", 2026, 12)]
    [InlineData("And Marco's?", "marco", 2026, 12)]
    [InlineData("¿Y Marco?", "marco", 2026, 12)]
    [InlineData("¿y marco?", "marco", 2026, 12)]
    [InlineData("What about Marco?", "marco", 2026, 12)]
    [InlineData("Explícame la de Marco", "marco", 2026, 12)]
    [InlineData("And Marco's November charge?", "marco", 2026, 11)]
    [InlineData("¿Y la del mes de julio?", "laura", 2026, 7)]
    [InlineData("¿Y la de Julio Vega?", "julio", 2026, 12)]
    [InlineData("¿Y la de Julio en agosto?", "julio", 2026, 8)]
    [InlineData("¿Y la de julio de Julio?", "julio", 2026, 7)]
    public async Task FollowUp_ExplainsTheExpectedTenantAndPeriod_WhateverTheModelSays(
        string question, string who, int year, int month)
    {
        var tenant = who == "laura" ? _laura : who == "marco" ? _marco : _julio;

        foreach (var mode in Enum.GetValues<Model>())
        {
            var context = await ExplainLaura(2026, 12);

            var answer = await Ask(question, context, mode);

            AssertExplains(answer, tenant, year, month, IsSpanishQuestion(question), context, $"{question} [{mode}]");
        }
    }

    // El seguimiento no nombra a nadie: se mantiene el inquilino de la explicación anterior
    [Theory]
    [InlineData("¿Y su cuota del mes pasado?", 2026, 12)]
    [InlineData("¿Y la suya de noviembre?", 2026, 11)]
    [InlineData("¿Me la puedes explicar para noviembre?", 2026, 11)]
    [InlineData("And for November, please?", 2026, 11)]
    public async Task FollowUpThatNamesNobody_KeepsThePreviousTenant(string question, int year, int month)
    {
        var context = await ExplainLaura(2026, 12);

        var answer = await Ask(question, context, Model.MarkedWrong);

        AssertExplains(answer, _laura, year, month, IsSpanishQuestion(question), context, question);
    }

    [Theory]
    [InlineData(2025, 3, "¿Y la de abril?", 2025, 4)]
    [InlineData(2025, 3, "¿Y la de septiembre?", 2024, 9)]
    [InlineData(2025, 3, "And September's?", 2024, 9)]
    [InlineData(2027, 1, "¿Y la de diciembre?", 2026, 12)]
    [InlineData(2026, 12, "¿Y la de enero?", 2027, 1)]
    public async Task FollowUpMonthWithoutYear_UsesTheClosestToTheExplainedOne(
        int explainedYear, int explainedMonth, string question, int year, int month)
    {
        var context = await ExplainLaura(explainedYear, explainedMonth);

        var answer = await Ask(question, context, Model.MarkedWrong);

        AssertExplains(answer, _laura, year, month, IsSpanishQuestion(question), context, question);
    }

    [Theory]
    [InlineData("Ana-Sofia Vidal", "¿Y la de Ana-Sofía Vidal?")]
    [InlineData("Ana-Sofia Vidal", "And Ana-Sofia's?")]
    [InlineData("Sean O'Brien", "And O'Brien's?")]
    [InlineData("Sean O'Brien", "¿Y la de Sean O’Brien?")]
    [InlineData("Maria del Carmen Ruiz", "¿Y la de María del Carmen?")]
    [InlineData("Maria del Carmen Ruiz", "¿Y LA DE MARÍA DEL CARMEN RUIZ?")]
    [InlineData("Abril Campos", "¿Y la de Abril Campos?")]
    public async Task FollowUp_FindsRegisteredCompoundNames(string fullName, string question)
    {
        var tenant = AddTenant(fullName, 280.05m);
        var context = await ExplainLaura(2026, 12);

        var answer = await Ask(question, context, Model.MarkedWrong);

        AssertExplains(answer, tenant, 2026, 12, IsSpanishQuestion(question), context, question);
    }

    // ---- 2. Otra persona que no se encuentra: nunca el inquilino anterior ----

    [Theory]
    [InlineData("¿Y la de Pedro?")]
    [InlineData("¿Y Pedro?")]
    [InlineData("¿y pedro?")]
    [InlineData("¿Y LA DE PEDRO?")]
    [InlineData("Y la de Pedro")]
    [InlineData("Explícame la de Pedro")]
    [InlineData("Vale, ¿y la de Pedro?")]
    [InlineData("Ahora la de Pedro")]
    [InlineData("¿Y el de Pedro?")]
    [InlineData("¿Y la del Pedro?")]
    [InlineData("¿Y la cuota de Pedro?")]
    [InlineData("¿Y para Pedro?")]
    [InlineData("¿Qué tal la de Pedro?")]
    [InlineData("¿Y la de Pedro en noviembre?")]
    [InlineData("¿Y la de noviembre de Pedro?")]
    [InlineData("¿Y la del mes pasado de Pedro?")]
    [InlineData("¿Y la de mayo de Pedro?")]
    [InlineData("¿Y Pedro Perez?")]
    [InlineData("¿y pedro perez?")]
    [InlineData("¿y pedro perez en noviembre?")]
    [InlineData("¿Y la de Pedro Ruiz Soler?")]
    [InlineData("¿Y la de la señora Marín?")]
    [InlineData("¿Y la de Julio Pérez?")]
    [InlineData("¿y la de julio perez?")]
    [InlineData("¿Y la de Abril Soto?")]
    [InlineData("¿Y la de Juan Carlos?")]
    [InlineData("¿Y la de María del Mar?")]
    [InlineData("¿Y la de Paco?")]
    [InlineData("¿Y la de Pepe?")]
    [InlineData("¿Y la de Marko?")]
    [InlineData("¿Y la de Laur?")]
    [InlineData("¿Y la de Laura Pérez?")]
    [InlineData("¿Y la de Marco Soto?")]
    [InlineData("¿Y la de Marco Abril?")]
    [InlineData("¿Y la de Laura Mayo?")]
    [InlineData("¿Y la de Jean-Luc?")]
    [InlineData("¿Y la de O'Connor?")]
    [InlineData("¿Y la de Dolores?")]
    [InlineData("¿Y la de Consuelo?")]
    [InlineData("¿Y la de Sol?")]
    [InlineData("¿Y la de Luz?")]
    [InlineData("¿Y la de Perfecto?")]
    [InlineData("What about Pedro?")]
    [InlineData("How about Pedro?")]
    [InlineData("And Pedro?")]
    [InlineData("and pedro?")]
    [InlineData("And Pedro's?")]
    [InlineData("AND PEDRO'S?")]
    [InlineData("And the charge for Pedro?")]
    [InlineData("And the one for Pedro?")]
    [InlineData("And Pedro's November charge?")]
    [InlineData("And for Pedro last month?")]
    [InlineData("Explain Pedro's")]
    [InlineData("and john smith?")]
    [InlineData("And Mrs Smith's?")]
    [InlineData("And O'Brien's?")]
    [InlineData("And Mary-Jane's?")]
    [InlineData("And Will's?")]
    [InlineData("And April Soto's?")]
    [InlineData("What about June Carter?")]
    [InlineData("And Julio Perez's?")]
    [InlineData("What about Can?")]
    public async Task FollowUpNamingAnUnknownPerson_NeverShowsAmounts(string question)
    {
        AddPayment(_laura, 2026, 12);

        // El modelo devuelve al inquilino anterior, con y sin la marca de explicación
        foreach (var mode in new[] { Model.MarkedWrong, Model.RepeatsMarked, Model.RepeatsUnmarked, Model.PreviousResult })
        {
            var context = await ExplainLaura(2026, 12);

            var answer = await Ask(question, context, mode);

            AssertNoAmounts(answer, $"{question} [{mode}]");
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, NoAnswerPattern),
                $"{question} [{mode}] no pide aclaración: {answer}");
            Assert.Equal(_laura.Id, context.LastTenantId);
        }
    }

    [Theory]
    [InlineData("¿Y la de otro inquilino?", "¿De qué inquilino")]
    [InlineData("¿Y la de otra persona?", "¿De qué inquilino")]
    [InlineData("And another tenant's?", "Which tenant")]
    [InlineData("¿Y la de Julio?", "puede ser el mes o un inquilino")]
    [InlineData("And Julio's?", "can be the month or a tenant")]
    public async Task FollowUpWithoutAnIdentifiablePerson_AsksWithoutAmounts(string question, string expected)
    {
        var context = await ExplainLaura(2026, 12);

        var answer = await Ask(question, context, Model.RepeatsMarked);

        Assert.Contains(expected, answer);
        AssertNoAmounts(answer, question);
    }

    [Theory]
    [InlineData("¿Y la de Laura?")]
    [InlineData("And Laura's?")]
    public async Task FollowUpWithAnAmbiguousName_AsksWithoutAmounts(string question)
    {
        AddTenant("Laura Sanz", 777.77m);
        var context = await ExplainLaura(2026, 12);

        var answer = await Ask(question, context, Model.RepeatsMarked);

        Assert.Contains("Laura Sanz", answer);
        AssertNoAmounts(answer, question);
    }

    // ---- 3. Preguntas completas: año ----

    [Theory]
    [InlineData("2027-01-15", "Explícame la cuota de diciembre de Laura Gomez", 2026, 12)]
    [InlineData("2027-01-15", "Explain Laura Gomez's December charge", 2026, 12)]
    [InlineData("2027-01-15", "Explícame la cuota de enero de Laura Gomez", 2027, 1)]
    [InlineData("2027-01-15", "Explain Laura Gomez's January charge", 2027, 1)]
    [InlineData("2027-01-15", "Explícame la cuota de febrero de Laura Gomez", 2027, 2)]
    [InlineData("2027-01-15", "Explain Laura Gomez's February charge", 2027, 2)]
    [InlineData("2027-01-15", "Explícame la cuota de marzo de Laura Gomez", 2026, 3)]
    [InlineData("2027-01-15", "Explain Laura Gomez's March charge", 2026, 3)]
    [InlineData("2027-01-15", "Explícame la cuota de hace dos meses de Laura Gomez", 2026, 11)]
    [InlineData("2027-01-15", "Explain Laura Gomez's charge from two months ago", 2026, 11)]
    [InlineData("2027-01-15", "Explícame la cuota del mes antepasado de Laura Gomez", 2026, 11)]
    [InlineData("2027-01-15", "Explain Laura Gomez's charge for the month before last", 2026, 11)]
    [InlineData("2027-01-15", "Explícame la cuota del mes anterior de Laura Gomez", 2026, 12)]
    [InlineData("2027-01-15", "Explain Laura Gomez's charge for the previous month", 2026, 12)]
    [InlineData("2026-12-15", "Explícame la cuota de enero de Laura Gomez", 2027, 1)]
    [InlineData("2026-12-15", "Explícame la cuota de febrero de Laura Gomez", 2026, 2)]
    [InlineData("2026-12-15", "Explain Laura Gomez's February charge", 2026, 2)]
    [InlineData("2027-01-15", "Explícame la cuota de diciembre de 2025 de Laura Gomez", 2025, 12)]
    [InlineData("2027-01-15", "Explain Laura Gomez's March 2027 charge", 2027, 3)]
    public async Task CompleteQuestion_InfersTheYearWithoutTheModel(string today, string question, int year, int month)
    {
        _now = new DateTimeOffset(DateTime.SpecifyKind(DateTime.Parse(today, CultureInfo.InvariantCulture), DateTimeKind.Utc));

        foreach (var withConversation in new[] { false, true })
        {
            // Año y mes del modelo equivocados
            var context = withConversation ? await ExplainLaura(2025, 3) : new AssistantContext();

            var answer = await Ask(question, context, Model.MarkedWrongPeriod);

            AssertExplains(answer, _laura, year, month, question.StartsWith("Explícame"), context,
                $"{question} (conversación previa: {withConversation})");
        }
    }

    // ---- 4. Preguntas completas tras explicar a Laura, con el modelo repitiendo a Laura ----

    [Theory]
    [InlineData("Explícame la cuota de Marco")]
    [InlineData("Explain Marco's charge")]
    [InlineData("Explícame la cuota del inquilino Marco")]
    public async Task CompleteQuestionNamingAnotherTenant_UsesThatTenant(string question)
    {
        var context = await ExplainLaura(2026, 12);

        var answer = await Ask(question, context, Model.RepeatsMarked);

        AssertExplains(answer, _marco, 2027, 1, question.StartsWith("Explícame"), context, question);
    }

    [Theory]
    [InlineData("Explain Pedro's December charge")]
    [InlineData("Explícame la cuota de Pedro")]
    [InlineData("Explícame la cuota de diciembre de Julio Pérez")]
    [InlineData("Explain the charge for Pedro")]
    [InlineData("Explícame la cuota del inquilino Pedro")]
    [InlineData("Explain the charge for tenant Pedro")]
    [InlineData("Explícame la cuota que tiene Pedro")]
    [InlineData("Pedro: explícame la cuota de diciembre")]
    public async Task CompleteQuestionNamingAnUnknownPerson_NeverUsesThePreviousTenant(string question)
    {
        var context = await ExplainLaura(2026, 12);

        var answer = await Ask(question, context, Model.RepeatsMarked);

        AssertNoAmounts(answer, question);
    }

    [Theory]
    [InlineData("Explain Pedro's December charge")]
    [InlineData("Explícame la cuota de Pedro")]
    public async Task CompleteQuestionNamingAnUnknownPerson_ModelReturnsADifferentTenant_ShowsNoAmounts(string question)
    {
        var context = await ExplainLaura(2026, 12);

        var answer = await Ask(question, context, Model.MarkedWrong); // el modelo devuelve a Marco

        AssertNoAmounts(answer, question);
    }

    // ---- 5. No son seguimiento ----

    [Theory]
    [InlineData("¿Y los gastos?")]
    [InlineData("¿Cuánto se ingresó en noviembre?")]
    [InlineData("¿Y el pago de noviembre?")]
    [InlineData("¿Y por qué?")]
    [InlineData("¿A qué mes corresponde?")]
    public async Task OtherQuestions_AreNotTreatedAsFollowUps(string question)
    {
        var context = await ExplainLaura(2026, 12);

        Assert.False(ChargeExplanationRequestResolver.IsRecognizedFollowUp(
            question, context, _db.Tenants.AsNoTracking().ToList()));

        var answer = await Ask(question, context, Model.UnmarkedExpenses);

        Assert.DoesNotContain("Periodo:", answer);
        Assert.DoesNotContain("Explicación de cuota", answer);
        if (question == "¿A qué mes corresponde?")
            Assert.Equal("La consulta anterior correspondía a diciembre de 2026.", answer);
        else
            Assert.True(_model.Calls > 0, $"{question} no ha seguido el camino normal");
    }

    // ---- 6. Cadenas, cambio de vivienda y solo lectura ----

    [Fact]
    public async Task ChainOfFollowUps_KeepsTenantAndPeriodStepByStep()
    {
        var context = await ExplainLaura(2026, 12);
        var steps = new (string Question, Tenant Tenant, int Year, int Month)[]
        {
            ("¿Y la del mes pasado?", _laura, 2026, 12),
            ("¿Y la de noviembre?", _laura, 2026, 11),
            ("¿Y la de Marco?", _marco, 2026, 11),
            ("¿Y la del mes anterior?", _marco, 2026, 10),
            ("And Laura's?", _laura, 2026, 10),
            ("¿Y la de enero?", _laura, 2027, 1),
            ("¿Y la de Julio Vega?", _julio, 2027, 1),
            ("¿Y la de hace dos meses?", _julio, 2026, 11)
        };

        foreach (var step in steps)
        {
            var answer = await Ask(step.Question, context, Model.NoResponse);
            AssertExplains(answer, step.Tenant, step.Year, step.Month, IsSpanishQuestion(step.Question), context, step.Question);
        }
    }

    [Theory]
    [InlineData("¿Y la del mes pasado?", 2026, 12)]
    [InlineData("¿Y la de noviembre?", 2026, 11)]
    public async Task AfterAnUnknownPerson_TheNextFollowUpIsAboutThePreviousTenantAgain(string next, int year, int month)
    {
        var context = await ExplainLaura(2026, 12);
        AssertNoAmounts(await Ask("¿Y la de Pedro?", context, Model.RepeatsMarked), "¿Y la de Pedro?");

        var answer = await Ask(next, context, Model.RepeatsMarked);

        AssertExplains(answer, _laura, year, month, true, context, next);
    }

    [Theory]
    [InlineData("¿Y la del mes pasado?")]
    [InlineData("¿Y la de noviembre?")]
    [InlineData("And last month's?")]
    public async Task AfterChangingProperty_ThePreviousTenantIsNotUsed(string question)
    {
        var context = await ExplainLaura(2026, 12);
        var other = Save(new Property { Name = "Otra vivienda ficticia" });
        AddTenant("Nadia Ferrer", 999.99m, other.Id);

        var answer = await Ask(question, context, Model.RepeatsMarked, other.Id);

        AssertNoAmounts(answer, question);
        Assert.Matches(NoAnswerPattern, answer);
    }

    [Fact]
    public async Task FollowUps_DoNotCreateOrChangeAnyRecord()
    {
        AddPayment(_laura, 2026, 12);
        var context = await ExplainLaura(2026, 12);
        var before = Dump();

        foreach (var question in new[] { "¿Y la del mes pasado?", "¿Y la de Marco?", "¿Y la de Pedro?", "¿Y la de Julio?", "And three months ago?" })
            await Ask(question, context, Model.MarkedWrong);

        Assert.Equal(before, Dump());
        Assert.False(_db.ChangeTracker.HasChanges());
    }

    // ---- 7. Segunda ronda de P-040: el modelo repite a Laura cuando se le llama ----

    private static readonly Model[] RepeatingModes = { Model.RepeatsMarked, Model.RepeatsUnmarked, Model.PreviousResult };

    [Theory]
    [InlineData("Quiero la de Pedro")]
    [InlineData("Show me Pedro's")]
    public async Task Round2_UnknownPerson_AsksWithoutAmounts(string question)
    {
        AddPayment(_laura, 2026, 12);
        var failures = new List<string>();

        foreach (var mode in RepeatingModes.Append(Model.MarkedWrong))
        {
            var context = await ExplainLaura(2026, 12);
            var answer = await Ask(question, context, mode);

            var failure = Record.Exception(() =>
            {
                AssertNoAmounts(answer, question);
                Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, NoAnswerPattern),
                    $"{question} no pide aclaración: {answer}");
                Assert.Equal(_laura.Id, context.LastTenantId);
            });
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    [InlineData("¿Y la del Mes Pasado?", 2026, 12, true)]
    [InlineData("And Last Month's?", 2026, 12, false)]
    [InlineData("¿Y la de Laura mayo de 2026?", 2026, 5, true)]
    [InlineData("¿Y la de Laura de noviembre?", 2026, 11, true)]
    [InlineData("¿Y la de Noviembre?", 2026, 11, true)]
    [InlineData("And November's?", 2026, 11, false)]
    [InlineData("Explain her December charge", 2026, 12, false)]
    [InlineData("Explícame la cuota de diciembre detalladamente", 2026, 12, true)]
    public async Task Round2_FollowUpAboutLaura_ExplainsTheExpectedPeriod(
        string question, int year, int month, bool spanish)
    {
        var failures = new List<string>();

        foreach (var mode in RepeatingModes)
        {
            var context = await ExplainLaura(2026, 12);
            var answer = await Ask(question, context, mode);

            var failure = Record.Exception(
                () => AssertExplains(answer, _laura, year, month, spanish, context, question));
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    [InlineData("Sean O’Brien", "And O'Brien's?", false)]
    [InlineData("Can Yilmaz", "What about Can?", false)]
    [InlineData("José Prado", "¿Y la de Pepe?", true)]
    [InlineData("María José Ortega Molina", "¿Y la de María José?", true)]
    [InlineData("María José Ortega Molina", "¿Y la de Ortega?", true)]
    [InlineData("María José Ortega Molina", "And María José's?", false)]
    [InlineData("María José Ortega Molina", "What about Ortega?", false)]
    [InlineData("Juan Pablo Serrano Quiles", "¿Y la de Juan Pablo?", true)]
    [InlineData("Juan Pablo Serrano Quiles", "¿Y la de Serrano?", true)]
    public async Task Round2_FollowUp_FindsTheRegisteredPerson(string fullName, string question, bool spanish)
    {
        var tenant = AddTenant(fullName, 281.15m);
        var failures = new List<string>();

        foreach (var mode in RepeatingModes)
        {
            var context = await ExplainLaura(2026, 12);
            var answer = await Ask(question, context, mode);

            var failure = Record.Exception(
                () => AssertExplains(answer, tenant, 2026, 12, spanish, context, question));
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Fact]
    public async Task Round2_CanYouExplain_IsAboutLauraNotAboutTheTenantCalledCan()
    {
        AddTenant("Can Yilmaz", 281.15m);
        const string question = "Can you explain Laura Gomez's December charge?";

        foreach (var withConversation in new[] { false, true })
        {
            var context = withConversation ? await ExplainLaura(2026, 12) : new AssistantContext();
            var answer = await Ask(question, context, Model.RepeatsMarked);

            AssertExplains(answer, _laura, 2026, 12, false, context,
                $"{question} (conversación previa: {withConversation})");
        }
    }

    [Fact]
    public async Task Round2_LongerNameThanTheRegisteredOne_WithoutConversation_AsksWithoutAmounts()
    {
        const string question = "Explícame la cuota de Laura Gómez Pérez";
        var failures = new List<string>();

        foreach (var mode in new[] { Model.RepeatsMarked, Model.RepeatsUnmarked })
        {
            var answer = await Ask(question, new AssistantContext(), mode);

            var failure = Record.Exception(() =>
            {
                AssertNoAmounts(answer, question);
                Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, NoAnswerPattern),
                    $"{question} no pide aclaración: {answer}");
            });
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    [Theory]
    [InlineData("Explícame la cuota de diciembre de Laura Gomez", 2026, 12, true)]
    [InlineData("¿Puedes explicarme cómo se calcula la cuota de Laura este mes, por favor?", 2027, 1, true)]
    [InlineData("Hola, explícame la mensualidad de Laura", 2027, 1, true)]
    [InlineData("Explica la cuota de Laura del mes pasado con detalle", 2026, 12, true)]
    [InlineData("How is Laura Gomez's charge calculated?", 2027, 1, false)]
    [InlineData("Could you please break down the December charge for Laura?", 2026, 12, false)]
    [InlineData("Desglosa la cuota de alquiler de diciembre de Laura", 2026, 12, true)]
    public async Task Round2_CompleteQuestionWithoutConversation_ExplainsLaura(
        string question, int year, int month, bool spanish)
    {
        var failures = new List<string>();

        foreach (var mode in new[] { Model.RepeatsMarked, Model.RepeatsUnmarked, Model.MarkedWrongPeriod })
        {
            var context = new AssistantContext();
            var answer = await Ask(question, context, mode);

            var failure = Record.Exception(
                () => AssertExplains(answer, _laura, year, month, spanish, context, question));
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    // ---- 8. Tercera ronda de P-040: todos los modos del modelo simulado ----

    [Theory]
    [InlineData(2026, 12, "¿Y cómo se calcula la cuota de noviembre?", "laura", 2026, 11, true)]
    [InlineData(2026, 12, "¿Y me explicas la cuota de noviembre?", "laura", 2026, 11, true)]
    [InlineData(2026, 12, "And can you explain how November's charge is calculated?", "laura", 2026, 11, false)]
    [InlineData(2026, 10, "And how is last month's charge calculated?", "laura", 2026, 12, false)]
    [InlineData(2025, 3, "¿Y cómo se calcula la cuota de abril?", "laura", 2025, 4, true)]
    [InlineData(2025, 3, "Vale, ¿y cómo se calcula la cuota de abril?", "laura", 2025, 4, true)]
    [InlineData(2025, 3, "Ahora explícame la cuota de abril", "laura", 2025, 4, true)]
    [InlineData(2025, 3, "Now explain the April charge", "laura", 2025, 4, false)]
    [InlineData(2026, 12, "¿Y cómo se calcula la cuota de Marco?", "marco", 2026, 12, true)]
    [InlineData(2026, 12, "¿Y la de 'Marco'?", "marco", 2026, 12, true)]
    [InlineData(2026, 12, "And Marco's Jan charge?", "marco", 2027, 1, false)]
    [InlineData(2026, 12, "¿Y la de jan?", "laura", 2027, 1, true)]
    [InlineData(2026, 12, "And in Jan?", "laura", 2027, 1, false)]
    [InlineData(2026, 12, "¿Y la de 2025?", "laura", 2025, 12, true)]
    [InlineData(2026, 12, "What about November?", "laura", 2026, 11, false)]
    [InlineData(2026, 12, "¿Y la de hace un año?", "laura", 2025, 12, true)]
    [InlineData(2026, 12, "And the one from a year ago?", "laura", 2025, 12, false)]
    [InlineData(2026, 12, "¿Y la de hace dos años?", "laura", 2024, 12, true)]
    [InlineData(2026, 12, "¿Y la de noviembre de hace un año?", "laura", 2026, 11, true)]
    [InlineData(2026, 12, "And her charge for November?", "laura", 2026, 11, false)]
    [InlineData(2026, 12, "¿Y la de ella?", "laura", 2026, 12, true)]
    [InlineData(2026, 12, "¿Y su cuota?", "laura", 2026, 12, true)]
    [InlineData(2026, 12, "¿Y la de hace quince meses?", "laura", 2025, 10, true)]
    [InlineData(2026, 12, "And fifteen months ago?", "laura", 2025, 10, false)]
    [InlineData(2026, 12, "¿Y la de hace veintiún meses?", "laura", 2025, 4, true)]
    [InlineData(2026, 12, "And twenty-one months ago?", "laura", 2025, 4, false)]
    [InlineData(2026, 12, "¿Y la de hace veinticuatro meses?", "laura", 2025, 1, true)]
    [InlineData(2026, 12, "Muéstrame la cuota de Marco", "marco", 2026, 12, true)]
    [InlineData(2026, 12, "Show me Marco's charge", "marco", 2026, 12, false)]
    public async Task Round3_RecognizedFollowUp_ExplainsWithoutCallingTheModel(
        int explainedYear, int explainedMonth, string question, string who, int year, int month, bool spanish)
    {
        var tenant = who == "laura" ? _laura : _marco;

        await ForEveryMode(explainedYear, explainedMonth, question, (answer, context) =>
        {
            AssertExplains(answer, tenant, year, month, spanish, context, question);
            Assert.True(_model.Calls == 0, $"llama al modelo {_model.Calls} veces");
        });
    }

    [Theory]
    [InlineData("¿Y cómo se calcula la cuota de Pedro?", NoAnswerPattern)]
    [InlineData("And how is Pedro's charge calculated?", NoAnswerPattern)]
    [InlineData("What about pedro?", NoAnswerPattern)]
    [InlineData("¿Y la de 'Pedro'?", NoAnswerPattern)]
    [InlineData("¿Y la de ‘Pedro’?", NoAnswerPattern)]
    [InlineData("¿Y la de Jan?", "puede ser el mes o un inquilino")]
    [InlineData("And Jan's?", "can be the month or a tenant")]
    [InlineData("¿Y la de Jan Rinaldi?", NoAnswerPattern)]
    [InlineData("¿Y la de él?", "¿De qué inquilino")]
    [InlineData("And thirty-five months ago?", @"\?|[Ww]hich month")]
    [InlineData("Muéstrame la cuota de Pedro", NoAnswerPattern)]
    [InlineData("Show me Pedro's charge", NoAnswerPattern)]
    public async Task Round3_RecognizedFollowUp_AsksWithoutAmountsOrModel(string question, string expected)
    {
        await ForEveryMode(2026, 12, question, (answer, context) =>
        {
            AssertNoAmounts(answer, question);
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, expected), $"no pide aclaración: {answer}");
            Assert.Equal(_laura.Id, context.LastTenantId);
            Assert.True(_model.Calls == 0, $"llama al modelo {_model.Calls} veces; responde: {answer}");
        });
    }

    [Theory]
    [InlineData(2025, 3, "Explícame la cuota de diciembre", 2026, 12, true)]
    [InlineData(2026, 12, "Explícame la cuota de la habitación de Laura", 2027, 1, true)]
    [InlineData(2026, 12, "Explain the charge for Laura's room", 2027, 1, false)]
    public async Task Round3_NewQuestion_ExplainsLaura(
        int explainedYear, int explainedMonth, string question, int year, int month, bool spanish)
    {
        // "Explícame la cuota de diciembre" no nombra a nadie: solo se explica si el modelo repite a Laura
        var namesLaura = question.Contains("Laura");

        await ForEveryMode(explainedYear, explainedMonth, question, (answer, context) =>
        {
            bool explains = !IsUnusableModel(_mode)
                && (namesLaura || _mode is Model.RepeatsMarked or Model.RepeatsUnmarked or Model.PreviousResult
                    or Model.MarkedWrongPeriod);
            if (explains) AssertExplains(answer, _laura, year, month, spanish, context, question);
            else AssertNoAmounts(answer, question);
        });
    }

    [Theory]
    [InlineData("Explícame la cuota de 'Pedro'", NoAnswerPattern)]
    [InlineData("Explícame la cuota de la habitación de Pedro", NoAnswerPattern)]
    [InlineData("Explain the charge for Pedro's room", NoAnswerPattern)]
    [InlineData("Explícame la cuota de la habitación 3", "¿De qué inquilino")]
    [InlineData("Explain the charge for room 3", "Which tenant")]
    public async Task Round3_NewQuestion_AsksWithoutAmounts(string question, string expected)
    {
        await ForEveryMode(2026, 12, question, (answer, _) =>
        {
            AssertNoAmounts(answer, question);
            if (!IsUnusableModel(_mode))
                Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, expected), $"no pide aclaración: {answer}");
        });
    }

    private Model _mode;

    private static bool IsUnusableModel(Model mode) => mode is Model.EmptyPlan or Model.InvalidJson or Model.NoResponse;

    [Theory]
    [InlineData("What about occupancy?")]
    [InlineData("What about the tenants?")]
    [InlineData("And tenants?")]
    [InlineData("¿y ocupación?")]
    [InlineData("¿Y los inquilinos?")]
    [InlineData("¿Y el resumen?")]
    [InlineData("And Marco's phone number?")]
    [InlineData("What about Marco's email?")]
    [InlineData("¿Y el teléfono de Marco?")]
    [InlineData("¿Y el total de 2026?")]
    [InlineData("¿Y el total de noviembre?")]
    [InlineData("And in 2026?")]
    [InlineData("And last month's occupancy?")]
    [InlineData("¿Cuánto es la cuota de Marco?")]
    [InlineData("¿Quién debe la cuota?")]
    [InlineData("Muéstrame los pagos de Marco")]
    public async Task Round3_OtherQuestion_TakesTheGeneralPath(string question)
    {
        await ForEveryMode(2026, 12, question, (answer, _) =>
        {
            Assert.True(_model.Calls > 0, $"no llama al modelo; responde: {answer}");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(answer,
                    @"^(?:Periodo|Period):|No encuentro ningún inquilino|I cannot find"),
                $"sale explicación o inquilino no encontrado: {answer}");
        });
    }

    [Theory]
    [InlineData("Muéstrame la cuota de Pedro")]
    [InlineData("Show me Pedro's charge")]
    [InlineData("Muéstrame la cuota de Marco")]
    [InlineData("Show me Marco's charge")]
    public async Task Round3_ShowWithoutPreviousExplanation_CallsTheModel(string question)
    {
        await ForEveryMode(null, null, question, (answer, _) =>
            Assert.True(_model.Calls > 0, $"no llama al modelo; responde: {answer}"));
    }

    [Theory]
    [InlineData("Explícame la cuota de diciembre de Laura Gomez", "laura", 2026, 12)]
    [InlineData("Explain Laura Gomez's December charge", "laura", 2026, 12)]
    [InlineData("Explícame la cuota de Marco", "marco", 2027, 1)]
    [InlineData("Explícame la cuota de Pedro", null, 0, 0)]
    [InlineData("Explain Pedro's December charge", null, 0, 0)]
    [InlineData("Explícame la cuota de diciembre", null, 0, 0)]
    [InlineData("Explícame la cuota de la habitación 3", null, 0, 0)]
    [InlineData("Explícame la cuota de Julio", null, 0, 0)]
    public async Task Round3_CompleteQuestionWithoutUsableModel_NeverShowsSomebodyElse(
        string question, string? who, int year, int month)
    {
        var failures = new List<string>();

        foreach (var mode in new[] { Model.EmptyPlan, Model.InvalidJson, Model.NoResponse })
        {
            var context = new AssistantContext();
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = await Ask(question, context, mode);
                _output.WriteLine($"RESPUESTA10 | {question} | {mode} | {answer.Replace("\n", " / ")}");

                // Con importes, solo puede ser la explicación de la persona y el periodo nombrados
                if (answer.Contains('€'))
                {
                    Assert.True(who != null, $"muestra importes: {answer}");
                    AssertExplains(answer, who == "laura" ? _laura : _marco, year, month,
                        question.StartsWith("Explícame"), context, question);
                }
                else
                {
                    AssertNoAmounts(answer, question);
                }
            });
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>Runs the question once per model mode and reports every mode that fails.</summary>
    private async Task ForEveryMode(
        int? explainedYear, int? explainedMonth, string question, Action<string, AssistantContext> check)
    {
        var failures = new List<string>();

        foreach (var mode in Enum.GetValues<Model>())
        {
            var context = explainedYear is { } y ? await ExplainLaura(y, explainedMonth!.Value) : new AssistantContext();
            _mode = mode;
            var failure = await Record.ExceptionAsync(async () => check(await Ask(question, context, mode), context));
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    // ---- Apoyo ----

    private enum Model
    {
        MarkedWrong,        // otro inquilino, año y mes
        MarkedWrongPeriod,  // Laura, año y mes equivocados
        RepeatsMarked,      // repite al inquilino anterior y su periodo
        RepeatsUnmarked,    // igual, sin marca chargeExplanation
        EmptyPlan,
        UnmarkedExpenses,   // otro recurso
        PreviousResult,
        InvalidJson,
        NoResponse
    }

    private void SetModel(Model mode)
    {
        string Request(string intent, string resource, bool marked) => JsonSerializer.Serialize(new
        {
            language = "es",
            intent,
            resource,
            operation = "list",
            requested_outputs = marked ? new[] { new { field = "chargeExplanation", label = "Explicación" } } : [],
            confidence = 0.95
        });
        string Plan(string resource, bool marked, string? tenant, int? year, int? month)
        {
            var filters = new List<object>();
            if (tenant != null) filters.Add(new { field = "tenantName", @operator = "equals", value = tenant });
            if (year != null) filters.Add(new { field = "year", @operator = "equals", value = year });
            if (month != null) filters.Add(new { field = "month", @operator = "equals", value = month });
            return JsonSerializer.Serialize(new
            {
                language = "es",
                resource,
                operation = "list",
                filters,
                projection = marked ? new[] { "chargeExplanation" } : [],
                sort = Array.Empty<object>(),
                limit = 20,
                confidence = 0.95
            });
        }

        switch (mode)
        {
            case Model.MarkedWrong:
                _model.Respond(Request("data_query", "payments", true), Plan("payments", true, "Marco Rinaldi", 2024, 5));
                break;
            case Model.MarkedWrongPeriod:
                _model.Respond(Request("data_query", "payments", true), Plan("payments", true, "Laura Gomez", 2024, 5));
                break;
            case Model.RepeatsMarked:
                _model.Respond(Request("data_query", "payments", true), Plan("payments", true, "Laura Gomez", 2026, 12));
                break;
            case Model.RepeatsUnmarked:
                _model.Respond(Request("data_query", "payments", false), Plan("payments", false, "Laura Gomez", 2026, 12));
                break;
            case Model.EmptyPlan:
                _model.Respond("{}", "{}");
                break;
            case Model.UnmarkedExpenses:
                _model.Respond(Request("data_query", "expenses", false), Plan("expenses", false, null, 2026, 11));
                break;
            case Model.PreviousResult:
                _model.Respond(Request("previous_result_query", "payments", false), Plan("payments", false, "Laura Gomez", 2026, 12));
                break;
            case Model.InvalidJson:
                _model.Respond("esto no es JSON {", "tampoco {");
                break;
            default:
                _model.Respond();
                break;
        }
    }

    private async Task<string> Ask(string question, AssistantContext context, Model mode, int? propertyId = null)
    {
        SetModel(mode);
        var (answer, _) = await _service.ResolveIntentAndGetDataAsync(
            question, context, propertyId ?? _property.Id, clock: () => _now);
        Assert.NotNull(answer);
        return answer!;
    }

    private async Task<AssistantContext> ExplainLaura(int year, int month)
    {
        var context = new AssistantContext();
        var monthName = CultureInfo.GetCultureInfo("es-ES").DateTimeFormat.GetMonthName(month);
        var answer = await Ask($"Explícame la cuota de {monthName} de {year} de Laura Gomez", context, Model.RepeatsMarked);
        AssertExplains(answer, _laura, year, month, true, context, "explicación inicial");
        return context;
    }

    private static bool IsSpanishQuestion(string question) =>
        !(question.StartsWith("And", StringComparison.OrdinalIgnoreCase)
          || question.StartsWith("What", StringComparison.Ordinal)
          || question.StartsWith("How", StringComparison.Ordinal));

    private void AssertExplains(
        string answer, Tenant tenant, int year, int month, bool spanish, AssistantContext context, string label)
    {
        var culture = CultureInfo.GetCultureInfo(spanish ? "es-ES" : "en-US");
        var monthName = culture.DateTimeFormat.GetMonthName(month);
        var period = spanish ? $"Periodo: {monthName} de {year}" : $"Period: {monthName} {year}";
        var expected = ChargeExplanationFormatter.Format(
            ChargeExplanationService.ExplainFromDb(_db, _property.Id, tenant.Id, year, month, false), spanish);

        Assert.True(answer.StartsWith(period, StringComparison.Ordinal) && answer.Contains(tenant.FullName)
                && answer.EndsWith(expected, StringComparison.Ordinal),
            $"{label}\nEsperado: {period} / {tenant.FullName}\nObtenido: {answer}");
        Assert.Equal(tenant.Id, context.LastTenantId);
        Assert.Equal(year, context.LastYear);
        Assert.Equal(month, context.LastMonth);
    }

    private static void AssertNoAmounts(string answer, string label) =>
        Assert.True(!answer.Contains('€') && !System.Text.RegularExpressions.Regex.IsMatch(answer, @"\d+[.,]\d{2}\b"),
            $"{label} muestra importes:\n{answer}");

    private string Dump()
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
                dump.AppendLine(string.Join("|", values.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))));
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

    private Tenant AddTenant(string name, decimal rent, int? propertyId = null)
    {
        var tenant = Save(new Tenant { FullName = name, PropertyId = propertyId ?? _property.Id });
        Save(new RentalContract
        {
            PropertyId = tenant.PropertyId,
            TenantId = tenant.Id,
            StartDate = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
            MonthlyRent = rent,
            ExpensePaymentType = ExpensePaymentType.Variable,
            VariableExpensePercentage = 33.33m
        });
        return tenant;
    }

    private void AddPayment(Tenant tenant, int year, int month) =>
        Save(new MonthlyPayment
        {
            PropertyId = _property.Id,
            TenantId = tenant.Id,
            Year = year,
            Month = month,
            ExpectedRentAmount = 420.55m,
            ExpectedExpenseAmount = 0m,
            PaidAmount = 450.75m,
            Status = PaymentStatus.Paid,
            PaidDate = new DateTime(year, month, 5)
        });

    private class ModelHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses = new();

        /// <summary>Requests received since the last Respond.</summary>
        public int Calls { get; private set; }

        public void Respond(params string[] contents)
        {
            Calls = 0;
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
            Calls++;
            return Task.FromResult(_responses.TryDequeue(out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
