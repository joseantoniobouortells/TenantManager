using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using TenantManager.Core.Services.Export;

namespace TenantManager.App.Views;

internal static class CsvFileSaver
{
    /// <summary>
    /// Asks for a location and writes the file. Returns false if the user cancels; write errors are thrown.
    /// </summary>
    public static async Task<bool> SaveAsync(Control view, CsvExportFile export)
    {
        var topLevel = TopLevel.GetTopLevel(view);
        if (topLevel == null) return false;

        using var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Text(view, "ExportCsvDialogTitle"),
            SuggestedFileName = export.SuggestedFileName,
            DefaultExtension = "csv",
            FileTypeChoices = new[]
            {
                new FilePickerFileType(Text(view, "CsvFileTypeName")) { Patterns = new[] { "*.csv" } }
            }
        });
        if (file == null) return false;

        await using var stream = await file.OpenWriteAsync();
        await export.WriteToAsync(stream);
        return true;
    }

    private static string Text(Control view, string key) =>
        view.TryFindResource(key, out var resource) && resource is string text ? text : "CSV";
}
