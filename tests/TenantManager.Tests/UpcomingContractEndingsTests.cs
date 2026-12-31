using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.Contracts;
using Xunit;

namespace TenantManager.Tests;

/// <summary>
/// P-036: contracts of the active property that end within the next 60 calendar days.
/// All dates are fixed. See docs/specs/upcoming-contract-endings.gherkin.md.
/// </summary>
public class UpcomingContractEndingsTests : IDisposable
{
    private const string Today = "2030-03-01";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public UpcomingContractEndingsTests()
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

    // ----- Window, order and calendar days -----

    [Theory]
    [InlineData("2030-02-28", null)] // yesterday
    [InlineData("2030-03-01", 0)]
    [InlineData("2030-03-02", 1)]
    [InlineData("2030-04-30", 60)]
    [InlineData("2030-05-01", null)] // day 61
    public void Window_GoesFromTodayToDay60BothIncluded(string end, int? daysLeft)
    {
        var result = Calculate(new[] { Contract(1, end: end) });

        if (daysLeft == null)
        {
            Assert.Empty(result);
            return;
        }

        var ending = Assert.Single(result);
        Assert.Equal(1, ending.Contract.Id);
        Assert.Equal(Day(end), ending.EndDate);
        Assert.Equal(daysLeft, ending.DaysLeft);
    }

    [Fact]
    public void Endings_AreSortedByEndDateAndThenById()
    {
        var result = Calculate(new[]
        {
            Contract(7, tenant: 1, room: 1, end: "2030-04-30"),
            Contract(5, tenant: 2, room: 2, end: "2030-03-10"),
            Contract(3, tenant: 3, room: 3, end: "2030-04-30"),
            Contract(9, tenant: 4, room: 4, end: "2030-03-01")
        });

        Assert.Equal(new[] { 9, 5, 3, 7 }, result.Select(e => e.Contract.Id));
    }

    [Theory]
    [InlineData(14, -11)]
    [InlineData(-11, 14)]
    [InlineData(14, 0)]
    [InlineData(0, -11)]
    public void DifferentOffsets_KeepTheStoredCalendarDay(int storedOffset, int referenceOffset)
    {
        var contracts = new[]
        {
            Contract(1, tenant: 1, room: 1, end: "2030-03-01T00:00", offset: storedOffset),
            Contract(2, tenant: 2, room: 2, end: "2030-04-30T23:59", offset: storedOffset),
            Contract(3, tenant: 3, room: 3, end: "2030-05-01T00:00", offset: storedOffset),
            Contract(4, tenant: 4, room: 4, end: "2030-02-28T23:59", offset: storedOffset)
        };

        foreach (var time in new[] { "T00:00", "T23:59" })
        {
            var result = UpcomingContractEndingsCalculator.Calculate(
                contracts, Array.Empty<RentalContractExtension>(), At(Today + time, referenceOffset));

            Assert.Equal(new[] { (1, 0), (2, 60) }, result.Select(e => (e.Contract.Id, e.DaysLeft)));
        }
    }

    // ----- Extensions -----

    [Theory]
    [InlineData("2030-03-31", "2030-05-01", null)]         // moves the end out of the window
    [InlineData("2030-03-31", "2030-04-30", "2030-04-30")] // ends inside: its date is used
    [InlineData("2030-03-31", null, null)]                 // open-ended
    [InlineData("2030-04-15", "2030-03-20", "2030-04-15")] // shorter than the contract
    [InlineData("2030-02-15", "2030-03-15", "2030-03-15")] // contract already over, extension running
    public void Extensions_MoveTheEndDate(string contractEnd, string? extensionEnd, string? expectedEnd)
    {
        var extensionStart = contractEnd == "2030-02-15" ? "2030-02-16" : "2030-02-01";
        var result = Calculate(
            new[] { Contract(1, end: contractEnd) },
            new[] { Extension(1, extensionStart, extensionEnd) });

        if (expectedEnd == null)
        {
            Assert.Empty(result);
            return;
        }

        var ending = Assert.Single(result);
        Assert.Equal(Day(expectedEnd), ending.EndDate);
        Assert.Equal((Day(expectedEnd) - Day(Today)).Days, ending.DaysLeft);
    }

