using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Biz.Bizadm.ModelRouter.Server;
using Biz.Bizadm.ModelRouter.Server.Models.Provider;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Biz.Bizadm.ModelRouter.Tests;

/// <summary>가짜 upstream이 받은 요청. <see cref="Json"/>은 본문이 JSON 객체일 때만 있다.</summary>
internal sealed record UpstreamRequest(Uri Uri, string Body, JsonObject? Json)
{
    public string Path => Uri.AbsolutePath;

    public bool Stream => Json?["stream"] is JsonValue value && value.TryGetValue(out bool stream) && stream;
}

internal sealed class UsageFakeUpstream : HttpMessageHandler
{
    public Func<UpstreamRequest, HttpResponseMessage> Respond { get; set; } = UpstreamResponses.Default();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        JsonObject? json = null;
        try
        {
            json = JsonNode.Parse(body) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return Respond(new UpstreamRequest(request.RequestUri!, body, json));
    }
}

internal sealed record LogRecord(string Category, LogLevel Level, string Message);

/// <summary>기록을 목록에 모으는 <see cref="ILoggerProvider"/>.</summary>
internal sealed class ListLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<LogRecord> _records = new();

    public IReadOnlyList<LogRecord> Records => _records.ToArray();

    public ILogger CreateLogger(string categoryName) => new ListLogger(categoryName, _records);

    public void Dispose()
    {
    }

    private sealed class ListLogger(string category, ConcurrentQueue<LogRecord> records) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => records.Enqueue(new LogRecord(category, logLevel, formatter(state, exception)));
    }
}

/// <summary>
/// 서버 전체(<c>UseTestServer</c>, <c>Program.ConfigureServices</c>, 가짜 upstream, <c>Program.ConfigurePipeline</c>)를 띄운다.
/// <c>EndToEndTests.StartAsync</c>와 같은 방식에 전송 설정과 단가를 넣고, 로그는 목록에 모은다.
/// </summary>
internal sealed class UsageTestHost : IAsyncDisposable
{
    public const string AnthropicVersion = "2023-06-01";

    private readonly FakeOtlpReceiver? _receiver;
    private int _appDisposed;

    private UsageTestHost(WebApplication app, UsageFakeUpstream upstream, ListLoggerProvider logs, FakeOtlpReceiver? receiver)
    {
        App = app;
        Client = app.GetTestClient();
        Upstream = upstream;
        Logs = logs;
        _receiver = receiver;
    }

    public WebApplication App { get; }

    public HttpClient Client { get; }

    public UsageFakeUpstream Upstream { get; }

    public ListLoggerProvider Logs { get; }

    /// <summary>
    /// <paramref name="endpoint"/>가 null이면 <c>Telemetry</c>가 없는 설정이다.
    /// <paramref name="receiver"/>를 주면 이 서버를 닫을 때 그 수신 서버를 먼저 닫아, 응답하지 않는 수신 서버 때문에 닫는 시간이 늘지 않게 한다.
    /// </summary>
    public static async Task<UsageTestHost> StartAsync(
        string? endpoint,
        int? exportIntervalSeconds = null,
        FakeOtlpReceiver? receiver = null,
        Action<Configuration>? configure = null)
    {
        UsageFakeUpstream upstream = new();
        ListLoggerProvider logs = new();

        Configuration configuration = CreateConfiguration();
        if (endpoint is not null)
        {
            configuration.Telemetry = new Configuration.TelemetryConfiguration
            {
                Endpoint = endpoint,
                ExportIntervalSeconds = exportIntervalSeconds
            };
        }
        configure?.Invoke(configuration);

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        Program.ConfigureServices(builder.Services, configuration);
        builder.Services.AddHttpClient(ProviderClientRegistry.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => upstream)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        WebApplication app = builder.Build();
        Program.ConfigurePipeline(app);
        await app.StartAsync();
        return new UsageTestHost(app, upstream, logs, receiver);
    }

