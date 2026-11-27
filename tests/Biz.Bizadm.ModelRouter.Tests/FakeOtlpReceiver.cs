using System.IO.Compression;
using System.Net;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;

namespace Biz.Bizadm.ModelRouter.Tests;

/// <summary>가짜 수신 서버가 요청에 응답하는 방식.</summary>
internal enum ReceiverMode
{
    /// <summary>200과 빈 <c>ExportMetricsServiceResponse</c>.</summary>
    Normal,

    /// <summary>500.</summary>
    Error,

    /// <summary>요청을 받고 응답하지 않는다.</summary>
    NoResponse,

    /// <summary>지정한 시간 뒤 200.</summary>
    Delayed
}

/// <summary>받은 지표 포인트 하나(데이터 형식이 Sum이고 시간성이 델타인 것만).</summary>
internal sealed record ReceivedPoint(string Metric, string? User, string? Model, string? Type, double Value);

/// <summary>
/// 받는 쪽(Biz.Bizadm.ClaudeTokenUsage)을 흉내 내는 가짜 OTLP/HTTP 수신 서버(T01_02 단계 9).
/// Kestrel을 <c>127.0.0.1</c>의 빈 포트로 띄워 <c>POST /v1/metrics</c>만 받고, 다른 경로에는 404를 돌려준다.
/// </summary>
internal sealed class FakeOtlpReceiver : IAsyncDisposable
{
    public const string TokenMetric = "claude_code.token.usage";
    public const string CostMetric = "claude_code.cost.usage";

    private readonly WebApplication _app;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<ReceivedPoint> _points = new();
    private readonly object _gate = new();
    private int _requestCount;
    private int _disposed;

    private FakeOtlpReceiver(WebApplication app, string baseUrl, ReceiverMode mode, TimeSpan delay)
    {
        _app = app;
        BaseUrl = baseUrl;
        Mode = mode;
        Delay = delay;
    }

    /// <summary>끝에 <c>/</c>가 있는 주소. 설정의 <c>Telemetry.Endpoint</c>로 쓴다.</summary>
    public string BaseUrl { get; }

    /// <summary>다음 요청부터 적용된다.</summary>
    public ReceiverMode Mode { get; set; }

    /// <summary><see cref="ReceiverMode.Delayed"/>에서 응답하기 전에 기다리는 시간.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary><c>/v1/metrics</c>로 받은 요청 수(응답하지 않은 요청 포함).</summary>
    public int RequestCount => Volatile.Read(ref _requestCount);

    /// <summary><see cref="BaseUrl"/>의 호스트와 포트(<c>127.0.0.1:12345</c>). 전송 실패 기록을 이 서버 것으로 가를 때 쓴다.</summary>
    public string HostAndPort
    {
        get
        {
            Uri uri = new(BaseUrl);
            return $"{uri.Host}:{uri.Port}";
        }
    }

    public static async Task<FakeOtlpReceiver> StartAsync(ReceiverMode mode = ReceiverMode.Normal, TimeSpan? delay = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

        WebApplication app = builder.Build();
        FakeOtlpReceiver? receiver = null;
        app.Run(context => receiver!.HandleAsync(context));
        await app.StartAsync();

        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        receiver = new FakeOtlpReceiver(app, address.TrimEnd('/') + "/", mode, delay ?? TimeSpan.Zero);
        return receiver;
    }

    /// <summary>받은 모든 포인트.</summary>
    public IReadOnlyList<ReceivedPoint> AllPoints
    {
        get
        {
            lock (_gate)
                return _points.ToList();
        }
    }

    /// <summary>그 사용자의 모든 포인트.</summary>
    public IReadOnlyList<ReceivedPoint> PointsFor(string user)
    {
        lock (_gate)
            return _points.Where(point => point.User == user).ToList();
    }

    /// <summary>그 사용자의 토큰 지표 포인트.</summary>
    public IReadOnlyList<ReceivedPoint> TokenPointsFor(string user)
        => PointsFor(user).Where(point => point.Metric == TokenMetric).ToList();

