using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using TenantManager.App.Data;

namespace TenantManager.Core.Services.ExpenseRegistration;

/// <summary>
/// Appends the audit record of each registration to a JSON Lines file, readable only by its owner.
/// It never receives concepts, amounts, notes, file names or exception texts.
/// </summary>
public sealed class ExpenseAuditLog
{
    public const string AuditFileEnvVar = "TENANTMANAGER_EXPENSE_AUDIT_FILE";
    public const string FileName = "expense-registration-audit.jsonl";

    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _path;

    public ExpenseAuditLog(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("An audit file path is required.", nameof(path));
        _path = Path.GetFullPath(path.Trim());
    }

    /// <summary>The path in the environment variable or, without it, next to settings.json.</summary>
    public static string GetDefaultFilePath()
    {
        var envOverride = Environment.GetEnvironmentVariable(AuditFileEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
            return Path.GetFullPath(envOverride.Trim());

        var settingsPath = SettingsPersistence.SettingsFilePath;
        var directory = string.IsNullOrWhiteSpace(settingsPath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TenantManager")
            : Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
        return Path.Combine(directory, FileName);
    }

    internal void WriteStarted(DateTimeOffset now, ExpenseProposal proposal) => Append(_path, new
    {
        timeUtc = now.UtcDateTime,
        entry = "started",
        propertyId = proposal.PropertyId,
        digest = proposal.Digest,
        source = proposal.Source,
        rowCount = proposal.Rows.Count
    });

    internal void WriteFinished(DateTimeOffset now, ExpenseProposal proposal, ExpenseCommitOutcome outcome)
    {
        int[] expenseIds = outcome.Rows.Where(r => r.ExpenseInvoiceId.HasValue).Select(r => r.ExpenseInvoiceId!.Value).ToArray();
        Append(_path, new
        {
            timeUtc = now.UtcDateTime,
            entry = "finished",
            outcome = outcome.State,
            propertyId = proposal.PropertyId,
            expenseIds,
            digest = proposal.Digest,
            source = proposal.Source,
            rowCount = proposal.Rows.Count,
            createdCount = expenseIds.Length
        });
    }

    /// <summary>Shared with the audit of payments, which has its own file.</summary>
    internal static void Append<T>(string path, T entry)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var options = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = OwnerOnly;

        using var stream = new FileStream(path, options);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(stream.SafeFileHandle, OwnerOnly);

        var bytes = new List<byte>();
        if (stream.Length > 0)
        {
            // An interrupted write can leave a partial line; keep it from spoiling this one.
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n')
                bytes.Add((byte)'\n');
        }

        bytes.AddRange(JsonSerializer.SerializeToUtf8Bytes(entry, JsonOptions));
        bytes.Add((byte)'\n');
        stream.Seek(0, SeekOrigin.End);
        stream.Write(bytes.ToArray());
        stream.Flush(flushToDisk: true);
    }
}
