using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TenantManager.Tests;

/// <summary>P-053: reads the window, its code and the texts as files; no interface is started.</summary>
public class PaymentConfirmationWindowTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string AppDir([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "TenantManager.App"));

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(AppDir(), Path.Combine(parts)));

    private static XDocument Window() => XDocument.Parse(Read("Views", "PaymentConfirmationWindow.axaml"));

    private static XElement Named(string name) =>
        Window().Descendants().Single(e => (string?)e.Attribute(Xaml + "Name") == name);

    private static string Code(string text) => Regex.Replace(text, @"//.*", string.Empty);

    [Fact]
    public void Only_a_click_on_the_accept_button_accepts()
    {
        var accept = Named("AcceptButton");
        Assert.Equal("{Binding AcceptCommand}", (string?)accept.Attribute("Command"));
        Assert.Equal("False", (string?)accept.Attribute("Focusable"));
        Assert.NotEqual("True", (string?)accept.Attribute("IsDefault"));
        Assert.Null(accept.Attribute("IsCancel"));
        Assert.Null(accept.Attribute("HotKey"));
        Assert.Null(accept.Attribute("Click"));

        var elements = Window().Descendants().ToList();
        var attributes = elements.SelectMany(e => e.Attributes()).ToList();
        Assert.DoesNotContain(attributes, a => a.Name.LocalName == "IsDefault" && a.Value != "False");
        Assert.DoesNotContain(elements, e => e.Name.LocalName.Contains("KeyBinding"));
        Assert.DoesNotContain(attributes, a => a.Name.LocalName is "HotKey" or "KeyDown" or "KeyUp");
        Assert.Single(attributes, a => a.Value.Contains("Accept") && a.Value.StartsWith("{Binding"));
    }

    [Fact]
    public void Cancel_has_the_focus_and_closing_the_window_rejects()
    {
        var cancel = Named("CancelButton");
        Assert.Equal("True", (string?)cancel.Attribute("IsCancel"));
        Assert.Equal("{Binding CloseCommand}", (string?)cancel.Attribute("Command"));

        var code = Code(Read("Views", "PaymentConfirmationWindow.axaml.cs"));
        Assert.Matches(@"OnOpened\([^)]*\)\s*\{[^}]*CancelButton\.Focus\(\)", code);
        Assert.Single(Regex.Matches(code, @"\.Focus\("));
        Assert.Matches(@"OnClosed\([^)]*\)\s*\{[^}]*ViewModel\?\.Reject\(\)", code);
        Assert.DoesNotContain("Accept", code);
    }

    private static Dictionary<string, string> Texts(string language) =>
        XDocument.Parse(Read("Assets", "i18n", language + ".axaml")).Root!.Elements()
            .Where(e => e.Attribute(Xaml + "Key") != null)
            .ToDictionary(e => e.Attribute(Xaml + "Key")!.Value, e => e.Value);

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public void Every_used_text_exists_and_is_not_empty(string language)
    {
        var texts = Texts(language);
        var used = new SortedSet<string>(StringComparer.Ordinal)
        {
            "EditedPaymentChangedNotice", "McpPaymentWriteLabel", "McpPaymentWriteDesc"
        };
        var viewModel = Read("ViewModels", "PaymentConfirmationViewModel.cs");
        foreach (Match m in Regex.Matches(viewModel,
                     "\"((?:PaymentConfirm\\w+|Payment\\w+StatusText|CloseButton|CancelButton))\""))
            used.Add(m.Groups[1].Value);
        foreach (Match m in Regex.Matches(Read("Views", "PaymentConfirmationWindow.axaml"), @"\{DynamicResource (\w+)\}"))
        {
            if (!m.Groups[1].Value.EndsWith("Brush", StringComparison.Ordinal))
                used.Add(m.Groups[1].Value);
        }

        Assert.Contains("PaymentConfirmTitle", used);
        Assert.Contains("PaymentConfirmUncertainDetail", used);
        Assert.DoesNotContain(used, k => !texts.TryGetValue(k, out var value) || string.IsNullOrWhiteSpace(value));
        Assert.Contains("{Binding Settings.IsMcpPaymentWriteEnabled", Read("Views", "SettingsView.axaml"));
        Assert.Contains("PaymentList.IsEditedPaymentChanged", Read("Views", "PaymentsView.axaml"));
    }

    [Fact]
    public void Both_languages_have_the_same_payment_keys()
    {
        static string[] Keys(string language) => Texts(language).Keys
            .Where(k => k.StartsWith("PaymentConfirm") || k.StartsWith("McpPayment"))
            .Order().ToArray();

        Assert.Equal(Keys("es"), Keys("en"));
    }

    // The application cannot be started here, so its wiring is checked in the code.
    [Fact]
    public void The_application_shares_the_slot_and_closes_and_discards_the_payments_on_exit()
    {
        var app = Code(Read("App.axaml.cs"));

        Assert.Equal(2, Regex.Matches(app, @"confirmationSlot:\s*_confirmationSlot\b").Count);
        Assert.Single(Regex.Matches(app, @"ConfirmationSlot _confirmationSlot = new\(\)"));
        Assert.Contains("PaymentOptions.IsWriteEnabled = settings.IsMcpPaymentWriteEnabled", app);
        Assert.Contains("PaymentOptions.Close();", app);
        Assert.Contains("_paymentCoordinator?.DiscardAll()", app);

        // Outside the application only the part that cannot accept is handed out.
        Assert.Matches(@"public static IPaymentProposalCoordinator\? PaymentProposals => _paymentCoordinator\?\.Proposals;", app);
        Assert.Single(Regex.Matches(app, @"IPaymentProposalCoordinator"));
        Assert.DoesNotMatch(@"public[^;{]*\bPaymentRegistrationCoordinator\b", app);
        Assert.DoesNotMatch(@"_paymentCoordinator\??\.Accept", app);
        var start = Assert.Single(Regex.Matches(app, @"McpServer\.StartAsync\([^;]*;")).Value;
        Assert.Contains("PaymentProposals", start);
        Assert.DoesNotContain("_paymentCoordinator", start);
    }
}
