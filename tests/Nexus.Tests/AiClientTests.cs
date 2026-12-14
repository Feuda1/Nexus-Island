using System.Net;
using System.Text;
using System.Text.Json;
using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class AiClientTests
{
    private const string SuccessJson = """
        {
          "id": "chatcmpl-123",
          "model": "gpt-4o-mini",
          "choices": [
            {
              "index": 0,
              "message": { "role": "assistant", "content": "hello from the model" },
              "finish_reason": "stop"
            }
          ]
        }
        """;

    private static AiChatClient CreateClient(HttpMessageHandler handler, string baseUrl = "https://api.example.com/v1")
    {
        var config = new AiChatConfig(baseUrl, "gpt-4o-mini");
        return new AiChatClient(config, new HttpClient(handler));
    }

    [Fact]
    public async Task CompleteAsync_ParsesContentModelAndFinishReason()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SuccessJson, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        AiChatResult result = await client.CompleteAsync(
            new[] { AiMessage.User("hi") }, apiKey: "testkey");

        Assert.Equal("hello from the model", result.Content);
        Assert.Equal("gpt-4o-mini", result.Model);
        Assert.Equal("stop", result.FinishReason);
    }

    [Fact]
    public async Task CompleteAsync_SendsExpectedRequestShape()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SuccessJson, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        await client.CompleteAsync(
            new[]
            {
                AiMessage.System("be brief"),
                AiMessage.User("hello there"),
            },
            apiKey: "testkey",
            temperature: 0.25);

        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.NotNull(handler.RequestUri);
        Assert.EndsWith("/chat/completions", handler.RequestUri!.ToString());
        Assert.Equal("Bearer testkey", handler.Authorization);

        using JsonDocument body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("gpt-4o-mini", body.RootElement.GetProperty("model").GetString());
        Assert.Equal(0.25, body.RootElement.GetProperty("temperature").GetDouble());

        JsonElement messages = body.RootElement.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("be brief", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("hello there", messages[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CompleteAsync_BlankApiKeySendsNoAuthorizationHeader(string? apiKey)
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SuccessJson, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        await client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: apiKey);

        Assert.Null(handler.Authorization);

        // Temperature must be omitted from the payload when not specified.
        using JsonDocument body = JsonDocument.Parse(handler.Body!);
        Assert.False(body.RootElement.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task CompleteAsync_Http401WithKeyInBody_NeverLeaksKeyIntoExceptionMessage()
    {
        const string key = "sk-secret-12345";
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent(
                $"{{\"error\": \"invalid api key {key} provided\"}}", Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        AiChatException ex = await Assert.ThrowsAsync<AiChatException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: key));

        Assert.Equal(401, ex.StatusCode);
        Assert.DoesNotContain(key, ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_MalformedJsonOn200_ThrowsAiChatException()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("this is not json {{{", Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        await Assert.ThrowsAsync<AiChatException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: "testkey"));
    }

    [Fact]
    public async Task CompleteAsync_EmptyChoices_ThrowsAiChatException()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{ "model": "gpt-4o-mini", "choices": [] }""", Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        await Assert.ThrowsAsync<AiChatException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: "testkey"));
    }

    [Fact]
    public async Task ListModelIds_ParsesIdsAndSkipsBlankOnes()
    {
        const string json = """{"object":"list","data":[{"id":"claude-fable-5-2"},{"id":"claude-haiku-5-5"},{"id":""},{"object":"model"}]}""";
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        IReadOnlyList<string> ids = await client.ListModelIdsAsync(apiKey: null);

        Assert.Equal(new[] { "claude-fable-5-2", "claude-haiku-5-5" }, ids);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.NotNull(handler.RequestUri);
        Assert.EndsWith("/models", handler.RequestUri!.ToString());
        Assert.Null(handler.Authorization);
    }

    [Fact]
    public async Task ListModelIds_Http500WithKeyInBody_NeverLeaksKey()
    {
        const string key = "sk-secret-12345";
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent($"{{\"error\": \"boom {key}\"}}", Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        AiChatException ex = await Assert.ThrowsAsync<AiChatException>(() =>
            client.ListModelIdsAsync(apiKey: key));

        Assert.Equal(500, ex.StatusCode);
        Assert.DoesNotContain(key, ex.Message);
        Assert.Equal("Bearer " + key, handler.Authorization);
    }

    [Fact]
    public async Task ListModelIds_MalformedShape_ThrowsAiChatException()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"data":{"id":"x"}}""", Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        await Assert.ThrowsAsync<AiChatException>(() => client.ListModelIdsAsync(apiKey: null));
    }

    [Fact]
    public void Config_BlankModel_Throws()
    {
        Assert.Throws<ArgumentException>(() => new AiChatConfig("https://api.example.com/v1", "  "));
    }

    [Theory]
    [InlineData("ftp://api.example.com/v1")]
    [InlineData("/relative/path")]
    [InlineData("api.example.com/v1")]
    [InlineData("")]
    [InlineData("https://api.example.com/v1?api-version=1")]
    [InlineData("https://api.example.com/v1#fragment")]
    [InlineData("https:api.example.com/v1")]
    [InlineData("https://user:pass@api.example.com/v1")]
    public void Config_NonHttpOrRelativeBaseUrl_Throws(string baseUrl)
    {
        Assert.Throws<ArgumentException>(() => new AiChatConfig(baseUrl, "gpt-4o-mini"));
    }

    [Fact]
    public void Config_TrailingSlashIsTrimmed()
    {
        var config = new AiChatConfig("https://api.example.com/v1///", "gpt-4o-mini");

        Assert.Equal("https://api.example.com/v1", config.BaseUrl);
    }

    [Fact]
    public void Config_WithAndInitializerCannotBypassValidation()
    {
        var config = new AiChatConfig("https://api.example.com/v1", "gpt-4o-mini");

        Assert.Throws<ArgumentException>(() => { _ = config with { BaseUrl = "ftp://evil.example/v1" }; });
        Assert.Throws<ArgumentException>(() => { _ = config with { BaseUrl = null! }; });
        Assert.Throws<ArgumentException>(() => { _ = config with { Model = " " }; });
        Assert.Throws<ArgumentException>(() => { _ = config with { Model = null! }; });
        Assert.Throws<ArgumentException>(() => { _ = new AiChatConfig("https://api.example.com/v1", "gpt-4o-mini") { Model = " " }; });
    }

    [Fact]
    public void AiMessage_NullOrBlankFields_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => AiMessage.User(null!));
        Assert.Throws<ArgumentException>(() => new AiMessage(" ", "hi"));
        Assert.Throws<ArgumentException>(() => { _ = AiMessage.User("hi") with { Role = null! }; });
    }

    [Fact]
    public async Task CompleteAsync_EmptyOrNullMessages_ThrowArgumentException()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SuccessJson, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CompleteAsync(Array.Empty<AiMessage>(), apiKey: "testkey"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CompleteAsync(new AiMessage[] { AiMessage.User("hi"), null! }, apiKey: "testkey"));
        Assert.Null(handler.RequestUri);
    }

    [Fact]
    public async Task CompleteAsync_KeyWithSpace_ThrowsWithoutLeakingKey()
    {
        const string key = "sk-secret with space";
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SuccessJson, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        ArgumentException ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: key));

        Assert.DoesNotContain(key, ex.Message);
        Assert.Null(handler.RequestUri);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task CompleteAsync_NonFiniteTemperature_ThrowsOutOfRange(double temperature)
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SuccessJson, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        ArgumentOutOfRangeException ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: "testkey", temperature: temperature));

        Assert.Equal("temperature", ex.ParamName);
        Assert.Null(handler.RequestUri);
    }

    [Theory]
    [InlineData("""{"choices":[{"message":{"content":42}}]}""")]
    [InlineData("""{"choices":[{"message":{}}]}""")]
    [InlineData("""{"choices":[{"finish_reason":"stop"}]}""")]
    public async Task CompleteAsync_InvalidChoiceShape_ThrowsAiChatException(string json)
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        await Assert.ThrowsAsync<AiChatException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: "testkey"));
    }

    [Fact]
    public async Task CompleteAsync_OversizedErrorBody_ExcerptIsCapped()
    {
        string body = new string('a', 5000) + "TAILMARKER";
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);

        AiChatException ex = await Assert.ThrowsAsync<AiChatException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: "testkey"));

        Assert.Equal(500, ex.StatusCode);
        Assert.DoesNotContain("TAILMARKER", ex.Message);
        Assert.True(ex.Message.Length < 300, $"Excerpt was not capped: {ex.Message.Length} chars.");
    }

    [Fact]
    public async Task CompleteAsync_HttpFailure_WrapsWithoutLeakingKeyIntoFullChain()
    {
        const string key = "sk-secret-12345";
        var handler = new ThrowingHandler(new HttpRequestException("connection refused"));
        using var client = CreateClient(handler);

        AiChatException ex = await Assert.ThrowsAsync<AiChatException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: key));

        Assert.DoesNotContain(key, ex.ToString());
    }

    [Fact]
    public async Task CompleteAsync_Timeout_IsAiChatExceptionKeepingInner()
    {
        var handler = new ThrowingHandler(new TaskCanceledException("The request was canceled.", new TimeoutException("timed out")));
        using var client = CreateClient(handler);

        AiChatException ex = await Assert.ThrowsAsync<AiChatException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: "testkey"));

        TaskCanceledException? inner = Assert.IsType<TaskCanceledException>(ex.InnerException);
        Assert.IsType<TimeoutException>(inner.InnerException);
    }

    [Fact]
    public async Task CompleteAsync_PreCancelledToken_SurfacesAsCancellation()
    {
        var handler = new FakeHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(SuccessJson, Encoding.UTF8, "application/json"),
        });
        using var client = CreateClient(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.CompleteAsync(new[] { AiMessage.User("hi") }, apiKey: "testkey", cancellationToken: cts.Token));
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly HttpResponseMessage _response;

        public FakeHandler(HttpResponseMessage response)
        {
            _response = response;
        }

        public HttpMethod? Method { get; private set; }

        public Uri? RequestUri { get; private set; }

        public string? Authorization { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestUri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return _response;
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHandler(Exception exception)
        {
            _exception = exception;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromException<HttpResponseMessage>(_exception);
        }
    }
}
