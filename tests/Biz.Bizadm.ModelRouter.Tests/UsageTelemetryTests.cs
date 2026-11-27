using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Metrics;
using static Biz.Bizadm.ModelRouter.Tests.UpstreamResponses;
using static Biz.Bizadm.ModelRouter.Tests.UsageRequests;

namespace Biz.Bizadm.ModelRouter.Tests;

/// <summary>
/// 서버 전체(라우팅·DI·미들웨어·가짜 upstream)를 거쳐 가짜 수신 서버가 받은 지표를 확인한다(T01_02 단계 9, 검증 방법 표).
/// 지표를 바로 보내야 하는 테스트는 <c>ForceFlush</c> 뒤 수신 서버의 포인트를 본다.
/// 같은 프로세스의 모든 지표 공급자가 같은 이름의 <c>Meter</c>를 듣고 로그 로거도 프로세스 전체 이벤트를 받으므로, 순서대로만 돌리고 테스트마다 다른 사용자 값을 쓴다.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class UsageTelemetryTests
{
    public TestContext TestContext { get; set; } = null!;

    private const string Chat = "/v1/chat/completions";
    private const string Responses = "/v1/responses";
    private const string Messages = "/v1/messages";

    /// <summary>수신 서버와 그곳으로 보내는 서버를 한 쌍으로 묶는다. 닫을 때 수신 서버를 먼저 닫는다(<see cref="UsageTestHost.DisposeAsync"/>).</summary>
    private sealed class Rig(FakeOtlpReceiver receiver, UsageTestHost host) : IAsyncDisposable
    {
        public FakeOtlpReceiver Receiver { get; } = receiver;

        public UsageTestHost Host { get; } = host;

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    private static async Task<Rig> StartRigAsync(
        ReceiverMode mode = ReceiverMode.Normal,
        int? exportIntervalSeconds = null,
        TimeSpan? delay = null)
    {
        FakeOtlpReceiver receiver = await FakeOtlpReceiver.StartAsync(mode, delay);
        UsageTestHost host = await UsageTestHost.StartAsync(receiver.BaseUrl, exportIntervalSeconds, receiver);
        host.Upstream.Respond = UpstreamResponses.Default();
        return new Rig(receiver, host);
    }

    /// <summary>그 사용자의 토큰 포인트가 네 종류 한 점씩이고 값이 기대와 같다.</summary>
    private static void AssertTokens(
        FakeOtlpReceiver receiver,
        string user,
        string model,
        long input,
        long output,
        long cacheRead,
        long cacheCreation)
    {
        IReadOnlyList<ReceivedPoint> points = receiver.TokenPointsFor(user);
        Assert.AreEqual(4, points.Count, "토큰 포인트는 네 종류 한 점씩이다.");
        foreach (ReceivedPoint point in points)
            Assert.AreEqual(model, point.Model, $"type={point.Type}의 model");

        Dictionary<string, double> byType = receiver.TokensByType(user);
        Assert.AreEqual(4, byType.Count, "토큰 종류가 네 개다.");
        Assert.AreEqual(input, byType["input"], "input");
        Assert.AreEqual(output, byType["output"], "output");
        Assert.AreEqual(cacheRead, byType["cacheRead"], "cacheRead");
        Assert.AreEqual(cacheCreation, byType["cacheCreation"], "cacheCreation");
    }

    private static async Task<HttpStatusCode> SendAsync(UsageTestHost host, string path, string body)
    {
        (HttpStatusCode status, _) = await host.PostAndReadAsync(path, body);
        return status;
    }

    // ---------- R01-A1 ----------

    // 입력 경로와 응답 처리 방식(그대로 복사, 변환, Responses 우회)의 조합 일곱 개 × 스트림 여부 둘에서 토큰 지표가 upstream 사용량과 같다.
    [TestMethod]
    [DataRow(1, false)]
    [DataRow(1, true)]
    [DataRow(2, false)]
    [DataRow(2, true)]
    [DataRow(3, false)]
    [DataRow(3, true)]
    [DataRow(4, false)]
    [DataRow(4, true)]
    [DataRow(5, false)]
    [DataRow(5, true)]
    [DataRow(6, false)]
    [DataRow(6, true)]
    [DataRow(7, false)]
    [DataRow(7, true)]
    public async Task Usage_ArrivesForEveryPathAndStreamMode(int combo, bool stream)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a1");
        UsageRequests.Combo c = ComboOf(combo);

        HttpStatusCode status = await SendAsync(rig.Host, c.Path, Build(c, user, stream, includeUsage: stream));
        rig.Host.Flush();

        Assert.AreEqual(HttpStatusCode.OK, status);
        AssertTokens(rig.Receiver, user, c.Model, input: 100, output: 20, cacheRead: 30, cacheCreation: 0);
    }

    // ---------- R01-A2 ----------

    // upstream 오류, 사용량 없는 200, 사용량 조각 없는 스트림에서는 그 요청의 포인트가 오지 않는다.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    public async Task NoUsage_DoesNotArrive(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a2");
        (Func<UpstreamRequest, HttpResponseMessage> respond, bool stream, HttpStatusCode expectedStatus) = row switch
        {
            1 => (_ => Json("""{"error":{"message":"bad request","type":"invalid_request_error"}}""", HttpStatusCode.BadRequest), false, HttpStatusCode.BadRequest),
            2 => (_ => Json(ChatJson(null)), false, HttpStatusCode.OK),
            3 => ((Func<UpstreamRequest, HttpResponseMessage>)(_ => Sse(ChatStream(null))), true, HttpStatusCode.OK),
            _ => ((Func<UpstreamRequest, HttpResponseMessage>)(_ => Sse(AnthropicStreamWithoutUsage())), true, HttpStatusCode.OK)
        };
        rig.Host.Upstream.Respond = respond;

        // 4번은 Anthropic 스트림이라 /v1/messages로 보낸다.
        HttpStatusCode status = row == 4
            ? await SendAsync(rig.Host, Messages, Build(Messages, "claude-sonnet-5-5", user, stream))
            : await SendAsync(rig.Host, Chat, Build(Chat, "gpt-chat", user, stream));
        rig.Host.Flush();

        Assert.AreEqual(expectedStatus, status);
        Assert.AreEqual(0, rig.Receiver.PointsFor(user).Count);
    }

    // ---------- R01-A3 ----------

    // 요청이 끝난 뒤 내보내기 주기(2초) 안에 포인트가 온다. ForceFlush는 부르지 않는다. 0.5초는 전송과 해석 여유다.
    [TestMethod]
    public async Task Usage_ArrivesWithinExportInterval()
    {
        await using Rig rig = await StartRigAsync(exportIntervalSeconds: 2);
        string user = NewUser("a3");

        HttpStatusCode status = await SendAsync(rig.Host, Chat, Build(Chat, "gpt-chat", user));
        Stopwatch stopwatch = Stopwatch.StartNew();
        bool arrived = await rig.Receiver.WaitForPointsAsync(user, TimeSpan.FromSeconds(6));
        TimeSpan elapsed = stopwatch.Elapsed;

        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.IsTrue(arrived, "6초가 지나도 포인트가 오지 않았다.");
        TestContext.WriteLine($"[측정] 응답을 다 읽은 뒤 포인트가 올 때까지 {elapsed.TotalSeconds:F3}초");
        Assert.IsLessThanOrEqualTo(2.5, elapsed.TotalSeconds, $"응답을 다 읽은 뒤 {elapsed.TotalSeconds:F2}초 만에 왔다.");
    }

    // ---------- R01-A4 ----------

    // 형식마다 upstream 사용량의 네 종류 대응이 C01-E2와 같다(캐시 생성은 두 보관 시간의 합).
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task TokenTypes_MapPerFormat(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a4");

        if (row == 1)
        {
            rig.Host.Upstream.Respond = _ => Json(AnthropicJson(
                """{"input_tokens":10,"output_tokens":5,"cache_read_input_tokens":7,"cache_creation_input_tokens":9}"""));
            await SendAsync(rig.Host, Messages, Build(Messages, "claude-sonnet-5-5", user));
            rig.Host.Flush();
            AssertTokens(rig.Receiver, user, "claude-sonnet-5-5", input: 10, output: 5, cacheRead: 7, cacheCreation: 9);
        }
        else
        {
            rig.Host.Upstream.Respond = _ => Json(ChatJson(
                """{"prompt_tokens":50,"completion_tokens":4,"prompt_tokens_details":{"cached_tokens":20}}"""));
            await SendAsync(rig.Host, Chat, Build(Chat, "gpt-chat", user));
            rig.Host.Flush();
            AssertTokens(rig.Receiver, user, "gpt-chat", input: 30, output: 4, cacheRead: 20, cacheCreation: 0);
        }
    }

    // ---------- R01-A5 ----------

    // 본문의 사용자 값이 지표의 user.id다(OpenAI 형식 user, Anthropic 형식 metadata.user_id).
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task BodyUser_IsUserId(int row)
    {
        await using Rig rig = await StartRigAsync();
        (string path, string model, string user) = row == 1
            ? (Chat, "gpt-chat", "alice-a5")
            : (Messages, "claude-sonnet-5-5", "bob-a5");

        await SendAsync(rig.Host, path, Build(path, model, user));
        rig.Host.Flush();

        Assert.AreEqual(4, rig.Receiver.TokenPointsFor(user).Count);
        Assert.IsTrue(rig.Receiver.AllPoints.All(point => point.User == user), "받은 모든 포인트의 user.id가 본문의 사용자 값이다.");
    }

    // ---------- R01-A6 ----------

    // 본문에 사용자 값이 없으면 연결의 원격 IP 주소가 user.id다. TestServer.SendAsync로 원격 IP를 10.1.2.3으로 넣는다.
    [TestMethod]
    public async Task NoBodyUser_IsRemoteIp()
    {
        await using Rig rig = await StartRigAsync();

        (int status, _) = await rig.Host.PostFromAsync(Chat, Build(Chat, "gpt-chat", null), IPAddress.Parse("10.1.2.3"));
        rig.Host.Flush();

        Assert.AreEqual(200, status);
        Assert.AreEqual(4, rig.Receiver.TokenPointsFor("10.1.2.3").Count);
        Assert.IsTrue(rig.Receiver.AllPoints.All(point => point.User == "10.1.2.3"));
    }

    // ---------- R01-A7 ----------

    // model은 effort 접미사도 upstream 모델 이름도 아닌 설정의 Name이다.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task Model_IsConfiguredName(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a7");
        (string path, string requestModel, string expectedModel) = row == 1
            ? (Chat, "gpt-chat-high", "gpt-chat")
            : (Messages, "foundry-claude", "foundry-claude");

        HttpStatusCode status = await SendAsync(rig.Host, path, Build(path, requestModel, user));
        rig.Host.Flush();

        Assert.AreEqual(HttpStatusCode.OK, status);
        IReadOnlyList<ReceivedPoint> points = rig.Receiver.PointsFor(user);
        Assert.AreNotEqual(0, points.Count);
        Assert.IsTrue(points.All(point => point.Model == expectedModel), $"model이 {expectedModel}이 아닌 포인트가 있다.");
    }

    // ---------- R01-A8, A27, A28 ----------

    // 다섯 단가 종류 모두: 0.003 + 0.03 + 0.0009 + 0.00375 + 0.018 = 0.05565
    [TestMethod]
    public async Task Cost_AllPrices()
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a8");
        rig.Host.Upstream.Respond = _ => Json(AnthropicJson(
            """{"input_tokens":1000,"output_tokens":2000,"cache_read_input_tokens":3000,"cache_creation_input_tokens":4000,"cache_creation":{"ephemeral_5m_input_tokens":1000,"ephemeral_1h_input_tokens":3000}}"""));

        await SendAsync(rig.Host, Messages, Build(Messages, "claude-sonnet-5-5", user));
        rig.Host.Flush();

        IReadOnlyList<ReceivedPoint> cost = rig.Receiver.CostPointsFor(user);
        Assert.AreEqual(1, cost.Count, "비용 포인트가 하나다.");
        Assert.AreEqual(0.05565, cost[0].Value, 1e-12);
        Assert.AreEqual("claude-sonnet-5-5", cost[0].Model);
    }

    // 단가가 없는 모델: 토큰 포인트 네 개, 비용 포인트 없음.
    [TestMethod]
    public async Task Cost_NoPricing_NotSent()
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a9");

        await SendAsync(rig.Host, Chat, Build(Chat, "gpt-chat", user));
        rig.Host.Flush();

        Assert.AreEqual(4, rig.Receiver.TokenPointsFor(user).Count);
        Assert.AreEqual(0, rig.Receiver.CostPointsFor(user).Count);
    }

    // 단가가 출력(10)만 있는 모델: 500 × 10 ÷ 1,000,000 = 0.005
    [TestMethod]
    public async Task Cost_PartialPricing()
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a10");
        rig.Host.Upstream.Respond = _ => Json(AnthropicJson("""{"input_tokens":1000,"output_tokens":500}"""));

        await SendAsync(rig.Host, Messages, Build(Messages, "foundry-claude", user));
        rig.Host.Flush();

        IReadOnlyList<ReceivedPoint> cost = rig.Receiver.CostPointsFor(user);
        Assert.AreEqual(1, cost.Count);
        Assert.AreEqual(0.005, cost[0].Value, 1e-12);
        Assert.AreEqual("foundry-claude", cost[0].Model);
    }

    // 5분·1시간 보관 캐시 생성: 비용은 단가를 따로 적용하고(0.00375 + 0.018), 토큰 지표의 캐시 생성은 두 수의 합이다.
    [TestMethod]
    public async Task Cost_SplitCacheRetention()
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a27");
        rig.Host.Upstream.Respond = _ => Json(AnthropicJson(
            """{"input_tokens":0,"output_tokens":0,"cache_read_input_tokens":0,"cache_creation_input_tokens":4000,"cache_creation":{"ephemeral_5m_input_tokens":1000,"ephemeral_1h_input_tokens":3000}}"""));

        await SendAsync(rig.Host, Messages, Build(Messages, "claude-sonnet-5-5", user));
        rig.Host.Flush();

        IReadOnlyList<ReceivedPoint> cost = rig.Receiver.CostPointsFor(user);
        Assert.AreEqual(1, cost.Count);
        Assert.AreEqual(0.02175, cost[0].Value, 1e-12);
        Assert.AreEqual(4000, rig.Receiver.TokensByType(user)["cacheCreation"]);
    }

    // 보관 시간별 항목이 없으면 캐시 생성 전부에 5분 보관 단가를 적용한다: 4000 × 3.75 ÷ 1,000,000 = 0.015
    [TestMethod]
    public async Task Cost_NoRetentionBreakdown_Uses5m()
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a28");
        rig.Host.Upstream.Respond = _ => Json(AnthropicJson("""{"cache_creation_input_tokens":4000}"""));

        await SendAsync(rig.Host, Messages, Build(Messages, "claude-sonnet-5-5", user));
        rig.Host.Flush();

        IReadOnlyList<ReceivedPoint> cost = rig.Receiver.CostPointsFor(user);
        Assert.AreEqual(1, cost.Count);
        Assert.AreEqual(0.015, cost[0].Value, 1e-12);
    }

    // ---------- R01-A11 ----------

    // 전송 설정이 없으면 요청은 정상 처리되고, 내보내기와 연결을 만드는 구성 요소(MeterProvider)가 없다.
    [TestMethod]
    public async Task NoEndpoint_ServesAndRegistersNoExporter()
    {
        await using UsageTestHost host = await UsageTestHost.StartAsync(endpoint: null);
        host.Upstream.Respond = UpstreamResponses.Default();

        HttpStatusCode status = await SendAsync(host, Chat, Build(Chat, "gpt-chat", NewUser("a11")));

        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.IsNull(host.App.Services.GetService<MeterProvider>());
    }

    // ---------- R01-A12 ----------

    // 전송이 실패하면 서버 로그에 그 수신 서버 주소가 든 경고 이상 기록이 남는다.
    // 오류 모드(500)는 ForceFlush가 끝난 뒤 바로, 무응답 모드는 전송 시간 제한(10초)이 지난 뒤(9초 안에는 없고 15초 안에 생김).
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task ExportFailure_IsLogged(int row)
    {
        await using Rig rig = await StartRigAsync(row == 1 ? ReceiverMode.Error : ReceiverMode.NoResponse);
        string user = NewUser("a12");
        string address = rig.Receiver.HostAndPort;

        List<LogRecord> Failures() => rig.Host.Logs.Records
            .Where(record => record.Category.EndsWith("OtlpExportFailureLogger", StringComparison.Ordinal)
                             && record.Level >= LogLevel.Warning
                             && record.Message.Contains(address, StringComparison.Ordinal))
            .ToList();

        await SendAsync(rig.Host, Chat, Build(Chat, "gpt-chat", user));

        if (row == 1)
        {
            rig.Host.Flush();

            Assert.IsGreaterThanOrEqualTo(1, Failures().Count, "오류 응답 뒤 실패 기록이 없다.");
            Assert.IsGreaterThanOrEqualTo(1, rig.Receiver.RequestCount, "수신 서버가 요청을 받지 못했다.");
            return;
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        Task flush = Task.Run(() => rig.Host.Flush());
        TimeSpan quietTarget = TimeSpan.FromSeconds(8.8);
        TimeSpan lastQuietCheck = TimeSpan.Zero;
        while (stopwatch.Elapsed < quietTarget)
        {
            double remainingMs = (quietTarget - stopwatch.Elapsed).TotalMilliseconds;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(remainingMs, 0, 1000)));
            TimeSpan checkedAt = stopwatch.Elapsed;
            int count = Failures().Count;
            if (stopwatch.Elapsed <= TimeSpan.FromSeconds(9))
            {
                Assert.AreEqual(0, count, $"{checkedAt.TotalSeconds:F2}초에 이미 실패 기록이 있다.");
                lastQuietCheck = checkedAt;
            }
        }

        TestContext.WriteLine($"[측정] 마지막 실패 기록 0개 단언 시각 {lastQuietCheck.TotalSeconds:F2}초");

        while (Failures().Count == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(1000);

        TestContext.WriteLine($"[측정] 실패 기록 확인 시각 {stopwatch.Elapsed.TotalSeconds:F1}초, 기록 {Failures().Count}개");
        Assert.IsGreaterThanOrEqualTo(1, Failures().Count, $"{stopwatch.Elapsed.TotalSeconds:F1}초가 지나도 실패 기록이 없다.");
        Assert.IsGreaterThanOrEqualTo(1, rig.Receiver.RequestCount, "수신 서버가 요청을 받지 못했다.");
        await flush;
    }

    // ---------- R01-A13, A25 ----------

    /// <summary>켠 서버(수신 서버 무응답, 주기 1초)와 끈 서버가 같은 upstream 응답을 받아 클라이언트에게 돌려주는 응답을 모아 비교한다.</summary>
    private static async Task<(HttpResponseMessage On, byte[] OnBody, HttpResponseMessage Off, byte[] OffBody, IAsyncDisposable Cleanup)> SendToBothAsync(
        int combo,
        bool stream,
        bool withHeaders)
    {
        Rig onRig = await StartRigAsync(ReceiverMode.NoResponse, exportIntervalSeconds: 1);
        UsageTestHost offHost = await UsageTestHost.StartAsync(endpoint: null);
        CleanupPair cleanup = new(onRig, offHost);
        try
        {
            onRig.Host.Upstream.Respond = UpstreamResponses.Default(withHeaders);
            offHost.Upstream.Respond = UpstreamResponses.Default(withHeaders);

            // 1. 켠 서버에 요청 하나를 보내고 1.5초 기다려 전송이 걸린 상태를 만든다.
            HttpStatusCode first = await SendAsync(onRig.Host, Chat, Build(Chat, "gpt-chat", NewUser("hang")));
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            Assert.AreEqual(HttpStatusCode.OK, first);
            Assert.IsGreaterThanOrEqualTo(1, onRig.Receiver.RequestCount, "전송이 걸린 상태가 만들어지지 않았다.");

            // 2. 같은 요청을 두 서버에 보낸다.
            UsageRequests.Combo c = ComboOf(combo);
            string body = Build(c, NewUser("a13"), stream, includeUsage: stream);
            HttpResponseMessage on = await onRig.Host.PostAsync(c.Path, body);
            byte[] onBody = await on.Content.ReadAsByteArrayAsync();
            HttpResponseMessage off = await offHost.PostAsync(c.Path, body);
            byte[] offBody = await off.Content.ReadAsByteArrayAsync();

            return (on, onBody, off, offBody, cleanup);
        }
        catch
        {
            await cleanup.DisposeAsync();
            throw;
        }
    }

    private sealed class CleanupPair(Rig rig, UsageTestHost host) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await rig.DisposeAsync();
            await host.DisposeAsync();
        }
    }

    // 전송 주소가 응답하지 않는 동안에도 켠 서버와 끈 서버의 상태 코드가 같고, id·created를 뺀 본문이 같다.
    [TestMethod]
    [DataRow(1, false)]
    [DataRow(1, true)]
    [DataRow(2, false)]
    [DataRow(2, true)]
    [DataRow(3, false)]
    [DataRow(3, true)]
    [DataRow(4, false)]
    [DataRow(4, true)]
    [DataRow(5, false)]
    [DataRow(5, true)]
    [DataRow(6, false)]
    [DataRow(6, true)]
    [DataRow(7, false)]
    [DataRow(7, true)]
    public async Task ClientResponse_SameWithHangingReceiver(int combo, bool stream)
    {
        (HttpResponseMessage on, byte[] onBody, HttpResponseMessage off, byte[] offBody, IAsyncDisposable cleanup) =
            await SendToBothAsync(combo, stream, withHeaders: false);
        await using (cleanup)
        using (on)
        using (off)
        {
            Assert.AreEqual(off.StatusCode, on.StatusCode, "상태 코드");
            Assert.AreEqual(HttpStatusCode.OK, on.StatusCode);
            Assert.AreEqual(off.Content.Headers.ContentType?.MediaType, on.Content.Headers.ContentType?.MediaType, "Content-Type");

            string mediaType = on.Content.Headers.ContentType?.MediaType ?? string.Empty;
            string expected = Normalize(mediaType, Encoding.UTF8.GetString(offBody));
            string actual = Normalize(mediaType, Encoding.UTF8.GetString(onBody));
            Assert.IsFalse(string.IsNullOrEmpty(expected), "비교할 본문이 비어 있다.");
            Assert.AreEqual(expected, actual, "id·created를 뺀 본문");
        }
    }

    // 전송 주소가 응답하지 않는 동안에도 응답 헤더 이름 목록이 같고, X-Request-Id와 Date를 뺀 값이 같다.
    [TestMethod]
    [DataRow(1, false)]
    [DataRow(1, true)]
    [DataRow(2, false)]
    [DataRow(2, true)]
    [DataRow(3, false)]
    [DataRow(3, true)]
    [DataRow(4, false)]
    [DataRow(4, true)]
    [DataRow(5, false)]
    [DataRow(5, true)]
    [DataRow(6, false)]
    [DataRow(6, true)]
    [DataRow(7, false)]
    [DataRow(7, true)]
    public async Task ClientHeaders_SameWithHangingReceiver(int combo, bool stream)
    {
        (HttpResponseMessage on, _, HttpResponseMessage off, _, IAsyncDisposable cleanup) =
            await SendToBothAsync(combo, stream, withHeaders: true);
        await using (cleanup)
        using (on)
        using (off)
        {
            List<KeyValuePair<string, string>> onHeaders = HeaderList(on);
            List<KeyValuePair<string, string>> offHeaders = HeaderList(off);

            CollectionAssert.AreEqual(
                offHeaders.Select(header => header.Key).ToList(),
                onHeaders.Select(header => header.Key).ToList(),
                "헤더 이름 목록. 켠 서버: " + string.Join(", ", onHeaders.Select(header => header.Key)));

            Dictionary<string, string> Comparable(List<KeyValuePair<string, string>> headers) => headers
                .Where(header => !header.Key.Equals("X-Request-Id", StringComparison.OrdinalIgnoreCase)
                                 && !header.Key.Equals("Date", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);

            CollectionAssert.AreEquivalent(Comparable(offHeaders), Comparable(onHeaders), "X-Request-Id·Date를 뺀 헤더 값");
            // Responses 우회 경로(조합 2·7)는 응답을 새로 만들어 upstream 헤더를 옮기지 않는다. 옮기는 경로에서는 비교가 비어 있지 않은지 본다.
            if (combo is not (2 or 7))
                Assert.IsTrue(onHeaders.Any(header => header.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)), "옮겨 쓰는 Retry-After가 있다.");
        }
    }

    private static List<KeyValuePair<string, string>> HeaderList(HttpResponseMessage response)
        => response.Headers.Concat(response.Content.Headers)
            .Select(header => new KeyValuePair<string, string>(header.Key, string.Join(",", header.Value)))
            .OrderBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>본문(스트림은 각 data JSON)에서 이름이 id, created인 속성을 모든 깊이에서 지운 문자열.</summary>
    private static string Normalize(string mediaType, string text)
    {
        if (mediaType != "text/event-stream")
            return StripJson(text);

        StringBuilder builder = new();
        foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
                builder.Append("data: ").Append(StripJson(line[5..].TrimStart())).Append('\n');
            else
                builder.Append(line).Append('\n');
        }
        return builder.ToString();
    }

    private static string StripJson(string text)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(text);
            Strip(node);
            return node?.ToJsonString() ?? text;
        }
        catch (System.Text.Json.JsonException)
        {
            return text;
        }
    }

    private static void Strip(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                obj.Remove("id");
                obj.Remove("created");
                foreach (KeyValuePair<string, JsonNode?> child in obj.ToList())
                    Strip(child.Value);
                break;
            case JsonArray array:
                foreach (JsonNode? child in array)
                    Strip(child);
                break;
        }
    }

    // ---------- R01-A14 ----------

    // 전송 주소가 5초 늦게 응답해도 클라이언트 응답은 늦어지지 않는다(20개 모두 1초 안).
    [TestMethod]
    public async Task ClientResponse_NotDelayedBySlowReceiver()
    {
        await using Rig rig = await StartRigAsync(ReceiverMode.Delayed, exportIntervalSeconds: 1, delay: TimeSpan.FromSeconds(5));

        await SendAsync(rig.Host, Chat, Build(Chat, "gpt-chat", NewUser("a14")));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        Assert.IsGreaterThanOrEqualTo(1, rig.Receiver.RequestCount, "지연 중인 전송이 만들어지지 않았다.");

        List<double> seconds = new();
        for (int i = 0; i < 20; i++)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            (HttpStatusCode status, _) = await rig.Host.PostAndReadAsync(Chat, Build(Chat, "gpt-chat", NewUser("a14")));
            seconds.Add(stopwatch.Elapsed.TotalSeconds);
            Assert.AreEqual(HttpStatusCode.OK, status);
        }

        TestContext.WriteLine("[측정] 20개 응답 시간(초): " + string.Join(", ", seconds.Select(value => value.ToString("F3"))));
        Assert.IsLessThan(1.0, seconds.Max(), "가장 느린 응답: " + string.Join(", ", seconds.Select(value => value.ToString("F3"))));
    }

    // ---------- R01-A16 ----------

    // 내보내기 주기(60초)가 되기 전에 정상 종료해도 그 요청의 지표가 도착한다.
    [TestMethod]
    public async Task Shutdown_FlushesPendingUsage()
    {
        await using Rig rig = await StartRigAsync(exportIntervalSeconds: 60);
        string user = NewUser("a16");

        await SendAsync(rig.Host, Chat, Build(Chat, "gpt-chat", user));
        Assert.AreEqual(0, rig.Receiver.PointsFor(user).Count, "종료 전에는 아직 보내지 않았다.");
        await rig.Host.StopAndDisposeAppAsync();

        Assert.AreEqual(4, rig.Receiver.TokenPointsFor(user).Count);
    }

    // ---------- R01-A20 ----------

    // 끝 표시 없이 본문이 끝난 스트림은 사용량이 들어 있어도 포인트가 오지 않는다.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task StreamCutBeforeEnd_DoesNotArrive(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a20");
        (string path, string model, string sse) = row switch
        {
            1 => (Messages, "claude-sonnet-5-5", AnthropicStart("""{"input_tokens":100,"output_tokens":1,"cache_read_input_tokens":30}""") + AnthropicText()),
            2 => (Chat, "gpt-chat", ChatChunks() + ChatUsageChunk(ChatUsage)),
            _ => (Chat, "claude-sonnet-5-5", AnthropicStart("""{"input_tokens":100,"output_tokens":1,"cache_read_input_tokens":30}""") + AnthropicText()
                + AnthropicDelta("""{"output_tokens":20}"""))
        };
        rig.Host.Upstream.Respond = _ => Sse(sse);

        await SendAsync(rig.Host, path, Build(path, model, user, stream: true, includeUsage: true));
        rig.Host.Flush();

        Assert.AreEqual(0, rig.Receiver.PointsFor(user).Count);
    }

    // ---------- R01-A21 ----------

    // 클라이언트가 include_usage를 켜지 않은 스트림이라도 upstream 응답에 사용량이 있으면 토큰 포인트 네 개가 온다.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task StreamWithoutIncludeUsage_ArrivesWhenUpstreamHasUsage(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a21");
        UsageRequests.Combo c = row == 1 ? ComboOf(3) : ComboOf(2);

        HttpStatusCode status = await SendAsync(rig.Host, c.Path, Build(c, user, stream: true, includeUsage: false));
        rig.Host.Flush();

        Assert.AreEqual(HttpStatusCode.OK, status);
        AssertTokens(rig.Receiver, user, c.Model, input: 100, output: 20, cacheRead: 30, cacheCreation: 0);
    }

    // ---------- R01-A22 ----------

    // 토큰 수 세기 요청은 응답에 input_tokens가 있어도 지표를 보내지 않는다.
    [TestMethod]
    public async Task CountTokens_DoesNotArrive()
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a22");
        rig.Host.Upstream.Respond = _ => Json("""{"input_tokens":12}""");

        HttpStatusCode status = await SendAsync(rig.Host, "/v1/messages/count_tokens", Build("/v1/messages/count_tokens", "claude-sonnet-5-5", user));
        rig.Host.Flush();

        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.AreEqual(0, rig.Receiver.PointsFor(user).Count);
        Assert.AreEqual(0, rig.Receiver.AllPoints.Count);
    }

    // ---------- R01-A26 ----------

    // 전송 주소가 응답하지 않는 동안 정상 종료하면, 남은 지표 때문에 늦어지는 시간이 전송 시간 제한(10초) 이하다.
    [TestMethod]
    public async Task Shutdown_WithHangingReceiver_BoundedDelay()
    {
        await using Rig onRig = await StartRigAsync(ReceiverMode.NoResponse, exportIntervalSeconds: 60);
        await using UsageTestHost offHost = await UsageTestHost.StartAsync(endpoint: null);
        offHost.Upstream.Respond = UpstreamResponses.Default();

        await SendAsync(onRig.Host, Chat, Build(Chat, "gpt-chat", NewUser("a26")));
        await SendAsync(offHost, Chat, Build(Chat, "gpt-chat", NewUser("a26")));

        Stopwatch onWatch = Stopwatch.StartNew();
        await onRig.Host.StopAndDisposeAppAsync();
        TimeSpan onTime = onWatch.Elapsed;

        Stopwatch offWatch = Stopwatch.StartNew();
        await offHost.StopAndDisposeAppAsync();
        TimeSpan offTime = offWatch.Elapsed;

        double extra = (onTime - offTime).TotalSeconds;
        Assert.IsGreaterThanOrEqualTo(1, onRig.Receiver.RequestCount, "종료 때 보낸 전송이 수신 서버에 도착하지 않았다(무응답 상황이 만들어지지 않음).");
        TestContext.WriteLine($"[측정] 켠 서버 종료 {onTime.TotalSeconds:F3}초, 끈 서버 종료 {offTime.TotalSeconds:F3}초, 차이 {extra:F3}초");
        Assert.IsLessThanOrEqualTo(10.0, extra, $"켠 서버 {onTime.TotalSeconds:F2}초, 끈 서버 {offTime.TotalSeconds:F2}초");
    }

    // ---------- R01-A29 ----------

    // 오류 이벤트로 끝난 스트림은 사용량이 들어 있어도 포인트가 오지 않는다.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task StreamEndedByError_DoesNotArrive(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a29");
        string failed = ResponsesStream(ResponsesEvent("response.failed", "failed", ResponsesUsage));
        (string path, string model, string sse, bool tools) = row switch
        {
            1 => (Messages, "claude-sonnet-5-5",
                AnthropicStart("""{"input_tokens":100,"output_tokens":1,"cache_read_input_tokens":30}""") + AnthropicText()
                + Frame("error", """{"type":"error","error":{"type":"overloaded_error","message":"x"}}"""), false),
            2 => (Responses, "gpt-chat", failed, false),
            _ => (Chat, "gpt-bridge", failed, true)
        };
        rig.Host.Upstream.Respond = _ => Sse(sse);

        await SendAsync(rig.Host, path, Build(path, model, user, stream: true, tools: tools));
        rig.Host.Flush();

        Assert.AreEqual(0, rig.Receiver.PointsFor(user).Count);
    }

    // ---------- R01-A30 ----------

    // 사유가 매핑되지 않은 미완료 응답은 클라이언트에게 오류를 돌려줘도 토큰 포인트 네 개가 온다.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    public async Task IncompleteWithUsage_Arrives(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a30");
        string model = row == 3 ? "gpt-chat" : "gpt-bridge";
        string path = row == 3 ? Responses : Chat;
        bool tools = row != 3;
        bool stream = row == 2;
        rig.Host.Upstream.Respond = _ => stream
            ? Sse(ResponsesStream(ResponsesEvent("response.incomplete", "incomplete", ResponsesUsage, "max_tool_calls")))
            : Json(ResponsesJson("incomplete", ResponsesUsage, "max_tool_calls"));

        (HttpStatusCode status, byte[] body) = await rig.Host.PostAndReadAsync(path, Build(path, model, user, stream, tools: tools));
        rig.Host.Flush();

        if (row == 1)
            Assert.AreEqual(HttpStatusCode.BadGateway, status, "① 클라이언트 응답이 502다.");
        else if (row == 2)
            AssertStreamErrorThenDone(Encoding.UTF8.GetString(body));
        AssertTokens(rig.Receiver, user, model, input: 100, output: 20, cacheRead: 30, cacheCreation: 0);
    }

    /// <summary>스트림의 data 가운데 error 객체가 있고, 그 뒤에는 <c>data: [DONE]</c>만 온다.</summary>
    private static void AssertStreamErrorThenDone(string sse)
    {
        List<string> data = sse.Replace("\r\n", "\n").Split('\n')
            .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
            .Select(line => line[5..].TrimStart())
            .ToList();

        int errorIndex = data.FindIndex(item =>
        {
            try
            {
                return item != "[DONE]" && JsonNode.Parse(item) is JsonObject obj && obj["error"] is JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
        });

        Assert.IsGreaterThanOrEqualTo(0, errorIndex, "스트림에 error 객체가 있다. data: " + string.Join(" | ", data));
        CollectionAssert.AreEqual(new[] { "[DONE]" }, data.Skip(errorIndex + 1).ToList(), "error 객체 뒤에는 [DONE]만 온다.");
    }

    // ---------- R01-A31 ----------

    // HTTP 성공 상태이지만 본문 status가 failed인 스트림이 아닌 응답은 사용량이 들어 있어도 포인트가 오지 않는다.
    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    public async Task NonStreamFailedStatus_DoesNotArrive(int row)
    {
        await using Rig rig = await StartRigAsync();
        string user = NewUser("a31");
        (string path, string model, bool tools) = row == 1 ? (Chat, "gpt-bridge", true) : (Responses, "gpt-chat", false);
        rig.Host.Upstream.Respond = _ => Json(ResponsesJson("failed", ResponsesUsage));

        await SendAsync(rig.Host, path, Build(path, model, user, tools: tools));
        rig.Host.Flush();

        Assert.AreEqual(0, rig.Receiver.PointsFor(user).Count);
    }
}
