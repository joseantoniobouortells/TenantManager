using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.AI;
using TenantManager.Core.Services.Contracts;
using Xunit;

namespace TenantManager.Tests;

/// <summary>
/// P-033: a contract or extension counts during its whole first and last calendar day.
/// All dates are fixed and every consumer receives an injected clock.
/// </summary>
public class ContractActivityRuleTests : IDisposable
{
    private const decimal RoomBaseRent = 300.25m;
    private const decimal ContractRent = 400.50m;
    private const decimal ExtensionRent = 450.75m;

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public ContractActivityRuleTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var db = new AppDbContext(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    // ----- Criteria 1 and 2: the rule itself -----

    [Theory]
    [InlineData("2030-02-28T23:59", false)] // day before start
    [InlineData("2030-03-01T00:00", true)]  // first day, earlier than the stored start time
    [InlineData("2030-03-01T23:59", true)]
    [InlineData("2030-03-31T00:00", true)]  // last day
    [InlineData("2030-03-31T23:59", true)]  // last day, later than the stored end time
    [InlineData("2030-04-01T00:00", false)] // day after end
    public void Contract_IsActiveOnWholeFirstAndLastDay(string reference, bool expected)
    {
        var contract = new RentalContract { Id = 1, StartDate = At("2030-03-01T18:00"), EndDate = At("2030-03-31T00:00") };
        var none = new List<RentalContractExtension>();
        var day = At(reference);

        Assert.Equal(expected, ContractActivityRule.IsWithinPeriod(contract.StartDate, contract.EndDate, day));
        Assert.Equal(expected, ContractActivityRule.IsActiveByPeriods(contract, none, day));
        Assert.Equal(expected, ContractActivityRule.IsActiveBySpan(contract, none, contract.EndDate, day));
    }

    [Theory]
    [InlineData("2030-02-28T23:59", false)]
    [InlineData("2030-03-01T00:00", true)]
    [InlineData("2030-03-01T23:59", true)]
    [InlineData("2030-03-31T00:00", true)]
    [InlineData("2030-03-31T23:59", true)]
    [InlineData("2030-04-01T00:00", false)]
    public void Extension_IsActiveOnWholeFirstAndLastDay(string reference, bool expected)
    {
        var contract = new RentalContract { Id = 1, StartDate = At("2030-01-01T00:00"), EndDate = At("2030-01-31T00:00") };
        var extensions = new List<RentalContractExtension>
        {
            new() { RentalContractId = 1, StartDate = At("2030-03-01T18:00"), EndDate = At("2030-03-31T00:00") }
        };

        Assert.Equal(expected, ContractActivityRule.IsActiveByPeriods(contract, extensions, At(reference)));
    }

    [Theory]
    [InlineData("2030-02-28T23:59", false)]
    [InlineData("2030-03-01T00:00", true)]
    [InlineData("2099-12-31T23:59", true)]
    public void OpenEndedContractOrExtension_StaysActiveFromItsFirstDay(string reference, bool expected)
    {
        var day = At(reference);
        var open = new RentalContract { Id = 1, StartDate = At("2030-03-01T00:00"), EndDate = null };
        var none = new List<RentalContractExtension>();

        Assert.Equal(expected, ContractActivityRule.IsActiveByPeriods(open, none, day));
        Assert.Equal(expected, ContractActivityRule.IsActiveBySpan(open, none, open.EndDate, day));

        var closed = new RentalContract { Id = 2, StartDate = At("2030-01-01T00:00"), EndDate = At("2030-01-31T00:00") };
        var openExtension = new List<RentalContractExtension>
        {
            new() { RentalContractId = 2, StartDate = At("2030-03-01T00:00"), EndDate = null }
        };

        Assert.Equal(expected, ContractActivityRule.IsActiveByPeriods(closed, openExtension, day));
    }

    [Theory]
    [InlineData(14, -11)]
    [InlineData(-11, 14)]
    [InlineData(14, 0)]
    [InlineData(0, -11)]
    public void DifferentOffsets_KeepTheStoredCalendarDay(int storedOffset, int referenceOffset)
    {
        var contract = new RentalContract
        {
            Id = 1,
            StartDate = At("2030-03-01T00:00", storedOffset),
            EndDate = At("2030-03-31T23:59", storedOffset)
        };
        var none = new List<RentalContractExtension>();

        bool Active(string reference) =>
            ContractActivityRule.IsActiveByPeriods(contract, none, At(reference, referenceOffset))
            && ContractActivityRule.IsActiveBySpan(contract, none, contract.EndDate, At(reference, referenceOffset));

        Assert.False(Active("2030-02-28T23:59"));
        Assert.True(Active("2030-03-01T00:00"));
        Assert.True(Active("2030-03-31T23:59"));
        Assert.False(Active("2030-04-01T00:00"));
    }

    // ----- Criterion 3: Dashboard, contract list and assistant agree -----

    [Theory]
    // Contract only: 01-01 to 03-31
    [InlineData("2030-03-31", null, null, "2029-12-31T23:59", false, 300.25)]
    [InlineData("2030-03-31", null, null, "2030-01-01T00:00", true, 400.50)]
    [InlineData("2030-03-31", null, null, "2030-03-31T23:59", true, 400.50)]
    [InlineData("2030-03-31", null, null, "2030-04-01T00:00", false, 300.25)]
    // Contract to 01-31, extension 02-01 to 03-31
    [InlineData("2030-01-31", "2030-02-01", "2030-03-31", "2030-03-31T23:59", true, 450.75)]
    [InlineData("2030-01-31", "2030-02-01", "2030-03-31", "2030-04-01T00:00", false, 300.25)]
    // Open-ended extension
    [InlineData("2030-01-31", "2030-02-01", null, "2035-07-15T12:00", true, 450.75)]
    // First day of an extension: its rent applies from 00:00
    [InlineData("2030-01-31", "2030-02-01", "2030-03-31", "2030-02-01T00:00", true, 450.75)]
    // Open-ended extension already started: first day and a later day
    [InlineData("2030-01-31", "2030-03-01", null, "2030-03-01T00:00", true, 450.75)]
    [InlineData("2030-01-31", "2030-03-01", null, "2030-03-15T12:00", true, 450.75)]
    // Extension ending before the base contract
    [InlineData("2030-03-31", "2030-02-01", "2030-02-28", "2030-03-31T23:59", true, 400.50)]
    [InlineData("2030-03-31", "2030-02-01", "2030-02-28", "2030-04-01T00:00", false, 300.25)]
    public async Task DashboardListAndAssistant_Agree(
        string contractEnd, string? extensionStart, string? extensionEnd, string reference, bool active, double rent)
    {
        var propertyId = Seed(
            At("2030-01-01T00:00"),
            At(contractEnd + "T00:00"),
            extensionStart == null ? null : At(extensionStart + "T00:00"),
            extensionEnd == null ? null : At(extensionEnd + "T00:00"));

        var view = await ReadAllViews(propertyId, At(reference));

        AssertDashboard(view, active);
        AssertListAndAssistant(view, active, (decimal)rent);
    }

    [Theory]
    [InlineData("2029-12-31T23:59", false)]
    [InlineData("2030-01-01T00:00", true)]
    [InlineData("2030-03-31T23:59", true)]
    [InlineData("2030-04-01T00:00", false)]
    public async Task StoredOffsets_SurviveDatabaseRoundTrip_InAllViews(string reference, bool active)
    {
        var propertyId = Seed(At("2030-01-01T00:00", 14), At("2030-03-31T00:00", -11));

        var view = await ReadAllViews(propertyId, At(reference, active ? -11 : 14));

        AssertDashboard(view, active);
        AssertListAndAssistant(view, active, active ? ContractRent : RoomBaseRent);
    }

    // ----- Criterion 4: current behaviour in a gap is preserved -----

    // Contract 01-01 to 01-31 in all rows. The Dashboard is inactive and the list active in every gap;
    // the assistant only bridges a gap up to the latest end date among the extensions that have one.
    [Theory]
    // Extension 03-01 to 03-31
    [InlineData("2030-03-31", false, "2030-02-15T12:00", true)]
    // Open-ended extension from 03-01
    [InlineData(null, false, "2030-02-15T12:00", false)]
    // Extension 03-01 to 03-31 and another open-ended one from 05-01
    [InlineData("2030-03-31", true, "2030-02-15T12:00", true)]
    [InlineData("2030-03-31", true, "2030-04-15T12:00", false)]
    public async Task GapBetweenPeriods_KeepsTheBehaviourOfEachView(
        string? firstExtensionEnd, bool laterOpenExtension, string reference, bool assistantActive)
    {
        var propertyId = Seed(
            At("2030-01-01T00:00"), At("2030-01-31T00:00"),
            At("2030-03-01T00:00"), firstExtensionEnd == null ? null : At(firstExtensionEnd + "T00:00"));

        if (laterOpenExtension)
        {
            using var db = new AppDbContext(_options);
            db.RentalContractExtensions.Add(new RentalContractExtension
            {
                RentalContractId = db.RentalContracts.Single().Id,
                StartDate = At("2030-05-01T00:00"),
                EndDate = null,
                MonthlyRent = 500.10m
            });
            db.SaveChanges();
        }

        var view = await ReadAllViews(propertyId, At(reference));

        AssertDashboard(view, active: false);
        AssertList(view, active: true);
        AssertAssistant(view, assistantActive, assistantActive ? ContractRent : RoomBaseRent);
    }

    [Fact]
    public async Task AnotherContractInTheGapBeforeAnOpenExtension_AssistantCountsOnlyThatTenant()
    {
        const decimal interimRent = 275.35m;
        const string interimTenant = "Ocupante Provisional Ficticio";
        var propertyId = Seed(
            At("2030-01-01T00:00"), At("2030-01-31T00:00"),
            At("2030-03-01T00:00"), extensionEnd: null);

        using (var db = new AppDbContext(_options))
        {
            var tenant = new Tenant { PropertyId = propertyId, FullName = interimTenant };
            db.Tenants.Add(tenant);
            db.SaveChanges();
            db.RentalContracts.Add(new RentalContract
            {
                PropertyId = propertyId,
                TenantId = tenant.Id,
                RoomId = db.Rooms.Single().Id,
                MonthlyRent = interimRent,
                StartDate = At("2030-02-01T00:00"),
                EndDate = At("2030-02-28T00:00")
            });
            db.SaveChanges();
        }

        using var readDb = new AppDbContext(_options);
        var executor = new SemanticQueryExecutor(readDb, () => At("2030-02-15T12:00"));

        var tenants = await Query<SemanticTenantResult>(executor, propertyId, SemanticQueryResource.Tenants);
        var activeTenant = Assert.Single(tenants, t => t.Active);
        Assert.Equal(interimTenant, activeTenant.FullName);
        Assert.Equal("Habitacion A", activeTenant.CurrentRoom);

        var contracts = await Query<SemanticContractResult>(executor, propertyId, SemanticQueryResource.Contracts);
        Assert.Equal(interimTenant, Assert.Single(contracts, c => c.Active).TenantName);

        var room = Assert.Single(await Query<SemanticRoomResult>(executor, propertyId, SemanticQueryResource.Rooms));
        Assert.True(room.Occupied);
        Assert.Equal(interimRent, room.CurrentRent);

        var report = await Report(executor, propertyId);
        Assert.Equal(1, report.ActiveTenantsCount);
        Assert.Equal(1, report.OccupiedRooms);
        Assert.Equal(100.0, report.OccupancyRate);
        Assert.Equal(interimTenant, Assert.Single(report.Leases, l => l.IsActive).TenantName);
    }

    [Fact]
    public async Task ExtensionFirstDay_AssistantGivesItsRentBeforeTheStoredStartTime()
    {
        var propertyId = Seed(
            At("2030-01-01T00:00"), At("2030-01-31T00:00"),
            At("2030-02-01T18:00"), At("2030-03-31T00:00"));

        var view = await ReadAllViews(propertyId, At("2030-02-01T00:00"));

        AssertDashboard(view, active: true);
        AssertListAndAssistant(view, active: true, ExtensionRent);
    }

    // ----- Assistant date filters relative to today -----

    [Theory]
    [InlineData("hoy")]
    [InlineData("current")]
    public async Task EffectiveEndDateFilter_FromToday_IncludesContractEndingToday(string today)
    {
        int propertyId;
        using (var db = new AppDbContext(_options))
        {
            var property = new Property { Name = "Vivienda Ficticia" };
            db.Properties.Add(property);
            db.SaveChanges();
            propertyId = property.Id;

            foreach (var (name, end) in new[]
            {
                ("Ficticio Ayer", "2030-03-30T23:59"),
                ("Ficticio Hoy", "2030-03-31T00:00"),
                ("Ficticio Manana", "2030-04-01T00:00")
            })
            {
                var tenant = new Tenant { PropertyId = propertyId, FullName = name };
                db.Tenants.Add(tenant);
                db.SaveChanges();
                db.RentalContracts.Add(new RentalContract
                {
                    PropertyId = propertyId,
                    TenantId = tenant.Id,
                    StartDate = At("2030-01-01T00:00"),
                    EndDate = At(end, 14)
                });
            }
            db.SaveChanges();
        }

        using var readDb = new AppDbContext(_options);
        var executor = new SemanticQueryExecutor(readDb, () => At("2030-03-31T23:59", -11));

        var results = await Query<SemanticContractResult>(executor, propertyId, SemanticQueryResource.Contracts,
            new SemanticQueryFilter { Field = "effectiveEndDate", Operator = SemanticQueryOperator.GreaterThanOrEqual, Value = today });

        Assert.Equal(new[] { "Ficticio Hoy", "Ficticio Manana" }, results.Select(r => r.TenantName).OrderBy(n => n));
    }

    // ----- Helpers -----

    private static DateTimeOffset At(string dateTime, int offsetHours = 0) =>
        new(DateTime.ParseExact(dateTime, "yyyy-MM-dd'T'HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan.FromHours(offsetHours));

    private int Seed(DateTimeOffset start, DateTimeOffset? end, DateTimeOffset? extensionStart = null, DateTimeOffset? extensionEnd = null)
    {
        using var db = new AppDbContext(_options);
        var property = new Property { Name = "Vivienda Ficticia" };
        db.Properties.Add(property);
        db.SaveChanges();

        var room = new Room { PropertyId = property.Id, Name = "Habitacion A", BaseRent = RoomBaseRent, IsActive = true };
        var tenant = new Tenant { PropertyId = property.Id, FullName = "Inquilino Ficticio" };
        db.Rooms.Add(room);
        db.Tenants.Add(tenant);
        db.SaveChanges();

        var contract = new RentalContract
        {
            PropertyId = property.Id,
            TenantId = tenant.Id,
            RoomId = room.Id,
            MonthlyRent = ContractRent,
            StartDate = start,
            EndDate = end
        };
        db.RentalContracts.Add(contract);
        db.SaveChanges();

        if (extensionStart.HasValue)
        {
            db.RentalContractExtensions.Add(new RentalContractExtension
            {
                RentalContractId = contract.Id,
                StartDate = extensionStart.Value,
                EndDate = extensionEnd,
                MonthlyRent = ExtensionRent
            });
            db.SaveChanges();
        }

        return property.Id;
    }

    private sealed record Views(
        DashboardViewModel Dashboard,
        ContractDisplayItem ListItem,
        int ListActiveCount,
        int ListExpiredCount,
        SemanticTenantResult Tenant,
        SemanticContractResult Contract,
        SemanticRoomResult Room,
        SemanticDashboardResult Report);

    private async Task<Views> ReadAllViews(int propertyId, DateTimeOffset reference)
    {
        using var dashboardDb = new AppDbContext(_options);
        var dashboard = new DashboardViewModel(dashboardDb, () => reference);
        dashboard.Refresh(propertyId);

        using var listDb = new AppDbContext(_options);
        var list = new ContractListViewModel(listDb, () => reference);
        list.LoadContracts(propertyId); // default filter: active only
        var activeCount = list.Contracts.Count;
        list.SelectedStatusFilter = ContractStatusFilter.Expired;
        var expiredCount = list.Contracts.Count;
        list.SelectedStatusFilter = ContractStatusFilter.All;
        var listItem = Assert.Single(list.Contracts);

        using var aiDb = new AppDbContext(_options);
        var executor = new SemanticQueryExecutor(aiDb, () => reference);
        var tenant = Assert.Single(await Query<SemanticTenantResult>(executor, propertyId, SemanticQueryResource.Tenants));
        var contract = Assert.Single(await Query<SemanticContractResult>(executor, propertyId, SemanticQueryResource.Contracts));
        var room = Assert.Single(await Query<SemanticRoomResult>(executor, propertyId, SemanticQueryResource.Rooms));

        var report = await Report(executor, propertyId);

        return new Views(dashboard, listItem, activeCount, expiredCount, tenant, contract, room, report);
    }

    private static async Task<SemanticDashboardResult> Report(SemanticQueryExecutor executor, int propertyId)
    {
        var plan = new SemanticQueryPlan
        {
            Resource = SemanticQueryResource.Dashboard,
            Operation = SemanticQueryOperation.Summary,
            Projection = new List<string> { "occupancyRate" },
            Confidence = 0.95
        };
        Assert.True(SemanticQueryPlanValidator.Validate(plan, propertyId).IsValid);
        return Assert.IsType<SemanticDashboardResult>(await executor.ExecuteAsync(plan));
    }

    private static async Task<List<T>> Query<T>(SemanticQueryExecutor executor, int propertyId,
        SemanticQueryResource resource, params SemanticQueryFilter[] filters)
    {
        var plan = new SemanticQueryPlan
        {
            Resource = resource,
            Operation = SemanticQueryOperation.List,
            Filters = filters.ToList(),
            Limit = 20,
            Confidence = 0.95
        };
        Assert.True(SemanticQueryPlanValidator.Validate(plan, propertyId).IsValid);
        var result = await executor.ExecuteAsync(plan);
        return Assert.IsAssignableFrom<IEnumerable<object>>(result).Cast<T>().ToList();
    }

    private static void AssertDashboard(Views view, bool active)
    {
        var count = active ? 1 : 0;
        Assert.Equal(count, view.Dashboard.ActiveTenants);
        Assert.Equal(count, view.Dashboard.OccupiedRoomsCount);
        Assert.Equal(1 - count, view.Dashboard.AvailableRoomsCount);
        Assert.Equal(count, view.Dashboard.OccupiedRooms.Count);
    }

    private static void AssertListAndAssistant(Views view, bool active, decimal currentRent)
    {
        AssertList(view, active);
        AssertAssistant(view, active, currentRent);
    }

    private static void AssertList(Views view, bool active)
    {
        var count = active ? 1 : 0;

        Assert.Equal(active, view.ListItem.IsActive);
        Assert.Equal(count, view.ListActiveCount);
        Assert.Equal(1 - count, view.ListExpiredCount);
    }

    private static void AssertAssistant(Views view, bool active, decimal currentRent)
    {
        var count = active ? 1 : 0;

        Assert.Equal(active, view.Tenant.Active);
        Assert.Equal(active ? "Habitacion A" : "", view.Tenant.CurrentRoom);
        Assert.Equal(active, view.Contract.Active);
        Assert.Equal(active, view.Room.Occupied);
        Assert.Equal(currentRent, view.Room.CurrentRent);

        Assert.Equal(count, view.Report.ActiveTenantsCount);
        Assert.Equal(count, view.Report.OccupiedRooms);
        Assert.Equal(active ? 100.0 : 0.0, view.Report.OccupancyRate);
        Assert.Equal(active, Assert.Single(view.Report.Leases).IsActive);
    }
}
