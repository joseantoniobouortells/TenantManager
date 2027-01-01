using Avalonia;
using Avalonia.Controls;

namespace TenantManager.App.Views;

/// <summary>
/// Shows the i18n text of a key chosen by the ViewModel. Equivalent to a DynamicResource with a bound key,
/// so the text also follows a language change.
/// </summary>
public sealed class LocalizedText
{
    public static readonly AttachedProperty<string?> KeyProperty =
        AvaloniaProperty.RegisterAttached<LocalizedText, TextBlock, string?>("Key");

    static LocalizedText()
    {
        KeyProperty.Changed.AddClassHandler<TextBlock>((textBlock, e) =>
        {
            if (e.NewValue is string { Length: > 0 } key)
                textBlock.Bind(TextBlock.TextProperty, textBlock.GetResourceObservable(key));
            else
                textBlock.ClearValue(TextBlock.TextProperty);
        });
    }

    private LocalizedText()
    {
    }

    public static string? GetKey(TextBlock textBlock) => textBlock.GetValue(KeyProperty);

    public static void SetKey(TextBlock textBlock, string? value) => textBlock.SetValue(KeyProperty, value);
}
