using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TenantManager.Tests;

/// <summary>Reads the window, its code and the texts as files; no interface is started.</summary>
public class ExpenseConfirmationWindowTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string AppDir([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "TenantManager.App"));

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(AppDir(), Path.Combine(parts)));

    private static XDocument Window() => XDocument.Parse(Read("Views", "ExpenseConfirmationWindow.axaml"));

    private static XElement Named(string name) =>
        Window().Descendants().Single(e => (string?)e.Attribute(Xaml + "Name") == name);

    private static string CodeWithoutComments(string text) => Regex.Replace(text, @"//.*", string.Empty);

    [Fact]
    public void The_accept_button_cannot_be_reached_with_the_keyboard()
    {
        var accept = Named("AcceptButton");

        Assert.Equal("{Binding AcceptCommand}", (string?)accept.Attribute("Command"));
        Assert.Equal("False", (string?)accept.Attribute("Focusable"));
        Assert.NotEqual("True", (string?)accept.Attribute("IsDefault"));
        Assert.Null(accept.Attribute("IsCancel"));
        Assert.Null(accept.Attribute("HotKey"));
        Assert.Null(accept.Attribute("Click"));
    }

    [Fact]
    public void No_default_button_key_binding_or_second_control_accepts()
    {
        var elements = Window().Descendants().ToList();
        var attributes = elements.SelectMany(e => e.Attributes()).ToList();

        Assert.DoesNotContain(attributes, a => a.Name.LocalName == "IsDefault" && a.Value != "False");
        Assert.DoesNotContain(elements, e => e.Name.LocalName.Contains("KeyBinding"));
        Assert.DoesNotContain(attributes, a => a.Name.LocalName is "HotKey" or "KeyDown" or "KeyUp");
        Assert.Single(attributes, a => a.Value.Contains("Accept") && a.Value.StartsWith("{Binding"));
        Assert.Equal("True", (string?)Named("CancelButton").Attribute("IsCancel"));
        Assert.Equal("{Binding CloseCommand}", (string?)Named("CancelButton").Attribute("Command"));
    }

    [Fact]
    public void Cancel_receives_the_initial_focus_and_the_code_behind_never_accepts()
    {
        var code = CodeWithoutComments(Read("Views", "ExpenseConfirmationWindow.axaml.cs"));

        Assert.Matches(@"OnOpened\([^)]*\)\s*\{[^}]*CancelButton\.Focus\(\)", code);
        Assert.Single(Regex.Matches(code, @"\.Focus\("));
        Assert.DoesNotContain("Accept", code);
    }

    [Fact]
    public void Only_the_ViewModel_command_accepts_in_the_application()
    {
        var sources = Directory.EnumerateFiles(AppDir(), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .ToDictionary(p => Path.GetFileName(p), p => CodeWithoutComments(File.ReadAllText(p)));

        var callers = sources
            .Where(s => Regex.IsMatch(s.Value, @"\.Accept\(|AcceptAsync\(|AcceptCommand"))
            .Select(s => s.Key);

        string[] viewModels = { "ExpenseConfirmationViewModel.cs", "PaymentConfirmationViewModel.cs" };
        Assert.Equal(viewModels, callers.Order(StringComparer.Ordinal));
        foreach (var name in viewModels)
        {
            var viewModel = sources[name];
            Assert.Single(Regex.Matches(viewModel, @"_coordinator\.Accept\("));
            // Its declaration and the command.
            Assert.Equal(2, Regex.Matches(viewModel, @"AcceptAsync\(").Count);
        }
    }

    // ---- Texts ----

    private static Dictionary<string, string> Texts(string language) =>
        XDocument.Parse(Read("Assets", "i18n", language + ".axaml")).Root!.Elements()
            .Where(e => e.Attribute(Xaml + "Key") != null)
            .ToDictionary(e => e.Attribute(Xaml + "Key")!.Value, e => e.Value);

    private static SortedSet<string> UsedKeys()
    {
        var keys = new SortedSet<string>(StringComparer.Ordinal);
        var viewModel = Read("ViewModels", "ExpenseConfirmationViewModel.cs");
        foreach (Match m in Regex.Matches(viewModel, "\"((?:ExpenseConfirm\\w+|CloseButton|CancelButton))\""))
            keys.Add(m.Groups[1].Value);

        var window = Read("Views", "ExpenseConfirmationWindow.axaml");
        foreach (Match m in Regex.Matches(window, @"\{DynamicResource (\w+)\}"))
        {
            if (!m.Groups[1].Value.EndsWith("Brush", StringComparison.Ordinal))
                keys.Add(m.Groups[1].Value);
        }

        foreach (Match m in Regex.Matches(Read("Views", "SettingsView.axaml"), @"\{DynamicResource (Mcp\w+)\}"))
        {
            if (!m.Groups[1].Value.EndsWith("Brush", StringComparison.Ordinal))
                keys.Add(m.Groups[1].Value);
        }
        return keys;
    }

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public void Every_used_text_exists_and_is_not_empty(string language)
    {
        var used = UsedKeys();
        var texts = Texts(language);

        Assert.Contains("ExpenseConfirmAccept", used);
        Assert.Contains("ExpenseConfirmUncertainDetail", used);
        Assert.Contains("McpExpenseWriteLabel", used);
        Assert.Contains("McpExpenseExpiryLabel", used);
        Assert.DoesNotContain(used, k => !texts.TryGetValue(k, out var value) || string.IsNullOrWhiteSpace(value));
    }

    [Fact]
    public void Both_languages_have_the_same_confirmation_keys_and_no_access_key_accepts()
    {
        static string[] Confirmation(string language) => Texts(language).Keys
            .Where(k => k.StartsWith("ExpenseConfirm") || k.StartsWith("McpExpense"))
            .Order().ToArray();

        Assert.Equal(Confirmation("es"), Confirmation("en"));
        Assert.DoesNotContain("_", Texts("es")["ExpenseConfirmAccept"]);
        Assert.DoesNotContain("_", Texts("en")["ExpenseConfirmAccept"]);
    }

    [Theory]
    [InlineData("es", "solo lectura", "gastos", "aceptar")]
    [InlineData("en", "read-only", "expenses", "accept")]
    public void Server_texts_no_longer_present_it_as_read_only(
        string language, string readOnly, string expenses, string accept)
    {
        var texts = Texts(language);

        Assert.DoesNotContain(readOnly, texts["McpSettingsLabel"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(readOnly, texts["McpSettingsDesc"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expenses, texts["McpSettingsDesc"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(accept, texts["McpSettingsDesc"], StringComparison.OrdinalIgnoreCase);
    }
}
