using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using TenantManager.App.Data;

namespace TenantManager.Core.Services.AI;

public class ChatMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

public class ChatRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("messages")]
    public List<ChatMessage> Messages { get; set; } = new();

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0.0;

    [JsonPropertyName("max_tokens")]
    public int? MaxTokens { get; set; }
    [JsonPropertyName("stream")]
    public bool Stream { get; set; } = false;

    [JsonPropertyName("response_format")]
    public object? ResponseFormat { get; set; }
}

public class NativeChatRequest
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = string.Empty;

    [JsonPropertyName("system_prompt")]
    public string SystemPrompt { get; set; } = string.Empty;

    [JsonPropertyName("input")]
    public string Input { get; set; } = string.Empty;

    [JsonPropertyName("reasoning")]
    public string Reasoning { get; set; } = "off";

    [JsonPropertyName("temperature")]
    public double Temperature { get; set; } = 0.0;

    [JsonPropertyName("max_output_tokens")]
    public int MaxOutputTokens { get; set; } = 512;

    [JsonPropertyName("stream")]
    public bool Stream { get; set; } = false;

    [JsonPropertyName("store")]
    public bool Store { get; set; } = false;
}

public class NativeChatResponseOutputItem
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

public class NativeChatResponse
{
    [JsonPropertyName("output")]
    public List<NativeChatResponseOutputItem>? Output { get; set; }
}

public class ChatResponseChoice
{
    [JsonPropertyName("message")]
    public ChatMessage? Message { get; set; }

    [JsonPropertyName("finish_reason")]
    public string? FinishReason { get; set; }
}

public class ChatResponse
{
    [JsonPropertyName("choices")]
    public List<ChatResponseChoice> Choices { get; set; } = new();
}

public class LocalAiClient
{
    private readonly HttpClient _httpClient;

    public LocalAiClient(HttpClient? httpClient = null)
    {
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    }

    public async Task<string> SendChatCompletionAsync(string systemPrompt, string userMessage, bool isSpanish = false, CancellationToken cancellationToken = default)
    {
        var result = await SendChatCompletionInternalAsync(systemPrompt, userMessage, isSpanish, cancellationToken);

        // If content is completely empty, it might be stuck reasoning. Retry once with a harder prompt.
        if (result == "The AI returned an empty response." || result == "La IA devolvió una respuesta vacía." || string.IsNullOrWhiteSpace(result))
        {
            var harderPrompt = systemPrompt + "\n\nCRITICAL: DO NOT use reasoning. DO NOT output <think>. Provide ONLY the final answer in 1-2 sentences max.";
            var retryResult = await SendChatCompletionInternalAsync(harderPrompt, userMessage, isSpanish, cancellationToken);
            
            if (retryResult == "The AI returned an empty response." || retryResult == "La IA devolvió una respuesta vacía." || string.IsNullOrWhiteSpace(retryResult))
            {
                return isSpanish 
                    ? "Lo siento, la IA no devolvió una respuesta válida. Es posible que el modelo esté generando un razonamiento excesivo."
                    : "Sorry, the AI did not return a valid response. The model might be generating excessive reasoning.";
            }
            return retryResult;
        }

        return result;
    }

