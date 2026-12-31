using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TenantManager.App.Data;
using TenantManager.App.Domain;
using TenantManager.Core.Services.Contracts;
using TenantManager.Core.Services.Payments;

namespace TenantManager.App.ViewModels;

public class RoomOccupancyItem
{
    public string RoomName { get; set; } = string.Empty;
    public string TenantName { get; set; } = string.Empty;
}



public class AvailableRoomItem
{
    public string RoomName { get; set; } = string.Empty;
    public decimal MonthlyRent { get; set; }
}

public class MissingContractItem
{
    public string TenantName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
}

/// <summary>
/// Row of the upcoming endings list. It holds no generated text: the view picks the localized strings,
/// so they follow a language change without a refresh.
/// </summary>
public class UpcomingContractEndingItem
{
    public string TenantName { get; set; } = string.Empty;
    /// <summary>Room or garage spot name; empty when the contract has no known unit.</summary>
    public string UnitName { get; set; } = string.Empty;
    public bool IsGarageSpot { get; set; }
    public DateTime EndDate { get; set; }
    public int DaysLeft { get; set; }

    public bool HasNoUnit => UnitName.Length == 0;
    public bool EndsToday => DaysLeft == 0;
    public bool HasOneDayLeft => DaysLeft == 1;
    public bool HasSeveralDaysLeft => DaysLeft > 1;
}

public class MonthlyBarChartItem
{
    public string MonthName { get; set; } = string.Empty;
    public decimal Income { get; set; }
    public decimal Expenses { get; set; }
    public double IncomeHeight { get; set; }
    public double ExpenseHeight { get; set; }
    public string IncomeString => Income.ToString("C0");
    public string ExpenseString => Expenses.ToString("C0");
}

public class IntervalOption
{
    public string DisplayText { get; set; } = string.Empty;
    public int Value { get; set; }

    public override bool Equals(object? obj)
    {
        return obj is IntervalOption other && Value == other.Value;
    }

    public override int GetHashCode()
    {
        return Value.GetHashCode();
    }
}

