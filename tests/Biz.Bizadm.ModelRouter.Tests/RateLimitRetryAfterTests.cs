using System.Net;
using System.Text;
using Biz.Bizadm.ModelRouter.Server;
using Biz.Bizadm.ModelRouter.Server.Models.Provider;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Biz.Bizadm.ModelRouter.Tests;

/// <summary>TestHost와 가짜 upstream으로 429 응답의 Retry-After 값을 경로별로 확인한다.</summary>
[TestClass]
public sealed class RateLimitRetryAfterTests
{
    private const string EarlyFailureEvent =
        "data: {\"type\":\"response.failed\",\"response\":{\"id\":\"resp_1\",\"status\":\"failed\","
        + "\"error\":{\"code\":\"rate_limit_exceeded\",\"message\":\"Rate limit is exceeded. Try again later.\"}}}\n\n";

    private sealed class FakeUpstream : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Respond { get; set; } = () => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Respond());
    }

    private static Configuration CreateConfiguration() => new()
    {
        Providers = new Dictionary<string, Configuration.ProviderConfiguration>
        {
            ["foundry"] = ProviderSupportTests.Provider(
                ProviderType.AzureFoundry,
                "https://res.services.ai.azure.com",
                ProviderSupportTests.Model("foundry-claude", "claude-sonnet-5-5", ApiProtocol.Anthropic),
                ProviderSupportTests.Model("gpt-chat", "gpt-6-luna"),
                ProviderSupportTests.Model("gpt-bridge", "gpt-6.1-sol")),
            ["anthropic"] = ProviderSupportTests.Provider(
                ProviderType.Anthropic,
                "https://api.anthropic.com",
                ProviderSupportTests.Model("claude-sonnet-5-5")),
            ["openai"] = ProviderSupportTests.Provider(
                ProviderType.OpenAI,
                "https://api.openai.com",
                ProviderSupportTests.Model("gpt-openai"))
        },
        ReasoningByModel = new Dictionary<string, ModelReasoningOptions>
        {
            ["gpt-bridge"] = new() { Effort = "medium", ChatToolsMode = "BridgeToResponses", SupportsNone = false }
        }
    };

    private static async Task<(WebApplication App, HttpClient Client, FakeUpstream Upstream)> StartAsync()
    {
        FakeUpstream upstream = new();
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        Program.ConfigureServices(builder.Services, CreateConfiguration());
        builder.Services.AddHttpClient(ProviderClientRegistry.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => upstream)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        WebApplication app = builder.Build();
        Program.ConfigurePipeline(app);
        await app.StartAsync();
        return (app, app.GetTestClient(), upstream);
    }

    private static string RequestJson(string path, string model, bool withTools, bool stream)
    {
        string streamField = stream ? ",\"stream\":true" : string.Empty;
        if (path == "/v1/responses")
            return $$"""{"model":"{{model}}","input":"hi"{{streamField}}}""";

        if (path.StartsWith("/v1/messages", StringComparison.Ordinal))
        {
            string tools = withTools
                ? ""","tools":[{"name":"lookup","input_schema":{"type":"object","properties":{"q":{"type":"integer"}}}}]"""
                : string.Empty;
            return $$"""{"model":"{{model}}","max_tokens":100,"messages":[{"role":"user","content":"hi"}]{{tools}}{{streamField}}}""";
        }

        string chatTools = withTools
            ? ""","tools":[{"type":"function","function":{"name":"lookup","parameters":{"type":"object","properties":{"q":{"type":"integer"}}}}}]"""
            : string.Empty;
        return $$"""{"model":"{{model}}","messages":[{"role":"user","content":"hi"}]{{chatTools}}{{streamField}}}""";
    }

    /// <summary>"date:20"은 지금부터 20초 뒤(음수면 이전)의 RFC 1123 날짜, 그 밖은 값 그대로, null은 헤더 없음이다.</summary>
    private static string? ResolveRetryAfter(string? spec)
        => spec is not null && spec.StartsWith("date:", StringComparison.Ordinal)
            ? DateTimeOffset.UtcNow.AddSeconds(int.Parse(spec["date:".Length..])).ToString("R", System.Globalization.CultureInfo.InvariantCulture)
            : spec;

    /// <summary>한도 초과를 돌려주는 가짜 upstream을 두고 요청을 보낸 응답을 받는다. 스트림 시작 전 한도 초과 경우(Responses 우회 스트림)는 200 SSE로 응답한다.</summary>
    private static async Task<HttpResponseMessage> SendRateLimitedAsync(
        string path,
        string model,
        bool withTools,
        bool stream,
        string? retryAfter)
    {
        (WebApplication app, HttpClient client, FakeUpstream upstream) = await StartAsync();
        await using (app)
        {
            bool earlyFailure = model == "gpt-bridge" && withTools && stream && path != "/v1/responses";
            upstream.Respond = () =>
            {
                HttpResponseMessage response = earlyFailure
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(EarlyFailureEvent, Encoding.UTF8, "text/event-stream") }
                    : new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent("""{"error":{"message":"slow down","type":"rate_limit_error"}}""", Encoding.UTF8, "application/json")
                    };
                if (retryAfter is not null)
                    response.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
                return response;
            };

            HttpRequestMessage request = new(HttpMethod.Post, path)
            {
                Content = new StringContent(RequestJson(path, model, withTools, stream), Encoding.UTF8, "application/json")
            };
            request.Headers.Add("anthropic-version", "2023-06-01");
            HttpResponseMessage result = await client.SendAsync(request);
            await result.Content.LoadIntoBufferAsync();
            return result;
        }
    }

    private static void AssertRetryAfter(HttpResponseMessage response, string expected)
    {
        Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.IsTrue(response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? values), "Retry-After 헤더가 없다.");
        Assert.AreEqual(expected, Assert.ContainsSingle(values));
    }

    // R01-A1
    [TestMethod]
    [DataRow("/v1/chat/completions", "gpt-chat", false, false)]
    [DataRow("/v1/chat/completions", "gpt-bridge", true, false)]
    [DataRow("/v1/chat/completions", "gpt-bridge", true, true)]
    [DataRow("/v1/responses", "gpt-chat", false, false)]
    [DataRow("/v1/messages", "gpt-chat", false, false)]
    [DataRow("/v1/messages", "foundry-claude", false, false)]
    [DataRow("/v1/messages/count_tokens", "foundry-claude", false, false)]
    [DataRow("/v1/chat/completions", "foundry-claude", false, false)]
    [DataRow("/v1/messages", "gpt-bridge", true, false)]
    [DataRow("/v1/messages", "gpt-bridge", true, true)]
    public async Task AzureRoutes_ShortSecondsRetryAfter_IsRaisedTo60(string path, string model, bool withTools, bool stream)
    {
        using HttpResponseMessage response = await SendRateLimitedAsync(path, model, withTools, stream, "5");

        AssertRetryAfter(response, "60");
    }

    // R01-A2
    [TestMethod]
    [DataRow("date:20")]
    [DataRow("date:-3600")]
    public async Task AzureRoute_ShortDateRetryAfter_IsRaisedTo60(string retryAfter)
    {
        using HttpResponseMessage response = await SendRateLimitedAsync(
            "/v1/chat/completions", "gpt-chat", false, false, ResolveRetryAfter(retryAfter));

        AssertRetryAfter(response, "60");
    }

    // R01-A3
    [TestMethod]
    [DataRow("/v1/chat/completions", "gpt-chat", false, false, "60")]
    [DataRow("/v1/chat/completions", "gpt-chat", false, false, "120")]
    [DataRow("/v1/chat/completions", "gpt-chat", false, false, "99999999999999999999")]
    [DataRow("/v1/chat/completions", "gpt-chat", false, false, "date:3600")]
    [DataRow("/v1/chat/completions", "gpt-bridge", true, true, "99999999999999999999")]
    public async Task AzureRoute_LongRetryAfter_IsKept(string path, string model, bool withTools, bool stream, string retryAfter)
    {
        string upstreamValue = ResolveRetryAfter(retryAfter)!;

        using HttpResponseMessage response = await SendRateLimitedAsync(path, model, withTools, stream, upstreamValue);

        AssertRetryAfter(response, upstreamValue);
    }

    // R01-A4
    [TestMethod]
    [DataRow("/v1/messages", "claude-sonnet-5-5")]
    [DataRow("/v1/chat/completions", "gpt-openai")]
    public async Task NonAzureRoutes_ShortRetryAfter_IsKept(string path, string model)
    {
        using HttpResponseMessage response = await SendRateLimitedAsync(path, model, false, false, "5");

        AssertRetryAfter(response, "5");
    }

    // R01-A5
    [TestMethod]
    [DataRow("/v1/chat/completions", "gpt-chat", false, false)]
    [DataRow("/v1/chat/completions", "gpt-bridge", true, false)]
    [DataRow("/v1/chat/completions", "gpt-bridge", true, true)]
    [DataRow("/v1/responses", "gpt-chat", false, false)]
    [DataRow("/v1/messages", "gpt-chat", false, false)]
    [DataRow("/v1/messages", "foundry-claude", false, false)]
    [DataRow("/v1/messages/count_tokens", "foundry-claude", false, false)]
    [DataRow("/v1/chat/completions", "foundry-claude", false, false)]
    [DataRow("/v1/messages", "gpt-bridge", true, false)]
    [DataRow("/v1/messages", "gpt-bridge", true, true)]
    public async Task AzureRoutes_MissingRetryAfter_Is60(string path, string model, bool withTools, bool stream)
    {
        using HttpResponseMessage response = await SendRateLimitedAsync(path, model, withTools, stream, null);

        AssertRetryAfter(response, "60");
    }

    // R01-A6
    [TestMethod]
    [DataRow("-5")]
    [DataRow("1.5")]
    [DataRow("soon")]
    public async Task AzureRoute_UnreadableRetryAfter_Is60(string retryAfter)
    {
        using HttpResponseMessage response = await SendRateLimitedAsync(
            "/v1/chat/completions", "gpt-chat", false, false, retryAfter);

        AssertRetryAfter(response, "60");
    }

    // R01-A7
    [TestMethod]
    [DataRow("/v1/messages", "claude-sonnet-5-5")]
    [DataRow("/v1/chat/completions", "gpt-openai")]
    public async Task NonAzureRoutes_MissingRetryAfter_StaysMissing(string path, string model)
    {
        using HttpResponseMessage response = await SendRateLimitedAsync(path, model, false, false, null);

        Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.IsFalse(response.Headers.Contains("Retry-After"));
    }
}
