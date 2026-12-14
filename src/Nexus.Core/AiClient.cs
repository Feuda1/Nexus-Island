using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Nexus.Core;

/// <summary>
/// Configuration for an OpenAI-compatible chat completions endpoint (AI-1).
/// Deliberately carries NO api key: keys never live in this layer and are
/// never persisted here — callers pass the key per request.
/// </summary>
public sealed record AiChatConfig
{
    public AiChatConfig(string BaseUrl, string Model)
    {
        this.BaseUrl = NormalizeBaseUrl(BaseUrl);
        this.Model = ValidateModel(Model);
    }

    private readonly string _baseUrl = string.Empty;
    private readonly string _model = string.Empty;

    /// <summary>
    /// Endpoint root without a trailing '/', e.g. https://api.openai.com/v1.
    /// Validation also runs in the init setter, so `with` expressions and object
    /// initializers cannot bypass it.
    /// </summary>
    public string BaseUrl
    {
        get => _baseUrl;
        init => _baseUrl = NormalizeBaseUrl(value);
    }

    /// <summary>Model identifier. Validation also runs in the init setter (see <see cref="BaseUrl"/>).</summary>
    public string Model
    {
        get => _model;
        init => _model = ValidateModel(value);
    }

    private static string NormalizeBaseUrl(string baseUrl)
    {
        const string message = "BaseUrl must be a non-blank absolute http/https URI with a host and without query, fragment, or user info.";
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException(message, nameof(baseUrl));
        }

        string trimmed = baseUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new ArgumentException(message, nameof(baseUrl));
        }

        // Rebuild from the parsed URI instead of trusting the raw input: this
        // canonicalizes scheme/host casing and percent-encodings.
        return uri.AbsoluteUri.TrimEnd('/');
    }

    /// <summary>
    /// Default endpoint root: the local Free Claude Code (FCC) server, which
    /// exposes an OpenAI-compatible API on this machine and needs no API key.
    /// </summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:8082/v1";

    /// <summary>
    /// Default model id on the local FCC server: its auto-switching entry point
    /// (providers are picked transparently behind this id; see GET /v1/models there).
    /// </summary>
    public const string DefaultModel = "claude-fable-5-2";

    private static string ValidateModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("Model must be non-blank.", nameof(model));
        }

        return model.Trim();
    }
}

/// <summary>One chat message. Use the static helpers for the standard roles.</summary>
public sealed record AiMessage
{
    private readonly string _role = string.Empty;
    private readonly string _content = string.Empty;

    public AiMessage(string role, string content)
    {
        Role = role;
        Content = content;
    }

    /// <summary>Non-blank message role (e.g. "system", "user", "assistant").</summary>
    public string Role
    {
        get => _role;
        init => _role = ValidateRole(value);
    }

    /// <summary>Message text. Null is rejected; empty text is allowed.</summary>
    public string Content
    {
        get => _content;
        init => _content = ValidateContent(value);
    }

    public static AiMessage System(string content) => new("system", content);

    public static AiMessage User(string content) => new("user", content);

    public static AiMessage Assistant(string content) => new("assistant", content);

    private static string ValidateRole(string role)
    {
        if (string.IsNullOrWhiteSpace(role))
        {
            throw new ArgumentException("Role must be non-blank.", nameof(role));
        }

        return role.Trim();
    }

    private static string ValidateContent(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        return content;
    }
}

/// <summary>Parsed completion: choices[0] content plus model/finish_reason when the API returned them.</summary>
public sealed record AiChatResult(string Content, string? Model, string? FinishReason);

/// <summary>
/// Failure talking to a chat completions endpoint. <see cref="Exception.Message"/>
/// never contains the api key or authorization headers.
/// </summary>
public sealed class AiChatException : Exception
{
    public AiChatException(string message, int? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public int? StatusCode { get; }
}

/// <summary>
/// Minimal client for OpenAI-compatible <c>POST /chat/completions</c> endpoints
/// (OpenAI, Ollama, LM Studio, ...). BCL only, no UI dependencies.
/// Ownership: a caller-supplied <see cref="HttpClient"/> is never disposed here;
/// an internally created one is disposed when this client is disposed.
/// </summary>
public sealed class AiChatClient : IDisposable
{
    private const int MaxErrorBodyChars = 200;

    // Response bodies are read capped: a misbehaving endpoint must not be able
    // to hang or OOM the process with an unbounded chunked body.
    private const int MaxResponseBodyBytes = 1024 * 1024;

