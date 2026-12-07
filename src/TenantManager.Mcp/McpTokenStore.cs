using System;
using System.IO;
using System.Runtime.InteropServices;

namespace TenantManager.Mcp;

/// <summary>
/// Manages a persistent, OS user-scoped pairing Bearer token for the local read-only MCP server.
/// Stored outside the repository (in LocalApplicationData/TenantManager/mcp-token) with strict 0600
/// owner-only permissions on macOS/Linux so clients do not need token reconfiguration on every restart,
/// while supporting explicit revocation/rotation.
/// </summary>
public static class McpTokenStore
{
    public const string TokenFileEnvVar = "TENANTMANAGER_MCP_TOKEN_FILE";

    public static string DefaultTokenFilePath
    {
        get
        {
            var envOverride = Environment.GetEnvironmentVariable(TokenFileEnvVar);
            if (!string.IsNullOrWhiteSpace(envOverride))
                return Path.GetFullPath(envOverride.Trim());

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TenantManager",
                "mcp-token");
        }
    }

    /// <summary>
    /// Reads the existing persistent token if present and valid; otherwise generates and persists a new one.
    /// </summary>
    public static string GetOrCreateToken(string? tokenFilePath = null)
    {
        var path = ResolvePath(tokenFilePath);
        var existing = TryReadToken(path);
        if (!string.IsNullOrWhiteSpace(existing))
            return existing;

        return RotateToken(path);
    }

    /// <summary>
    /// Generates a new cryptographically random Bearer token, writes it atomically with owner-only
    /// permissions (0600 on Unix), and returns it. Immediately invalidates any previous token once
    /// the server restarts with the new value.
    /// </summary>
    public static string RotateToken(string? tokenFilePath = null)
    {
        var path = ResolvePath(tokenFilePath);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                try
                {
                    File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
                catch
                {
                    // Best-effort directory hardening
                }
            }
        }

        var token = LocalMcpHttpServer.GenerateAccessToken();
        var tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");

        try
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                // Create file directly with 0600 permissions on Unix/macOS before writing secret bytes
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                };
                using var stream = new FileStream(tempPath, options);
                using var writer = new StreamWriter(stream);
                writer.Write(token);
                writer.Flush();
            }
            else
            {
                File.WriteAllText(tempPath, token);
            }

            File.Move(tempPath, path, overwrite: true);

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        return token;
    }

    /// <summary>
    /// Strictly read-only lookup used by clients/bridge. Never creates or modifies the token file.
    /// </summary>
    public static string? TryReadToken(string? tokenFilePath = null)
    {
        var path = ResolvePath(tokenFilePath);
        if (!File.Exists(path))
            return null;

        try
        {
            var content = File.ReadAllText(path).Trim();
            return string.IsNullOrWhiteSpace(content) ? null : content;
        }
        catch
        {
            return null;
        }
    }

    private static string ResolvePath(string? tokenFilePath) =>
        string.IsNullOrWhiteSpace(tokenFilePath)
            ? DefaultTokenFilePath
            : Path.GetFullPath(tokenFilePath.Trim());
}
