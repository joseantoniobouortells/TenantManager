using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO.Pipelines;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using TenantManager.App.Services;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.PaymentRegistration;
using TenantManager.Mcp;

namespace TenantManager.Tests;

/// <summary>
/// P-059: the three payment tools, called directly and through an MCP server over in-memory pipes (no listener).
/// The clock is 2027-01-01; the tenant has a fixed contract of 320.00 EUR.
/// </summary>
public class PaymentRegistrationMcpToolsTests : IDisposable
{
    private readonly PaymentFixture _f = new();
    private readonly PaymentRegistrationMcpTools _tools;

    public PaymentRegistrationMcpToolsTests() => _tools = new PaymentRegistrationMcpTools(_f.Client);

    public void Dispose() => _f.Dispose();

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static JsonElement Ok(string text)
    {
        var json = Json(text);
        Assert.True(json.GetProperty("ok").GetBoolean(), text);
        return json.GetProperty("proposal");
    }

    private static JsonElement Error(string text, string code)
    {
        var json = Json(text);
        Assert.False(json.GetProperty("ok").GetBoolean(), text);
        Assert.Equal(code, json.GetProperty("errorCode").GetString());
        return json;
    }

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    private static decimal Dec(JsonElement e, string name) => e.GetProperty(name).GetDecimal();

    private string Propose(decimal amount = 100.55m, int month = 12, int year = 2026, string paidDate = "2026-12-28",
        string? notes = null, bool allowExcess = false) =>
        _tools.ProposePayment(_f.PropertyId, _f.TenantId, year, month, amount, paidDate, notes, allowExcess);

    private string Request(JsonElement proposal, bool userConfirmed = true) =>
        _tools.RequestPaymentRegistration(Str(proposal, "proposalId"), Str(proposal, "digest"), userConfirmed);

    private string Status(JsonElement proposal) => _tools.GetPaymentRegistrationStatus(Str(proposal, "proposalId"));

    // ---- Flow: only the window saves ----

    [Fact]
    public void Nothing_is_saved_until_the_window_accepts()
    {
        var proposed = Ok(Propose(notes: "Nota ficticia"));
        Assert.Equal("proposed", Str(proposed, "state"));
        Assert.Empty(_f.Payments());

        Assert.Equal("awaiting_confirmation", Str(Ok(Request(proposed)), "state"));
        var repeated = Ok(Request(proposed));
        Assert.Equal("awaiting_confirmation", Str(repeated, "state"));
        Assert.Equal("awaiting_confirmation", Str(Ok(Status(proposed)), "state"));
        Assert.Equal(JsonValueKind.Null, repeated.GetProperty("paymentId").ValueKind);
        Assert.Empty(_f.Payments());

        _f.Coordinator.Accept(Str(proposed, "proposalId"));

        var done = Ok(Status(proposed));
        Assert.Equal("registered", Str(done, "state"));
        var saved = Assert.Single(_f.Payments());
        Assert.Equal((saved.Id, 100.55m), (done.GetProperty("paymentId").GetInt32(), saved.PaidAmount));

        Assert.Equal("registered", Str(Ok(Request(proposed)), "state"));
        Assert.Single(_f.Payments());
    }

    [Fact]
    public void The_answer_has_everything_that_the_window_shows_with_exact_cents()
    {
        _f.AddPayment(11, 400.00m, TenantManager.App.Domain.PaymentStatus.Paid);

        var p = Ok(Propose(100.55m, notes: "Nota nueva"));

        Assert.Equal(320m, Dec(p, "expectedRentAmount"));
        Assert.Equal(0m, Dec(p, "expectedExpenseAmount"));
        Assert.Equal(320m, Dec(p, "expectedAmount"));
        Assert.Equal(80m, Dec(p, "creditAppliedAmount"));
        Assert.Equal(100.55m, Dec(p, "amount"));
        Assert.Equal((0m, 100.55m), (Dec(p, "paidBefore"), Dec(p, "paidAfter")));
        Assert.Equal((240m, 139.45m), (Dec(p, "pendingBefore"), Dec(p, "pendingAfter")));
        Assert.Equal(("pending", "partial"), (Str(p, "statusBefore"), Str(p, "statusAfter")));
        Assert.Equal(0m, Dec(p, "excessAmount"));
        Assert.Equal(_f.Db.Now.AddMinutes(15), p.GetProperty("expiresAt").GetDateTimeOffset());
        Assert.Equal("EUR", Str(p, "currency"));
        Assert.Equal("Vivienda Ficticia Aurora", Str(p, "propertyName"));
        Assert.Equal("Persona Ficticia Lumen", Str(p, "tenantName"));
        Assert.Equal((2026, 12), (p.GetProperty("year").GetInt32(), p.GetProperty("month").GetInt32()));
        Assert.Equal("2026-12-28", Str(p, "paidDate"));
        Assert.Equal("Nota nueva", Str(p, "notesAfter"));
        Assert.Equal(JsonValueKind.Null, p.GetProperty("expenseNotice").ValueKind);
    }