public class DashboardViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private readonly Func<DateTimeOffset> _clock;
    private int _totalRooms;
    private int _occupiedRooms;
    private int _totalGarageSpots;
    private int _occupiedGarageSpots;
    private int _activeTenants;

    private int _availableRoomsCount;
    private int _availableGarageSpotsCount;
    private decimal _expectedIncome;
    private decimal _collectedIncome;

    private int _paidPaymentsCount;
    private int _partialPaymentsCount;
    private int _totalPaymentsCount;

    private double _paidStartAngle;
    private double _paidSweepAngle;
    private double _pendingStartAngle;
    private double _pendingSweepAngle;
    private double _partialStartAngle;
    private double _partialSweepAngle;
    private double _unitOccupancySweepAngle;
    private double _incomeSweepAngle;

    private IntervalOption _selectedInterval = null!;
    private decimal _totalPeriodIncome;
    private decimal _totalPeriodExpenses;
    private decimal _periodProfit;

    public DashboardViewModel() : this(new AppDbContext())
    {
    }

    public DashboardViewModel(AppDbContext db, Func<DateTimeOffset>? clock = null)
    {
        _db = db;
        _clock = clock ?? (() => DateTimeOffset.Now);
        OccupiedRooms = new ObservableCollection<RoomOccupancyItem>();
        PendingPayments = new ObservableCollection<ComputedPendingPayment>();
        AvailableRooms = new ObservableCollection<AvailableRoomItem>();
        MissingContracts = new ObservableCollection<MissingContractItem>();
        MonthlyBarChartItems = new ObservableCollection<MonthlyBarChartItem>();

        AvailableIntervals = new ObservableCollection<IntervalOption>
        {
            new() { DisplayText = "3 meses", Value = 3 },
            new() { DisplayText = "6 meses", Value = 6 },
            new() { DisplayText = "12 meses", Value = 12 },
            new() { DisplayText = "Este año", Value = -2 },
            new() { DisplayText = "Desde el inicio", Value = -1 }
        };
        _selectedInterval = AvailableIntervals[1]; // default 6 months
        _lastNotificationTime = DateTime.MinValue;

        RefreshCommand = new RelayCommand(_ => Refresh(_currentPropertyId));
    }

    private int _currentPropertyId;

    public ObservableCollection<RoomOccupancyItem> OccupiedRooms { get; }
    public ObservableCollection<ComputedPendingPayment> PendingPayments { get; }
    public ObservableCollection<AvailableRoomItem> AvailableRooms { get; }
    public ObservableCollection<MissingContractItem> MissingContracts { get; }
    public ObservableCollection<UpcomingContractEndingItem> UpcomingContractEndings { get; } = new();
    public ObservableCollection<MonthlyBarChartItem> MonthlyBarChartItems { get; } = new();
    public ObservableCollection<CategoryDonutItem> ExpenseCategoryChartItems { get; } = new();
    public ObservableCollection<IntervalOption> AvailableIntervals { get; }

    public bool HasNoPendingPayments => PendingPayments.Count == 0;
    public bool HasExpenseCategoryChartItems => ExpenseCategoryChartItems.Count > 0;
    public bool HasNoAvailableRooms => AvailableRooms.Count == 0;
    public bool HasNoMissingContracts => MissingContracts.Count == 0;
    public bool HasNoUpcomingContractEndings => UpcomingContractEndings.Count == 0;

    public RelayCommand RefreshCommand { get; }

    public int TotalRooms
    {
        get => _totalRooms;
        set => SetProperty(ref _totalRooms, value);
    }

    public int OccupiedRoomsCount
    {
        get => _occupiedRooms;
        set => SetProperty(ref _occupiedRooms, value);
    }

    public int TotalGarageSpots
    {
        get => _totalGarageSpots;
        set => SetProperty(ref _totalGarageSpots, value);
    }

    public int OccupiedGarageSpotsCount
    {
        get => _occupiedGarageSpots;
        set => SetProperty(ref _occupiedGarageSpots, value);
    }

    public int ActiveTenants
    {
        get => _activeTenants;
        set => SetProperty(ref _activeTenants, value);
    }

    private decimal _estimatedNextMonthIncome;
    public decimal EstimatedNextMonthIncome
    {
        get => _estimatedNextMonthIncome;
        set => SetProperty(ref _estimatedNextMonthIncome, value);
    }

    public int AvailableRoomsCount
    {
        get => _availableRoomsCount;
        set => SetProperty(ref _availableRoomsCount, value);
    }

    public int AvailableGarageSpotsCount
    {
        get => _availableGarageSpotsCount;
        set => SetProperty(ref _availableGarageSpotsCount, value);
    }

    public decimal ExpectedIncome
    {
        get => _expectedIncome;
        set => SetProperty(ref _expectedIncome, value);
    }

    public decimal CollectedIncome
    {
        get => _collectedIncome;
        set => SetProperty(ref _collectedIncome, value);
    }

    public IntervalOption SelectedInterval
    {
        get => _selectedInterval;
        set
        {
            if (SetProperty(ref _selectedInterval, value))
            {
                Refresh(_currentPropertyId);
            }
        }
    }

    public decimal TotalPeriodIncome
    {
        get => _totalPeriodIncome;
        set => SetProperty(ref _totalPeriodIncome, value);
    }

    public decimal TotalPeriodExpenses
    {
        get => _totalPeriodExpenses;
        set => SetProperty(ref _totalPeriodExpenses, value);
    }

    public decimal PeriodProfit
    {
        get => _periodProfit;
        set => SetProperty(ref _periodProfit, value);
    }

    public int PaidPaymentsCount
    {
        get => _paidPaymentsCount;
        set => SetProperty(ref _paidPaymentsCount, value);
    }

    public int PartialPaymentsCount
    {
        get => _partialPaymentsCount;
        set => SetProperty(ref _partialPaymentsCount, value);
    }

    public int TotalPaymentsCount
    {
        get => _totalPaymentsCount;
        set => SetProperty(ref _totalPaymentsCount, value);
    }

    public double PaidStartAngle
    {
        get => _paidStartAngle;
        set => SetProperty(ref _paidStartAngle, value);
    }

    public double PaidSweepAngle
    {
        get => _paidSweepAngle;
        set => SetProperty(ref _paidSweepAngle, value);
    }

    public double PendingStartAngle
    {
        get => _pendingStartAngle;
        set => SetProperty(ref _pendingStartAngle, value);
    }

    public double PendingSweepAngle
    {
        get => _pendingSweepAngle;
        set => SetProperty(ref _pendingSweepAngle, value);
    }

    public double PartialStartAngle
    {
        get => _partialStartAngle;
        set => SetProperty(ref _partialStartAngle, value);
    }

    public double PartialSweepAngle
    {
        get => _partialSweepAngle;
        set => SetProperty(ref _partialSweepAngle, value);
    }

    public double UnitOccupancySweepAngle
    {
        get => _unitOccupancySweepAngle;
        set => SetProperty(ref _unitOccupancySweepAngle, value);
    }

    public double IncomeSweepAngle
    {
        get => _incomeSweepAngle;
        set => SetProperty(ref _incomeSweepAngle, value);
    }

    public int TotalUnits => TotalRooms + TotalGarageSpots;
    public int OccupiedUnitsCount => OccupiedRoomsCount + OccupiedGarageSpotsCount;
    public int AvailableUnitsCount => AvailableRoomsCount + AvailableGarageSpotsCount;

    public string UnitOccupancyPercentageString => TotalUnits > 0 ? $"{(int)Math.Round(((double)OccupiedUnitsCount / TotalUnits) * 100)}%" : "0%";
    
    public string RoomsOccupancyText => $"{OccupiedRoomsCount} / {TotalRooms}";
    public string GarageSpotsOccupancyText => $"{OccupiedGarageSpotsCount} / {TotalGarageSpots}";

    public string IncomeCollectedPercentageString => ExpectedIncome > 0 ? $"{(int)Math.Round(((double)CollectedIncome / (double)ExpectedIncome) * 100)}%" : "0%";

    public void Refresh(int propertyId)
    {
        _currentPropertyId = propertyId;
        if (_currentPropertyId == 0) return;

        _db.ChangeTracker.Clear();

        var today = _clock();
        var now = today.Date;
        var currentYear = now.Year;
        var currentMonth = now.Month;

        var rooms = _db.Rooms.Where(r => r.PropertyId == propertyId).ToList();
        var garageSpots = _db.GarageSpots.Where(s => s.PropertyId == propertyId).ToList();
        var allTenants = _db.Tenants.Where(t => t.PropertyId == propertyId).ToList();

        TotalRooms = rooms.Count;
        TotalGarageSpots = garageSpots.Count;

        var propertyContracts = _db.RentalContracts.Where(c => c.PropertyId == propertyId).ToList();
        var propertyContractIds = propertyContracts.Select(c => c.Id).ToList();
        var propertyExtensions = _db.RentalContractExtensions.Where(e => propertyContractIds.Contains(e.RentalContractId)).ToList();

        // Active contracts TODAY (for Occupancy and Tenant counts)
        var activeContracts = propertyContracts
            .Where(c => ContractActivityRule.IsActiveByPeriods(c, propertyExtensions, today))
            .ToList();

        var occupiedRoomIds = activeContracts
            .Where(c => c.RoomId.HasValue)
            .Select(c => c.RoomId!.Value)
            .Distinct()
            .ToHashSet();
            
        var occupiedGarageSpotIds = activeContracts
            .Where(c => c.GarageSpotId.HasValue)
            .Select(c => c.GarageSpotId!.Value)
            .Distinct()
            .ToHashSet();

        OccupiedRoomsCount = occupiedRoomIds.Count;
        OccupiedGarageSpotsCount = occupiedGarageSpotIds.Count;
        ActiveTenants = activeContracts.Select(c => c.TenantId).Distinct().Count();

        AvailableRoomsCount = TotalRooms - OccupiedRoomsCount;
        AvailableGarageSpotsCount = TotalGarageSpots - OccupiedGarageSpotsCount;

        var nextMonthDate = now.AddMonths(1);
        int daysInNextMonth = DateTime.DaysInMonth(nextMonthDate.Year, nextMonthDate.Month);

        // Calculate Estimated Income iterating per day.
        // IMPORTANT: Compare using .Date (strips timezone offset) to avoid last-day exclusion bugs
        // caused by dates stored without offset (e.g. "2026-08-31 00:00:00") being treated as UTC
        // midnight, which is LESS than the previously used UTC-noon DateTimeOffset, dropping the
        // last day from the proration silently.
        decimal estimatedIncome = 0;
        foreach (var contract in propertyContracts)
        {
            var extensions = propertyExtensions.Where(e => e.RentalContractId == contract.Id).ToList();
            var contractStart = contract.StartDate.Date;
            var contractEnd = contract.EndDate?.Date;

            for (int day = 1; day <= daysInNextMonth; day++)
            {
                var dayDate = new DateTime(nextMonthDate.Year, nextMonthDate.Month, day);

                var activeExt = extensions.FirstOrDefault(e =>
                    e.StartDate.Date <= dayDate && (e.EndDate == null || e.EndDate.Value.Date >= dayDate));

                if (activeExt != null)
                {
                    decimal monthlyTotal = activeExt.MonthlyRent + (activeExt.ExpensePaymentType == ExpensePaymentType.Fixed ? activeExt.FixedExpenseAmount : 0);
                    estimatedIncome += monthlyTotal / daysInNextMonth;
                }
                else if (contractStart <= dayDate && (contractEnd == null || contractEnd.Value >= dayDate))
                {
                    decimal monthlyTotal = contract.MonthlyRent + (contract.ExpensePaymentType == ExpensePaymentType.Fixed ? contract.FixedExpenseAmount : 0);
                    estimatedIncome += monthlyTotal / daysInNextMonth;
                }
            }
        }
        EstimatedNextMonthIncome = estimatedIncome;

        var roomLookup = rooms.ToDictionary(r => r.Id, r => r);

        OccupiedRooms.Clear();
        foreach (var contract in activeContracts)
        {
            var tenant = allTenants.FirstOrDefault(t => t.Id == contract.TenantId);
            if (tenant == null) continue;
            var roomName = contract.RoomId.HasValue && roomLookup.TryGetValue(contract.RoomId.Value, out var rn) ? rn.Name : (contract.GarageSpotId.HasValue ? $"(Garaje {contract.GarageSpotId})" : "(Sin unidad)");
            OccupiedRooms.Add(new RoomOccupancyItem
            {
                RoomName = roomName,
                TenantName = tenant.FullName
            });
        }

        AvailableRooms.Clear();
        foreach (var room in rooms.Where(r => r.IsActive && !occupiedRoomIds.Contains(r.Id)))
        {
            AvailableRooms.Add(new AvailableRoomItem
            {
                RoomName = room.Name,
                MonthlyRent = room.BaseRent
            });
        }

        var allPayments = _db.MonthlyPayments.Where(p => p.PropertyId == propertyId).ToList();

        var currentMonthPayments = allPayments
            .Where(p => p.Year == currentYear && p.Month == currentMonth)
            .ToList();

        ExpectedIncome = currentMonthPayments.Sum(p => p.ExpectedAmount);
        CollectedIncome = currentMonthPayments.Sum(p => p.PaidAmount);

        TotalPaymentsCount = allPayments.Count;
        PaidPaymentsCount = allPayments.Count(p => p.Status == PaymentStatus.Paid);
        PartialPaymentsCount = allPayments.Count(p => p.Status == PaymentStatus.Partial);

        var tenantLookup = _db.Tenants.ToDictionary(t => t.Id, t => t.FullName);

        UpcomingContractEndings.Clear();
        foreach (var ending in UpcomingContractEndingsCalculator.Calculate(propertyContracts, propertyExtensions, today))
        {
            var contract = ending.Contract;
            var roomName = contract.RoomId.HasValue && roomLookup.TryGetValue(contract.RoomId.Value, out var room) ? room.Name : null;
            var garageSpotName = roomName == null ? garageSpots.FirstOrDefault(s => s.Id == contract.GarageSpotId)?.Name : null;
            UpcomingContractEndings.Add(new UpcomingContractEndingItem
            {
                TenantName = tenantLookup.TryGetValue(contract.TenantId, out var endingTenant) ? endingTenant : $"(id={contract.TenantId})",
                UnitName = roomName ?? garageSpotName ?? string.Empty,
                IsGarageSpot = garageSpotName != null,
                EndDate = ending.EndDate,
                DaysLeft = ending.DaysLeft
            });
        }

        // --- 2. Recálculo de Pagos Pendientes (Automático) ---
        var contracts = _db.RentalContracts
            .Include(c => c.ExpenseOverrides)
            .Where(c => c.PropertyId == propertyId).ToList();
        var contractIds = contracts.Select(c => c.Id).ToList();
        var allExtensions = _db.RentalContractExtensions.Where(e => contractIds.Contains(e.RentalContractId)).ToList();
        var propertyInvoices = _db.ExpenseInvoices.Where(i => i.PropertyId == propertyId).ToList();
        var allCategories = _db.ExpenseCategories.ToList();
        var paidMonths = allPayments.Select(p => (p.TenantId, p.Year, p.Month)).ToHashSet();

        PendingPayments.Clear();
        var pendingList = new List<ComputedPendingPayment>();
        foreach (var contract in contracts)
        {
            var contractExtensions = allExtensions.Where(e => e.RentalContractId == contract.Id).ToList();
            var startDate = new DateTime(contract.StartDate.Year, contract.StartDate.Month, 1);

            DateTime? effectiveEnd = null;
            if (contract.EndDate.HasValue)
                effectiveEnd = new DateTime(contract.EndDate.Value.Year, contract.EndDate.Value.Month, 1);
            foreach (var ext in contractExtensions)
            {
                if (!ext.EndDate.HasValue) { effectiveEnd = null; break; }
                var extEnd = new DateTime(ext.EndDate.Value.Year, ext.EndDate.Value.Month, 1);
                if (effectiveEnd == null || extEnd > effectiveEnd) effectiveEnd = extEnd;
            }

            var cutoff = effectiveEnd.HasValue
                ? new DateTime(Math.Min(effectiveEnd.Value.Ticks, new DateTime(now.Year, now.Month, 1).Ticks))
                : new DateTime(now.Year, now.Month, 1);

            var cursor = startDate;
            while (cursor <= cutoff)
            {
                if (!paidMonths.Contains((contract.TenantId, cursor.Year, cursor.Month)))
                {
                    var charge = ExpectedChargeCalculator.CalculateForContractMonth(
                        contract, contractExtensions, cursor.Year, cursor.Month, propertyInvoices, allCategories);

                    if (charge != null)
                    {
                        pendingList.Add(new ComputedPendingPayment
                        {
                            TenantId = contract.TenantId,
                            TenantName = tenantLookup.TryGetValue(contract.TenantId, out var tn) ? tn : $"(id={contract.TenantId})",
                            Year = cursor.Year,
                            Month = cursor.Month,
                            ExpectedRentAmount = charge.ExpectedRentAmount,
                            ExpectedExpenseAmount = charge.ExpectedExpenseAmount,
                            ContractId = contract.Id,
                            RequiresExpenseReview = charge.RequiresExpenseReview,
                            ReferenceFullMonthExpenseAmount = charge.ReferenceFullMonthExpenseAmount,
                            PreviousMonthCoveredDays = charge.PreviousMonthCoveredDays,
                            PreviousMonthTotalDays = charge.PreviousMonthTotalDays,
                            ExpenseReviewNotice = charge.ExpenseReviewNotice
                        });
                    }
                }
                cursor = cursor.AddMonths(1);
            }
        }
        foreach (var item in pendingList
            .GroupBy(p => (p.TenantId, p.Year, p.Month)).Select(g => g.First())
            .OrderBy(p => p.Year).ThenBy(p => p.Month).ThenBy(p => p.TenantName))
        {
            PendingPayments.Add(item);
        }

        MissingContracts.Clear();
        foreach (var contract in contracts)
        {
            if (!string.IsNullOrWhiteSpace(contract.FilePath) && !System.IO.File.Exists(contract.FilePath))
            {
                MissingContracts.Add(new MissingContractItem
                {
                    TenantName = tenantLookup.TryGetValue(contract.TenantId, out var name) ? name : $"(id={contract.TenantId})",
                    FilePath = contract.FilePath
                });
            }
        }

        // Donut Chart: only Paid vs Partial (no Pending in DB anymore)
        double currentAngle = -90;
        double total = TotalPaymentsCount;
        if (total > 0)
        {
            PaidSweepAngle = (PaidPaymentsCount / total) * 360.0;
            PaidStartAngle = currentAngle;
            currentAngle += PaidSweepAngle;

            PartialSweepAngle = (PartialPaymentsCount / total) * 360.0;
            PartialStartAngle = currentAngle;
        }
        else
        {
            PaidSweepAngle = 0; PaidStartAngle = -90;
            PartialSweepAngle = 0; PartialStartAngle = -90;
        }
        // Keep Pending angles at 0 for compatibility with existing XAML bindings
        PendingSweepAngle = 0; PendingStartAngle = -90;

        UnitOccupancySweepAngle = (TotalUnits > 0) ? ((double)OccupiedUnitsCount / TotalUnits) * 360.0 : 0.0;
        IncomeSweepAngle = (ExpectedIncome > 0) ? (double)(CollectedIncome / ExpectedIncome) * 360.0 : 0.0;

        // Calculate Monthly Bar Chart items (Income vs Expenses) for SelectedInterval
        var chartItems = new List<MonthlyBarChartItem>();
        decimal totalIncome = 0;
        decimal totalExpenses = 0;
        var expensesInPeriod = new List<ExpenseInvoice>();

        int monthsToFetch = SelectedInterval.Value;
        if (monthsToFetch == -1)
        {
            var earliestPayment = allPayments.Any() ? allPayments.Min(p => new DateTime(p.Year, p.Month, 1)) : now;
            var invoiceDates = _db.ExpenseInvoices
                .Where(exp => exp.PropertyId == propertyId)
                .Select(exp => new { exp.Year, exp.Month })
                .ToList();
            
            var earliestInvoice = invoiceDates.Any()
                ? invoiceDates.Min(exp => new DateTime(exp.Year, exp.Month, 1))
                : now;

            var earliestDate = earliestPayment < earliestInvoice ? earliestPayment : earliestInvoice;
            int diffMonths = ((now.Year - earliestDate.Year) * 12) + now.Month - earliestDate.Month + 1;
            monthsToFetch = Math.Max(1, diffMonths);
        }
        else if (monthsToFetch == -2)
        {
            monthsToFetch = now.Month; // Enero hasta el mes actual
        }

        for (int i = monthsToFetch - 1; i >= 0; i--)
        {
            var targetMonthDate = now.AddMonths(-i);
            var yearVal = targetMonthDate.Year;
            var monthVal = targetMonthDate.Month;

            var monthPayments = allPayments
                .Where(p => p.Year == yearVal && p.Month == monthVal)
                .ToList();
            
            var monthInvoices = _db.ExpenseInvoices
                .Where(exp => exp.PropertyId == propertyId && exp.Year == yearVal && exp.Month == monthVal)
                .ToList();

            var income = monthPayments.Sum(p => p.PaidAmount);
            var expenses = monthInvoices.Sum(exp => exp.Amount);

            totalIncome += income;
            totalExpenses += expenses;
            expensesInPeriod.AddRange(monthInvoices);

            chartItems.Add(new MonthlyBarChartItem
            {
                MonthName = targetMonthDate.ToString("MMM yy"),
                Income = income,
                Expenses = expenses
            });
        }

        TotalPeriodIncome = totalIncome;
        TotalPeriodExpenses = totalExpenses;
        PeriodProfit = totalIncome - totalExpenses;

        // --- 4. Gastos por Categoría (Donut) ---
        ExpenseCategoryChartItems.Clear();
        var categoryGroups = expensesInPeriod
            .GroupBy(e => e.CategoryId)
            .Select(g => new { 
                CategoryId = g.Key, 
                Total = g.Sum(e => e.Amount) 
            })
            .Where(g => g.Total > 0)
            .OrderByDescending(g => g.Total)
            .ToList();

        if (categoryGroups.Any())
        {
            var categoriesDb = _db.ExpenseCategories.ToDictionary(c => c.Id, c => c.Name);
            double donutAngle = -90; // Start at top
            var totalExpensesAmount = (double)categoryGroups.Sum(g => g.Total);
            int colorIdx = 0;
            string[] palette = { "#3F51B5", "#E91E63", "#009688", "#FF9800", "#9C27B0", "#4CAF50", "#FF5722", "#00BCD4" };

            foreach (var group in categoryGroups)
            {
                var name = categoriesDb.ContainsKey(group.CategoryId) ? categoriesDb[group.CategoryId] : "Desconocido";
                double sweep = ((double)group.Total / totalExpensesAmount) * 360.0;
                double pct = ((double)group.Total / totalExpensesAmount) * 100.0;
                
                ExpenseCategoryChartItems.Add(new CategoryDonutItem
                {
                    CategoryName = name,
                    Amount = group.Total,
                    Percentage = pct,
                    StartAngle = donutAngle,
                    SweepAngle = sweep,
                    Color = palette[colorIdx % palette.Length]
                });
                
                donutAngle += sweep;
                colorIdx++;
            }
        }
        
        OnPropertyChanged(nameof(HasExpenseCategoryChartItems));

        var maxVal = chartItems.Any() 
            ? chartItems.Max(x => Math.Max(x.Income, x.Expenses)) 
            : 0;

        if (maxVal == 0) maxVal = 100; // prevent division by zero

        foreach (var item in chartItems)
        {
            item.IncomeHeight = (double)(item.Income / maxVal) * 140.0; // max height 140px
            item.ExpenseHeight = (double)(item.Expenses / maxVal) * 140.0;
        }

        MonthlyBarChartItems.Clear();
        foreach (var item in chartItems)
        {
            MonthlyBarChartItems.Add(item);
        }

        OnPropertyChanged(nameof(UnitOccupancyPercentageString));
        OnPropertyChanged(nameof(RoomsOccupancyText));
        OnPropertyChanged(nameof(GarageSpotsOccupancyText));
        OnPropertyChanged(nameof(TotalUnits));
        OnPropertyChanged(nameof(OccupiedUnitsCount));
        OnPropertyChanged(nameof(AvailableUnitsCount));
        OnPropertyChanged(nameof(IncomeCollectedPercentageString));

        OnPropertyChanged(nameof(HasNoPendingPayments));
        OnPropertyChanged(nameof(HasNoAvailableRooms));
        OnPropertyChanged(nameof(HasNoMissingContracts));
        OnPropertyChanged(nameof(HasNoUpcomingContractEndings));

        Console.WriteLine($"[DASH] Refresh complete. PendingPayments={PendingPayments.Count}, TimeSinceLastNotif={(DateTime.Now - _lastNotificationTime).TotalHours:F1}h");

        if (Avalonia.Application.Current != null && PendingPayments.Count > 0 && (DateTime.Now - _lastNotificationTime).TotalHours > 12)
        {
            _lastNotificationTime = DateTime.Now;
            var paymentsToNotify = PendingPayments.ToList();
            Console.WriteLine($"[DASH] Scheduling {paymentsToNotify.Count} notification(s) in 2s...");
            // Delay so macOS NSRunLoop is fully started before delivering notifications
            _ = Task.Delay(2000).ContinueWith(_ =>
            {
                Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var payment in paymentsToNotify)
                    {
                        Console.WriteLine($"[DASH] Firing notification for {payment.TenantName}");
                        
                        string titleStr = "Pending Rent";
                        string bodyFormatStr = "{0} has a pending payment for {1}.";
                        
                        if (Avalonia.Application.Current != null)
                        {
                            if (Avalonia.Application.Current.TryGetResource("NotificationPendingTitle", Avalonia.Styling.ThemeVariant.Default, out var titleRes) && titleRes is string t) 
                                titleStr = t;
                            if (Avalonia.Application.Current.TryGetResource("NotificationPendingBody", Avalonia.Styling.ThemeVariant.Default, out var bodyRes) && bodyRes is string b) 
                                bodyFormatStr = b;
                        }

                        TenantManager.App.Services.NativeNotificationService.ShowNotification(
                            titleStr,
                            string.Format(bodyFormatStr, payment.TenantName, payment.MonthLabel));
                    }
                });
            });
        }
        else
        {
            Console.WriteLine("[DASH] Skipping notifications (no pending or cooldown active).");
        }
    }

    private static DateTime _lastNotificationTime = DateTime.MinValue;
}

public class CategoryDonutItem
{
    public string CategoryName { get; set; } = string.Empty;
    public decimal Amount { get; set; }
    public string AmountString => $"{Amount:C0}";
    public double Percentage { get; set; }
    public string PercentageString => $"{Percentage:0.1}%";
    public double StartAngle { get; set; }
    public double SweepAngle { get; set; }
    public string Color { get; set; } = string.Empty;
}
