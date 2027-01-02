using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TenantManager.Mcp;

namespace TenantManager.Tests;

/// <summary>End to end with the HTTP server. It runs outside the sandbox.</summary>
public class LocalMcpHttpServerExpenseRegistrationTests : IDisposable
{
    private readonly ExpenseFixture _f = new();

    public void Dispose() => _f.Dispose();

    private string DbPath => Path.Combine(_f.Dir, "test.db");

    private static Task<McpClient> Connect(LocalMcpHttpServer server, string token) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(server.EndpointUrl),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {token}" }
        }));

    private static async Task<JsonElement> Call(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync(tool, arguments);
        return JsonDocument.Parse(Assert.IsType<TextContentBlock>(result.Content[0]).Text).RootElement.Clone();
    }

    private Dictionary<string, object?> Expense() => new()
    {
        ["propertyId"] = _f.PropertyId,
        ["categoryId"] = _f.PowerId,
        ["year"] = 2026,
        ["month"] = 12,
        ["concept"] = "Suministro Nimbo",
        ["amount"] = 45.13m
    };

    [Fact]
    public async Task LocalMcpHttpServer_ProposesRequestsAndRegistersAnExpenseOnlyAfterAccepting()
    {
        var token = McpTokenStore.GetOrCreateToken(Path.Combine(_f.Dir, "token"));
        await using var server = new LocalMcpHttpServer();
        Assert.True(
            await server.StartAsync(DbPath, port: 0, explicitAccessToken: token, expenseProposals: _f.Client),
            server.StatusMessage);
        await using var client = await Connect(server, token);

        var proposed = await Call(client, "propose_single_expense", Expense());
        Assert.True(proposed.GetProperty("ok").GetBoolean(), proposed.GetRawText());
        var id = proposed.GetProperty("proposal").GetProperty("proposalId").GetString()!;

        var requested = await Call(client, "request_expense_registration", new Dictionary<string, object?>
        {
            ["proposalId"] = id,
            ["digest"] = proposed.GetProperty("proposal").GetProperty("digest").GetString(),
            ["userConfirmed"] = true
        });
        Assert.Equal("awaiting_confirmation", requested.GetProperty("proposal").GetProperty("state").GetString());
        Assert.Empty(_f.Expenses());

        _f.Coordinator.Accept(id);

        var status = await Call(client, "get_expense_registration_status",
            new Dictionary<string, object?> { ["proposalId"] = id });
        Assert.Equal("registered", status.GetProperty("proposal").GetProperty("state").GetString());
        var saved = Assert.Single(_f.Expenses());
        Assert.Equal(45.13m, saved.Amount);
        Assert.Equal(saved.Id,
            status.GetProperty("proposal").GetProperty("rows")[0].GetProperty("expenseInvoiceId").GetInt32());

        await server.StopAsync();
    }

    [Fact]
    public async Task LocalMcpHttpServer_WithoutCoordinatorAnswersWriteUnavailable()
    {
        var token = McpTokenStore.GetOrCreateToken(Path.Combine(_f.Dir, "token"));
        await using var server = new LocalMcpHttpServer();
        Assert.True(await server.StartAsync(DbPath, port: 0, explicitAccessToken: token), server.StatusMessage);
        await using var client = await Connect(server, token);

        var answer = await Call(client, "propose_single_expense", Expense());

        Assert.False(answer.GetProperty("ok").GetBoolean());
        Assert.Equal("write_unavailable", answer.GetProperty("errorCode").GetString());
        Assert.Empty(_f.Expenses());

        await server.StopAsync();
    }
}