    private const int MaxStreamedContentChars = 256_000;

    // Transport budget for streams: counts raw bytes (reasoning, comments,
    // malformed chunks, single unterminated lines) — independent of content.
    private const int MaxStreamedTransportBytes = 4_000_000;

    /// <summary>Max silence between stream chunks before the request is declared timed out.</summary>
    private static readonly TimeSpan StreamIdleTimeout = TimeSpan.FromSeconds(30);

    private readonly AiChatConfig _config;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;

    public AiChatClient(AiChatConfig config, HttpClient? httpClient = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient();
            _ownsHttpClient = true;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    public async Task<AiChatResult> CompleteAsync(
        IReadOnlyList<AiMessage> messages,
        string? apiKey,
        double? temperature = null,
        CancellationToken cancellationToken = default)
    {
        ValidateMessagesAndTemperature(messages, temperature);

        var payload = new Dictionary<string, object>
        {
            ["model"] = _config.Model,
            ["messages"] = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
        };
        if (temperature is not null)
        {
            payload["temperature"] = temperature.Value;
        }

        string json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{_config.BaseUrl}/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        string? key = NormalizeApiKey(apiKey);
        ApplyAuthorization(request, key);

        using HttpResponseMessage response = await SendMappedAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await ReadBodyCappedAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, body, key);
        return ParseSuccess(body);
    }

    /// <summary>
    /// Streams a chat completion (SSE): each <c>choices[0].delta.content</c>
    /// chunk is reported via <paramref name="onDelta"/> as it arrives and the
    /// full accumulated content is returned. Reasoning deltas are ignored.
    /// </summary>
    public async Task<string> CompleteStreamingAsync(
        IReadOnlyList<AiMessage> messages,
        string? apiKey,
        Func<string, Task> onDelta,
        double? temperature = null,
        CancellationToken cancellationToken = default)
    {
        ValidateMessagesAndTemperature(messages, temperature);
        ArgumentNullException.ThrowIfNull(onDelta);
        cancellationToken.ThrowIfCancellationRequested();

        var payload = new Dictionary<string, object>
        {
            ["model"] = _config.Model,
            ["messages"] = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            ["stream"] = true,
        };
        if (temperature is not null)
        {
            payload["temperature"] = temperature.Value;
        }

        string json = JsonSerializer.Serialize(payload);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"{_config.BaseUrl}/chat/completions")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        string? key = NormalizeApiKey(apiKey);
        ApplyAuthorization(request, key);

        using HttpResponseMessage response = await SendMappedAsync(request, cancellationToken, responseHeadersRead: true).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string errorBody = await ReadBodyCappedAsync(response, cancellationToken).ConfigureAwait(false);
            EnsureSuccess(response, errorBody, key);
        }

        var accumulated = new StringBuilder();
        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        // Returns true when the stream is finished ([DONE] seen).
        async Task<bool> ProcessLineAsync(string line)
        {
            // SSE framing: blank lines and comments (": ...") are skipped; only
            // "data:" lines carry payload. "[DONE]" ends the stream.
            string trimmed = line.TrimStart();
            if (trimmed.Length == 0 || !trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                return false;
            }

            string data = trimmed["data:".Length..].Trim();
            if (data == "[DONE]")
            {
                return true;
            }

            // Mid-stream provider errors surface as failures, not empty answers.
            if (TryGetErrorMessage(data, out string? errorMessage))
            {
                throw new AiChatException(SanitizeExcerpt(errorMessage!, key), (int)response.StatusCode);
            }

            if (!TryGetDeltaContent(data, out string? content) || string.IsNullOrEmpty(content))
            {
                return false;
            }

            accumulated.Append(content);
            if (accumulated.Length > MaxStreamedContentChars)
            {
                throw new AiChatException("AI response exceeded the maximum supported length.");
            }

            await onDelta(content).ConfigureAwait(false);
            return false;
        }

