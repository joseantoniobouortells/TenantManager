using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using TenantManager.App.Data;
using TenantManager.Core.Services.AI;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.PaymentRegistration;

namespace TenantManager.App.ViewModels;

public class LanguageOption
{
    public string Code { get; }
    public string Name { get; }

    public LanguageOption(string code, string name)
    {
        Code = code;
        Name = name;
    }
}

public class SettingsViewModel : ViewModelBase
{
    private bool _isLight;
    private bool _isDark;
    private bool _isSystem;
    private LanguageOption _selectedLanguage;

    public List<LanguageOption> SupportedLanguages { get; } = new()
    {
        new LanguageOption("en", "English"),
        new LanguageOption("es", "Español")
    };

    private bool _isAiEnabled;
    private string _aiEndpoint = "";
    private string _aiModelName = "";
    private string? _selectedAiModel;
    private bool _isLoadingModels;
    private string _modelsStatusMessage = "";
    private bool _isMcpEnabled = true;
    private int _mcpPort = 5189;
    private readonly ExpenseRegistrationOptions _expenseOptions;
    private readonly PaymentRegistrationOptions _paymentOptions;
    private bool _isMcpExpenseWriteEnabled;
    private bool _isMcpPaymentWriteEnabled;
    private int _mcpExpenseExpiryMinutes;

    public ObservableCollection<string> AvailableModels { get; } = new();

    public string? SelectedAiModel
    {
        get => _selectedAiModel;
        set
        {
            if (SetProperty(ref _selectedAiModel, value) && value != null)
            {
                _aiModelName = value;
                OnPropertyChanged(nameof(AiModelName));
                SaveCurrentSettings();
            }
        }
    }

    public bool IsLoadingModels
    {
        get => _isLoadingModels;
        set => SetProperty(ref _isLoadingModels, value);
    }

    public string ModelsStatusMessage
    {
        get => _modelsStatusMessage;
        set => SetProperty(ref _modelsStatusMessage, value);
    }

    public ICommand LoadModelsCommand { get; }
    public ICommand RestartMcpServerCommand { get; }
    public ICommand RotateMcpTokenCommand { get; }

    public bool IsMcpEnabled
    {
        get => _isMcpEnabled;
        set
        {
            if (SetProperty(ref _isMcpEnabled, value))
            {
                SaveCurrentSettings();
                _ = ApplyMcpServerSettingAsync();
            }
        }
    }

    public decimal McpPort
    {
        get => _mcpPort;
        set
        {
            int intVal = (int)value;
            if (intVal is >= 1024 and <= 65535 && SetProperty(ref _mcpPort, intVal))
            {
                SaveCurrentSettings();
            }
        }
    }

    /// <summary>Permission to register expenses through MCP. It applies at once, also to an open proposal.</summary>
    public bool IsMcpExpenseWriteEnabled
    {
        get => _isMcpExpenseWriteEnabled;
        set
        {
            if (SetProperty(ref _isMcpExpenseWriteEnabled, value))
            {
                _expenseOptions.IsWriteEnabled = value;
                SaveCurrentSettings();
            }
        }
    }

    /// <summary>Permission to register payments through MCP. It applies at once, also to an open proposal.</summary>
    public bool IsMcpPaymentWriteEnabled
    {
        get => _isMcpPaymentWriteEnabled;
        set
        {
            if (SetProperty(ref _isMcpPaymentWriteEnabled, value))
            {
                _paymentOptions.IsWriteEnabled = value;
                SaveCurrentSettings();
            }
        }
    }

    /// <summary>Minutes until a proposal of expenses or payments expires, from 1 to 60. It applies to new proposals.</summary>
    public decimal McpExpenseExpiryMinutes
    {
        get => _mcpExpenseExpiryMinutes;
        set
        {
            var rounded = Math.Round(value, MidpointRounding.AwayFromZero);
            if (rounded is >= ExpenseRegistrationCoordinator.MinExpiryMinutes and <= ExpenseRegistrationCoordinator.MaxExpiryMinutes &&
                SetProperty(ref _mcpExpenseExpiryMinutes, (int)rounded))
            {
                _expenseOptions.ExpiryMinutes = _mcpExpenseExpiryMinutes;
                _paymentOptions.ExpiryMinutes = _mcpExpenseExpiryMinutes;
                SaveCurrentSettings();
            }
        }
    }

    public string McpStatusText => App.McpServer.StatusMessage;
    public string McpEndpointUrl => App.McpServer.EndpointUrl;
    public string McpAccessToken => App.McpServer.AccessToken;
    public bool IsMcpRunning => App.McpServer.Status == TenantManager.Mcp.McpServerStatus.Running;

