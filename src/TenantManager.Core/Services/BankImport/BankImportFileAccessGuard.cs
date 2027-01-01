using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TenantManager.Core.Services.BankImport;

public sealed record BankImportFileLoadResult(
    bool Ok,
    string? ErrorCode,
    string? ErrorMessage,
    string FileName,
    byte[]? ContentBytes);

/// <summary>
/// Enforces strict filesystem and payload safety limits before reading any bank statement file.
/// Supports both portable Base64 payloads (for clients that do not share a filesystem path with the local server)
/// and strictly allowlisted local file paths (blocking sensitive OS/app directories and symlinks escaping them).
/// </summary>
public static class BankImportFileAccessGuard
{
    public const string AllowedDirsEnvVar = "TENANTMANAGER_BANK_IMPORT_ALLOWED_DIRS";
    public const long MaxFileSizeBytes = 10 * 1024 * 1024; // 10 MiB

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".xlsx",
        ".csv",
        ".tsv"
    };

    public static BankImportFileLoadResult LoadFromBase64(string fileName, string contentBase64)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return Fail("invalid_file_name", "fileName is required when providing fileContentBase64.");

        var safeName = Path.GetFileName(fileName.Trim());
        var ext = Path.GetExtension(safeName);
        if (!AllowedExtensions.Contains(ext))
        {
            return Fail(
                "unsupported_file_extension",
                $"Unsupported file extension '{ext}'. Allowed extensions are: .xlsx, .csv, .tsv.");
        }

        if (string.IsNullOrWhiteSpace(contentBase64))
            return Fail("empty_file_content", "fileContentBase64 cannot be empty.");

        // Quick pre-check before allocating decode buffer (Base64 expands ~4/3)
        if (contentBase64.Length > (MaxFileSizeBytes * 4 / 3) + 1024)
        {
            return Fail(
                "file_too_large",
                $"Bank statement payload exceeds the maximum allowed size of {MaxFileSizeBytes / (1024 * 1024)} MB.");
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(contentBase64.Trim());
        }
        catch (FormatException)
        {
            return Fail("invalid_base64", "fileContentBase64 is not valid Base64.");
        }

        if (bytes.Length == 0)
            return Fail("empty_file_content", "Decoded bank statement file is empty.");

        if (bytes.Length > MaxFileSizeBytes)
        {
            return Fail(
                "file_too_large",
                $"Decoded bank statement exceeds the maximum allowed size of {MaxFileSizeBytes / (1024 * 1024)} MB.");
        }

        return new BankImportFileLoadResult(true, null, null, safeName, bytes);
    }

    public static BankImportFileLoadResult LoadFromLocalPath(
        string filePath,
        IReadOnlyList<string>? explicitAllowedDirectories = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || filePath.IndexOf('\0') >= 0)
            return Fail("invalid_file_path", "filePath must be a non-empty valid file path.");

        var trimmed = filePath.Trim();
        if (!Path.IsPathFullyQualified(trimmed))
            return Fail("relative_path_not_allowed", "filePath must be an absolute path (for example, <home folder>/Downloads/statement.xlsx with the home folder written in full; '~' is not expanded).");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception)
        {
            return Fail("invalid_file_path", "filePath could not be resolved. Check that it is a valid absolute path.");
        }

        var ext = Path.GetExtension(fullPath);
        if (!AllowedExtensions.Contains(ext))
        {
            return Fail(
                "unsupported_file_extension",
                $"Unsupported file extension '{ext}'. Allowed extensions are: .xlsx, .csv, .tsv.");
        }

        if (!File.Exists(fullPath))
        {
            // On macOS, TCC denial on ~/Downloads, ~/Desktop, or ~/Documents makes File.Exists() silently return false.
            // Probe parent directory access to distinguish OS permission denial from an actually missing file.
            var parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir) && IsDirectoryAccessDenied(parentDir))
            {
                return Fail(
                    "os_permission_denied",
                    $"Operating system denied access to '{Path.GetFileName(parentDir)}' (on macOS, grant TenantManager access in System Settings -> Privacy & Security -> Files and Folders, or pass the file via fileContentBase64 + fileName).");
            }

            return Fail("file_not_found", $"Bank statement file not found: '{Path.GetFileName(fullPath)}'.");
        }

        // Resolve final symlink target so a symlink inside Downloads cannot escape to /etc or TenantManager app data.
        string effectivePath = fullPath;
        try
        {
            var info = new FileInfo(fullPath);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target != null)
            {
                effectivePath = Path.GetFullPath(target.FullName);
                var targetExt = Path.GetExtension(effectivePath);
                if (!AllowedExtensions.Contains(targetExt))
                {
                    return Fail(
                        "unsupported_file_extension",
                        $"Resolved target file extension '{targetExt}' is not allowed.");
                }
            }
        }
        catch (Exception)
        {
            return Fail("file_access_denied", "The real location of the bank statement file could not be verified. If it is a symbolic link, use the original file.");
        }

        if (IsBlockedSensitivePath(effectivePath))
        {
            return Fail(
                "path_access_denied",
                "Access to application data, credential, or system directories is strictly prohibited for bank import.");
        }

        var allowedDirs = ResolveAllowedDirectories(explicitAllowedDirectories);
        if (!allowedDirs.Any(dir => IsPathWithinDirectory(effectivePath, dir)))
        {
            return Fail(
                "path_outside_allowed_directories",
                "File path is outside the allowed import directories (Downloads, Desktop, Documents, temp, or TENANTMANAGER_BANK_IMPORT_ALLOWED_DIRS). Use fileContentBase64 or place the export in an allowed directory.");
        }

        FileInfo fileInfo;
        try
        {
            fileInfo = new FileInfo(effectivePath);
            if (fileInfo.Length == 0)
                return Fail("empty_file_content", "Bank statement file is empty.");
            if (fileInfo.Length > MaxFileSizeBytes)
            {
                return Fail(
                    "file_too_large",
                    $"Bank statement file exceeds the maximum allowed size of {MaxFileSizeBytes / (1024 * 1024)} MB.");
            }
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(
                "os_permission_denied",
                "Operating system denied permission to inspect this bank statement file (on macOS, check System Settings -> Privacy & Security -> Files and Folders, or pass the file via fileContentBase64 + fileName).");
        }
        catch (Exception)
        {
            return Fail("file_access_denied", "The bank statement file could not be inspected. Check that it still exists and is accessible.");
        }

        try
        {
            var bytes = File.ReadAllBytes(effectivePath);
            return new BankImportFileLoadResult(true, null, null, Path.GetFileName(effectivePath), bytes);
        }
        catch (UnauthorizedAccessException)
        {
            return Fail(
                "os_permission_denied",
                "Operating system denied permission to read this bank statement file (on macOS, check System Settings -> Privacy & Security -> Files and Folders, or pass the file via fileContentBase64 + fileName).");
        }
        catch (Exception)
        {
            return Fail("file_read_error", "The bank statement file could not be read. Check that it still exists and is not open in another program.");
        }
    }

    public static IReadOnlyList<string> ResolveAllowedDirectories(IReadOnlyList<string>? explicitAllowedDirectories = null)
    {
        var dirs = new List<string>();
        if (explicitAllowedDirectories != null && explicitAllowedDirectories.Count > 0)
        {
            foreach (var d in explicitAllowedDirectories)
            {
                if (!string.IsNullOrWhiteSpace(d))
                    dirs.Add(Path.GetFullPath(d.Trim()));
            }
            return dirs;
        }

        var env = Environment.GetEnvironmentVariable(AllowedDirsEnvVar);
        if (!string.IsNullOrWhiteSpace(env))
        {
            foreach (var part in env.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Path.IsPathFullyQualified(part))
                    dirs.Add(Path.GetFullPath(part));
            }
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            dirs.Add(Path.GetFullPath(Path.Combine(home, "Downloads")));
            dirs.Add(Path.GetFullPath(Path.Combine(home, "Desktop")));
            dirs.Add(Path.GetFullPath(Path.Combine(home, "Documents")));
        }

        var temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp))
            dirs.Add(Path.GetFullPath(temp));

        return ExpandResolvedDirectoryTargets(dirs);
    }

    private static IReadOnlyList<string> ExpandResolvedDirectoryTargets(List<string> dirs)
    {
        var expanded = new List<string>(dirs.Count * 2);
        foreach (var dir in dirs)
        {
            expanded.Add(dir);
            try
            {
                if (Directory.Exists(dir))
                {
                    var info = new DirectoryInfo(dir);
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null)
                        expanded.Add(Path.GetFullPath(target.FullName));
                }
                // On macOS, /var and /tmp are symlinks to /private/var and /private/tmp
                if (OperatingSystem.IsMacOS())
                {
                    if (dir.StartsWith("/var/", StringComparison.OrdinalIgnoreCase))
                        expanded.Add("/private" + dir);
                    else if (dir.StartsWith("/tmp/", StringComparison.OrdinalIgnoreCase))
                        expanded.Add("/private" + dir);
                }
            }
            catch
            {
                // Ignore permission errors when probing optional symlink targets
            }
        }

        return expanded.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsDirectoryAccessDenied(string directoryPath)
    {
        try
        {
            using var enumerator = Directory.EnumerateFileSystemEntries(directoryPath).GetEnumerator();
            enumerator.MoveNext();
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsBlockedSensitivePath(string fullPath)
    {
        var blockedDirs = new List<string>();

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
            blockedDirs.Add(Path.GetFullPath(Path.Combine(appData, "TenantManager")));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            blockedDirs.Add(Path.GetFullPath(Path.Combine(home, ".ssh")));
            blockedDirs.Add(Path.GetFullPath(Path.Combine(home, ".gnupg")));
            blockedDirs.Add(Path.GetFullPath(Path.Combine(home, ".aws")));
            blockedDirs.Add(Path.GetFullPath(Path.Combine(home, ".kube")));
        }

        if (!OperatingSystem.IsWindows())
        {
            blockedDirs.Add("/etc");
            blockedDirs.Add("/private/etc");
            blockedDirs.Add("/System");
            blockedDirs.Add("/var/root");
        }

        return blockedDirs.Any(b => IsPathWithinDirectory(fullPath, b));
    }

    private static bool IsPathWithinDirectory(string candidatePath, string directoryPath)
    {
        var dir = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                  + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return candidatePath.StartsWith(dir, comparison);
    }

    private static BankImportFileLoadResult Fail(string code, string message) =>
        new(false, code, message, string.Empty, null);
}