        // Chunked reader: the transport budget is enforced while reading, so an
        // endless stream of ignored chunks (reasoning/comments/malformed) or a
        // single unterminated line cannot grow memory or run forever.
        var decoder = Encoding.UTF8.GetDecoder();
        byte[] byteBuffer = new byte[8192];
        char[] charBuffer = new char[8192];
        string leftover = string.Empty;
        long transportBytes = 0;
        bool done = false;
        while (!done)
        {
            int read = await ReadChunkWithIdleTimeoutAsync(stream, byteBuffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break; // EOF
            }

            transportBytes += read;
            if (transportBytes > MaxStreamedTransportBytes)
            {
                throw new AiChatException("AI response exceeded the maximum supported length.");
            }

            int charCount = decoder.GetChars(byteBuffer, 0, read, charBuffer, 0);
            string text = leftover + new string(charBuffer, 0, charCount);
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n')
                {
                    continue;
                }

                if (await ProcessLineAsync(text[start..i].TrimEnd('\r')).ConfigureAwait(false))
                {
                    done = true;
                    break;
                }

                start = i + 1;
            }

            leftover = text[start..];
            if (leftover.Length > MaxStreamedTransportBytes)
            {
                throw new AiChatException("AI response exceeded the maximum supported length.");
            }
        }

        if (!done && leftover.Length > 0)
        {
            await ProcessLineAsync(leftover.TrimEnd('\r')).ConfigureAwait(false);
        }

        return accumulated.ToString();
    }

    /// <summary>
    /// Reads one transport chunk with an idle timeout and the same error mapping
    /// as the headers phase: caller cancellation propagates, a stalled stream
    /// times out into AiChatException, transport failures wrap the same way.
    /// </summary>
    private static async Task<int> ReadChunkWithIdleTimeoutAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            using var idle = new CancellationTokenSource(StreamIdleTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idle.Token);
            return await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            throw new AiChatException("AI chat request timed out.", innerException: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new AiChatException("AI chat request failed.", innerException: ex);
        }
    }

    /// <summary>Detects a mid-stream SSE error payload: {"error": {...}} or {"error": "..."}.</summary>
    private static bool TryGetErrorMessage(string data, out string? message)
    {
        message = null;
        // Cheap pre-filter: only JSON objects can be errors; avoid parsing every chunk twice.
        if (!data.StartsWith("{", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(data);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("error", out JsonElement error)
                || error.ValueKind == JsonValueKind.Null)
            {
                return false;
            }

            message = error.ValueKind == JsonValueKind.String
                ? error.GetString()
                : GetStringProperty(error, "message") ?? error.GetRawText();
            return !string.IsNullOrWhiteSpace(message);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ValidateMessagesAndTemperature(IReadOnlyList<AiMessage> messages, double? temperature)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (messages.Count == 0)
        {
            throw new ArgumentException("At least one message is required.", nameof(messages));
        }

        for (int i = 0; i < messages.Count; i++)
        {
            if (messages[i] is null)
            {
                throw new ArgumentException("Messages must not contain null elements.", nameof(messages));
            }
        }

        if (temperature is { } t && !double.IsFinite(t))
        {
            throw new ArgumentOutOfRangeException(nameof(temperature), "Temperature must be finite.");
        }
    }

    private static bool TryGetDeltaContent(string data, out string? content)
    {
        content = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(data);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("choices", out JsonElement choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return false;
            }

            JsonElement first = choices[0];
            if (first.ValueKind != JsonValueKind.Object
                || !first.TryGetProperty("delta", out JsonElement delta)
                || delta.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // Only delta.content is reported; reasoning_content / reasoning_details
            // are deliberately ignored (not appended, not surfaced).
            content = GetStringProperty(delta, "content");
            return content is not null;
        }
        catch (JsonException)
        {
            // Malformed chunks are skipped silently; later chunks may still parse.
            return false;
        }
    }

    /// <summary>
    /// Lists model ids from GET {BaseUrl}/models (e.g. the local FCC server
    /// advertises its Claude/groq models there). No key needed for local servers.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListModelIdsAsync(string? apiKey, CancellationToken cancellationToken = default)
    {
        string? key = NormalizeApiKey(apiKey);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.BaseUrl}/models");
        ApplyAuthorization(request, key);

        using HttpResponseMessage response = await SendMappedAsync(request, cancellationToken).ConfigureAwait(false);
        string body = await ReadBodyCappedAsync(response, cancellationToken).ConfigureAwait(false);
        EnsureSuccess(response, body, key);
        return ParseModelIds(body);
    }

    private async Task<HttpResponseMessage> SendMappedAsync(HttpRequestMessage request, CancellationToken cancellationToken, bool responseHeadersRead = false)
    {
        try
        {
            return await _httpClient.SendAsync(request, responseHeadersRead ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller actually cancelled: surface it as cancellation.
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // HttpClient's own timeout also surfaces as OperationCanceledException
            // (with a TimeoutException inside) even when nobody cancelled.
            throw new AiChatException("AI chat request timed out.", innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new AiChatException("AI chat request failed.", innerException: ex);
        }
    }

    private static void ApplyAuthorization(HttpRequestMessage request, string? key)
    {
        if (key is null)
        {
            return;
        }

        try
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        catch (FormatException)
        {
            // Never attach the parser exception: on some runtimes its message
            // embeds the offending header value, which would leak the key.
            throw new ArgumentException("API key is not valid for an Authorization header.", "apiKey");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string body, string? key)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string excerpt = SanitizeExcerpt(body, key);
        string message = excerpt.Length == 0
            ? $"AI chat request failed with HTTP {(int)response.StatusCode} ({response.StatusCode})."
            : $"AI chat request failed with HTTP {(int)response.StatusCode} ({response.StatusCode}): {excerpt}";
        throw new AiChatException(message, (int)response.StatusCode);
    }

    private static IReadOnlyList<string> ParseModelIds(string body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new AiChatException("AI models response was not valid JSON.", innerException: ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out JsonElement data)
                || data.ValueKind != JsonValueKind.Array)
            {
                throw new AiChatException("AI models response had an unexpected shape.");
            }

            var ids = new List<string>();
            foreach (JsonElement item in data.EnumerateArray())
            {
                string? id = GetStringProperty(item, "id");
                if (!string.IsNullOrWhiteSpace(id))
                {
                    ids.Add(id);
                }
            }

            return ids;
        }
    }

    /// <summary>
    /// Validates/trims a key for Authorization use (used before saving a key so
    /// problems surface immediately). Error messages never include the key itself.
    /// </summary>
    public static string? ValidateApiKey(string? apiKey) => NormalizeApiKey(apiKey);

    /// <summary>
    /// Trims the key and rejects characters that are invalid in a Bearer token68
    /// value. Error messages here never include the key itself.
    /// </summary>
    private static string? NormalizeApiKey(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        string trimmed = apiKey.Trim();
        foreach (char c in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.' or '_' or '~' or '+' or '/' or '='))
            {
                throw new ArgumentException("API key contains characters that are not valid in an Authorization header.", nameof(apiKey));
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Reads at most <see cref="MaxResponseBodyBytes"/> of the body. Read failures
    /// (other than caller cancellation) degrade to an empty string so the caller
    /// still gets a well-formed <see cref="AiChatException"/> from the parse path.
    /// </summary>
    private static async Task<string> ReadBodyCappedAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using MemoryStream buffer = new();
            byte[] chunk = new byte[8192];
            while (buffer.Length < MaxResponseBodyBytes)
            {
                int remaining = MaxResponseBodyBytes - (int)buffer.Length;
                int read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    /// <summary>Strips every occurrence of the api key first, then caps the excerpt at 200 chars.</summary>
    private static string SanitizeExcerpt(string body, string? apiKey)
    {
        string excerpt = body;
        if (!string.IsNullOrEmpty(apiKey))
        {
            excerpt = excerpt.Replace(apiKey, "***", StringComparison.Ordinal);

            // Also strip a URL-escaped echo of the key, if it differs.
            string escaped = Uri.EscapeDataString(apiKey);
            if (!string.Equals(escaped, apiKey, StringComparison.Ordinal))
            {
                excerpt = excerpt.Replace(escaped, "***", StringComparison.Ordinal);
            }
        }

        if (excerpt.Length > MaxErrorBodyChars)
        {
            excerpt = excerpt[..MaxErrorBodyChars];
        }

        return excerpt;
    }

    private static AiChatResult ParseSuccess(string body)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new AiChatException("AI response was not valid JSON.", innerException: ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new AiChatException("AI response had an unexpected shape.");
            }

            string? model = GetStringProperty(root, "model");

            if (!root.TryGetProperty("choices", out JsonElement choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                throw new AiChatException("AI response contained no choices.");
            }

            JsonElement first = choices[0];
            string? content = first.ValueKind == JsonValueKind.Object
                && first.TryGetProperty("message", out JsonElement message)
                && message.ValueKind == JsonValueKind.Object
                    ? GetStringProperty(message, "content")
                    : null;
            if (content is null)
            {
                throw new AiChatException("AI response had no message content in choices[0].");
            }

            string? finishReason = GetStringProperty(first, "finish_reason");
            return new AiChatResult(content, model, finishReason);
        }
    }

    private static string? GetStringProperty(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
