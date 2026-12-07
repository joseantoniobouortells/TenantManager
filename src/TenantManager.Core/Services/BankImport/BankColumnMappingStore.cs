using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TenantManager.Core.Services.BankImport;

/// <summary>
/// Manages user-confirmed bank column mapping profiles in a dedicated local JSON configuration file
/// strictly separate from the SQLite database.
/// - Read operations (LoadAll, FindByHeaderSignature) are strictly read-only and never create or modify files.
/// - SaveMapping is an explicit, separate action and rejects sensitive bank identifiers (e.g., IBANs)
///   so only structural column headers and index mappings are stored.
/// </summary>
public static class BankColumnMappingStore
{
    public const string MappingsFileEnvVar = "TENANTMANAGER_BANK_MAPPINGS_FILE";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly Regex IbanLikePattern = new(
        @"\b[A-Z]{2}\d{2}[A-Z0-9]{10,30}\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LongDigitAccountPattern = new(
        @"\b\d{12,24}\b",
        RegexOptions.Compiled);

    private static readonly Regex EmailLikePattern = new(
        @"[^\s@]+@[^\s@]+\.[^\s@]+",
        RegexOptions.Compiled);

    public static string GetDefaultFilePath()
    {
        var envOverride = Environment.GetEnvironmentVariable(MappingsFileEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride.Trim());

        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TenantManager");
        return Path.Combine(baseDir, "bank-import-mappings.json");
    }

    public static IReadOnlyList<SavedBankColumnMapping> LoadAll(string? explicitFilePath = null)
    {
        var path = string.IsNullOrWhiteSpace(explicitFilePath)
            ? GetDefaultFilePath()
            : Path.GetFullPath(explicitFilePath.Trim());

        if (!File.Exists(path))
            return Array.Empty<SavedBankColumnMapping>();

        try
        {
            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return Array.Empty<SavedBankColumnMapping>();

            return JsonSerializer.Deserialize<List<SavedBankColumnMapping>>(json, JsonOptions)
                ?? new List<SavedBankColumnMapping>();
        }
        catch
        {
            return Array.Empty<SavedBankColumnMapping>();
        }
    }

    public static IReadOnlyList<SavedBankColumnMapping> FindByHeaderSignature(
        string headerSignature,
        string? explicitFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(headerSignature))
            return Array.Empty<SavedBankColumnMapping>();