    /// <param name="expenseOptions">Receives the changes of permission and expiry; by default, those of the application.</param>
    /// <param name="paymentOptions">The same for payments.</param>
    public SettingsViewModel(
        ExpenseRegistrationOptions? expenseOptions = null, PaymentRegistrationOptions? paymentOptions = null)
    {
        _expenseOptions = expenseOptions ?? App.ExpenseOptions;
        _paymentOptions = paymentOptions ?? App.PaymentOptions;
        var settings = SettingsPersistence.LoadSettings();

        // 1. Initialize Theme
        if (settings.Theme == "Light")
        {
            _isLight = true;
            ApplyTheme(ThemeVariant.Light);
        }
        else if (settings.Theme == "Dark")
        {
            _isDark = true;
            ApplyTheme(ThemeVariant.Dark);
        }
        else
        {
            _isSystem = true;
            ApplyTheme(ThemeVariant.Default);
        }

        // 2. Initialize Language
        var lang = SupportedLanguages.Find(l => l.Code == settings.Language) ?? SupportedLanguages[0];
        _selectedLanguage = lang;
        ApplyLanguage(lang.Code);
        
        // 3. Initialize AI Settings
        _isAiEnabled = settings.IsAiEnabled;
        _aiEndpoint = settings.AiEndpoint;
        _aiModelName = settings.AiModelName;
        _selectedAiModel = settings.AiModelName;

        // 4. Initialize Local MCP Settings
        _isMcpEnabled = settings.IsMcpEnabled;
        _mcpPort = settings.McpPort is >= 1024 and <= 65535 ? settings.McpPort : TenantManager.Mcp.LocalMcpHttpServer.DefaultPort;
        _isMcpExpenseWriteEnabled = settings.IsMcpExpenseWriteEnabled;
        _isMcpPaymentWriteEnabled = settings.IsMcpPaymentWriteEnabled;
        _mcpExpenseExpiryMinutes = ExpenseRegistrationOptions.ClampExpiry(settings.McpExpenseExpiryMinutes);

        LoadModelsCommand = new RelayCommand(
            _ => { _ = LoadModelsAsync(); },
            _ => !IsLoadingModels && IsAiEnabled && !string.IsNullOrWhiteSpace(AiEndpoint)
        );

        RestartMcpServerCommand = new RelayCommand(_ => { _ = ApplyMcpServerSettingAsync(); });
        RotateMcpTokenCommand = new RelayCommand(_ => { _ = RotateMcpTokenAsync(); });

        App.McpServer.StateChanged += OnMcpServerStateChanged;
    }

