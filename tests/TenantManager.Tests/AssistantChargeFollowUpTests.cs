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

    public AssistantChargeFollowUpTests()
    {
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

    // ---- 9. P-044: «anterior» y «siguiente» cuentan desde el mes explicado ----

    [Theory]
    [InlineData("¿Y la cuota anterior?", "laura", -1, true)]
    [InlineData("¿Y la cuota siguiente?", "laura", 1, true)]
    [InlineData("And the previous charge?", "laura", -1, false)]
    [InlineData("And the next charge?", "laura", 1, false)]
    [InlineData("¿Y la cuota previa?", "laura", -1, true)]
    [InlineData("¿Y la cuota próxima?", "laura", 1, true)]
    [InlineData("¿Y la anterior cuota?", "laura", -1, true)]
    [InlineData("¿Y la próxima cuota?", "laura", 1, true)]
    [InlineData("¿Y la anterior?", "laura", -1, true)]
    [InlineData("¿Y la previa?", "laura", -1, true)]
    [InlineData("¿Y la siguiente?", "laura", 1, true)]
    [InlineData("¿Y la próxima?", "laura", 1, true)]
    [InlineData("And the previous one?", "laura", -1, false)]
    [InlineData("And the next one?", "laura", 1, false)]
    [InlineData("¿Y la cuota anterior de Marco?", "marco", -1, true)]
    [InlineData("¿Y la cuota siguiente de Marco?", "marco", 1, true)]
    [InlineData("¿Y la anterior de Marco?", "marco", -1, true)]
    [InlineData("¿Y la próxima de Marco?", "marco", 1, true)]
    [InlineData("And Marco's previous charge?", "marco", -1, false)]
    [InlineData("And Marco's next charge?", "marco", 1, false)]
    public async Task P044_AdjacentCharge_IsRelativeToTheExplainedMonthWithoutTheModel(
        string question, string who, int offset, bool spanish)
    {
        var tenant = who == "laura" ? _laura : _marco;

        // Lejos de hoy, y los dos cambios de año
        foreach (var (year, month) in new[] { (2025, 6), (2026, 1), (2025, 12) })
        {
            var expected = new DateTime(year, month, 1).AddMonths(offset);

            await ForEveryMode(year, month, question, (answer, context) =>
            {
                AssertExplains(answer, tenant, expected.Year, expected.Month, spanish, context,
                    $"{question} tras {month}/{year}");
                Assert.True(_model.Calls == 0, $"llama al modelo {_model.Calls} veces");
            });
        }
    }

    [Fact]
    public async Task P044_RepeatedPreviousCharge_KeepsGoingBack()
    {
        var context = await ExplainLaura(2026, 2);

        foreach (var (year, month) in new[] { (2026, 1), (2025, 12), (2025, 11) })
        {
            var answer = await Ask("¿Y la cuota anterior?", context, Model.MarkedWrong);

            AssertExplains(answer, _laura, year, month, true, context, $"encadenada {month}/{year}");
        }
    }

    [Theory]
    [InlineData("¿Y la cuota anterior de Pedro?")]
    [InlineData("¿Y la siguiente de Pedro?")]
    [InlineData("And Pedro's previous charge?")]
    [InlineData("And Pedro's next one?")]
    public async Task P044_AdjacentChargeOfUnknownPerson_AsksWithoutAmountsOrModel(string question)
    {
        await ForEveryMode(2026, 12, question, (answer, context) =>
        {
            AssertNoAmounts(answer, question);
            Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, NoAnswerPattern),
                $"no pide aclaración: {answer}");
            Assert.Equal(_laura.Id, context.LastTenantId);
            Assert.True(_model.Calls == 0, $"llama al modelo {_model.Calls} veces; responde: {answer}");
        });
    }

    // Hoy es enero de 2027 y lo explicado, marzo de 2025: así se distingue desde dónde se cuenta
    [Theory]
    [InlineData("¿Y la cuota del mes pasado?", 2026, 12, true)]
    [InlineData("And last month's charge?", 2026, 12, false)]
    [InlineData("¿Y la cuota del mes anterior?", 2025, 2, true)]
    [InlineData("¿Y la cuota del mes siguiente?", 2025, 4, true)]
    [InlineData("And the previous month?", 2025, 2, false)]
    [InlineData("And the following month?", 2025, 4, false)]
    [InlineData("¿Y la cuota del próximo mes?", 2027, 2, true)]
    [InlineData("And next month's charge?", 2027, 2, false)]
    [InlineData("¿Y la cuota del año anterior?", 2024, 3, true)]
    [InlineData("¿Y la cuota del año siguiente?", 2026, 3, true)]
    [InlineData("And the charge for the previous year?", 2024, 3, false)]
    [InlineData("And the previous year's charge?", 2024, 3, false)]
    [InlineData("¿Y la cuota anterior, la de noviembre?", 2024, 11, true)]
    [InlineData("¿Y la cuota siguiente, la de noviembre?", 2024, 11, true)]
    [InlineData("And the previous charge, the one for November?", 2024, 11, false)]
    public async Task P044_OtherPeriodWording_KeepsItsMeaning(string question, int year, int month, bool spanish)
    {
        await ForEveryMode(2025, 3, question, (answer, context) =>
        {
            AssertExplains(answer, _laura, year, month, spanish, context, question);
            Assert.True(_model.Calls == 0, $"llama al modelo {_model.Calls} veces");
        });
    }

    [Theory]
    [InlineData("¿Y los gastos anteriores?")]
    [InlineData("¿Y el inquilino anterior?")]
    [InlineData("And the previous tenant?")]
    [InlineData("¿Y el año anterior?")]
    [InlineData("And the previous year?")]
    [InlineData("And the next tenant?")]
    [InlineData("¿Y el pago anterior?")]
    [InlineData("¿Y la próxima factura?")]
    [InlineData("¿Y el contrato anterior?")]
    [InlineData("¿Y la habitación siguiente?")]
    public async Task P044_PreviousOrNextOfAnotherTopic_TakesTheGeneralPath(string question)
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
    [InlineData("¿Y la cuota anterior?")]
    [InlineData("And the next charge?")]
    [InlineData("¿Y la siguiente?")]
    public async Task P044_WithoutPreviousExplanation_IsNotAFollowUp(string question)
    {
        Assert.False(ChargeExplanationRequestResolver.IsRecognizedFollowUp(
            question, new AssistantContext(), new[] { _laura, _marco, _julio }));

        await ForEveryMode(null, null, question, (answer, _) =>
            Assert.True(_model.Calls > 0, $"no llama al modelo; responde: {answer}"));
    }

    [Theory]
    [InlineData("Vale, ¿y la anterior?", -1, true)]
    [InlineData("Gracias. Y la cuota siguiente", 1, true)]
    [InlineData("Y la cuota anterior", -1, true)]
    [InlineData("¿Y LA CUOTA ANTERIOR?", -1, true)]
    [InlineData("What about the previous charge?", -1, false)]
    [InlineData("And the following charge?", 1, false)]
    [InlineData("¿Y la mensualidad previa?", -1, true)]
    [InlineData("¿Y cómo se calcula la cuota anterior?", -1, true)]
    [InlineData("¿Y la cuota anterior, por favor?", -1, true)]
    [InlineData("¿Y la anterior por favor?", -1, true)]
    [InlineData("¿Y ahora la siguiente?", 1, true)]
    public async Task P044_CourtesyAndVariants_ExplainTheAdjacentMonth(string question, int offset, bool spanish)
    {
        var expected = new DateTime(2026, 1, 1).AddMonths(offset);

        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, _laura, expected.Year, expected.Month, spanish, context, question));
    }

    [Theory]
    [InlineData("And Marco's previous?", -1)]
    [InlineData("And Marco's next?", 1)]
    public async Task P044_NameFollowedOnlyByPreviousOrNext_ExplainsThatPerson(string question, int offset)
    {
        var expected = new DateTime(2026, 1, 1).AddMonths(offset);

        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, _marco, expected.Year, expected.Month, false, context, question));
    }

    [Fact]
    public async Task P044_MixedChain_CountsFromTheLastExplanation()
    {
        var context = await ExplainLaura(2026, 1);

        foreach (var (question, tenant, year, month) in new[]
                 {
                     ("¿Y la cuota anterior?", _laura, 2025, 12),
                     ("¿Y la siguiente?", _laura, 2026, 1),
                     ("¿Y la de Marco?", _marco, 2026, 1),
                     ("¿Y la anterior?", _marco, 2025, 12)
                 })
        {
            var answer = await Ask(question, context, Model.MarkedWrong);

            AssertExplains(answer, tenant, year, month, true, context, question);
        }
    }

    [Theory]
    [InlineData("¿Y la cuota anterior de Julio Vega?", "Julio Vega", -1)]
    [InlineData("¿Y la siguiente de Julio Vega?", "Julio Vega", 1)]
    [InlineData("¿Y la cuota anterior de Nora Mayo?", "Nora Mayo", -1)]
    public async Task P044_TenantNamedLikeAMonth_ExplainsTheAdjacentMonth(string question, string name, int offset)
    {
        var tenant = name == "Julio Vega" ? _julio : AddTenant(name, 289.15m);
        var expected = new DateTime(2026, 1, 1).AddMonths(offset);

        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, tenant, expected.Year, expected.Month, true, context, question));
    }

    [Theory]
    [InlineData("¿Y la anterior de Julio?")]
    [InlineData("¿Y la cuota siguiente de Julio?")]
    public async Task P044_AmbiguousMonthName_AsksWithoutAmounts(string question)
    {
        await ForEveryMode(2026, 1, question, (answer, _) =>
        {
            AssertNoAmounts(answer, question);
            Assert.Contains("puede ser el mes o un inquilino", answer);
        });
    }

    [Theory]
    [InlineData(2026, 3, "¿Y la cuota anterior de 2025?", 2025, 3)]
    [InlineData(2026, 1, "¿Y la cuota anterior de 2025?", 2025, 12)]
    [InlineData(2025, 12, "¿Y la cuota siguiente del año pasado?", 2026, 1)]
    [InlineData(2026, 6, "¿Y la cuota siguiente del año pasado?", 2026, 7)]
    [InlineData(2025, 6, "¿Y la cuota siguiente del año pasado?", 2026, 6)]
    public async Task P044_AdjacentChargeWithYear_FollowsTheStatedYear(
        int explainedYear, int explainedMonth, string question, int year, int month)
    {
        await ForEveryMode(explainedYear, explainedMonth, question, (answer, context) =>
            AssertExplains(answer, _laura, year, month, true, context, question));
    }

    [Theory]
    [InlineData("¿Y la próxima vez?")]
    [InlineData("¿Y la habitación anterior?")]
    [InlineData("¿Y la factura siguiente?")]
    [InlineData("And the next payment?")]
    [InlineData("¿Y el inquilino siguiente?")]
    [InlineData("¿Y el inquilino anterior, por favor?")]
    [InlineData("And the previous tenant, please?")]
    [InlineData("¿Y la anterior factura?")]
    public async Task P044_OtherTopicVariants_DoNotExplainAnotherMonth(string question)
    {
        await ForEveryMode(2026, 12, question, (answer, _) =>
        {
            Assert.True(_model.Calls > 0, $"no llama al modelo; responde: {answer}");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(answer, @"^(?:Periodo|Period):"),
                $"sale una explicación: {answer.Split('\n')[0]}");
        });
    }

    [Theory]
    [InlineData("¿Y la cuota del inquilino Marco?", true)]
    [InlineData("And the charge for tenant Marco?", false)]
    public async Task P044_ChargeNamingTenantWithTheWord_KeepsTheExplainedMonth(string question, bool spanish)
    {
        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, _marco, 2026, 1, spanish, context, question));
    }

    [Theory]
    [InlineData("¿Y la del inquilino anterior?")]
    [InlineData("¿Y la del inquilino siguiente?")]
    public async Task P044_ChargeOfAdjacentTenant_DoesNotMoveTheMonth(string question)
    {
        await ForEveryMode(2026, 1, question, (_, context) =>
        {
            Assert.Equal(2026, context.LastYear);
            Assert.Equal(1, context.LastMonth);
        });
    }

    [Fact]
    public async Task P044_ChargeOfAnotherTenant_AsksWithoutAmounts()
    {
        await ForEveryMode(2026, 1, "¿Y la de otro inquilino?", (answer, context) =>
        {
            AssertNoAmounts(answer, "¿Y la de otro inquilino?");
            Assert.Equal(1, context.LastMonth);
        });
    }

    // Detrás de «la anterior» no hay otro sustantivo: sigue refiriéndose a la cuota
    [Theory]
    [InlineData("¿Y la anterior también?", -1)]
    [InlineData("¿Y la siguiente entonces?", 1)]
    public async Task P044_AdjacentChargeFollowedByAnAdverb_ExplainsTheAdjacentMonth(string question, int offset)
    {
        var expected = new DateTime(2026, 1, 1).AddMonths(offset);

        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, _laura, expected.Year, expected.Month, true, context, question));
    }

    // Detrás de «la anterior / la siguiente» hay una palabra de función, de cierre o puntuación
    [Theory]
    [InlineData("¿Y la anterior cómo se calculó?", -1, true)]
    [InlineData("¿Y la anterior en detalle?", -1, true)]
    [InlineData("¿Y la anterior a esa?", -1, true)]
    [InlineData("¿Y la siguiente con el desglose?", 1, true)]
    [InlineData("¿Y la anterior por qué conceptos sale?", -1, true)]
    [InlineData("¿Y la anterior y la siguiente?", -1, true)]
    [InlineData("¿Y la anterior gracias?", -1, true)]
    [InlineData("¿Y la siguiente ahora?", 1, true)]
    [InlineData("And the previous one too?", -1, false)]
    [InlineData("And the previous too?", -1, false)]
    [InlineData("And the next then?", 1, false)]
    [InlineData("And the previous now?", -1, false)]
    [InlineData("And the next also?", 1, false)]
    [InlineData("And the previous thanks?", -1, false)]
    [InlineData("And the next with the breakdown?", 1, false)]
    public async Task P044_AdjacentChargeWithoutTheWord_ExplainsTheAdjacentMonth(string question, int offset, bool spanish)
    {
        // Los dos cambios de año
        foreach (var (year, month) in new[] { (2026, 1), (2025, 12) })
        {
            var expected = new DateTime(year, month, 1).AddMonths(offset);

            await ForEveryMode(year, month, question, (answer, context) =>
            {
                AssertExplains(answer, _laura, expected.Year, expected.Month, spanish, context,
                    $"{question} tras {month}/{year}");
                Assert.True(_model.Calls == 0, $"llama al modelo {_model.Calls} veces");
            });
        }
    }

    // Palabras que no son nombre ni sustantivo de otro tema: si sale una explicación, es la del mes contiguo
    [Theory]
    [InlineData("¿Y la anterior exactamente cómo se calculó?", -1)]
    [InlineData("¿Y la anterior salió igual?", -1)]
    [InlineData("¿Y la anterior sale igual?", -1)]
    [InlineData("¿Y la anterior porfa?", -1)]
    [InlineData("¿Y la anterior puedes explicarla?", -1)]
    [InlineData("¿Y la siguiente completa?", 1)]
    [InlineData("¿Y la anterior tiene el mismo desglose?", -1)]
    [InlineData("And the previous exactly how was it calculated?", -1)]
    [InlineData("And the previous full breakdown?", -1)]
    public async Task P044_AdjacentChargeFollowedByOtherKnownWords_NeverExplainsAnotherMonth(string question, int offset)
    {
        var expected = new DateTime(2026, 1, 1).AddMonths(offset);
        var spanish = IsSpanishQuestion(question);

        await ForEveryMode(2026, 1, question, (answer, context) =>
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(answer, @"^(?:Periodo|Period):"))
                AssertExplains(answer, _laura, expected.Year, expected.Month, spanish, context, question);
        });
    }

    [Theory]
    [InlineData("¿Y la anterior de Marco cómo se calculó?", -1, true)]
    [InlineData("¿Y la siguiente de Marco en detalle?", 1, true)]
    [InlineData("And Marco's previous one too?", -1, false)]
    public async Task P044_AdjacentChargeOfAnotherPersonWithMoreWords_ExplainsThatPerson(
        string question, int offset, bool spanish)
    {
        var expected = new DateTime(2026, 1, 1).AddMonths(offset);

        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, _marco, expected.Year, expected.Month, spanish, context, question));
    }

    [Theory]
    [InlineData("¿Y la anterior de Pedro cómo se calculó?")]
    [InlineData("¿Y la anterior de Marko por qué conceptos sale?")]
    [InlineData("¿Y la de No?")]
    [InlineData("¿Y la de Salió?")]
    [InlineData("¿Y la de Igual?")]
    [InlineData("¿Y la de Desde?")]
    [InlineData("¿Y la anterior de Si?")]
    [InlineData("And Too's?")]
    [InlineData("What about But?")]
    public async Task P044_UnknownNameLikeAWord_AsksWithoutAmounts(string question)
    {
        await ForEveryMode(2026, 1, question, (answer, context) =>
        {
            AssertNoAmounts(answer, question);
            Assert.Matches(NoAnswerPattern, answer);
            Assert.Equal(_laura.Id, context.LastTenantId);
        });
    }

    [Theory]
    [InlineData("Nora Salió", "¿Y la de Salió?", 0)]
    [InlineData("Igual", "¿Y la de Igual?", 0)]
    [InlineData("Según", "¿y la de según?", 0)]
    [InlineData("No", "¿Y la anterior de No?", -1)]
    public async Task P044_TenantNamedLikeAWord_ExplainsThatPerson(string name, string question, int offset)
    {
        var tenant = AddTenant(name, 265.45m);
        var expected = new DateTime(2026, 1, 1).AddMonths(offset);

        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, tenant, expected.Year, expected.Month, true, context, question));
    }

    [Theory]
    [InlineData("¿Y la de Marco como la anterior?", true)]
    [InlineData("¿Y la de Marco igual que la anterior?", true)]
    [InlineData("¿Y la de Marco por qué conceptos sale?", true)]
    [InlineData("¿Y la de Marco igual a la anterior?", true)]
    [InlineData("¿Y la de Marco igual al anterior?", true)]
    [InlineData("¿Y la de Marco como en la anterior?", true)]
    [InlineData("¿Y la de Marco como la cuota anterior?", true)]
    public async Task P044_ComparisonOrConcepts_ExplainsThatPersonInTheSameMonth(string question, bool spanish)
    {
        await ForEveryMode(2026, 1, question, (answer, context) =>
            AssertExplains(answer, _marco, 2026, 1, spanish, context, question));
    }

    [Theory]
    [InlineData("And Marco's, same as the previous one?")]
    [InlineData("And Marco's, like the previous one?")]
    public async Task P044_EnglishComparison_DoesNotMoveTheMonth(string question)
    {
        // Estas preguntas van al modelo, que en la simulación responde en español: solo se mira persona y mes
        await ForEveryMode(2026, 1, question, (answer, context) =>
        {
            if (System.Text.RegularExpressions.Regex.IsMatch(answer, @"^(?:Periodo|Period):"))
                AssertExplains(answer, _marco, 2026, 1, answer.StartsWith("Periodo:"), context, question);
        });
    }

    // No está claro a qué se refieren: vale pedir el mes o el camino general, nunca repetir el mes explicado
    [Theory]
    [InlineData("¿Y el anterior?", true)]
    [InlineData("And next?", false)]
    [InlineData("¿Y el desglose anterior?", true)]
    public async Task P044_UnclearPreviousOrNext_NeverSilentlyRepeatsTheExplainedMonth(string question, bool spanish)
    {
        var clarification = spanish
            ? "¿De qué mes quieres que explique la cuota?"
            : "Which month's charge do you want me to explain?";

        // Lejos de hoy y el mismo periodo que repite el modelo simulado
        foreach (var (year, month) in new[] { (2025, 6), (2026, 12) })
        {
            var culture = CultureInfo.InvariantCulture.DateTimeFormat;
            var spanishMonth = CultureInfo.GetCultureInfo("es-ES").DateTimeFormat.GetMonthName(month);

            await ForEveryMode(year, month, question, (answer, _) =>
            {
                Assert.True(answer == clarification || _model.Calls > 0,
                    $"tras {month}/{year} ni aclara ni va al modelo: {answer}");
                Assert.False(answer.StartsWith($"Periodo: {spanishMonth} de {year}", StringComparison.Ordinal)
                        || answer.StartsWith($"Period: {culture.GetMonthName(month)} {year}", StringComparison.Ordinal),
                    $"tras {month}/{year} repite el mes explicado: {answer}");
            });
        }
    }

    [Fact]
    public async Task P044_HowThePreviousTenantWasCalculated_DoesNotExplainLaura()
    {
        await ForEveryMode(2025, 6, "¿Y el inquilino anterior cómo se calculó?", (answer, _) =>
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(answer, @"^(?:Periodo|Period):")
                         && answer.Contains(_laura.FullName), $"explica a Laura: {answer}"));
    }

    [Theory]
    [InlineData("¿Y la anterior otra vez?", "laura", 2025, 5)]
    [InlineData("¿Y la de Marco paso a paso?", "marco", 2025, 6)]
    [InlineData("¿Y la de Marco con más detalles?", "marco", 2025, 6)]
    [InlineData("¿Y el total de la cuota de Marco?", "marco", 2025, 6)]
    // Sin conector es una pregunta nueva: sin mes, el actual
    [InlineData("Explícame otra vez la cuota de Laura", "laura", 2027, 1)]
    public async Task P044_EverydayWordsAroundTheCharge_KeepTheirMeaning(string question, string who, int year, int month)
    {
        var tenant = who == "laura" ? _laura : _marco;

        await ForEveryMode(2025, 6, question, (answer, context) =>
        {
            // Una pregunta nueva sin modelo utilizable puede no resolverse, pero nunca mostrar otra cosa
            if (question.StartsWith("Explícame") && IsUnusableModel(_mode) && !answer.Contains('€'))
                return;
            AssertExplains(answer, tenant, year, month, true, context, question);
        });
    }

    [Theory]
    [InlineData("¿Y la de Pedro paso a paso?")]
    [InlineData("Explícame otra vez la cuota de Pedro")]
    public async Task P044_EverydayWordsWithAnUnknownName_ShowNoAmounts(string question)
    {
        await ForEveryMode(2025, 6, question, (answer, context) =>
        {
            AssertNoAmounts(answer, question);
            if (!question.StartsWith("Explícame") || !IsUnusableModel(_mode))
                Assert.Matches(NoAnswerPattern, answer);
            Assert.Equal(_laura.Id, context.LastTenantId);
        });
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

    // ---- 10. P-047: la cuota anterior o siguiente, con o sin «y» y con «pasada», «que viene» o «last» ----

    // Ejemplos de «The previous or next charge after an explanation» y variantes, con y sin cambio de año
    [Theory]
    [InlineData("¿Y la cuota anterior?", -1, true)]
    [InlineData("¿Y la siguiente?", 1, true)]
    [InlineData("¿Y la cuota pasada?", -1, true)]
    [InlineData("¿Y la cuota que viene?", 1, true)]
    [InlineData("And the last charge?", -1, false)]
    [InlineData("Explícame la cuota anterior", -1, true)]
    [InlineData("Explain the next charge", 1, false)]
    [InlineData("Explícame la cuota pasada", -1, true)]
    [InlineData("Explícame la cuota siguiente", 1, true)]
    [InlineData("Explícame la próxima cuota", 1, true)]
    [InlineData("Explícame la cuota que viene", 1, true)]
    [InlineData("Explain the previous charge", -1, false)]
    [InlineData("Explain the last charge", -1, false)]
    public async Task P047_AdjacentCharge_CountsFromTheExplainedMonth(string question, int offset, bool spanish)
    {
        // Diciembre de 2026 es el ejemplo de la especificación; junio de 2025 está lejos de hoy
        foreach (var (year, month) in new[] { (2026, 12), (2025, 6), (2026, 1), (2025, 12) })
        {
            var expected = new DateTime(year, month, 1).AddMonths(offset);

            await P047ExpectExplanation((year, month), question, _laura, expected.Year, expected.Month, spanish);
        }
    }

    [Theory]
    [InlineData("Explícame la cuota anterior de Marco", -1, true)]
    [InlineData("Explícame la cuota pasada de Marco", -1, true)]
    [InlineData("Explícame la cuota siguiente de Marco", 1, true)]
    [InlineData("¿Y la cuota anterior de Marco?", -1, true)]
    [InlineData("¿Y la cuota pasada de Marco?", -1, true)]
    [InlineData("¿Y la cuota que viene de Marco?", 1, true)]
    [InlineData("Explain Marco's previous charge", -1, false)]
    [InlineData("Explain Marco's next charge", 1, false)]
    [InlineData("And Marco's last charge?", -1, false)]
    public async Task P047_AdjacentChargeOfNamedTenant_CountsFromTheExplainedMonth(
        string question, int offset, bool spanish)
    {
        foreach (var (year, month) in new[] { (2025, 6), (2026, 1), (2025, 12) })
        {
            var expected = new DateTime(year, month, 1).AddMonths(offset);

            await P047ExpectExplanation((year, month), question, _marco, expected.Year, expected.Month, spanish);
        }
    }

    [Theory]
    [InlineData("Explícame la cuota anterior de Pedro")]
    [InlineData("Explícame la cuota pasada de Pedro")]
    [InlineData("¿Y la cuota pasada de Pedro?")]
    [InlineData("¿Y la cuota que viene de Pedro?")]
    [InlineData("Explain Pedro's next charge")]
    [InlineData("And Pedro's last charge?")]
    public async Task P047_AdjacentChargeOfUnknownName_AsksWithoutAmounts(string question)
    {
        var failures = new List<string>();

        foreach (var mode in Enum.GetValues<Model>())
        {
            var context = await ExplainLaura(2025, 6);
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = await Ask(question, context, mode);

                AssertNoAmounts(answer, question);
                if (IsFollowUpWording(question) || !IsUnusableModel(mode))
                    Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, NoAnswerPattern),
                        $"no pide aclaración: {answer}");
                Assert.Equal(_laura.Id, context.LastTenantId);
                Assert.Equal(6, context.LastMonth);
            });
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    // «The previous or next charge without an earlier explanation»: se cuenta desde hoy
    [Theory]
    [InlineData("2027-01-15", "Explícame la cuota anterior de Laura Gomez", 2026, 12, true)]
    [InlineData("2027-01-15", "Explain Laura Gomez's next charge", 2027, 2, false)]
    [InlineData("2027-01-15", "Explícame la cuota pasada de Laura Gomez", 2026, 12, true)]
    [InlineData("2027-01-15", "Explícame la cuota que viene de Laura Gomez", 2027, 2, true)]
    [InlineData("2027-01-15", "Explain Laura Gomez's previous charge", 2026, 12, false)]
    [InlineData("2027-01-15", "Explain Laura Gomez's last charge", 2026, 12, false)]
    [InlineData("2026-12-15", "Explícame la cuota siguiente de Laura Gomez", 2027, 1, true)]
    [InlineData("2026-12-15", "Explain Laura Gomez's next charge", 2027, 1, false)]
    public async Task P047_AdjacentChargeWithoutExplanation_CountsFromToday(
        string today, string question, int year, int month, bool spanish)
    {
        _now = new DateTimeOffset(DateTime.SpecifyKind(
            DateTime.ParseExact(today, "yyyy-MM-dd", CultureInfo.InvariantCulture), DateTimeKind.Unspecified), TimeSpan.Zero);

        await P047ExpectExplanation(null, question, _laura, year, month, spanish);
    }

    // Con «y» pero sin explicación previa no es un seguimiento: lo interpreta el modelo y el mes se cuenta desde hoy
    [Fact]
    public async Task P047_ConnectedAdjacentChargeWithoutExplanation_CountsFromToday()
    {
        const string question = "¿Y la cuota anterior de Laura Gomez?";
        var context = new AssistantContext();

        var answer = await AskWithCorrectModel(question, context, _laura, 2026, 12);

        AssertExplains(answer, _laura, 2026, 12, true, context, question);
    }

    // Sin inquilino ni conversación, el asistente ya pide el inquilino
    [Theory]
    [InlineData("Explícame la cuota anterior")]
    [InlineData("Explícame la cuota pasada")]
    [InlineData("Explícame la cuota siguiente")]
    [InlineData("Explícame la cuota que viene")]
    [InlineData("Explain the previous charge")]
    [InlineData("Explain the next charge")]
    [InlineData("Explain the last charge")]
    public async Task P047_AdjacentChargeWithoutTenantOrConversation_AsksForTheTenant(string question)
    {
        var failures = new List<string>();

        foreach (var mode in Enum.GetValues<Model>())
        {
            var context = new AssistantContext();
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = await Ask(question, context, mode);

                AssertNoAmounts(answer, question);
                // Con una respuesta del modelo inservible, hoy contesta que no ha podido interpretar la pregunta
                if (!IsUnusableModel(mode))
                    Assert.Matches("¿De qué inquilino|Which tenant", answer);
                Assert.Null(context.LastTenantId);
            });
            if (failure != null) failures.Add($"[{mode}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    // No cambian: el mes escrito, la pregunta sin periodo y «mes pasado» cuentan desde hoy
    [Theory]
    [InlineData("Explícame la cuota de diciembre", 2026, 12, true)]
    [InlineData("Explícame la cuota", 2027, 1, true)]
    [InlineData("Explícame la cuota del mes pasado", 2026, 12, true)]
    [InlineData("Explain the charge for last month", 2026, 12, false)]
    [InlineData("Explain the charge for the last month", 2026, 12, false)]
    public async Task P047_MonthWording_StillCountsFromToday(string question, int year, int month, bool spanish)
    {
        // La pregunta no nombra a nadie: el modelo devuelve a Laura, con el periodo correcto o equivocado
        var context = await ExplainLaura(2025, 3);
        var answer = await AskWithCorrectModel(question, context, _laura, year, month);
        AssertExplains(answer, _laura, year, month, spanish, context, $"{question} [correcto]");

        context = await ExplainLaura(2025, 3);
        answer = await Ask(question, context, Model.MarkedWrongPeriod);
        AssertExplains(answer, _laura, year, month, spanish, context, $"{question} [periodo equivocado]");
    }

    [Theory]
    [InlineData("¿Y la del mes pasado?", true)]
    [InlineData("¿Y la cuota del último mes?", true)]
    [InlineData("And the last month?", false)]
    [InlineData("And the charge for the last month?", false)]
    public async Task P047_LastMonthFollowUp_StillCountsFromToday(string question, bool spanish)
    {
        await P047ExpectExplanation((2025, 3), question, _laura, 2026, 12, spanish);
    }

    [Theory]
    [InlineData("¿Y la de Marco como la anterior?")]
    [InlineData("¿Y la de Marco como la pasada?")]
    [InlineData("¿Y la de Marco igual que la siguiente?")]
    [InlineData("And Marco's, like the last one?")]
    [InlineData("And Marco's, same as the next one?")]
    public async Task P047_Comparison_DoesNotMoveTheMonth(string question)
    {
        // El idioma no se comprueba: si se llama al modelo, lo decide su respuesta simulada
        await ForEveryMode(2025, 6, question, (answer, context) =>
        {
            if (IsUnusableModel(_mode) && !answer.Contains('€')) return;
            // Hoy las formas inglesas llaman al modelo: si no marca la explicación, responde por la vía general
            bool marked = _mode is Model.MarkedWrong or Model.MarkedWrongPeriod or Model.RepeatsMarked;
            if (question.StartsWith("And") && !marked && !answer.StartsWith("Period")) return;

            Assert.Contains("Marco Rinaldi (2025-06)", answer);
            Assert.Equal(_marco.Id, context.LastTenantId);
            Assert.Equal(2025, context.LastYear);
            Assert.Equal(6, context.LastMonth);
        });
    }

    [Theory]
    [InlineData("¿Y el inquilino anterior?")]
    [InlineData("¿Y los próximos contratos que vencen?")]
    [InlineData("¿Qué próximos contratos vencen?")]
    [InlineData("¿Y el último pago?")]
    [InlineData("And the last payment?")]
    [InlineData("¿Y la factura anterior?")]
    [InlineData("¿Y la factura pasada?")]
    [InlineData("¿Y el contrato que viene?")]
    public async Task P047_OtherTopics_TakeTheGeneralPath(string question)
    {
        await ForEveryMode(2026, 12, question, (answer, _) =>
        {
            Assert.True(_model.Calls > 0, $"no llama al modelo; responde: {answer}");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(answer,
                    @"^(?:Periodo|Period):|No encuentro ningún inquilino|I cannot find"),
                $"sale explicación o inquilino no encontrado: {answer}");
        });
    }

    private static bool IsFollowUpWording(string question) =>
        question.StartsWith("¿Y", StringComparison.Ordinal) || question.StartsWith("And", StringComparison.Ordinal);

    /// <summary>
    /// Exige la explicación con el modelo correcto, equivocado o sin inquilino. Con una respuesta vacía, que no es
    /// JSON o sin respuesta, una pregunta nueva puede fallar, pero sin mostrar otros importes; un seguimiento no
    /// llama al modelo y se explica siempre.
    /// </summary>
    private async Task P047ExpectExplanation(
        (int Year, int Month)? explained, string question, Tenant tenant, int year, int month, bool spanish)
    {
        var failures = new List<string>();
        // null: modelo correcto; (Model)(-1): modelo correcto que no devuelve inquilino
        var noTenant = (Model?)(Model)(-1);
        var modes = Enum.GetValues<Model>().Select(m => (Model?)m).Prepend(noTenant).Prepend(null);

        foreach (var mode in modes)
        {
            var context = explained is { } e ? await ExplainLaura(e.Year, e.Month) : new AssistantContext();
            var label = $"{question} tras {explained?.Month}/{explained?.Year}";
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = mode == null ? await AskWithCorrectModel(question, context, tenant, year, month)
                    : mode == noTenant ? await AskWithCorrectModel(question, context, null, year, month)
                    : await Ask(question, context, mode.Value);

                bool followUp = explained != null && IsFollowUpWording(question);
                bool mayFail = !followUp && mode is Model.EmptyPlan or Model.InvalidJson or Model.NoResponse;
                if (!mayFail || answer.Contains('€'))
                    AssertExplains(answer, tenant, year, month, spanish, context, label);
                else
                    AssertNoAmounts(answer, label);
                if (followUp) Assert.True(_model.Calls == 0, $"llama al modelo {_model.Calls} veces");
            });
            var modeName = mode == null ? "Correct" : mode == noTenant ? "CorrectWithoutTenant" : mode.ToString();
            if (failure != null) failures.Add($"[{modeName}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    private async Task<string> AskWithCorrectModel(
        string question, AssistantContext context, Tenant? tenant, int year, int month)
    {
        var filters = new List<object>
        {
            new { field = "year", @operator = "equals", value = year },
            new { field = "month", @operator = "equals", value = month }
        };
        if (tenant != null) filters.Add(new { field = "tenantName", @operator = "equals", value = tenant.FullName });
        _model.Respond(
            JsonSerializer.Serialize(new
            {
                language = "es",
                intent = "data_query",
                resource = "payments",
                operation = "list",
                requested_outputs = new[] { new { field = "chargeExplanation", label = "Explicación" } },
                confidence = 0.95
            }),
            JsonSerializer.Serialize(new
            {
                language = "es",
                resource = "payments",
                operation = "list",
                filters,
                projection = new[] { "chargeExplanation" },
                sort = Array.Empty<object>(),
                limit = 20,
                confidence = 0.95
            }));

        var (answer, _) = await _service.ResolveIntentAndGetDataAsync(
            question, context, _property.Id, clock: () => _now);
        Assert.NotNull(answer);
        return answer!;
    }

    // ---- 11. P-047, fase 3: otras formas, otras personas, otros temas, comparaciones y consulta intermedia ----

    [Theory]
    [InlineData("¿Y la pasada?", -1, true)]
    [InlineData("¿Y la que viene?", 1, true)]
    [InlineData("And the last one?", -1, false)]
    [InlineData("Explícame la anterior cuota", -1, true)]
    public async Task P047_OtherWordings_CountFromTheExplainedMonth(string question, int offset, bool spanish)
    {
        foreach (var (year, month) in new[] { (2025, 6), (2026, 1), (2025, 12) })
        {
            var expected = new DateTime(year, month, 1).AddMonths(offset);

            await P047ExpectExplanation((year, month), question, _laura, expected.Year, expected.Month, spanish);
        }
    }

    // Sin «y», tras explicar a Laura: si no se identifica a una sola persona, aclaración sin importes
    [Theory]
    [InlineData("Explícame la cuota anterior del nuevo inquilino")]
    [InlineData("Explícame la cuota anterior del inquilino anterior")]
    [InlineData("Explain his previous charge")]
    [InlineData("Explícame la cuota anterior de él")]
    [InlineData("Explícame la cuota anterior de pepito")]
    [InlineData("Explain pepito's previous charge")]
    [InlineData("Explícame la cuota anterior de Marco", true)]
    [InlineData("Explícame la cuota anterior de otro inquilino")]
    [InlineData("Explain the new tenant's previous charge")]
    public async Task P047_AdjacentChargeOfSomebodyElse_NeverShowsThePreviousTenant(
        string question, bool ambiguous = false)
    {
        if (ambiguous) AddTenant("Marco Vidal", 298.75m);
        var failures = new List<string>();

        foreach (var mode in Enum.GetValues<Model>().Select(m => (Model?)m).Prepend(null))
        {
            var context = await ExplainLaura(2025, 6);
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = mode == null
                    ? await AskWithCorrectModel(question, context, null, 2025, 5)
                    : await Ask(question, context, mode.Value);

                AssertNoAmounts(answer, question);
                if (mode == null || !IsUnusableModel(mode.Value))
                    Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, NoAnswerPattern),
                        $"no pide aclaración: {answer}");
            });
            if (failure != null) failures.Add($"[{mode?.ToString() ?? "Correct"}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    [Theory]
    [InlineData("Explícame la cuota anterior de marco", true)]
    [InlineData("Explain marco's previous charge", false)]
    public async Task P047_AdjacentChargeOfUniqueLowerCaseName_ExplainsThatTenant(string question, bool spanish)
    {
        await P047ExpectExplanation((2025, 6), question, _marco, 2025, 5, spanish);
    }

    // Sin «y», tras una explicación, otro tema no se convierte en una explicación de cuota
    [Theory]
    [InlineData("último pago")]
    [InlineData("gastos del mes que viene")]
    [InlineData("contratos del año que viene")]
    [InlineData("last payment")]
    [InlineData("next expiring contracts")]
    public async Task P047_OtherTopicsWithoutConnector_AreNotAnExplanation(string question)
    {
        await ForEveryMode(2025, 6, question, (answer, _) =>
        {
            Assert.True(_model.Calls > 0, $"no llama al modelo; responde: {answer}");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(answer,
                    @"^(?:Periodo|Period):|No encuentro ningún inquilino|I cannot find"),
                $"sale explicación o inquilino no encontrado: {answer}");
        });
    }

    // Comparar con la anterior no mueve el mes: pregunta nueva, el mes actual
    [Theory]
    [InlineData("Explícame por qué la cuota de Laura Gomez es más que la anterior", true)]
    [InlineData("Explain why Laura Gomez's charge is higher than the last one", false)]
    [InlineData("Explícame por qué la cuota es más que la anterior", true)]
    public async Task P047_MoreThanThePrevious_InANewQuestion_ExplainsTheCurrentCharge(string question, bool spanish)
    {
        var context = await ExplainLaura(2025, 6);

        var answer = await AskWithCorrectModel(question, context, _laura, 2027, 1);
        AssertExplains(answer, _laura, 2027, 1, spanish, context, $"{question} [correcto]");

        context = await ExplainLaura(2025, 6);
        answer = await Ask(question, context, Model.MarkedWrongPeriod);
        AssertExplains(answer, _laura, 2027, 1, spanish, context, $"{question} [periodo equivocado]");

        // Con el modelo vacío puede fallar, pero no explicar otro mes ni a otra persona
        context = await ExplainLaura(2025, 6);
        answer = await Ask(question, context, Model.EmptyPlan);
        if (answer.Contains('€'))
            AssertExplains(answer, _laura, 2027, 1, spanish, context, $"{question} [vacío]");
    }

    // En inglés y sin nombre se pide el inquilino: es aceptable, no muestra datos ni mueve el contexto
    [Fact]
    public async Task P047_MoreThanThePrevious_InEnglishWithoutName_AsksForTheTenant()
    {
        const string question = "Explain why the charge is higher than the last one";

        foreach (var mode in new Model?[] { null, Model.MarkedWrongPeriod, Model.EmptyPlan })
        {
            var context = await ExplainLaura(2025, 6);
            var answer = mode == null
                ? await AskWithCorrectModel(question, context, _laura, 2027, 1)
                : await Ask(question, context, mode.Value);

            AssertNoAmounts(answer, question);
            // Con el modelo vacío puede contestar que no ha podido interpretar la pregunta
            if (mode != Model.EmptyPlan)
                Assert.Matches("¿De qué inquilino|Which tenant", answer);
            Assert.Equal(_laura.Id, context.LastTenantId);
            Assert.Equal(2025, context.LastYear);
            Assert.Equal(6, context.LastMonth);
        }
    }

    // Comparar en un seguimiento: la cuota de la que se habla es la ya explicada
    [Theory]
    [InlineData("¿Y por qué la cuota es más que la anterior?")]
    [InlineData("And why is the charge higher than the last one?")]
    public async Task P047_MoreThanThePrevious_InAFollowUp_KeepsTheExplainedMonth(string question)
    {
        // Si el modelo no marca la explicación puede responder por la vía general; solo se exige en las explicaciones
        await ForEveryMode(2025, 6, question, (answer, context) =>
        {
            if (!answer.StartsWith("Periodo:") && !answer.StartsWith("Period:")) return;

            Assert.Matches("^(?:Periodo: junio de 2025|Period: June 2025)", answer);
            Assert.Equal(_laura.Id, context.LastTenantId);
        });
    }

    // Comparar si es más alta tampoco mueve el mes: si hay explicación, es la ya explicada
    [Theory]
    [InlineData("¿Y la cuota es más alta que la anterior?")]
    [InlineData("And is it higher than the last one?")]
    public async Task P047_HigherThanThePrevious_InAFollowUp_KeepsTheExplainedMonth(string question)
    {
        var failures = new List<string>();

        foreach (var mode in new Model?[] { null, Model.MarkedWrong, Model.MarkedWrongPeriod, Model.EmptyPlan })
        {
            var context = await ExplainLaura(2025, 6);
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = mode == null
                    ? await AskWithCorrectModel(question, context, _laura, 2025, 6)
                    : await Ask(question, context, mode.Value);

                if (!answer.Contains('€') && !answer.StartsWith("Period")) return;

                Assert.Matches("^(?:Periodo: junio de 2025|Period: June 2025)", answer);
                Assert.Equal(_laura.Id, context.LastTenantId);
                Assert.Equal(2025, context.LastYear);
                Assert.Equal(6, context.LastMonth);
            });
            if (failure != null) failures.Add($"[{mode?.ToString() ?? "Correct"}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    [Fact]
    public async Task P047_TheNextOne_AfterJune2025_ExplainsJuly2025()
    {
        await P047ExpectExplanation((2025, 6), "¿Y la que viene?", _laura, 2025, 7, true);
    }

    // «Este inquilino» y «her» son Laura cuando el modelo la devuelve
    [Theory]
    [InlineData("Explícame la cuota anterior de este inquilino", true)]
    [InlineData("Explain her previous charge", false)]
    public async Task P047_PreviousChargeOfTheSameTenant_CountsFromTheExplainedMonth(string question, bool spanish)
    {
        var failures = new List<string>();

        foreach (var mode in new Model?[] { null, Model.MarkedWrongPeriod, Model.RepeatsMarked, Model.EmptyPlan })
        {
            var context = await ExplainLaura(2025, 6);
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = mode == null
                    ? await AskWithCorrectModel(question, context, _laura, 2025, 5)
                    : await Ask(question, context, mode.Value);

                // Con el modelo vacío puede fallar, pero no explicar otro mes ni a otra persona
                if (mode != Model.EmptyPlan || answer.Contains('€'))
                    AssertExplains(answer, _laura, 2025, 5, spanish, context, question);
                else
                    AssertNoAmounts(answer, question);
            });
            if (failure != null) failures.Add($"[{mode?.ToString() ?? "Correct"}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    // Tras otra consulta que no es una explicación, «anterior» vuelve a contarse desde hoy
    [Fact]
    public async Task P047_AfterAnotherQuery_ThePreviousChargeCountsFromToday()
    {
        const string question = "Explícame la cuota anterior de Laura Gomez";

        foreach (var mode in new Model?[] { null, Model.MarkedWrong, Model.MarkedWrongPeriod, Model.EmptyPlan })
        {
            var context = await ExplainLaura(2025, 3);
            await Ask("¿Qué gastos hubo en noviembre de 2026?", context, Model.UnmarkedExpenses);
            Assert.DoesNotContain(ChargeExplanationRequestResolver.ExplanationField, context.LastProjection);

            var answer = mode == null
                ? await AskWithCorrectModel(question, context, _laura, 2026, 12)
                : await Ask(question, context, mode.Value);

            if (mode != Model.EmptyPlan || answer.Contains('€'))
                AssertExplains(answer, _laura, 2026, 12, true, context, $"{question} [{mode?.ToString() ?? "Correct"}]");
        }
    }

    // Sin «y», una persona sin nombrar: aclaración del inquilino, sin importes ni datos de Laura
    [Theory]
    [InlineData("Explícame la cuota anterior del nuevo")]
    [InlineData("Explícame la cuota anterior del anterior")]
    [InlineData("Explícame la cuota anterior del primero")]
    [InlineData("Explícame la cuota anterior del segundo")]
    [InlineData("Explícame la cuota anterior del último")]
    [InlineData("Explícame la cuota anterior del que está ahora")]
    [InlineData("Explícame la cuota anterior del que ya no está")]
    [InlineData("Explícame la cuota anterior del segundo inquilino")]
    [InlineData("Explícame la cuota anterior del último inquilino")]
    [InlineData("Explícame la cuota anterior del inquilino que ya no está")]
    [InlineData("Explícame la cuota anterior que paga el nuevo")]
    [InlineData("Explícame la cuota anterior que pagó el otro")]
    [InlineData("Explícame la cuota anterior para el nuevo")]
    [InlineData("Explain the previous charge of the new one")]
    [InlineData("Explain the other one's previous charge")]
    [InlineData("Explain the last tenant's previous charge")]
    [InlineData("Explain the previous charge the new one paid")]
    [InlineData("Explícame la cuota anterior que pagaba el anterior")]
    [InlineData("Explícame la cuota anterior que le toca al nuevo")]
    [InlineData("Explícame la cuota anterior que debe el último")]
    [InlineData("Explícame la cuota anterior que paga quien vive ahora")]
    [InlineData("Explícame la cuota anterior que paga la nueva")]
    [InlineData("Explain the previous charge the last one paid")]
    [InlineData("Explain the previous charge the other one owes")]
    public async Task P047_AdjacentChargeOfAnUnnamedPerson_AsksForTheTenant(string question)
    {
        var failures = new List<string>();
        // null: modelo correcto que devuelve a Laura; (Model)(-1): modelo correcto sin inquilino
        var noTenant = (Model?)(Model)(-1);
        var modes = Enum.GetValues<Model>().Select(m => (Model?)m).Prepend(noTenant).Prepend(null);

        foreach (var mode in modes)
        {
            var context = await ExplainLaura(2025, 6);
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = mode == null ? await AskWithCorrectModel(question, context, _laura, 2025, 5)
                    : mode == noTenant ? await AskWithCorrectModel(question, context, null, 2025, 5)
                    : await Ask(question, context, mode.Value);

                AssertNoAmounts(answer, question);
                // «the new one»: vale la aclaración de nombre desconocido, que lista a los registrados
                var unknownName = question == "Explain the previous charge of the new one"
                    && answer.Contains("I cannot find a tenant named new", StringComparison.Ordinal);
                if (unknownName)
                {
                    Assert.DoesNotContain("Period:", answer);
                    Assert.DoesNotContain("Periodo:", answer);
                    return;
                }
                if (mode == null || mode == noTenant || !IsUnusableModel(mode.Value))
                    Assert.True(System.Text.RegularExpressions.Regex.IsMatch(answer, "¿De qué inquilino|Which tenant"),
                        $"no pide el inquilino: {answer}");
                Assert.DoesNotContain("Laura", answer);
            });
            var modeName = mode == null ? "CorrectLaura" : mode == noTenant ? "CorrectWithoutTenant" : mode.ToString();
            if (failure != null) failures.Add($"[{modeName}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    // Sin «y», sin señalar a nadie: sigue siendo Laura y se cuenta desde el mes explicado
    [Theory]
    [InlineData("Explícame la cuota anterior", true)]
    [InlineData("Explain the previous charge", false)]
    [InlineData("Explícame la cuota anterior de ella", true)]
    [InlineData("Explícame la cuota anterior de este inquilino", true)]
    [InlineData("Explícame la cuota anterior de la habitación", true)]
    [InlineData("Explícame la cuota anterior del piso", true)]
    [InlineData("Explícame la cuota anterior, por favor", true)]
    [InlineData("Explícame la cuota anterior otra vez", true)]
    [InlineData("Explícame la cuota anterior de nuevo", true)]
    [InlineData("Explícame la cuota anterior que no la entiendo", true)]
    [InlineData("Explícame la cuota anterior, que no la entiendo", true)]
    [InlineData("Explícame la anterior cuota", true)]
    [InlineData("Explícame la cuota anterior, no la entiendo bien", true)]
    [InlineData("Explain the previous charge, I don't understand it", false)]
    [InlineData("¿Y la cuota anterior?", true)]
    public async Task P047_AdjacentChargeWithoutAnotherPerson_KeepsTheExplainedTenant(string question, bool spanish)
    {
        await P047ExpectExplanation((2025, 6), question, _laura, 2025, 5, spanish);
    }

    // «Viene de los gastos» dice de dónde sale: no mueve el mes
    [Fact]
    public async Task P047_ChargeThatComesFromExpenses_DoesNotMoveToTheNextMonth()
    {
        const string question = "Explícame la cuota que viene de los gastos";
        var failures = new List<string>();

        foreach (var mode in Enum.GetValues<Model>().Select(m => (Model?)m).Prepend(null))
        {
            var context = await ExplainLaura(2025, 6);
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = mode == null
                    ? await AskWithCorrectModel(question, context, _laura, 2025, 6)
                    : await Ask(question, context, mode.Value);

                Assert.DoesNotContain("Periodo: julio de 2025", answer);
                Assert.DoesNotContain("Period: July 2025", answer);
                Assert.False(context.LastYear == 2025 && context.LastMonth == 7, $"contexto en julio de 2025: {answer}");
            });
            if (failure != null) failures.Add($"[{mode?.ToString() ?? "Correct"}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    [Fact]
    public async Task P047_ChargeThatComesFromATenant_IsTheNextOneOfThatTenant()
    {
        await P047ExpectExplanation((2025, 6), "Explícame la cuota que viene de Marco", _marco, 2025, 7, true);
    }

    [Fact]
    public async Task P047_PreviousChargeOfAStatedYear_KeepsTheExplainedTenantAndMonth()
    {
        await P047ExpectExplanation((2025, 6), "Explícame la cuota anterior de 2024", _laura, 2024, 6, true);
    }

    [Fact]
    public async Task P047_PreviousChargeOfAStatedYear_WithoutEarlierExplanation_AsksForTheMonth()
    {
        const string question = "Explícame la cuota anterior de Laura Gomez de 2024";
        var failures = new List<string>();

        foreach (var mode in Enum.GetValues<Model>().Select(m => (Model?)m).Prepend(null))
        {
            var context = new AssistantContext();
            var failure = await Record.ExceptionAsync(async () =>
            {
                var answer = mode == null
                    ? await AskWithCorrectModel(question, context, _laura, 2024, 12)
                    : await Ask(question, context, mode.Value);

                AssertNoAmounts(answer, question);
                if (mode == null || !IsUnusableModel(mode.Value))
                    Assert.Matches("¿De qué mes", answer);
            });
            if (failure != null) failures.Add($"[{mode?.ToString() ?? "Correct"}] {failure.Message}");
        }

        Assert.True(failures.Count == 0, question + "\n" + string.Join("\n", failures));
    }

    // Nombrar a otra persona registrada sigue llevando a esa persona
    [Theory]
    [InlineData("Explícame la cuota anterior de Marco Rinaldi", "Marco Rinaldi", true)]
    [InlineData("Explícame la cuota anterior de Julio Vega", "Julio Vega", true)]
    [InlineData("Explícame la cuota anterior de Abril Campos", "Abril Campos", true)]
    [InlineData("Explícame la cuota anterior de Maria del Carmen", "Maria del Carmen Ruiz", true)]
    [InlineData("Explain Marco Rinaldi's previous charge", "Marco Rinaldi", false)]
    public async Task P047_AdjacentChargeOfANamedTenant_ExplainsThatTenant(string question, string fullName, bool spanish)
    {
        var tenant = fullName == _marco.FullName ? _marco
            : fullName == _julio.FullName ? _julio
            : AddTenant(fullName, 280.05m);

        await P047ExpectExplanation((2025, 6), question, tenant, 2025, 5, spanish);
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