    [Fact]
    public void SeveralExtensions_UseTheLastEndDayAndIgnoreThoseOfOtherContracts()
    {
        var result = Calculate(
            new[] { Contract(1, end: "2030-03-10") },
            new[]
            {
                Extension(1, "2030-03-11", "2030-04-20"),
                Extension(1, "2030-02-01", "2030-03-25"),
                Extension(99, "2030-03-11", "2031-12-31")
            });

        Assert.Equal(Day("2030-04-20"), Assert.Single(result).EndDate);
    }

    // ----- A later contract of the same tenant for the same unit -----

    [Theory]
    // current contract ends 2030-03-31
    [InlineData("2030-03-15", "2031-03-31", false, true)] // overlaps
    [InlineData("2030-04-01", "2031-03-31", false, true)] // day after the end
    [InlineData("2030-04-01", null, false, true)]         // open-ended renewal
    [InlineData("2030-04-02", "2031-03-31", false, false)] // one day without contract
    [InlineData("2029-01-01", "2029-12-31", false, false)] // old finished contract
    [InlineData("2030-04-01", "2031-03-31", true, true)]  // garage spot
    [InlineData("2030-04-02", "2031-03-31", true, false)]
    public void LaterContractForTheSameTenantAndUnit_HidesTheEndingOne(
        string laterStart, string? laterEnd, bool garage, bool hidden)
    {
        int? room = garage ? null : 1;
        int? spot = garage ? 1 : null;

        var result = Calculate(new[]
        {
            Contract(1, room: room, garage: spot, end: "2030-03-31"),
            Contract(2, room: room, garage: spot, start: laterStart, end: laterEnd)
        });

        Assert.Equal(hidden ? Array.Empty<int>() : new[] { 1 }, result.Select(e => e.Contract.Id));
    }

    [Theory]
    [InlineData(2, 1, null)]    // other tenant, same room
    [InlineData(1, 2, null)]    // same tenant, other room
    [InlineData(1, null, 1)]    // same tenant, garage spot with the same number as the room
    public void LaterContractForAnotherTenantOrUnit_DoesNotHideTheEndingOne(int tenant, int? room, int? garage)
    {
        var result = Calculate(new[]
        {
            Contract(1, tenant: 1, room: 1, end: "2030-03-31"),
            Contract(2, tenant: tenant, room: room, garage: garage, start: "2030-04-01", end: "2031-03-31")
        });

        Assert.Equal(1, Assert.Single(result).Contract.Id);
    }

    [Theory]
    [InlineData("2030-04-16", true)]  // day after the extended end
    [InlineData("2030-04-17", false)]
    public void LaterContract_IsComparedWithTheExtendedEnd(string laterStart, bool hidden)
    {
        var result = Calculate(
            new[]
            {
                Contract(1, end: "2030-03-31"),
                Contract(2, start: laterStart, end: "2031-03-31")
            },
            new[] { Extension(1, "2030-04-01", "2030-04-15") });

        Assert.Equal(hidden ? 0 : 1, result.Count);
    }

    // ----- Contracts that are not relevant -----

    [Theory]
    [InlineData("2030-03-02", "2030-03-31", null, null)] // not started yet
    [InlineData("2030-01-01", null, null, null)]         // no end date
    [InlineData("2030-01-01", null, "2030-02-01", "2030-03-31")] // open-ended contract with a dated extension
    [InlineData("2030-01-01", "2030-01-31", "2030-03-15", "2030-04-15")] // today in a gap between periods
    public void NotStartedOpenEndedOrInGapContracts_AreNotListed(
        string start, string? end, string? extensionStart, string? extensionEnd)
    {
        var extensions = extensionStart == null
            ? Array.Empty<RentalContractExtension>()
            : new[] { Extension(1, extensionStart, extensionEnd) };

        Assert.Empty(Calculate(new[] { Contract(1, start: start, end: end) }, extensions));
    }

    [Fact]
    public void NoContracts_ReturnsAnEmptyList() => Assert.Empty(Calculate(Array.Empty<RentalContract>()));

    // ----- Dashboard ViewModel -----

