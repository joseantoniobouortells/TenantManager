using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.AI;
using Xunit;

namespace TenantManager.Tests;

[Collection("SequentialAiTests")]
public class SemanticConversationContextTests
{
    private class DynamicMockHttpMessageHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();
        public List<string> RequestUrls { get; } = new();
        public List<ChatRequest?> ParsedRequests { get; } = new();
        private readonly Queue<(HttpStatusCode StatusCode, string Content)> _responses = new();

        public void QueueResponse(HttpStatusCode statusCode, string content)
        {
            _responses.Enqueue((statusCode, content));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            if (request.Content != null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                Requests.Add(body);
                try
                {
                    var parsed = JsonSerializer.Deserialize<ChatRequest>(body);
                    ParsedRequests.Add(parsed);
                }
                catch
                {
                    ParsedRequests.Add(null);
                }
            }

            if (_responses.Count > 1)
            {
                if (_responses.TryDequeue(out var dequeued))
                {
                    return new HttpResponseMessage(dequeued.StatusCode)
                    {
                        Content = new StringContent(dequeued.Content)
                    };
                }
            }
            else if (_responses.TryPeek(out var res))
            {
                return new HttpResponseMessage(res.StatusCode)
                {
                    Content = new StringContent(res.Content)
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static AppDbContext GetMemoryDbContext()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("DataSource=:memory:")
            .Options;
        var db = new AppDbContext(opts);
        db.Database.OpenConnection();
        db.Database.EnsureCreated();
        return db;
    }

    private static void ConfigureMockSettings(string endpoint = "http://mock/v1/chat/completions")
    {
        SettingsPersistence.SaveSettings(new AppSettings { IsAiEnabled = true, AiEndpoint = endpoint });
    }

    private static string BuildChatResponse(string content)
    {
        var obj = new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        role = "assistant",
                        content = content
                    }
                }
            }
        };
        return JsonSerializer.Serialize(obj);
    }

    [Fact]
    public async Task Context_SuccessfulTenantQuery_StoresCanonicalTenantIdentity()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop = new Property { Name = "Active Property" };
        db.Properties.Add(prop);
        await db.SaveChangesAsync();

        var tenant = new Tenant { FullName = "Giulia Bellandi", PropertyId = prop.Id };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        var planJson = JsonSerializer.Serialize(new
        {
            language = "es",
            resource = "tenants",
            operation = "lookup",
            filters = new[] { new { field = "fullName", @operator = "equals", value = "Giulia" } },
            projection = new[] { "effectiveMoveOutDate" },
            sort = Array.Empty<object>(),
            limit = 20,
            confidence = 0.95
        });

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse(planJson));
        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);
        var context = new AssistantContext();

        // Act
        var (answer, _) = await service.ResolveIntentAndGetDataAsync("Cuando se fue Giulia?", context, prop.Id);

        // Assert
        Assert.NotNull(context.LastTenantId);
        Assert.Equal(tenant.Id, context.LastTenantId.Value);
        Assert.Equal("Giulia Bellandi", context.LastTenantDisplayName);
        Assert.Equal("tenants", context.LastResource);
        Assert.Contains("effectiveMoveOutDate", context.LastProjection);
    }

    [Fact]
    public async Task Context_FollowUpQuery_ReusesGiuliaAndReplacesProjection()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop = new Property { Name = "Active Property" };
        db.Properties.Add(prop);
        await db.SaveChangesAsync();

        var tenant = new Tenant { FullName = "Giulia Bellandi", PropertyId = prop.Id };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        var context = new AssistantContext
        {
            LastResolvedIntent = "tenants_lookup",
            LastLanguage = "es",
            LastResource = "tenants",
            LastOperation = "lookup",
            LastTenantId = tenant.Id,
            LastTenantDisplayName = tenant.FullName,
            LastPropertyId = prop.Id
        };
        context.LastProjection.Add("effectiveMoveOutDate");

        // The next plan expected for "En que fecha entró?"
        var planJson = JsonSerializer.Serialize(new
        {
            language = "es",
            resource = "tenants",
            operation = "list",
            filters = new[] { new { field = "fullName", @operator = "equals", value = "Giulia Bellandi" } },
            projection = new[] { "moveInDate" },
            sort = Array.Empty<object>(),
            limit = 20,
            confidence = 0.95
        });

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse(planJson));
        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);

        // Act
        await service.ResolveIntentAndGetDataAsync("En que fecha entró en la habitación?", context, prop.Id);

        // Assert
        Assert.Equal(2, handler.Requests.Count);
        var req = handler.ParsedRequests[1];
        Assert.NotNull(req);
        var sysContent = req.Messages[0].Content;
        
        // Assert the prompt contextHint contains the compact structured block
        Assert.Contains("Previous successful query:", sysContent);
        Assert.Contains("tenantName=Giulia Bellandi", sysContent);
        Assert.Contains("projection=effectiveMoveOutDate", sysContent);
    }

    [Fact]
    public async Task Context_NewExplicitTenant_OverridesPreviousTenant()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop = new Property { Name = "Active Property" };
        db.Properties.Add(prop);
        await db.SaveChangesAsync();

        var tenantGiulia = new Tenant { FullName = "Giulia Bellandi", PropertyId = prop.Id };
        var tenantDario = new Tenant { FullName = "Dario Montalban Quiroga", PropertyId = prop.Id };
        db.Tenants.AddRange(tenantGiulia, tenantDario);
        await db.SaveChangesAsync();

        var context = new AssistantContext
        {
            LastResolvedIntent = "tenants_lookup",
            LastLanguage = "es",
            LastResource = "tenants",
            LastOperation = "lookup",
            LastTenantId = tenantGiulia.Id,
            LastTenantDisplayName = tenantGiulia.FullName,
            LastPropertyId = prop.Id
        };
        context.LastProjection.Add("effectiveMoveOutDate");

        // The plan for the override query "Y Dario Montalban?"
        var planJson = JsonSerializer.Serialize(new
        {
            language = "es",
            resource = "tenants",
            operation = "lookup",
            filters = new[] { new { field = "fullName", @operator = "equals", value = "Dario Montalban" } },
            projection = new[] { "effectiveMoveOutDate" },
            sort = Array.Empty<object>(),
            limit = 20,
            confidence = 0.95
        });

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse(planJson));
        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);

        // Act
        await service.ResolveIntentAndGetDataAsync("Y Dario Montalban?", context, prop.Id);

        // Assert
        Assert.Equal(tenantDario.Id, context.LastTenantId.Value);
        Assert.Equal("Dario Montalban Quiroga", context.LastTenantDisplayName);
    }

    [Fact]
    public async Task Context_FailedQuery_DoesNotEraseOrReplacePreviousContext()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop = new Property { Name = "Active Property" };
        db.Properties.Add(prop);
        await db.SaveChangesAsync();

        var tenant = new Tenant { FullName = "Giulia Bellandi", PropertyId = prop.Id };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        var context = new AssistantContext
        {
            LastResolvedIntent = "tenants_lookup",
            LastLanguage = "es",
            LastResource = "tenants",
            LastOperation = "lookup",
            LastTenantId = tenant.Id,
            LastTenantDisplayName = tenant.FullName,
            LastPropertyId = prop.Id
        };
        context.LastProjection.Add("effectiveMoveOutDate");

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse("{ invalid json }")); // Failed query
        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);

        // Act
        await service.ResolveIntentAndGetDataAsync("Invalid Query", context, prop.Id);

        // Assert
        Assert.Equal(tenant.Id, context.LastTenantId.Value);
        Assert.Equal("Giulia Bellandi", context.LastTenantDisplayName);
    }

    [Fact]
    public async Task Context_CrossingActivePropertyBoundaries_ClearsContext()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop1 = new Property { Name = "Prop 1" };
        var prop2 = new Property { Name = "Prop 2" };
        db.Properties.AddRange(prop1, prop2);
        await db.SaveChangesAsync();

        var context = new AssistantContext
        {
            LastResolvedIntent = "tenants_lookup",
            LastLanguage = "es",
            LastResource = "tenants",
            LastOperation = "lookup",
            LastTenantId = 1,
            LastTenantDisplayName = "Giulia Bellandi",
            LastPropertyId = prop1.Id
        };

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse("{}")); // Empty response
        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);

        // Act
        await service.ResolveIntentAndGetDataAsync("Some Query", context, prop2.Id);

        // Assert
        Assert.Null(context.LastTenantId);
        Assert.Null(context.LastTenantDisplayName);
        Assert.Equal(prop2.Id, context.LastPropertyId.Value);
    }

    [Fact]
    public async Task Context_FollowUp_RewritesTenantNameFieldToFullName()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop = new Property { Name = "Active Property" };
        db.Properties.Add(prop);
        await db.SaveChangesAsync();

        var tenantMontalban = new Tenant { FullName = "Dario Montalban", PropertyId = prop.Id };
        var tenantMontenegro = new Tenant { FullName = "Dario Montenegro", PropertyId = prop.Id };
        db.Tenants.AddRange(tenantMontalban, tenantMontenegro);
        await db.SaveChangesAsync();

        var context = new AssistantContext
        {
            LastResolvedIntent = "tenants_list",
            LastLanguage = "es",
            LastResource = "tenants",
            LastOperation = "list",
            LastTenantId = tenantMontalban.Id,
            LastTenantDisplayName = tenantMontalban.FullName,
            LastPropertyId = prop.Id
        };
        context.LastProjection.Add("effectiveMoveOutDate");

        // The planner generates a plan with field "tenantName"
        var planJson = JsonSerializer.Serialize(new
        {
            language = "es",
            resource = "tenants",
            operation = "list",
            filters = new[] { new { field = "tenantName", @operator = "equals", value = "Dario Montenegro" } },
            projection = new[] { "effectiveMoveOutDate" },
            sort = Array.Empty<object>(),
            limit = 20,
            confidence = 0.95
        });

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse(planJson));
        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);

        // Act
        var (answer, isSpanish) = await service.ResolveIntentAndGetDataAsync("Y Dario Montenegro?", context, prop.Id);

        // Assert
        // We expect execution to succeed (so answer is formatted, not a validation error)
        Assert.NotNull(answer);
        Assert.Equal(tenantMontenegro.Id, context.LastTenantId.Value);
        Assert.Equal("Dario Montenegro", context.LastTenantDisplayName);
        Assert.Equal("tenants", context.LastResource);
        Assert.Contains("effectiveMoveOutDate", context.LastProjection);
    }

    [Fact]
    public async Task Context_DashboardProfit_ComputedCorrectly()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop = new Property { Name = "Active Property" };
        db.Properties.Add(prop);
        await db.SaveChangesAsync();

        var tenant = new Tenant { FullName = "Tenant", PropertyId = prop.Id };
        db.Tenants.Add(tenant);
        var contract = new RentalContract { PropertyId = prop.Id, TenantId = tenant.Id, StartDate = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) };
        db.RentalContracts.Add(contract);
        db.MonthlyPayments.Add(new MonthlyPayment { PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 1, ExpectedRentAmount = 1000, ExpectedExpenseAmount = 0, PaidAmount = 800, Status = PaymentStatus.Partial });
        db.MonthlyPayments.Add(new MonthlyPayment { PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 2, ExpectedRentAmount = 1000, ExpectedExpenseAmount = 0, PaidAmount = 1000, Status = PaymentStatus.Paid });
        
        var cat = new ExpenseCategory { Name = "Mantenimiento" };
        db.ExpenseCategories.Add(cat);
        await db.SaveChangesAsync();
        
        db.ExpenseInvoices.Add(new ExpenseInvoice { PropertyId = prop.Id, CategoryId = cat.Id, Year = 2026, Month = 1, Amount = 550.50m });
        await db.SaveChangesAsync();

        var context = new AssistantContext();
        
        var planJson = JsonSerializer.Serialize(new
        {
            language = "es",
            resource = "dashboard",
            operation = "sum", // To test canonicalization as well
            filters = new[] { new { field = "year", @operator = "equals", value = 2026 } },
            projection = new[] { "profit" },
            sort = Array.Empty<object>(),
            limit = 20,
            confidence = 0.95
        });

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse(planJson));
        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);

        // Act
        var (answer, _) = await service.ResolveIntentAndGetDataAsync("Cuanto beneficio?", context, prop.Id);

        // Assert
        // Total payments = 1800. Total expenses = 550.50. Profit = 1249.50.
        Assert.NotNull(answer);
        Assert.Contains("1249", answer.Replace(".", "").Replace(",", ""));
        Assert.Contains("2026", answer);
        Assert.Equal("dashboard", context.LastResource);
        Assert.Equal("summary", context.LastOperation); // Was canonicalized from sum
        Assert.Equal(2026, context.LastYear);
    }

    [Fact]
    public async Task Context_AnnualTenantPaymentsFollowUp_DoesNotInheritPreviousMonth()
    {
        // Arrange
        using var db = GetMemoryDbContext();
        var prop = new Property { Name = "Active Property" };
        db.Properties.Add(prop);
        await db.SaveChangesAsync();

        var tenant = new Tenant { FullName = "Dario Montalban Quiroga", PropertyId = prop.Id };
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();

        // Register payments for January (340) and September (340)
        db.MonthlyPayments.Add(new MonthlyPayment { PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 1, ExpectedRentAmount = 340, PaidAmount = 340, Status = PaymentStatus.Paid });
        db.MonthlyPayments.Add(new MonthlyPayment { PropertyId = prop.Id, TenantId = tenant.Id, Year = 2026, Month = 9, ExpectedRentAmount = 340, PaidAmount = 340, Status = PaymentStatus.Paid });
        await db.SaveChangesAsync();

        // Context has month=9, year=2026 from an earlier question about September
        var context = new AssistantContext
        {
            LastResolvedIntent = "payments_list",
            LastLanguage = "es",
            LastResource = "payments",
            LastOperation = "list",
            LastYear = 2026,
            LastMonth = 9,
            LastPropertyId = prop.Id
        };

        // Turn: User asks for total this year: "¿Cuánto me ha ingresado Dario Montalban en total este año?"
        // Request DTO (Call 1)
        var requestDtoJson = JsonSerializer.Serialize(new
        {
            language = "es",
            intent = "data_query",
            resource = "payments",
            operation = "sum",
            requestedOutputs = new[] { new { field = "paidAmount", label = "Importe pagado" } },
            confidence = 0.98
        });

        // Query Plan (Call 2): Model produces plan with year=2026 and tenantName, but NO month
        var planJson = JsonSerializer.Serialize(new
        {
            language = "es",
            resource = "payments",
            operation = "sum",
            filters = new[]
            {
                new { field = "tenantName", @operator = "equals", value = (object)"Dario Montalban" },
                new { field = "year", @operator = "equals", value = (object)2026 }
            },
            projection = new[] { "paidAmount" },
            sort = Array.Empty<object>(),
            limit = 20,
            confidence = 0.95
        });

        var handler = new DynamicMockHttpMessageHandler();
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse(requestDtoJson));
        handler.QueueResponse(HttpStatusCode.OK, BuildChatResponse(planJson));

        var aiClient = new LocalAiClient(new HttpClient(handler));
        ConfigureMockSettings();

        var service = new AiQueryService(db, aiClient);

        // Act
        var (answer, _) = await service.ResolveIntentAndGetDataAsync(
            "¿Cuánto me ha ingresado Dario Montalban en total este año?", context, prop.Id);

        // Assert:
        // Must sum all payments of 2026 (340 + 340 = 680), NOT just September (340)
        Assert.NotNull(answer);
        Assert.Contains("680,00", answer);
        Assert.Contains("Dario Montalban", answer);
        Assert.Contains("2026", answer);
        Assert.Equal(2026, context.LastYear);
        Assert.Null(context.LastMonth); // LastMonth must be reset to null when moving to annual context
    }
}
