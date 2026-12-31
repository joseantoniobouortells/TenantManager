namespace TenantManager.Core.Services.Export;

/// <summary>Content of a CSV export and the file name to suggest.</summary>
public sealed record CsvExportFile(string SuggestedFileName, byte[] Content)
{
    /// <summary>
    /// Writes the content, removing first whatever a seekable stream already had, so that overwriting
    /// a longer file leaves no remains.
    /// </summary>
    public async Task WriteToAsync(Stream stream)
    {
        if (stream.CanSeek)
            stream.SetLength(0);

        await stream.WriteAsync(Content);
        await stream.FlushAsync();
    }
}
