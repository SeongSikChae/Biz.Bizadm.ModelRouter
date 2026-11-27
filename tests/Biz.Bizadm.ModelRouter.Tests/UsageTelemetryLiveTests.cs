using System.Net;
using System.Text.Json;
using static Biz.Bizadm.ModelRouter.Tests.UpstreamResponses;
using static Biz.Bizadm.ModelRouter.Tests.UsageRequests;

namespace Biz.Bizadm.ModelRouter.Tests;

/// <summary>
/// 실제 Biz.Bizadm.ClaudeTokenUsage 서버로 보내 그 조회 API가 합계를 돌려주는지 본다(R01-A15).
/// 환경 변수 <c>CLAUDE_TOKEN_USAGE_URL</c>(예: <c>http://127.0.0.1:5080/</c>)이 없으면 결론 없음으로 끝난다.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class UsageTelemetryLiveTests
{
    public const string UrlVariable = "CLAUDE_TOKEN_USAGE_URL";

    // 단가와 가짜 upstream 사용량은 R01-A8과 같다: 입력 1000, 출력 2000, 캐시 읽기 3000, 캐시 생성 4000(5분 1000 + 1시간 3000), 비용 0.05565.
    [TestMethod]
    public async Task ClaudeTokenUsage_StoresAndReturnsTotals()
    {
        string? url = Environment.GetEnvironmentVariable(UrlVariable);
        if (string.IsNullOrWhiteSpace(url))
            Assert.Inconclusive($"환경 변수 {UrlVariable}이 없어 실제 ClaudeTokenUsage 서버로 확인하지 않았다(미확인).");

        string baseUrl = url.TrimEnd('/') + "/";
        string user = $"live-a15-{DateTime.UtcNow:yyyyMMddHHmmss}";
        await using UsageTestHost host = await UsageTestHost.StartAsync(baseUrl);
        host.Upstream.Respond = _ => Json(AnthropicJson(
            """{"input_tokens":1000,"output_tokens":2000,"cache_read_input_tokens":3000,"cache_creation_input_tokens":4000,"cache_creation":{"ephemeral_5m_input_tokens":1000,"ephemeral_1h_input_tokens":3000}}"""));

        DateTime sentAt = DateTime.UtcNow;
        HttpStatusCode status = (await host.PostAndReadAsync("/v1/messages", Build("/v1/messages", "claude-sonnet-5-5", user))).Status;
        bool flushed = host.Flush();

        Assert.AreEqual(HttpStatusCode.OK, status);
        Assert.IsTrue(flushed, "ForceFlush가 실패했다(실제 서버로 전송하지 못함).");

        string query = "unit=minute"
            + "&from=" + Uri.EscapeDataString(sentAt.AddMinutes(-1).ToString("O"))
            + "&to=" + Uri.EscapeDataString(sentAt.AddMinutes(1).ToString("O"))
            + "&groupBy=tokenType"
            + "&user=" + Uri.EscapeDataString(user)
            + "&model=claude-sonnet-5-5";
        using HttpClient client = new();
        using HttpResponseMessage response = await client.GetAsync(baseUrl + "api/usage/series?" + query);
        string text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);

        using JsonDocument json = JsonDocument.Parse(text);
        JsonElement totals = json.RootElement.GetProperty("totals");
        Assert.AreEqual(10000, totals.GetProperty("tokens").GetInt64(), "totals.tokens");
        Assert.AreEqual(0.05565, totals.GetProperty("costUsd").GetDouble(), 1e-9, "totals.costUsd");

        Dictionary<string, long> sums = new();
        foreach (JsonElement bucket in json.RootElement.GetProperty("buckets").EnumerateArray())
        {
            foreach (JsonProperty token in bucket.GetProperty("tokens").EnumerateObject())
                sums[token.Name] = sums.GetValueOrDefault(token.Name) + token.Value.GetInt64();
        }

        Assert.AreEqual(1000, sums.GetValueOrDefault("input"), "input");
        Assert.AreEqual(2000, sums.GetValueOrDefault("output"), "output");
        Assert.AreEqual(3000, sums.GetValueOrDefault("cacheRead"), "cacheRead");
        Assert.AreEqual(4000, sums.GetValueOrDefault("cacheCreation"), "cacheCreation");
    }
}