    /// <summary><c>EndToEndTests.CreateConfiguration</c>와 같은 네 모델에 단가를 붙인 설정.</summary>
    public static Configuration CreateConfiguration()
    {
        // 단가: claude-sonnet-5-5는 다섯 종류 모두(R01-A8), foundry-claude는 출력만(R01-A10), 나머지는 단가 없음(R01-A9).
        Configuration.ProviderModelConfiguration foundryClaude = ProviderSupportTests.Model("foundry-claude", "claude-sonnet-5-5", ApiProtocol.Anthropic);
        foundryClaude.Pricing = new Configuration.PricingConfiguration { Output = 10m };
        Configuration.ProviderModelConfiguration claude = ProviderSupportTests.Model("claude-sonnet-5-5");
        claude.Pricing = new Configuration.PricingConfiguration
        {
            Input = 3m,
            Output = 15m,
            CacheRead = 0.3m,
            CacheCreation5m = 3.75m,
            CacheCreation1h = 6m
        };

        return new Configuration
        {
            Providers = new Dictionary<string, Configuration.ProviderConfiguration>
            {
                ["foundry"] = ProviderSupportTests.Provider(
                    ProviderType.AzureFoundry,
                    "https://res.services.ai.azure.com",
                    foundryClaude,
                    ProviderSupportTests.Model("gpt-chat", "gpt-6-luna"),
                    ProviderSupportTests.Model("gpt-bridge", "gpt-6.1-sol")),
                ["anthropic"] = ProviderSupportTests.Provider(
                    ProviderType.Anthropic,
                    "https://api.anthropic.com",
                    claude)
            },
            ReasoningByModel = new Dictionary<string, ModelReasoningOptions>
            {
                ["gpt-bridge"] = new() { Effort = "medium", ChatToolsMode = "BridgeToResponses", SupportsNone = false }
            }
        };
    }

    public Task<HttpResponseMessage> PostAsync(string path, string json)
    {
        HttpRequestMessage request = new(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        if (path.StartsWith("/v1/messages", StringComparison.Ordinal))
            request.Headers.Add("anthropic-version", AnthropicVersion);
        return Client.SendAsync(request);
    }

    /// <summary>요청을 보내고 응답 본문을 끝까지 읽어 상태 코드와 본문 바이트를 돌려준다.</summary>
    public async Task<(HttpStatusCode Status, byte[] Body)> PostAndReadAsync(string path, string json)
    {
        using HttpResponseMessage response = await PostAsync(path, json);
        return (response.StatusCode, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>TestServer는 원격 IP를 채우지 않으므로, 원격 IP를 넣어 요청을 보낸다.</summary>
    public async Task<(int Status, string Body)> PostFromAsync(string path, string json, IPAddress remoteIp)
    {
        HttpContext context = await App.GetTestServer().SendAsync(httpContext =>
        {
            httpContext.Connection.RemoteIpAddress = remoteIp;
            httpContext.Request.Method = HttpMethods.Post;
            httpContext.Request.Path = path;
            httpContext.Request.ContentType = "application/json";
            httpContext.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        });
        using StreamReader reader = new(context.Response.Body, Encoding.UTF8);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    /// <summary><c>app.Services</c>의 <c>MeterProvider</c>로 지표를 바로 내보낸다. 없으면 false.</summary>
    public bool Flush()
    {
        OpenTelemetry.Metrics.MeterProvider? provider = App.Services.GetService<OpenTelemetry.Metrics.MeterProvider>();
        return provider is not null && OpenTelemetry.Metrics.MeterProviderExtensions.ForceFlush(provider);
    }

    /// <summary>서버를 정상 종료한다(<c>StopAsync</c> 뒤 <c>DisposeAsync</c>). 두 번 불러도 한 번만 한다.</summary>
    public async Task StopAndDisposeAppAsync()
    {
        if (Interlocked.Exchange(ref _appDisposed, 1) != 0)
            return;

        await App.StopAsync();
        await App.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (_receiver is not null)
            await _receiver.DisposeAsync();
        await StopAndDisposeAppAsync();
    }
}