    /// <summary>그 사용자의 비용 지표 포인트.</summary>
    public IReadOnlyList<ReceivedPoint> CostPointsFor(string user)
        => PointsFor(user).Where(point => point.Metric == CostMetric).ToList();

    /// <summary>토큰 지표 포인트를 <c>type</c> 값별로 모아 값을 돌려준다. 같은 종류가 둘 이상이면 합친다.</summary>
    public Dictionary<string, double> TokensByType(string user)
        => TokenPointsFor(user)
            .GroupBy(point => point.Type ?? string.Empty)
            .ToDictionary(group => group.Key, group => group.Sum(point => point.Value));

    /// <summary>그 사용자의 포인트가 하나라도 올 때까지 기다린다. 오면 true.</summary>
    public async Task<bool> WaitForPointsAsync(string user, TimeSpan timeout)
    {
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (PointsFor(user).Count > 0)
                return true;
            await Task.Delay(10);
        }
        return PointsFor(user).Count > 0;
    }

    private async Task HandleAsync(HttpContext context)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || context.Request.Path != "/v1/metrics")
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        Interlocked.Increment(ref _requestCount);

        using MemoryStream raw = new();
        await context.Request.Body.CopyToAsync(raw, context.RequestAborted);
        byte[] body = raw.ToArray();
        if (string.Equals(context.Request.Headers.ContentEncoding, "gzip", StringComparison.OrdinalIgnoreCase))
        {
            using MemoryStream unzipped = new();
            await using GZipStream gzip = new(new MemoryStream(body), CompressionMode.Decompress);
            await gzip.CopyToAsync(unzipped);
            body = unzipped.ToArray();
        }

        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping.Token);
        try
        {
            switch (Mode)
            {
                case ReceiverMode.Error:
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    return;

                case ReceiverMode.NoResponse:
                    await Task.Delay(Timeout.Infinite, linked.Token);
                    return;

                case ReceiverMode.Delayed:
                    await Task.Delay(Delay, linked.Token);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        Collect(ExportMetricsServiceRequest.Parser.ParseFrom(body));
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/x-protobuf";
        await context.Response.Body.WriteAsync(new ExportMetricsServiceResponse().ToByteArray());
    }

    private void Collect(ExportMetricsServiceRequest request)
    {
        List<ReceivedPoint> received = new();
        foreach (ResourceMetrics resource in request.ResourceMetrics)
        {
            foreach (ScopeMetrics scope in resource.ScopeMetrics)
            {
                foreach (Metric metric in scope.Metrics)
                {
                    if (metric.DataCase != Metric.DataOneofCase.Sum
                        || metric.Sum.AggregationTemporality != AggregationTemporality.Delta)
                        continue;

                    foreach (NumberDataPoint point in metric.Sum.DataPoints)
                    {
                        double value = point.ValueCase == NumberDataPoint.ValueOneofCase.AsInt ? point.AsInt : point.AsDouble;
                        received.Add(new ReceivedPoint(
                            metric.Name,
                            Attribute(point, "user.id"),
                            Attribute(point, "model"),
                            Attribute(point, "type"),
                            value));
                    }
                }
            }
        }

        lock (_gate)
            _points.AddRange(received);
    }

    private static string? Attribute(NumberDataPoint point, string key)
        => point.Attributes.FirstOrDefault(attribute => attribute.Key == key)?.Value?.StringValue;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // 응답하지 않는 요청이 남아 있어도 바로 끝나도록 먼저 기다리는 쪽을 깨운다.
        _stopping.Cancel();
        using CancellationTokenSource stopTimeout = new(TimeSpan.FromSeconds(2));
        try
        {
            await _app.StopAsync(stopTimeout.Token);
        }
        catch (OperationCanceledException)
        {
        }
        await _app.DisposeAsync();
        _stopping.Dispose();
    }
}
