using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TenantManager.Mcp;

/// <summary>
/// Thin, strictly client-side stdio-to-HTTP MCP bridge.
/// - NEVER opens SQLite, NEVER receives a database path, and NEVER starts an MCP server.
/// - Forwards NDJSON JSON-RPC messages from stdin to the already-running TenantManager.App
///   loopback server at http://127.0.0.1:&lt;port&gt;/mcp using the OS-protected persistent Bearer token.
/// - If TenantManager.App is closed, returns a clear JSON-RPC error without accessing any data.
/// - If TenantManager.App restarts or rotates its token, seamlessly reconnects on the next request.
/// </summary>
public static class LocalMcpHttpBridge
{
    public static async Task<int> RunAsync(
        int port = LocalMcpHttpServer.DefaultPort,
        string? tokenFilePath = null,
        string? explicitToken = null,
        CancellationToken cancellationToken = default)
    {
        if (port <= 0 || port > 65535)
        {
            Console.Error.WriteLine($"Error: Invalid bridge port {port}. Must be between 1 and 65535.");
            return 1;
        }

        var endpoint = $"http://127.0.0.1:{port}{LocalMcpHttpServer.McpPath}";
        using var http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        Console.Error.WriteLine($"TenantManager.Mcp bridge ready (forwarding stdio -> {endpoint}; requires TenantManager to be running).");

        using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true
        };

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await stdin.ReadLineAsync(cancellationToken);
            if (line == null)
                break; // Clean EOF on stdin

            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            JsonElement? requestId = null;
            bool isRequest = false;
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("id", out var idProp))
                {
                    requestId = idProp.Clone();
                    isRequest = true;
                }
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"Bridge ignored malformed JSON line: {ex.Message}");
                continue;
            }

            var token = !string.IsNullOrWhiteSpace(explicitToken)
                ? explicitToken.Trim()
                : McpTokenStore.TryReadToken(tokenFilePath);

            if (string.IsNullOrWhiteSpace(token))
            {
                if (isRequest && requestId.HasValue)
                {
                    await WriteJsonRpcErrorAsync(
                        stdout,
                        requestId.Value,
                        -32001,
                        "TenantManager MCP pairing token not found. Open TenantManager first to initialize the local MCP server.");
                }
                continue;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                req.Content = new StringContent(trimmed, Encoding.UTF8, "application/json");

                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                if (resp.StatusCode == HttpStatusCode.Accepted || resp.StatusCode == HttpStatusCode.NoContent)
                {
                    // Standard Streamable HTTP acknowledgment for JSON-RPC notifications (no stdout output)
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (isRequest && requestId.HasValue)
                    {
                        await WriteJsonRpcErrorAsync(
                            stdout,
                            requestId.Value,
                            -32002,
                            "Authentication rejected by TenantManager MCP server (401 Unauthorized). Check or rotate the pairing token in TenantManager Settings.");
                    }
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    var errBody = await resp.Content.ReadAsStringAsync(cancellationToken);
                    if (isRequest && requestId.HasValue)
                    {
                        await WriteJsonRpcErrorAsync(
                            stdout,
                            requestId.Value,
                            -32003,
                            $"TenantManager MCP server returned HTTP {(int)resp.StatusCode}: {errBody}");
                    }
                    continue;
                }

                var mediaType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (mediaType.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase))
                {
                    using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var sseLine = await reader.ReadLineAsync(cancellationToken);
                        if (sseLine == null)
                            break;
                        if (sseLine.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        {
                            var payload = sseLine.Substring("data:".Length).Trim();
                            if (!string.IsNullOrEmpty(payload))
                            {
                                await stdout.WriteLineAsync(payload);
                            }
                        }
                    }
                }
                else
                {
                    var body = (await resp.Content.ReadAsStringAsync(cancellationToken)).Trim();
                    if (!string.IsNullOrEmpty(body))
                    {
                        // Normalize to single-line NDJSON for MCP stdio clients
                        using var bodyDoc = JsonDocument.Parse(body);
                        await stdout.WriteLineAsync(bodyDoc.RootElement.GetRawText());
                    }
                }
            }
            catch (HttpRequestException)
            {
                if (isRequest && requestId.HasValue)
                {
                    await WriteJsonRpcErrorAsync(
                        stdout,
                        requestId.Value,
                        -32001,
                        $"TenantManager is not running on 127.0.0.1:{port}. Open TenantManager to enable read-only MCP access.");
                }
            }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (isRequest && requestId.HasValue)
                {
                    await WriteJsonRpcErrorAsync(
                        stdout,
                        requestId.Value,
                        -32004,
                        $"Timed out waiting for TenantManager MCP server on 127.0.0.1:{port}.");
                }
            }
        }

        return 0;
    }

    private static async Task WriteJsonRpcErrorAsync(
        StreamWriter stdout,
        JsonElement id,
        int code,
        string message)
    {
        var payload = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            error = new
            {
                code,
                message
            }
        });
        await stdout.WriteLineAsync(payload);
    }
}