        return LoadAll(explicitFilePath)
            .Where(m => string.Equals(m.HeaderSignature, headerSignature, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    /// <summary>
    /// Explicitly persists a confirmed column mapping profile to local configuration (outside SQLite).
    /// </summary>
    public static SavedBankColumnMapping SaveMapping(
        string profileName,
        IReadOnlyList<string> normalizedHeaders,
        BankColumnMapping mapping,
        string? explicitFilePath = null)
    {
        if (string.IsNullOrWhiteSpace(profileName))
            throw new ArgumentException("Profile name is required.", nameof(profileName));
        if (normalizedHeaders == null || normalizedHeaders.Count == 0)
            throw new ArgumentException("Normalized headers are required.", nameof(normalizedHeaders));
        if (normalizedHeaders.Count > BankSpreadsheetReader.MaxColumnsPerRow)
            throw new ArgumentException($"Too many headers (max {BankSpreadsheetReader.MaxColumnsPerRow}).", nameof(normalizedHeaders));
        if (mapping == null)
            throw new ArgumentNullException(nameof(mapping));

        var trimmedName = profileName.Trim();
        if (trimmedName.Length > 100)
            throw new ArgumentException("Profile name must be at most 100 characters.", nameof(profileName));

        AssertNoSensitiveBankIdentifier(trimmedName, "profileName");
        var cleanedHeaders = new List<string>(normalizedHeaders.Count);
        foreach (var h in normalizedHeaders)
        {
            var cleaned = BankColumnMappingDetector.NormalizeHeader(h ?? string.Empty);
            if (cleaned.Length > 80)
                throw new ArgumentException("Header names must be at most 80 characters.", nameof(normalizedHeaders));
            AssertNoSensitiveBankIdentifier(h ?? string.Empty, "normalizedHeader");
            cleanedHeaders.Add(cleaned);
        }

        ValidateMappingIndices(mapping, cleanedHeaders.Count);

        var path = string.IsNullOrWhiteSpace(explicitFilePath)
            ? GetDefaultFilePath()
            : Path.GetFullPath(explicitFilePath.Trim());

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var signature = BankColumnMappingDetector.ComputeHeaderSignature(cleanedHeaders);
        var existing = LoadAll(path).ToList();

        var existingMatch = existing.FirstOrDefault(m =>
            string.Equals(m.ProfileName, trimmedName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(m.HeaderSignature, signature, StringComparison.OrdinalIgnoreCase));

        var entry = new SavedBankColumnMapping
        {
            ProfileId = existingMatch?.ProfileId ?? Guid.NewGuid().ToString("N")[..12],
            ProfileName = trimmedName,
            HeaderSignature = signature,
            NormalizedHeaders = cleanedHeaders,
            Mapping = CloneMapping(mapping),
            SavedAtUtc = DateTimeOffset.UtcNow
        };

        existing.RemoveAll(m => string.Equals(m.ProfileId, entry.ProfileId, StringComparison.OrdinalIgnoreCase));
        existing.Add(entry);

        var tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
        var serialized = JsonSerializer.Serialize(existing, JsonOptions);
        File.WriteAllText(tempPath, serialized);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        File.Move(tempPath, path, overwrite: true);

        return entry;
    }

    private static void ValidateMappingIndices(BankColumnMapping m, int columnCount)
    {
        void Check(int? idx, string name)
        {
            if (idx.HasValue && (idx.Value < 0 || idx.Value >= columnCount))
                throw new ArgumentException($"Column index '{name}' ({idx.Value}) is out of range [0, {columnCount - 1}].", nameof(m));
        }

        Check(m.OperationDateColumnIndex, nameof(m.OperationDateColumnIndex));
        Check(m.ValueDateColumnIndex, nameof(m.ValueDateColumnIndex));
        Check(m.ConceptColumnIndex, nameof(m.ConceptColumnIndex));
        Check(m.MovementColumnIndex, nameof(m.MovementColumnIndex));
        Check(m.NotesColumnIndex, nameof(m.NotesColumnIndex));
        Check(m.AmountColumnIndex, nameof(m.AmountColumnIndex));
        Check(m.DebitColumnIndex, nameof(m.DebitColumnIndex));
        Check(m.CreditColumnIndex, nameof(m.CreditColumnIndex));
        Check(m.CurrencyColumnIndex, nameof(m.CurrencyColumnIndex));
        Check(m.BalanceColumnIndex, nameof(m.BalanceColumnIndex));
        Check(m.AccountColumnIndex, nameof(m.AccountColumnIndex));

        bool hasDate = m.OperationDateColumnIndex.HasValue || m.ValueDateColumnIndex.HasValue;
        bool hasAmount = m.AmountColumnIndex.HasValue || m.DebitColumnIndex.HasValue || m.CreditColumnIndex.HasValue;
        if (!hasDate)
            throw new ArgumentException("Mapping must include at least OperationDateColumnIndex or ValueDateColumnIndex.", nameof(m));
        if (!hasAmount)
            throw new ArgumentException("Mapping must include AmountColumnIndex or DebitColumnIndex/CreditColumnIndex.", nameof(m));
    }

    private static void AssertNoSensitiveBankIdentifier(string value, string fieldName)
    {
        if (IbanLikePattern.IsMatch(value) || LongDigitAccountPattern.IsMatch(value) || EmailLikePattern.IsMatch(value))
        {
            throw new ArgumentException(
                $"Field '{fieldName}' must not contain IBANs, raw account numbers, or personal email addresses.",
                fieldName);
        }
    }

    private static BankColumnMapping CloneMapping(BankColumnMapping m) => new()
    {
        OperationDateColumnIndex = m.OperationDateColumnIndex,
        ValueDateColumnIndex = m.ValueDateColumnIndex,
        ConceptColumnIndex = m.ConceptColumnIndex,
        MovementColumnIndex = m.MovementColumnIndex,
        NotesColumnIndex = m.NotesColumnIndex,
        AmountColumnIndex = m.AmountColumnIndex,
        DebitColumnIndex = m.DebitColumnIndex,
        CreditColumnIndex = m.CreditColumnIndex,
        CurrencyColumnIndex = m.CurrencyColumnIndex,
        BalanceColumnIndex = m.BalanceColumnIndex,
        AccountColumnIndex = m.AccountColumnIndex,
        DebitIsNegative = m.DebitIsNegative
    };
}