    private async Task<string> SendChatCompletionInternalAsync(string systemPrompt, string userMessage, bool isSpanish = false, CancellationToken cancellationToken = default)
    {
        var settings = SettingsPersistence.LoadSettings();

        if (!settings.IsAiEnabled)
        {
            return isSpanish ? "El asistente de IA está desactivado en la configuración." : "AI Assistant is currently disabled in settings.";
        }

        if (string.IsNullOrWhiteSpace(settings.AiEndpoint))
        {
            return isSpanish ? "El endpoint de IA no está configurado." : "AI Endpoint is not configured.";
        }

        var requestBody = new ChatRequest
        {
            Model = settings.AiModelName ?? string.Empty,
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "system", Content = systemPrompt },
                new ChatMessage { Role = "user", Content = userMessage }
            },
            Temperature = 0.0, // Keep it deterministic
            MaxTokens = 150, // Limit to avoid long reasoning output
            Stream = false
        };

        var jsonOptions = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        var jsonContent = JsonSerializer.Serialize(requestBody, jsonOptions);
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        try
        {
            var response = await _httpClient.PostAsync(settings.AiEndpoint, httpContent, cancellationToken);
            
            if (!response.IsSuccessStatusCode)
            {
                return isSpanish 
                    ? $"Error: El servidor de IA local respondió con código {response.StatusCode}."
                    : $"Error: The local AI server responded with status code {response.StatusCode}.";
            }

            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            var chatResponse = JsonSerializer.Deserialize<ChatResponse>(responseJson);

            if (chatResponse?.Choices != null && chatResponse.Choices.Count > 0)
            {
                var content = chatResponse.Choices[0].Message?.Content;
                if (!string.IsNullOrWhiteSpace(content))
                {
                    return content;
                }
                return isSpanish ? "La IA devolvió una respuesta vacía." : "The AI returned an empty response.";
            }

            return isSpanish ? "Formato de respuesta inesperado del servidor local." : "Unexpected response format from the local AI server.";
        }
        catch (HttpRequestException)
        {
            return isSpanish 
                ? "Error: No se pudo conectar al servidor de IA local. Asegúrate de que el servidor está ejecutándose y es accesible."
                : "Error: Could not connect to the local AI server. Please ensure your configured server is running and accessible.";
        }
        catch (TaskCanceledException)
        {
            return isSpanish ? "Error: La petición al servidor de IA local agotó el tiempo de espera." : "Error: The request to the local AI server timed out or was canceled.";
        }
        catch (Exception ex)
        {
            return isSpanish ? $"Error inesperado: {ex.Message}" : $"Error: An unexpected error occurred: {ex.Message}";
        }
    }

    public async Task<string?> ExtractIntentAsync(string userMessage, AssistantContext? context = null, CancellationToken cancellationToken = default)
    {
        var settings = SettingsPersistence.LoadSettings();

        if (!settings.IsAiEnabled || string.IsNullOrWhiteSpace(settings.AiEndpoint))
        {
            return null;
        }

        var contextHint = "";
        if (context != null && context.HasContext)
        {
            contextHint = $"\nConversation context: previous_intent={context.LastResolvedIntent}, previous_language={context.LastLanguage ?? "unknown"}.\nUse this context to interpret short follow-up questions that provide only a new name.\n";
        }

        string extractionPrompt = $@"Extract the user's intent and entities into JSON.
Return JSON ONLY. Do not use markdown. Do not include explanations.{contextHint}

{{
  ""language"": ""es"", // or en
  ""intent"": ""tenant_move_out_date"", // or tenant_current_room, dashboard_summary, available_rooms, pending_or_late_payments, missing_contract_files, unknown
  ""entities"": {{
    ""tenantName"": ""Dario Montalban"" // if present
  }},
  ""confidence"": 0.92 // 0.0 to 1.0
}}";

        var requestBody = new ChatRequest
        {
            Model = settings.AiModelName ?? string.Empty,
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "system", Content = extractionPrompt },
                new ChatMessage { Role = "user", Content = userMessage }
            },
            Temperature = 0.0
        };

        var jsonOptions = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        var jsonContent = JsonSerializer.Serialize(requestBody, jsonOptions);
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        try
        {
            var response = await _httpClient.PostAsync(settings.AiEndpoint, httpContent, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            var chatResponse = JsonSerializer.Deserialize<ChatResponse>(responseJson);

            return chatResponse?.Choices?[0]?.Message?.Content;
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            throw new InvalidOperationException("AI_OFFLINE", ex);
        }
        catch
        {
            return null;
        }
    }

    public static string NormalizeCompletionsEndpoint(string configuredEndpoint)
    {
        if (string.IsNullOrWhiteSpace(configuredEndpoint)) return string.Empty;
        var url = configuredEndpoint.Trim().TrimEnd('/');
        try
        {
            var uri = new Uri(url);
            var baseAddress = $"{uri.Scheme}://{uri.Authority}";
            return $"{baseAddress}/v1/chat/completions";
        }
        catch
        {
            if (url.Contains("/api/v1/chat"))
            {
                return url.Replace("/api/v1/chat", "/v1/chat/completions");
            }
            return $"{url}/v1/chat/completions";
        }
    }

    public static string NormalizeNativeChatEndpoint(string configuredEndpoint)
    {
        if (string.IsNullOrWhiteSpace(configuredEndpoint)) return string.Empty;
        var url = configuredEndpoint.Trim().TrimEnd('/');
        try
        {
            var uri = new Uri(url);
            var baseAddress = $"{uri.Scheme}://{uri.Authority}";
            return $"{baseAddress}/api/v1/chat";
        }
        catch
        {
            if (url.Contains("/v1/chat/completions"))
            {
                return url.Replace("/v1/chat/completions", "/api/v1/chat");
            }
            return $"{url}/api/v1/chat";
        }
    }

    public static object GetSemanticQueryPlanJsonSchema()
    {
        return new
        {
            type = "json_schema",
            json_schema = new
            {
                name = "SemanticQueryPlan",
                strict = true,
                schema = new
                {
                    type = "object",
                    properties = new
                    {
                        language = new
                        {
                            type = "string",
                            @enum = new[] { "es", "en" }
                        },
                        resource = new
                        {
                            type = "string",
                            @enum = new[] { "rooms", "tenants", "contracts", "payments", "expenses", "dashboard" }
                        },
                        operation = new
                        {
                            type = "string",
                            @enum = new[] { "count", "list", "lookup", "sum", "summary" }
                        },
                        filters = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    field = new { type = "string" },
                                    @operator = new
                                    {
                                        type = "string",
                                        @enum = new[] { "equals", "not_equals", "greater_than", "greater_than_or_equal", "less_than", "less_than_or_equal", "contains", "in", "between" }
                                    },
                                    value = new
                                    {
                                        anyOf = new object[]
                                        {
                                            new { type = "string" },
                                            new { type = "number" },
                                            new { type = "boolean" },
                                            new
                                            {
                                                type = "array",
                                                items = new
                                                {
                                                    anyOf = new object[]
                                                    {
                                                        new { type = "string" },
                                                        new { type = "number" }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                },
                                required = new[] { "field", "operator", "value" },
                                additionalProperties = false
                            }
                        },
                        projection = new
                        {
                            type = "array",
                            items = new { type = "string" }
                        },
                        sort = new
                        {
                            type = "array",
                            items = new
                            {
                                type = "object",
                                properties = new
                                {
                                    field = new { type = "string" },
                                    direction = new
                                    {
                                        type = "string",
                                        @enum = new[] { "asc", "desc" }
                                    }
                                },
                                required = new[] { "field", "direction" },
                                additionalProperties = false
                            }
                        },
                        limit = new { type = "integer" },
                        confidence = new { type = "number" }
                    },
                    required = new[] { "language", "resource", "operation", "filters", "projection", "sort", "limit", "confidence" },
                    additionalProperties = false
                }
            }
        };
    }

    public async Task<string?> BuildQueryPlanAsync(string userMessage, AssistantContext? context = null, CancellationToken cancellationToken = default)
    {
        return await BuildQueryPlanAsync(userMessage, context, clock: null, cancellationToken);
    }

    /// <summary>
    /// Overload that accepts an injectable date provider for deterministic testing.
    /// </summary>
    public async Task<string?> BuildQueryPlanAsync(string userMessage, AssistantContext? context, Func<DateTimeOffset>? clock, CancellationToken cancellationToken = default)
    {
        var settings = SettingsPersistence.LoadSettings();

        if (!settings.IsAiEnabled || string.IsNullOrWhiteSpace(settings.AiEndpoint))
        {
            return null;
        }

        var now = (clock ?? (() => DateTimeOffset.Now))();
        var currentDate = now.ToString("yyyy-MM-dd");
        var currentYear = now.Year;
        var currentMonth = now.Month;

        var contextHint = "";
        if (context != null && context.HasContext)
        {
            var lines = new List<string>();
            if (!string.IsNullOrEmpty(context.LastResource)) lines.Add($"resource={context.LastResource}");
            if (!string.IsNullOrEmpty(context.LastTenantDisplayName)) lines.Add($"tenantName={context.LastTenantDisplayName}");
            if (context.LastProjection != null && context.LastProjection.Count > 0) lines.Add($"projection={string.Join(",", context.LastProjection)}");
            if (!string.IsNullOrEmpty(context.LastLanguage)) lines.Add($"language={context.LastLanguage}");
            if (context.LastYear.HasValue) lines.Add($"year={context.LastYear}");
            if (context.LastMonth.HasValue) lines.Add($"month={context.LastMonth}");

            if (!string.IsNullOrEmpty(context.LastResolvedIntent)) lines.Add($"previous_intent={context.LastResolvedIntent}");
            if (!string.IsNullOrEmpty(context.LastLanguage)) lines.Add($"previous_language={context.LastLanguage}");

            if (lines.Count > 0)
            {
                contextHint = $"\nPrevious successful query:\n{string.Join("\n", lines)}\n";
            }
        }

        string plannerPrompt = $@"You are a Semantic Query Planner. Translate the user question into one SemanticQueryPlan JSON object.
Return JSON ONLY. No markdown. No explanation. No reasoning tokens.

Today is {currentDate} (year={currentYear}, month={currentMonth}).

Relative-date rules (apply automatically, do not reason about them):
- 'this month' / 'este mes' -> year={currentYear}, month={currentMonth}
- 'this year' / 'este año' -> year={currentYear}
- 'last month' / 'mes pasado' -> year={(currentMonth == 1 ? currentYear - 1 : currentYear)}, month={(currentMonth == 1 ? 12 : currentMonth - 1)}

Domain rules:
- 'ingresos' / 'income' / 'collected' / 'cobrado' means paidAmount (operation: sum, resource: payments, field: paidAmount).
- 'pendiente' / 'pending' means unpaid amounts (use pending filter).
- 'atrasado' / 'late' means overdue (use late filter).

Allowed resources and fields:
- rooms: active(bool), occupied(bool), available(bool), currentRent(decimal), name(string) -> count, list
- tenants: active(bool), fullName(string), currentRoom(string), moveInDate(date), effectiveMoveOutDate(date) -> count, list, lookup
- contracts: active(bool), tenantName(string), roomName(string), startDate(date), baseEndDate(date), effectiveEndDate(date), hasExtensions(bool), missingFile(bool) -> count, list
- payments: status(string), year(int), month(int), expectedAmount(decimal), paidAmount(decimal), tenantName(string), pending(bool), late(bool) -> count, list, sum
- expenses: category(string), amount(decimal), date(date), year(int), month(int) -> count, list, sum
- dashboard: -> summary

Allowed operators: equals, not_equals, greater_than, greater_than_or_equal, less_than, less_than_or_equal, contains, in, between

Concise Planning Rules:
- Tenant names always use `equals`; Core resolves partial natural-language names.
- Never use `contains` merely because a tenant name is incomplete.
- Date ranges must use the exact filter representation defined by the SemanticQueryPlan contract.
- Monthly collected income uses: resource `payments`, operation `sum`, projection `paidAmount`, and explicit `year` and `month` filters.
- Expense totals use: resource `expenses`, operation `sum`, projection `amount`, and only valid date filters from the contract.
- `tenants` tenant-name field: `fullName`. `contracts` and `payments` tenant-name field: `tenantName`.
- Tenant follow-ups on the `tenants` resource MUST use `fullName`, NEVER `tenantName`.
- 'inquilinos actuales' / 'vigentes' / 'current tenants' -> resource: tenants, operation: list, filters: [{{""field"": ""active"", ""operator"": ""equals"", ""value"": true}}].
- 'inquilinos sin contrato' / 'inactivos' / 'no actuales' / 'former tenants' / 'inactive tenants' -> resource: tenants, operation: list, filters: [{{""field"": ""active"", ""operator"": ""equals"", ""value"": false}}].
- In `tenants`, NEVER use `contracts` as a field. Always use `active` (boolean true or false).
- When querying tenants and their rooms (e.g., 'inquilinos actuales de las habitaciones'), include both `fullName` and `currentRoom` in projection.
- `beneficio`, `profit`, `ingresos menos gastos`, and `income minus expenses` map to: resource `dashboard`, operation `summary`, projection `profit`.
- 'informe ejecutivo', 'situación financiera', 'reporte financiero', 'balance general', and 'executive report' map to: resource `dashboard`, operation `summary`, projection [""totalIncome"", ""totalExpenses"", ""profit"", ""pendingAmount"", ""occupancyRate""].
- Never use `dashboard` + `sum` for profit.
- Explaining how one tenant's monthly charge is calculated ('explica / desglosa la cuota', 'explain / break down the charge') maps to: resource `payments`, operation `list`, projection [""chargeExplanation""], filter `tenantName` with the name written by the user, and `year` / `month` filters only when the question states them. Follow-ups to an explanation keep projection [""chargeExplanation""].
- Never use `chargeExplanation` for how much was paid, who owes money, or lists of payments.
- When the user requests multiple pieces of information in one question (e.g. 'cuánto y de qué mes'), include all requested fields in the projection list.
- Preserve the previous year and month for elliptical follow-ups unless the current question explicitly replaces them.

JSON schema:
{{""language"": ""detect 'es' or 'en'"", ""resource"": ""payments"", ""operation"": ""sum"", ""filters"": [{{""field"": ""year"", ""operator"": ""equals"", ""value"": {currentYear}}}], ""projection"": [""paidAmount""], ""sort"": [], ""limit"": 20, ""confidence"": 0.95}}{contextHint}";

        var completionsEndpoint = NormalizeCompletionsEndpoint(settings.AiEndpoint);

        var requestBody = new ChatRequest
        {
            Model = settings.AiModelName ?? string.Empty,
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "system", Content = plannerPrompt },
                new ChatMessage { Role = "user", Content = userMessage }
            },
            Temperature = 0.0,
            MaxTokens = 1024,
            Stream = false,
            ResponseFormat = GetSemanticQueryPlanJsonSchema()
        };

        var jsonOptions = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        var jsonContent = JsonSerializer.Serialize(requestBody, jsonOptions);
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        try
        {
            var response = await _httpClient.PostAsync(completionsEndpoint, httpContent, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            var chatResponse = JsonSerializer.Deserialize<ChatResponse>(responseJson);
            var content = chatResponse?.Choices?[0]?.Message?.Content;
            if (string.IsNullOrWhiteSpace(content)) return null;
            return StripThinkingBlocks(content);
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            throw new InvalidOperationException("AI_OFFLINE", ex);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine("[LocalAiClient] Request timed out after 60 seconds.");
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Asks the LLM to produce a lightweight SemanticRequest JSON that classifies
    /// the user question's intent and extracts requested outputs.
    /// </summary>
    public async Task<SemanticRequestDto?> BuildSemanticRequestAsync(
        string userMessage,
        AssistantContext? context = null,
        Func<DateTimeOffset>? clock = null,
        CancellationToken cancellationToken = default)
    {
        var settings = SettingsPersistence.LoadSettings();
        if (!settings.IsAiEnabled || string.IsNullOrWhiteSpace(settings.AiEndpoint))
            return null;

        var now = (clock ?? (() => DateTimeOffset.Now))();
        var currentYear = now.Year;
        var currentMonth = now.Month;
        var lastMonth = currentMonth == 1 ? 12 : currentMonth - 1;
        var lastMonthYear = currentMonth == 1 ? currentYear - 1 : currentYear;

        var contextHint = string.Empty;
        if (context != null && context.HasContext)
        {
            var hints = new List<string>();
            if (context.LastYear.HasValue) hints.Add($"last_year={context.LastYear}");
            if (context.LastMonth.HasValue) hints.Add($"last_month={context.LastMonth}");
            if (!string.IsNullOrEmpty(context.LastResource)) hints.Add($"last_resource={context.LastResource}");
            if (!string.IsNullOrEmpty(context.LastOperation)) hints.Add($"last_operation={context.LastOperation}");
            if (!string.IsNullOrWhiteSpace(context.LastFormattedAnswer)) hints.Add($"last_answer={context.LastFormattedAnswer}");
            if (hints.Count > 0)
                contextHint = $"\nPrevious successful query context:\n{string.Join("\n", hints)}\n";
        }

        string prompt = $@"You are a Semantic Request Classifier for a property and tenant management system. Classify the user's question into a JSON SemanticRequest.
Return JSON ONLY. No markdown. No explanation. No reasoning tokens.

Today: year={currentYear}, month={currentMonth}.
Last month: year={lastMonthYear}, month={lastMonth}.
{contextHint}
intent values:
- data_query: user wants to calculate or query data from the database. Use this for ANY question about tenants, rooms, contracts, payments, or expenses. If the user asks ""how much"", ""when"", ""who"", ""which"", or asks for a list, it is ALWAYS a data_query.
- previous_result_query: user is asking strictly about the metadata (period, month, year, label) of the PREVIOUSly answered query. They are NOT asking for a new calculation. Example: ""A qué mes corresponde?"" or ""Which month was that?"".
- unknown: cannot determine

Allowed resources: tenants, contracts, payments, expenses, rooms, dashboard.

Requested outputs: list every piece of information the user explicitly requests.
Examples:
- 'Cuánto se ha ingresado?' → intent=data_query, resource=payments, outputs: [{{""field"":""paidAmount"",""label"":""Importe ingresado""}}]
- 'Cuánto se ha ingresado el último mes? Indica a qué mes corresponde' → intent=data_query, resource=payments, outputs: [{{""field"":""paidAmount"",""label"":""Importe ingresado""}},{{""field"":""period"",""label"":""Mes""}}]
- 'Quiénes son los inquilinos actuales de las habitaciones?' → intent=data_query, resource=tenants, outputs: [{{""field"":""fullName"",""label"":""Inquilino""}},{{""field"":""currentRoom"",""label"":""Habitación""}}]
- 'Cuándo deja la habitación Pepe?' → intent=data_query, resource=tenants, outputs: [{{""field"":""effectiveMoveOutDate"",""label"":""Fecha de salida""}}]
- 'Qué habitaciones están disponibles?' → intent=data_query, resource=rooms, outputs: [{{""field"":""name"",""label"":""Habitación""}}]
- '¿Y cuáles han sido los gastos?' (after income query) → intent=data_query, resource=expenses, outputs: [{{""field"":""amount"",""label"":""Gastos""}}]
- 'What about April?' (after March query) → intent=data_query, outputs: [{{""field"":""amount"",""label"":""Total""}}]
- 'Explícame la cuota de diciembre de un inquilino' → intent=data_query, resource=payments, operation=list, outputs: [{{""field"":""chargeExplanation"",""label"":""Explicación""}}]
- 'A qué mes corresponde?' (after a previous query) → intent=previous_result_query, outputs: [{{""field"":""period"",""label"":""Mes""}}]

JSON schema:
{{""language"":""detect 'es' or 'en'"",""intent"":""data_query"",""resource"":""tenants|contracts|payments|expenses|rooms|dashboard"",""operation"":""list|sum|count|summary|lookup"",""requested_outputs"":[{{""field"":""<field_name>"",""label"":""<label>""}}],""confidence"":0.95}}";

        var completionsEndpoint = NormalizeCompletionsEndpoint(settings.AiEndpoint);
        var requestBody = new ChatRequest
        {
            Model = settings.AiModelName ?? string.Empty,
            Messages = new List<ChatMessage>
            {
                new ChatMessage { Role = "system", Content = prompt },
                new ChatMessage { Role = "user", Content = userMessage }
            },
            Temperature = 0.0,
            MaxTokens = 512,
            Stream = false
        };

        var jsonOptions = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var jsonContent = JsonSerializer.Serialize(requestBody, jsonOptions);
        var httpContent = new StringContent(jsonContent, Encoding.UTF8, "application/json");

        string? rawResponse = null;
        try
        {
            var response = await _httpClient.PostAsync(completionsEndpoint, httpContent, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            var responseJson = await response.Content.ReadAsStringAsync(cancellationToken);
            var chatResponse = JsonSerializer.Deserialize<ChatResponse>(responseJson);
            rawResponse = chatResponse?.Choices?[0]?.Message?.Content;
            if (string.IsNullOrWhiteSpace(rawResponse))
                return null;

            rawResponse = StripThinkingBlocks(rawResponse);

            var firstBackticks = rawResponse.IndexOf("```", StringComparison.Ordinal);
            var lastBackticks = rawResponse.LastIndexOf("```", StringComparison.Ordinal);
            if (firstBackticks != -1 && lastBackticks != -1 && lastBackticks > firstBackticks)
            {
                var firstNewline = rawResponse.IndexOf('\n', firstBackticks);
                if (firstNewline != -1 && firstNewline < lastBackticks)
                {
                    rawResponse = rawResponse.Substring(firstNewline + 1, lastBackticks - firstNewline - 1);
                }
            }

            return JsonSerializer.Deserialize<SemanticRequestDto>(rawResponse);
        }
        catch (System.Net.Http.HttpRequestException ex)
        {
            throw new InvalidOperationException("AI_OFFLINE", ex);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Console.WriteLine("[LocalAiClient] SemanticRequest request timed out after 60 seconds.");
            return null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SemanticRequest Deserialization Error]: {ex.Message}");
            Console.WriteLine($"[Raw Response]: {rawResponse}");
            return null;
        }
    }

    /// <summary>
    /// Queries the /v1/models endpoint on the configured server and returns
    /// the list of available model IDs. Returns an empty list on any error.
    /// </summary>
    public async Task<List<string>> GetAvailableModelsAsync(CancellationToken cancellationToken = default)
    {
        var settings = SettingsPersistence.LoadSettings();
        if (string.IsNullOrWhiteSpace(settings.AiEndpoint))
            return new List<string>();

        // Derive the /v1/models URL from the configured endpoint
        string modelsUrl;
        try
        {
            var uri = new Uri(NormalizeCompletionsEndpoint(settings.AiEndpoint));
            modelsUrl = $"{uri.Scheme}://{uri.Authority}/v1/models";
        }
        catch
        {
            return new List<string>();
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            var response = await _httpClient.GetAsync(modelsUrl, cts.Token);
            if (!response.IsSuccessStatusCode) return new List<string>();

            var json = await response.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(json);

            var ids = new List<string>();
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in data.EnumerateArray())
                {
                    if (model.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                    {
                        var idStr = id.GetString();
                        if (!string.IsNullOrWhiteSpace(idStr))
                            ids.Add(idStr!);
                    }
                }
            }
            return ids.OrderBy(x => x).ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Removes reasoning blocks like &lt;think&gt;...&lt;/think&gt; produced by models such as Qwen 3.5 / DeepSeek R1
    /// so the remaining JSON can be parsed cleanly.
    /// </summary>
    public static string StripThinkingBlocks(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return input;

        int thinkStart = input.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        while (thinkStart != -1)
        {
            int thinkEnd = input.IndexOf("</think>", thinkStart, StringComparison.OrdinalIgnoreCase);
            if (thinkEnd != -1)
            {
                input = input.Remove(thinkStart, (thinkEnd + "</think>".Length) - thinkStart);
            }
            else
            {
                // Unclosed think tag: truncate everything from <think> onwards
                input = input.Substring(0, thinkStart);
                break;
            }
            thinkStart = input.IndexOf("<think>", StringComparison.OrdinalIgnoreCase);
        }

        return input.Trim();
    }
}
