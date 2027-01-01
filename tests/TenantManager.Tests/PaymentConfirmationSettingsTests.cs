using System;
using System.IO;
using System.Linq;
using System.Reflection;
using ModelContextProtocol.Server;
using TenantManager.App.Data;
using TenantManager.App.ViewModels;
using TenantManager.Core.Services.ExpenseRegistration;
using TenantManager.Core.Services.PaymentRegistration;
using TenantManager.Mcp;

namespace TenantManager.Tests;

/// <summary>P-053: permission for payments, isolated settings file, and no MCP tool for them.</summary>
[Collection("SettingsFile")]
public class PaymentConfirmationSettingsTests : IDisposable
{
    private readonly string? _previousPath;
    private readonly string _dir;
    private readonly string _settingsPath;

    public PaymentConfirmationSettingsTests()
    {
        _previousPath = SettingsPersistence.SettingsFilePath;
        _dir = Path.Combine(Path.GetTempPath(), "tm-payment-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _settingsPath = Path.Combine(_dir, "settings.json");
        SettingsPersistence.SettingsFilePath = _settingsPath;
    }

    public void Dispose()
    {
        SettingsPersistence.SettingsFilePath = _previousPath;
        Directory.Delete(_dir, recursive: true);
    }

    private static (bool Expenses, bool Payments) Stored()
    {
        var s = SettingsPersistence.LoadSettings();
        return (s.IsMcpExpenseWriteEnabled, s.IsMcpPaymentWriteEnabled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"Theme\":\"Dark\",\"IsMcpEnabled\":false,\"IsMcpExpenseWriteEnabled\":true,\"McpExpenseExpiryMinutes\":7}")]
    public void Payments_are_disabled_by_default_and_with_an_old_settings_file(string? content)
    {
        if (content != null)
            File.WriteAllText(_settingsPath, content);
        var payments = new PaymentRegistrationOptions();

        var viewModel = new SettingsViewModel(new ExpenseRegistrationOptions(), payments);

        Assert.False(viewModel.IsMcpPaymentWriteEnabled);
        Assert.False(payments.IsWriteEnabled);
        Assert.False(SettingsPersistence.LoadSettings().IsMcpPaymentWriteEnabled);
        Assert.Equal(content != null, SettingsPersistence.LoadSettings().IsMcpExpenseWriteEnabled);
        Assert.Equal(content != null ? 7m : 15m, viewModel.McpExpenseExpiryMinutes);
    }

    [Fact]
    public void The_permission_is_saved_kept_and_independent_of_the_expense_one()
    {
        var expenses = new ExpenseRegistrationOptions();
        var payments = new PaymentRegistrationOptions();
        var viewModel = new SettingsViewModel(expenses, payments);

        viewModel.IsMcpPaymentWriteEnabled = true;
        Assert.Equal((false, true), (expenses.IsWriteEnabled, payments.IsWriteEnabled));
        Assert.Equal((false, true), Stored());
        var reloaded = new SettingsViewModel(new ExpenseRegistrationOptions(), new PaymentRegistrationOptions());
        Assert.False(reloaded.IsMcpExpenseWriteEnabled);
        Assert.True(reloaded.IsMcpPaymentWriteEnabled);

        viewModel.IsMcpExpenseWriteEnabled = true;
        viewModel.IsDark = true;
        viewModel.McpPort = 6003;
        Assert.Equal((true, true), Stored());

        viewModel.IsMcpPaymentWriteEnabled = false;
        Assert.Equal((true, false), (expenses.IsWriteEnabled, payments.IsWriteEnabled));
        Assert.Equal((true, false), Stored());

        viewModel.IsMcpPaymentWriteEnabled = true;
        viewModel.IsMcpExpenseWriteEnabled = false;
        Assert.Equal((false, true), (expenses.IsWriteEnabled, payments.IsWriteEnabled));
        Assert.Equal((false, true), Stored());
    }

    [Fact]
    public void The_expiry_applies_to_both()
    {
        var expenses = new ExpenseRegistrationOptions();
        var payments = new PaymentRegistrationOptions();
        var viewModel = new SettingsViewModel(expenses, payments);

        viewModel.McpExpenseExpiryMinutes = 42;
        Assert.Equal((42, 42), (expenses.ExpiryMinutes, payments.ExpiryMinutes));

        // Out of range: whatever is kept stays between 1 and 60 and is the same for both.
        foreach (var typed in new[] { 0, 99 })
        {
            viewModel.McpExpenseExpiryMinutes = typed;
            var value = (int)viewModel.McpExpenseExpiryMinutes;
            Assert.InRange(value, 1, 60);
            Assert.Equal((value, value), (expenses.ExpiryMinutes, payments.ExpiryMinutes));
            Assert.Equal(value, SettingsPersistence.LoadSettings().McpExpenseExpiryMinutes);
        }
    }

    // ---- No MCP tool for payments ----

    [Fact]
    public void The_MCP_assembly_announces_the_same_tools_and_knows_nothing_of_payment_registration()
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                 BindingFlags.Static | BindingFlags.DeclaredOnly;
        var types = typeof(TenantManagerMcpTools).Assembly.GetTypes();

        var tools = types.SelectMany(t => t.GetMethods(All))
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .Where(n => n != null).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(new[]
        {
            "explain_charge", "get_expense_registration_status", "list_bank_column_mappings",
            "list_expense_categories", "list_expenses", "list_properties", "list_tenants",
            "preview_bank_statement_import", "propose_single_expense", "propose_statement_expenses",
            "request_expense_registration", "save_bank_column_mapping"
        }, tools);

        var used = types.SelectMany(t =>
            t.GetFields(All).Select(f => f.FieldType)
                .Concat(t.GetProperties(All).Select(p => p.PropertyType))
                .Concat(t.GetMethods(All).SelectMany(m => m.GetParameters().Select(p => p.ParameterType)
                    .Append(m.ReturnType)
                    .Concat(m.GetMethodBody()?.LocalVariables.Select(v => v.LocalType) ?? Enumerable.Empty<Type>())))
                .Concat(t.GetConstructors(All).SelectMany(c => c.GetParameters().Select(p => p.ParameterType))));
        Assert.DoesNotContain(used, t => t.ToString().Contains("PaymentRegistration"));
    }
}