    [Fact]
    public void Dashboard_ListsOnlyTheActivePropertyWithTenantUnitDateAndDaysLeft()
    {
        var (propertyId, otherPropertyId) = SeedDashboard();

        using var db = new AppDbContext(_options);
        var dashboard = new DashboardViewModel(db, () => At(Today + "T23:30", -11));
        dashboard.Refresh(propertyId);

        Assert.False(dashboard.HasNoUpcomingContractEndings);
        Assert.Equal(
            new[]
            {
                ("Persona Ficticia Hoy", "Habitacion Azul", false, Day("2030-03-01"), 0),
                ("Persona Ficticia Manana", "Plaza Norte", true, Day("2030-03-02"), 1),
                ("Persona Ficticia Sin Unidad", "", false, Day("2030-03-03"), 2),
                ("Persona Ficticia Limite", "Habitacion Verde", false, Day("2030-04-30"), 60)
            },
            dashboard.UpcomingContractEndings.Select(i => (i.TenantName, i.UnitName, i.IsGarageSpot, i.EndDate, i.DaysLeft)));

        // (HasNoUnit, EndsToday, HasOneDayLeft, HasSeveralDaysLeft)
        Assert.Equal(
            new[]
            {
                (false, true, false, false),
                (false, false, true, false),
                (true, false, false, true),
                (false, false, false, true)
            },
            dashboard.UpcomingContractEndings.Select(i => (i.HasNoUnit, i.EndsToday, i.HasOneDayLeft, i.HasSeveralDaysLeft)));

        dashboard.Refresh(otherPropertyId);

        Assert.Equal("Persona Ficticia Otra Vivienda", Assert.Single(dashboard.UpcomingContractEndings).TenantName);
    }

    [Fact]
    public void Dashboard_RefreshingAgain_DoesNotDuplicateRowsNorWriteToTheDatabase()
    {
        var (propertyId, _) = SeedDashboard();
        var changesBefore = TotalChanges();

        using var db = new AppDbContext(_options);
        var dashboard = new DashboardViewModel(db, () => At(Today + "T12:00"));
        dashboard.Refresh(propertyId);
        dashboard.Refresh(propertyId);
        dashboard.RefreshCommand.Execute(null);

        Assert.Equal(4, dashboard.UpcomingContractEndings.Count);
        Assert.Equal(changesBefore, TotalChanges());
    }

