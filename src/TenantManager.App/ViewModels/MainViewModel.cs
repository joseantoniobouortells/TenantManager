using System.Collections.ObjectModel;
using System.Linq;
using TenantManager.App.Data;
using TenantManager.App.Domain;

namespace TenantManager.App.ViewModels;

public class MainViewModel : ViewModelBase
{
    private readonly AppDbContext _db;
    private Property? _selectedProperty;

    public string AppVersion 
    {
        get
        {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return version != null ? $"v{version.Major}.{version.Minor}.{version.Build}" : "v1.0.0";
        }
    }

    private string _currentPageTitle = "Dashboard";
    public string CurrentPageTitle
    {
        get => _currentPageTitle;
        set => SetProperty(ref _currentPageTitle, value);
    }

    public MainViewModel()
    {
        _db = new AppDbContext();
        Properties = new ObservableCollection<Property>();

        RoomList = new RoomListViewModel();
        GarageSpotList = new GarageSpotListViewModel();
        TenantList = new TenantListViewModel();
        ContractList = new ContractListViewModel();
        PaymentList = new MonthlyPaymentListViewModel();
        ExpenseList = new ExpenseInvoiceListViewModel();
        Dashboard = new DashboardViewModel();
        Settings = new SettingsViewModel();
        Settings.LanguageChanged += PaymentList.RefreshLanguage;
        PropertyList = new PropertyListViewModel(LoadProperties);
        Assistant = new AssistantViewModel(() => SelectedProperty?.Id ?? 0, () => SelectedProperty?.Name ?? "Vivienda");

        LoadProperties();
    }

    public ObservableCollection<Property> Properties { get; }

    public Property? SelectedProperty
    {
        get => _selectedProperty;
        set
        {
            if (SetProperty(ref _selectedProperty, value))
            {
                RefreshAll();
            }
        }
    }

    public RoomListViewModel RoomList { get; }
    public GarageSpotListViewModel GarageSpotList { get; }
    public TenantListViewModel TenantList { get; }
    public ContractListViewModel ContractList { get; }
    public MonthlyPaymentListViewModel PaymentList { get; }
    public ExpenseInvoiceListViewModel ExpenseList { get; }
    public DashboardViewModel Dashboard { get; }
    public SettingsViewModel Settings { get; }
    public PropertyListViewModel PropertyList { get; }
    public AssistantViewModel Assistant { get; }

    public void RefreshAll()
    {
        if (SelectedProperty == null) return;

        PropertyList.SetActiveProperty(SelectedProperty.Id);
        RoomList.LoadRooms(SelectedProperty.Id);
        GarageSpotList.LoadGarageSpots(SelectedProperty.Id);
        TenantList.LoadTenants(SelectedProperty.Id);
        ContractList.LoadContracts(SelectedProperty.Id);
        PaymentList.LoadPayments(SelectedProperty.Id);
        ExpenseList.LoadInvoices(SelectedProperty.Id);
        Dashboard.Refresh(SelectedProperty.Id);
        Assistant.RefreshSettings();
    }

    /// <summary>Shows expenses saved by another AppDbContext, without losing an expense that is being edited.</summary>
    public void RefreshExpenses(int propertyId)
    {
        // Another property loads its data when it is selected.
        if (SelectedProperty?.Id != propertyId) return;

        ExpenseList.AddNewInvoices(propertyId);
        Dashboard.Refresh(propertyId);
    }

    /// <summary>Shows payments saved by another AppDbContext, without losing a payment that is being edited.</summary>
    public void RefreshPayments(int propertyId)
    {
        // Another property loads its data when it is selected.
        if (SelectedProperty?.Id != propertyId) return;

        PaymentList.RefreshPayments(propertyId);
        Dashboard.Refresh(propertyId);
    }

    private void LoadProperties()
    {
        _db.ChangeTracker.Clear();
        
        if (!_db.Properties.Any())
        {
            _db.Properties.Add(new Property { Name = "Vivienda Principal" });
            _db.SaveChanges();
        }

        var oldSelectedId = SelectedProperty?.Id;

        Properties.Clear();
        foreach (var prop in _db.Properties.Where(p => p.IsActive).OrderBy(p => p.Name))
        {
            Properties.Add(prop);
        }

        if (oldSelectedId != null)
        {
            SelectedProperty = Properties.FirstOrDefault(p => p.Id == oldSelectedId) ?? Properties.FirstOrDefault();
        }
        else if (Properties.Any())
        {
            SelectedProperty = Properties.First();
        }
    }
}