    private void OnMcpServerStateChanged()
    {
        void Notify()
        {
            OnPropertyChanged(nameof(McpStatusText));
            OnPropertyChanged(nameof(McpEndpointUrl));
            OnPropertyChanged(nameof(McpAccessToken));
            OnPropertyChanged(nameof(IsMcpRunning));
        }

        if (Application.Current != null)
        {
            try
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(Notify);
            }
            catch
            {
                // Ignore UI dispatch errors if the application is shutting down
            }
        }
        else
        {
            Notify();
        }
    }

    private async Task ApplyMcpServerSettingAsync()
    {
        if (IsMcpEnabled)
        {
            var token = TenantManager.Mcp.McpTokenStore.GetOrCreateToken();
            await App.McpServer.StartAsync(DatabasePath.FullPath, _mcpPort, token, App.ExpenseProposals, App.PaymentProposals);
        }
        else
        {
            await App.McpServer.StopAsync();
        }
    }

    private async Task RotateMcpTokenAsync()
    {
        var newToken = TenantManager.Mcp.McpTokenStore.RotateToken();
        if (IsMcpEnabled)
        {
            await App.McpServer.StartAsync(DatabasePath.FullPath, _mcpPort, newToken, App.ExpenseProposals, App.PaymentProposals);
        }
        else
        {
            OnMcpServerStateChanged();
        }
    }

    public string DbPath => DatabasePath.FullPath;

    public string AppVersion
    {
        get
        {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            return version != null ? $"v{version.Major}.{version.Minor}.{version.Build}" : "v1.0.2";
        }
    }

    public bool IsLight
    {
        get => _isLight;
        set
        {
            if (SetProperty(ref _isLight, value) && value)
            {
                ApplyTheme(ThemeVariant.Light);
                SaveCurrentSettings();
            }
        }
    }

    public bool IsDark
    {
        get => _isDark;
        set
        {
            if (SetProperty(ref _isDark, value) && value)
            {
                ApplyTheme(ThemeVariant.Dark);
                SaveCurrentSettings();
            }
        }
    }

    public bool IsSystem
    {
        get => _isSystem;
        set
        {
            if (SetProperty(ref _isSystem, value) && value)
            {
                ApplyTheme(ThemeVariant.Default);
                SaveCurrentSettings();
            }
        }
    }

    public LanguageOption SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (SetProperty(ref _selectedLanguage, value) && value != null)
            {
                ApplyLanguage(value.Code);
                SaveCurrentSettings();
                LanguageChanged?.Invoke();
            }
        }
    }

    /// <summary>Raised when the texts of the new language are already available.</summary>
    public event Action? LanguageChanged;

    public bool IsAiEnabled
    {
        get => _isAiEnabled;
        set
        {
            if (SetProperty(ref _isAiEnabled, value))
                SaveCurrentSettings();
        }
    }

    public string AiEndpoint
    {
        get => _aiEndpoint;
        set
        {
            if (SetProperty(ref _aiEndpoint, value))
            {
                SaveCurrentSettings();
                (LoadModelsCommand as RelayCommand)?.RaiseCanExecuteChanged();
            }
        }
    }

    public string AiModelName
    {
        get => _aiModelName;
        set
        {
            if (SetProperty(ref _aiModelName, value))
            {
                _selectedAiModel = value;
                OnPropertyChanged(nameof(SelectedAiModel));
                SaveCurrentSettings();
            }
        }
    }

    private async Task LoadModelsAsync()
    {
        IsLoadingModels = true;
        ModelsStatusMessage = "";
        (LoadModelsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        try
        {
            var client = new LocalAiClient();
            var models = await client.GetAvailableModelsAsync();
            AvailableModels.Clear();
            if (models.Count == 0)
            {
                ModelsStatusMessage = "No models found. Check endpoint.";
            }
            else
            {
                foreach (var m in models)
                    AvailableModels.Add(m);

                // Auto-select the currently saved model if it exists in the list,
                // otherwise select the first available one.
                if (!string.IsNullOrWhiteSpace(_aiModelName) && AvailableModels.Contains(_aiModelName))
                    SelectedAiModel = _aiModelName;
                else
                    SelectedAiModel = AvailableModels[0];

                ModelsStatusMessage = $"{models.Count} model(s) loaded.";
            }
        }
        catch
        {
            ModelsStatusMessage = "Error connecting to server.";
        }
        finally
        {
            IsLoadingModels = false;
            (LoadModelsCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    private void SaveCurrentSettings()
    {
        var themeStr = "Default";
        if (IsLight) themeStr = "Light";
        else if (IsDark) themeStr = "Dark";

        var settings = new AppSettings
        {
            Theme = themeStr,
            Language = SelectedLanguage?.Code ?? "en",
            IsAiEnabled = this.IsAiEnabled,
            AiEndpoint = this.AiEndpoint,
            AiModelName = this.AiModelName,
            IsMcpEnabled = this.IsMcpEnabled,
            McpPort = this._mcpPort,
            IsMcpExpenseWriteEnabled = this.IsMcpExpenseWriteEnabled,
            IsMcpPaymentWriteEnabled = this.IsMcpPaymentWriteEnabled,
            McpExpenseExpiryMinutes = this._mcpExpenseExpiryMinutes
        };
        SettingsPersistence.SaveSettings(settings);
    }

    private void ApplyTheme(ThemeVariant theme)
    {
        if (Application.Current != null)
        {
            Application.Current.RequestedThemeVariant = theme;
        }
    }

    private void ApplyLanguage(string langCode)
    {
        if (Application.Current == null)
        {
            return;
        }

        var dicts = Application.Current.Resources.MergedDictionaries;

        bool replaced = false;

        // App.axaml wraps resources in an inner ResourceDictionary
        foreach (var dict in dicts)
        {
            if (dict is ResourceDictionary rd)
            {
                for (int i = 0; i < rd.MergedDictionaries.Count; i++)
                {
                    if (rd.MergedDictionaries[i] is Avalonia.Markup.Xaml.Styling.ResourceInclude ri)
                    {
                        var sourceStr = ri.Source?.OriginalString ?? "null";
                        if (sourceStr.Contains("i18n") || sourceStr.EndsWith("en.axaml") || sourceStr.EndsWith("es.axaml"))
                        {
                            rd.MergedDictionaries[i] = new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://TenantManager.App/App.axaml"))
                            {
                                Source = new Uri($"avares://TenantManager.App/Assets/i18n/{langCode}.axaml")
                            };
                            replaced = true;
                            break;
                        }
                    }
                }
            }
            if (replaced) break;
        }

        if (!replaced)
        {
            for (int i = 0; i < dicts.Count; i++)
            {
                var dict = dicts[i];

                if (dict is Avalonia.Markup.Xaml.Styling.ResourceInclude ri)
                {
                    var sourceStr = ri.Source?.OriginalString ?? "null";

                    if (sourceStr.Contains("i18n") || sourceStr.EndsWith("en.axaml") || sourceStr.EndsWith("es.axaml"))
                    {
                        var newRi = new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://TenantManager.App/App.axaml"))
                        {
                            Source = new Uri($"avares://TenantManager.App/Assets/i18n/{langCode}.axaml")
                        };
                        dicts[i] = newRi;
                        replaced = true;
                        break;
                    }
                }
            }
        }

        if (!replaced)
        {
            var newRi = new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://TenantManager.App/App.axaml"))
            {
                Source = new Uri($"avares://TenantManager.App/Assets/i18n/{langCode}.axaml")
            };
            dicts.Add(newRi);
        }
    }
}