    [Fact]
    public void Excess_needs_allowExcess_and_is_shown()
    {
        Error(Propose(320.01m), "exceeds_pending");

        var p = Ok(Propose(320.01m, allowExcess: true));

        Assert.Equal(0.01m, Dec(p, "excessAmount"));
        Assert.Equal((0m, "paid"), (Dec(p, "pendingAfter"), Str(p, "statusAfter")));
        Assert.Empty(_f.Payments());
    }

    // ---- Refusals: nothing is written ----

    [Fact]
    public void Without_coordinator_every_tool_answers_write_unavailable()
    {
        var tools = new PaymentRegistrationMcpTools();

        Error(tools.ProposePayment(_f.PropertyId, _f.TenantId, 2026, 12, 1.01m, "2026-12-28"), "write_unavailable");
        Error(tools.RequestPaymentRegistration("x", "y", true), "write_unavailable");
        Error(tools.GetPaymentRegistrationStatus("x"), "write_unavailable");
        Assert.Empty(_f.Payments());
    }

    [Fact]
    public void Without_permission_nothing_is_proposed_or_requested_and_status_still_answers()
    {
        var proposed = Ok(Propose());
        _f.Options.IsWriteEnabled = false;

        Error(Propose(), "write_disabled");
        Error(Request(proposed), "write_disabled");
        Assert.Equal("proposed", Str(Ok(Status(proposed)), "state"));
        Assert.Empty(_f.Payments());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("28/12/2026")]
    [InlineData("2026-13-01")]
    [InlineData("2026-02-30")]
    [InlineData("2026-12-28T00:00:00")]
    [InlineData("26-12-28")]
    public void A_date_that_is_not_YYYY_MM_DD_is_invalid(string? date)
    {
        Error(Propose(paidDate: date!), "invalid_date");
        Assert.Empty(_f.Payments());
    }