    [Fact]
    public void Dashboard_WithNothingEndingSoon_ReportsTheEmptyStateAndNotifiesChanges()
    {
        var (propertyId, _) = SeedDashboard();
        int emptyPropertyId;
        using (var seed = new AppDbContext(_options))
        {
            var empty = new Property { Name = "Vivienda Ficticia Vacia" };
            seed.Properties.Add(empty);
            seed.SaveChanges();
            emptyPropertyId = empty.Id;
        }

        using var db = new AppDbContext(_options);
        var dashboard = new DashboardViewModel(db, () => At(Today + "T12:00"));
        var notified = new List<bool>();
        dashboard.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DashboardViewModel.HasNoUpcomingContractEndings))
                notified.Add(dashboard.HasNoUpcomingContractEndings);
        };

        dashboard.Refresh(propertyId);
        dashboard.Refresh(emptyPropertyId);

        Assert.Empty(dashboard.UpcomingContractEndings);
        Assert.True(dashboard.HasNoUpcomingContractEndings);
        Assert.Equal(new[] { false, true }, notified);
    }

    // ----- Interface texts -----

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public void LanguageFile_HasTheNewTexts(string language)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var texts = XDocument.Load(LanguageFile(language)).Root!.Elements()
            .Where(e => e.Attribute(x + "Key") != null)
            .ToDictionary(e => e.Attribute(x + "Key")!.Value, e => e.Value);

        foreach (var key in new[]
        {
            "UpcomingContractEndingsTitle", "NoUpcomingContractEndingsMsg", "EndsTodayText",
            "OneDayLeftText", "DaysLeftText", "NoUnitText"
        })
        {
            Assert.True(texts.TryGetValue(key, out var text) && !string.IsNullOrWhiteSpace(text), $"{language}: {key}");
        }

        Assert.Contains("60", texts["NoUpcomingContractEndingsMsg"]);
    }

    // ----- Helpers -----

    private static string LanguageFile(string language)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "src", "TenantManager.App", "Assets", "i18n", language + ".axaml");
            if (File.Exists(path)) return path;
        }

        throw new FileNotFoundException($"Language file not found: {language}.axaml");
    }

    private static DateTime Day(string date) =>
        DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTimeOffset At(string dateTime, int offsetHours = 0) =>
        new(DateTime.ParseExact(dateTime, new[] { "yyyy-MM-dd", "yyyy-MM-dd'T'HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None),
            TimeSpan.FromHours(offsetHours));

    private static RentalContract Contract(int id, int tenant = 1, int? room = 1, int? garage = null,
        string start = "2030-01-01", string? end = null, int offset = 0) => new()
    {
        Id = id,
        PropertyId = 1,
        TenantId = tenant,
        RoomId = room,
        GarageSpotId = garage,
        MonthlyRent = 300.45m,
        StartDate = At(start, offset),
        EndDate = end == null ? null : At(end, offset)
    };

    private static RentalContractExtension Extension(int contractId, string start, string? end) => new()
    {
        RentalContractId = contractId,
        StartDate = At(start),
        EndDate = end == null ? null : At(end),
        MonthlyRent = 325.75m
    };

    private static IReadOnlyList<UpcomingContractEnding> Calculate(
        IEnumerable<RentalContract> contracts, IEnumerable<RentalContractExtension>? extensions = null) =>
        UpcomingContractEndingsCalculator.Calculate(
            contracts, extensions ?? Array.Empty<RentalContractExtension>(), At(Today + "T12:00"));

    private long TotalChanges()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT total_changes()";
        return (long)command.ExecuteScalar()!;
    }

    /// <summary>
    /// Four endings in the first property (one of them through an extension), some contracts that must
    /// not appear, and one ending in a second property.
    /// </summary>
    private (int PropertyId, int OtherPropertyId) SeedDashboard()
    {
        using var db = new AppDbContext(_options);
        var property = new Property { Name = "Vivienda Ficticia Uno" };
        var other = new Property { Name = "Vivienda Ficticia Dos" };
        db.Properties.AddRange(property, other);
        db.SaveChanges();

        var blue = new Room { PropertyId = property.Id, Name = "Habitacion Azul", BaseRent = 300.25m, IsActive = true };
        var green = new Room { PropertyId = property.Id, Name = "Habitacion Verde", BaseRent = 310.75m, IsActive = true };
        var otherRoom = new Room { PropertyId = other.Id, Name = "Habitacion Gris", BaseRent = 290.10m, IsActive = true };
        var spot = new GarageSpot { PropertyId = property.Id, Name = "Plaza Norte", BaseRent = 55.55m };
        db.Rooms.AddRange(blue, green, otherRoom);
        db.GarageSpots.Add(spot);
        db.SaveChanges();

        RentalContract Add(Property owner, string name, int? room, int? garage, string? end)
        {
            var tenant = new Tenant { PropertyId = owner.Id, FullName = name };
            db.Tenants.Add(tenant);
            db.SaveChanges();
            var contract = new RentalContract
            {
                PropertyId = owner.Id,
                TenantId = tenant.Id,
                RoomId = room,
                GarageSpotId = garage,
                MonthlyRent = 300.45m,
                StartDate = At("2030-01-01", 14),
                EndDate = end == null ? null : At(end, -11)
            };
            db.RentalContracts.Add(contract);
            db.SaveChanges();
            return contract;
        }

        var extended = Add(property, "Persona Ficticia Limite", green.Id, null, "2030-03-15");
        Add(property, "Persona Ficticia Sin Unidad", null, null, "2030-03-03");
        Add(property, "Persona Ficticia Manana", null, spot.Id, "2030-03-02");
        Add(property, "Persona Ficticia Hoy", blue.Id, null, "2030-03-01");
        Add(property, "Persona Ficticia Vencida", blue.Id, null, "2030-02-28");
        Add(property, "Persona Ficticia Indefinida", green.Id, null, null);
        Add(other, "Persona Ficticia Otra Vivienda", otherRoom.Id, null, "2030-03-20");

        db.RentalContractExtensions.Add(new RentalContractExtension
        {
            RentalContractId = extended.Id,
            PropertyId = property.Id,
            StartDate = At("2030-03-16"),
            EndDate = At("2030-04-30", 14),
            MonthlyRent = 325.75m
        });
        db.SaveChanges();

        return (property.Id, other.Id);
    }
}