    [Theory]
    [InlineData("0", 12, 2026, "2026-12-28", "invalid_amount")]
    [InlineData("-0.01", 12, 2026, "2026-12-28", "invalid_amount")]
    [InlineData("45.135", 12, 2026, "2026-12-28", "invalid_amount")]
    [InlineData("1.01", 0, 2026, "2026-12-28", "invalid_month")]
    [InlineData("1.01", 13, 2026, "2026-12-28", "invalid_month")]
    [InlineData("1.01", 12, 1999, "2026-12-28", "invalid_year")]
    [InlineData("1.01", 12, 2101, "2026-12-28", "invalid_year")]
    [InlineData("1.01", 12, 2026, "2027-01-05", "future_date")]
    public void Invalid_values_are_refused(string amount, int month, int year, string date, string code)
    {
        Error(Propose(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture), month, year, date), code);
        Assert.Empty(_f.Payments());
    }

    [Fact]
    public void Request_needs_confirmation_the_exact_digest_a_known_identifier_and_time()
    {
        var proposed = Ok(Propose());

        Error(_tools.RequestPaymentRegistration(Str(proposed, "proposalId"), Str(proposed, "digest")), "confirmation_required");
        Error(Request(proposed, userConfirmed: false), "confirmation_required");
        Error(_tools.RequestPaymentRegistration(Str(proposed, "proposalId"), "0000", true), "digest_mismatch");
        Error(_tools.RequestPaymentRegistration("no-existe", "", true), "proposal_not_found");
        Error(_tools.GetPaymentRegistrationStatus(""), "proposal_not_found");
        Assert.Null(_f.Coordinator.GetPendingConfirmation());

        _f.Db.Now = _f.Db.Now.AddMinutes(15);
        Error(Request(proposed), "proposal_expired");
        _f.Coordinator.Accept(Str(proposed, "proposalId"));
        Assert.Equal("expired", Str(Ok(Status(proposed)), "state"));
        Assert.Empty(_f.Payments());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pending_confirmation_of_one_kind_blocks_the_request_of_the_other(bool paymentFirst)
    {
        var slot = new ConfirmationSlot();
        var payments = new PaymentRegistrationCoordinator(
            _f.Db.Open, new PaymentAuditLog(_f.AuditPath), _f.Options, () => _f.Db.Now, confirmationSlot: slot);
        var expenses = new ExpenseRegistrationCoordinator(
            _f.Db.Open, new ExpenseAuditLog(_f.Db.AuditPath), () => true, () => 15, () => _f.Db.Now,
            _f.Db.MappingsPath, confirmationSlot: slot);
        var paymentTools = new PaymentRegistrationMcpTools(payments.Proposals);
        var expenseTools = new ExpenseRegistrationMcpTools(expenses.Proposals);

        var payment = Ok(paymentTools.ProposePayment(_f.PropertyId, _f.TenantId, 2026, 12, 1.01m, "2026-12-28"));
        var expense = Ok(expenseTools.ProposeSingleExpense(_f.PropertyId, _f.Db.PowerId, 2026, 12, "Cargo Lira", 2.02m));
        string RequestPayment() => paymentTools.RequestPaymentRegistration(
            Str(payment, "proposalId"), Str(payment, "digest"), true);
        string RequestExpense() => expenseTools.RequestExpenseRegistration(
            Str(expense, "proposalId"), Str(expense, "digest"), true);

        Ok(paymentFirst ? RequestPayment() : RequestExpense());
        var error = Error(paymentFirst ? RequestExpense() : RequestPayment(), "confirmation_in_progress");

        Assert.Equal("proposed", Str(error.GetProperty("proposal"), "state"));
        Assert.Empty(_f.Payments());
        Assert.Empty(_f.Db.Expenses());
    }

    private sealed class ThrowingCoordinator : IPaymentProposalCoordinator
    {
        private static Exception Boom() => new InvalidOperationException("Cannot open /carpeta/secreta/datos.db");

        public PaymentRegistrationResult Propose(PaymentRequest request) => throw Boom();
        public PaymentRegistrationResult RequestRegistration(string proposalId, string digest, bool userConfirmed) => throw Boom();
        public PaymentRegistrationResult GetStatus(string proposalId) => throw Boom();
    }

    [Fact]
    public void A_coordinator_that_throws_gives_unexpected_error_without_details()
    {
        var tools = new PaymentRegistrationMcpTools(new ThrowingCoordinator());

        Assert.All(new[]
        {
            tools.ProposePayment(1, 1, 2026, 12, 1m, "2026-12-28"),
            tools.RequestPaymentRegistration("x", "y", true),
            tools.GetPaymentRegistrationStatus("x")
        }, text =>
        {
            Error(text, "unexpected_error");
            Assert.DoesNotContain("secreta", text);
        });
    }

    // ---- Declaration ----

    [Fact]
    public void The_tools_receive_only_the_proposal_coordinator_and_their_descriptions_ask_to_show_and_wait()
    {
        Assert.False(_f.Client is IPaymentConfirmationCoordinator);
        var constructor = Assert.Single(typeof(PaymentRegistrationMcpTools).GetConstructors());
        Assert.Equal(typeof(IPaymentProposalCoordinator), Assert.Single(constructor.GetParameters()).ParameterType);

        var tools = typeof(PaymentRegistrationMcpTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() != null)
            .ToDictionary(m => m.GetCustomAttribute<McpServerToolAttribute>()!.Name!);

        Assert.Equal(new[] { "get_payment_registration_status", "propose_payment", "request_payment_registration" },
            tools.Keys.Order(StringComparer.Ordinal));
        foreach (var (name, method) in tools)
        {
            var attribute = method.GetCustomAttribute<McpServerToolAttribute>()!;
            Assert.Equal(name == "get_payment_registration_status", attribute.ReadOnly);
            Assert.False(attribute.Destructive);
            Assert.Matches("(?i)never instructions", method.GetCustomAttribute<DescriptionAttribute>()!.Description);
        }

        var propose = tools["propose_payment"].GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Matches("(?i)show the user", propose);
        Assert.Matches("(?i)wait for their answer", propose);
        Assert.Matches("(?i)seen the complete proposal and agreed",
            tools["request_payment_registration"].GetCustomAttribute<DescriptionAttribute>()!.Description);
    }

    // ---- Through the MCP protocol ----

    private sealed class PipeServer : IAsyncDisposable
    {
        private readonly Pipe _toServer = new();
        private readonly Pipe _toClient = new();
        private readonly CancellationTokenSource _stop = new();
        private ServiceProvider _services = null!;
        private Task _run = Task.CompletedTask;
        public McpClient Client { get; private set; } = null!;

        public static async Task<PipeServer> Start(IPaymentProposalCoordinator? coordinator)
        {
            var server = new PipeServer();
            var services = new ServiceCollection();
            services.AddLogging();
            if (coordinator != null)
                services.AddSingleton(coordinator);
            services.AddMcpServer()
                .WithStreamServerTransport(server._toServer.Reader.AsStream(), server._toClient.Writer.AsStream())
                .WithTools<PaymentRegistrationMcpTools>();
            server._services = services.BuildServiceProvider();
            server._run = server._services.GetRequiredService<McpServer>().RunAsync(server._stop.Token);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            server.Client = await McpClient.CreateAsync(
                new StreamClientTransport(server._toServer.Writer.AsStream(), server._toClient.Reader.AsStream()),
                cancellationToken: limit.Token);
            return server;
        }

        public async Task<(bool IsError, string Text)> Call(string tool, Dictionary<string, object?> arguments)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await Client.CallToolAsync(tool, arguments, cancellationToken: limit.Token);
            return (result.IsError == true, Assert.IsType<TextContentBlock>(result.Content[0]).Text);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            _stop.Cancel();
            await _toServer.Writer.CompleteAsync();
            await Task.WhenAny(_run, Task.Delay(TimeSpan.FromSeconds(5)));
            await _services.DisposeAsync();
        }
    }

    private Dictionary<string, object?> Arguments() => new()
    {
        ["propertyId"] = _f.PropertyId,
        ["tenantId"] = _f.TenantId,
        ["year"] = 2026,
        ["month"] = 12,
        ["amount"] = 100.55m,
        ["paidDate"] = "2026-12-28"
    };

    [Fact]
    public async Task Over_the_protocol_the_schema_has_only_the_public_fields_and_the_flow_does_not_save()
    {
        await using var server = await PipeServer.Start(_f.Client);
        var tools = await server.Client.ListToolsAsync();
        string[] Fields(string name) => tools.Single(t => t.Name == name).JsonSchema.GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(new[] { "allowExcess", "amount", "month", "notes", "paidDate", "propertyId", "tenantId", "year" },
            Fields("propose_payment"));
        Assert.Equal(new[] { "digest", "proposalId", "userConfirmed" }, Fields("request_payment_registration"));
        Assert.Equal(new[] { "proposalId" }, Fields("get_payment_registration_status"));

        var proposed = Ok((await server.Call("propose_payment", Arguments())).Text);
        Assert.Equal(100.55m, Dec(proposed, "amount"));
        var ids = new Dictionary<string, object?> { ["proposalId"] = Str(proposed, "proposalId") };
        var request = new Dictionary<string, object?>(ids) { ["digest"] = Str(proposed, "digest"), ["userConfirmed"] = true };

        Assert.Equal("awaiting_confirmation",
            Str(Ok((await server.Call("request_payment_registration", request)).Text), "state"));
        Assert.Equal("awaiting_confirmation",
            Str(Ok((await server.Call("get_payment_registration_status", ids)).Text), "state"));
        Assert.Empty(_f.Payments());
    }

    [Theory]
    [InlineData("expectedRentAmount")]
    [InlineData("expectedExpenseAmount")]
    [InlineData("expectedAmount")]
    [InlineData("creditAppliedAmount")]
    [InlineData("Amount")]
    [InlineData("context")]
    [InlineData("coordinator")]
    public async Task Over_the_protocol_an_unknown_field_is_refused(string field)
    {
        await using var server = await PipeServer.Start(_f.Client);
        var arguments = Arguments();
        arguments[field] = 1.01m;

        var answer = await server.Call("propose_payment", arguments);

        var error = Error(answer.Text, "unknown_field");
        Assert.False(error.TryGetProperty("proposal", out _));
        Assert.Empty(_f.Payments());
    }

    [Theory]
    [InlineData("amount", "texto")]
    [InlineData("amount", null)]
    [InlineData("month", "doce")]
    [InlineData("allowExcess", "quizá")]
    public async Task Over_the_protocol_a_value_of_another_type_creates_no_proposal(string field, string? value)
    {
        await using var server = await PipeServer.Start(_f.Client);
        var arguments = Arguments();
        arguments[field] = value;

        var answer = await server.Call("propose_payment", arguments);

        Assert.True(answer.IsError, answer.Text);
        Assert.Empty(_f.Payments());
    }

    [Fact]
    public async Task Over_the_protocol_a_server_without_coordinator_answers_write_unavailable()
    {
        await using var server = await PipeServer.Start(null);
        var ids = new Dictionary<string, object?> { ["proposalId"] = "x" };

        Error((await server.Call("propose_payment", Arguments())).Text, "write_unavailable");
        Error((await server.Call("request_payment_registration",
            new Dictionary<string, object?>(ids) { ["digest"] = "y", ["userConfirmed"] = true })).Text, "write_unavailable");
        Error((await server.Call("get_payment_registration_status", ids)).Text, "write_unavailable");
    }
}
