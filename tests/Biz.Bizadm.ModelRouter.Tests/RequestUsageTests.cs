using System.Text;
using System.Text.Json.Nodes;
using Biz.Bizadm.ModelRouter.Server.Telemetry;

namespace Biz.Bizadm.ModelRouter.Tests;

/// <summary>사용량 읽기(C01-E2)와 "끝까지 받음" 판정을 서버 없이 확인한다(T01_02 단계 2·3).</summary>
[TestClass]
public sealed class RequestUsageTests
{
    private const string EventStream = "text/event-stream";
    private const string Json = "application/json";

    // 보관 시간별 항목이 있으면 둘로 나누고, 없으면 캐시 생성 전부가 5분 보관이고, 합계가 1시간 값보다 작으면 5분은 0이다.
    [TestMethod]
    [DataRow("""{"cache_creation_input_tokens":4000,"cache_creation":{"ephemeral_1h_input_tokens":3000}}""", 1000L, 3000L)]
    [DataRow("""{"cache_creation_input_tokens":4000}""", 4000L, 0L)]
    [DataRow("""{"cache_creation_input_tokens":100,"cache_creation":{"ephemeral_1h_input_tokens":300}}""", 0L, 300L)]
    public void Read_Anthropic(string usageJson, long expected5m, long expected1h)
    {
        RequestUsage usage = RequestUsage.ReadAnthropic(JsonNode.Parse(usageJson));

        Assert.AreEqual(expected5m, usage.CacheCreation5m);
        Assert.AreEqual(expected1h, usage.CacheCreation1h);
        Assert.AreEqual(expected5m + expected1h, usage.CacheCreation);
    }

    [TestMethod]
    public void Read_Anthropic_MapsEveryItem()
    {
        RequestUsage usage = RequestUsage.Read(
            UpstreamFormat.AnthropicMessages,
            JsonNode.Parse("""{"input_tokens":10,"output_tokens":5,"cache_read_input_tokens":7,"cache_creation_input_tokens":9}"""));

        Assert.AreEqual(new RequestUsage(10, 5, 7, 9, 0), usage);
    }

    // 캐시 읽기가 입력보다 크면 입력은 0이고, 숫자가 아닌 항목은 0이다.
    [TestMethod]
    [DataRow(UpstreamFormat.OpenAiChat, """{"prompt_tokens":10,"completion_tokens":5,"prompt_tokens_details":{"cached_tokens":30}}""", 0L, 5L, 30L)]
    [DataRow(UpstreamFormat.OpenAiResponses, """{"input_tokens":10,"output_tokens":5,"input_tokens_details":{"cached_tokens":30}}""", 0L, 5L, 30L)]
    [DataRow(UpstreamFormat.OpenAiChat, """{"prompt_tokens":10,"completion_tokens":"x"}""", 10L, 0L, 0L)]
    [DataRow(UpstreamFormat.OpenAiResponses, """{"input_tokens":10,"output_tokens":"x"}""", 10L, 0L, 0L)]
    public void Read_OpenAi(UpstreamFormat format, string usageJson, long expectedInput, long expectedOutput, long expectedCacheRead)
    {
        RequestUsage usage = RequestUsage.Read(format, JsonNode.Parse(usageJson));

        Assert.AreEqual(new RequestUsage(expectedInput, expectedOutput, expectedCacheRead, 0, 0), usage);
    }

    // message_start와 message_delta에 같은 항목이 오면 나중 값이고, 객체인 항목(cache_creation)도 그렇다.
    [TestMethod]
    public void MergeAnthropicStream_LaterValueWins()
    {
        JsonObject? merged = RequestUsage.MergeAnthropicStream(
            null,
            JsonNode.Parse("""{"input_tokens":10,"cache_creation_input_tokens":100,"cache_creation":{"ephemeral_5m_input_tokens":100,"ephemeral_1h_input_tokens":0}}"""));
        merged = RequestUsage.MergeAnthropicStream(
            merged,
            JsonNode.Parse("""{"output_tokens":7,"cache_creation_input_tokens":100,"cache_creation":{"ephemeral_5m_input_tokens":40,"ephemeral_1h_input_tokens":60}}"""));

        RequestUsage usage = RequestUsage.ReadAnthropic(merged);

        Assert.AreEqual(10, usage.Input);
        Assert.AreEqual(7, usage.Output);
        Assert.AreEqual(40, usage.CacheCreation5m);
        Assert.AreEqual(60, usage.CacheCreation1h);
    }

    // 값이 null인 항목은 오지 않은 것으로 보고 앞의 값을 둔다.
    [TestMethod]
    public void MergeAnthropicStream_NullValueKeepsEarlier()
    {
        JsonObject? merged = RequestUsage.MergeAnthropicStream(
            null,
            JsonNode.Parse("""{"input_tokens":10,"cache_read_input_tokens":3,"cache_creation_input_tokens":5,"output_tokens":1}"""));
        merged = RequestUsage.MergeAnthropicStream(
            merged,
            JsonNode.Parse("""{"input_tokens":null,"cache_read_input_tokens":null,"cache_creation_input_tokens":null,"output_tokens":7}"""));

        RequestUsage usage = RequestUsage.ReadAnthropic(merged);

        Assert.AreEqual(new RequestUsage(10, 7, 3, 5, 0), usage);
    }

    // 사용량 객체가 한 번도 오지 않으면 합친 값도 없다. 받은 값은 그대로 돌려준다.
    [TestMethod]
    public void MergeAnthropicStream_NoUsageObjectStaysNull()
    {
        Assert.IsNull(RequestUsage.MergeAnthropicStream(null, null));
        Assert.IsNull(RequestUsage.MergeAnthropicStream(null, JsonNode.Parse("null")));

        JsonObject earlier = new() { ["input_tokens"] = 10 };
        Assert.AreSame(earlier, RequestUsage.MergeAnthropicStream(earlier, null));
    }

    private static string Sse(string? eventName, string data)
        => (eventName is null ? string.Empty : $"event: {eventName}\n") + $"data: {data}\n\n";

    private const string AnthropicStartJson =
        """{"type":"message_start","message":{"usage":{"input_tokens":10,"cache_creation_input_tokens":100,"cache_creation":{"ephemeral_5m_input_tokens":100,"ephemeral_1h_input_tokens":0}}}}""";

    private static readonly string AnthropicStart = Sse("message_start", AnthropicStartJson);
    private static readonly string AnthropicText =
        Sse("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hi"}}""");
    private static readonly string AnthropicDelta =
        Sse("message_delta", """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":7}}""");
    private static readonly string AnthropicStop = Sse("message_stop", """{"type":"message_stop"}""");
    private static readonly string AnthropicError =
        Sse("error", """{"type":"error","error":{"type":"overloaded_error","message":"x"}}""");

    private static readonly string ChatChunk = Sse(null, """{"choices":[{"delta":{"content":"hi"}}],"usage":null}""");
    private static readonly string ChatUsageChunk =
        Sse(null, """{"choices":[],"usage":{"prompt_tokens":130,"completion_tokens":20,"prompt_tokens_details":{"cached_tokens":30}}}""");
    private const string ChatDone = "data: [DONE]\n\n";

    private const string ResponsesUsage = """{"input_tokens":130,"output_tokens":20,"input_tokens_details":{"cached_tokens":30}}""";
    private static string ResponsesEvent(string type, string status)
        => Sse(type, "{\"type\":\"" + type + "\",\"response\":{\"status\":\"" + status + "\",\"usage\":" + ResponsesUsage + "}}");

    private static string ResponsesBody(string? status)
        => "{" + (status is null ? string.Empty : "\"status\":\"" + status + "\",") + "\"usage\":" + ResponsesUsage + "}";

    private static readonly string ResponsesDelta =
        Sse("response.output_text.delta", """{"type":"response.output_text.delta","delta":"hi"}""");
    private static readonly string ResponsesCompleted =
        ResponsesEvent("response.completed", "completed");
    private static readonly string ResponsesIncomplete =
        ResponsesEvent("response.incomplete", "incomplete");
    private static readonly string ResponsesFailed =
        ResponsesEvent("response.failed", "failed");
    private static readonly string ResponsesError = Sse("error", """{"type":"error","message":"x"}""");

    /// <summary>(이름, 형식, Content-Type, upstream 본문, 이 문자열 앞까지만 읽고 dispose, 기록 횟수)</summary>
    public static IEnumerable<object?[]> EndDetectionCases()
    {
        const UpstreamFormat anthropic = UpstreamFormat.AnthropicMessages;
        const UpstreamFormat chat = UpstreamFormat.OpenAiChat;
        const UpstreamFormat responses = UpstreamFormat.OpenAiResponses;

        string anthropicEnd = AnthropicStart + AnthropicText + AnthropicDelta + AnthropicStop;
        string chatEnd = ChatChunk + ChatUsageChunk + ChatDone;

        // 끝 표시가 온 스트림은 1번
        yield return ["anthropic stream end", anthropic, EventStream, anthropicEnd, null, 1];
        yield return ["anthropic stream end CRLF", anthropic, EventStream, anthropicEnd.Replace("\n", "\r\n"), null, 1];
        yield return ["chat stream end", chat, EventStream, chatEnd, null, 1];
        yield return ["responses stream completed", responses, EventStream, ResponsesDelta + ResponsesCompleted, null, 1];
        yield return ["responses stream incomplete", responses, EventStream, ResponsesDelta + ResponsesIncomplete, null, 1];

        // 끝 표시 없이 끝난 스트림은 0번
        yield return ["anthropic stream no end", anthropic, EventStream, AnthropicStart + AnthropicText + AnthropicDelta, null, 0];
        yield return ["chat stream no done", chat, EventStream, ChatChunk + ChatUsageChunk, null, 0];
        yield return ["responses stream no end", responses, EventStream, ResponsesDelta, null, 0];

        // 오류 이벤트로 끝난 스트림은 0번
        yield return ["anthropic stream error", anthropic, EventStream, AnthropicStart + AnthropicText + AnthropicError, null, 0];
        yield return ["responses stream failed", responses, EventStream, ResponsesDelta + ResponsesFailed, null, 0];
        yield return ["responses stream error", responses, EventStream, ResponsesDelta + ResponsesError, null, 0];

        // 끝 표시 전에 dispose하면 0번
        yield return ["anthropic dispose before end", anthropic, EventStream, anthropicEnd, "event: message_stop", 0];
        yield return ["chat dispose before done", chat, EventStream, chatEnd, "data: [DONE]", 0];
        yield return ["responses dispose before completed", responses, EventStream, ResponsesDelta + ResponsesCompleted, "event: response.completed", 0];

        // 끝 표시는 왔지만 사용량이 없으면 0번
        yield return ["anthropic stream no usage", anthropic, EventStream, AnthropicText + AnthropicStop, null, 0];
        yield return ["anthropic stream start without usage", anthropic, EventStream,
            Sse("message_start", """{"type":"message_start","message":{"id":"msg_1"}}""") + AnthropicText + AnthropicStop, null, 0];
        yield return ["anthropic stream start usage null", anthropic, EventStream,
            Sse("message_start", """{"type":"message_start","message":{"id":"msg_1","usage":null}}""") + AnthropicText + AnthropicStop, null, 0];
        yield return ["chat stream no usage", chat, EventStream, ChatChunk + ChatDone, null, 0];

        // 스트림이 아닌 응답
        yield return ["anthropic body", anthropic, Json, """{"type":"message","usage":{"input_tokens":1,"output_tokens":2}}""", null, 1];
        yield return ["anthropic body no usage", anthropic, Json, """{"type":"message"}""", null, 0];
        yield return ["anthropic body cut", anthropic, Json, """{"type":"message","usage":{"input_tokens":1""", null, 0];
        yield return ["chat body", chat, Json, """{"choices":[],"usage":{"prompt_tokens":5,"completion_tokens":2}}""", null, 1];
        yield return ["responses body completed", responses, Json, ResponsesBody("completed"), null, 1];
        yield return ["responses body incomplete", responses, Json, ResponsesBody("incomplete"), null, 1];
        yield return ["responses body failed", responses, Json, ResponsesBody("failed"), null, 0];
        yield return ["responses body no status", responses, Json, ResponsesBody(null), null, 0];
    }

    private enum ReadMode
    {
        ByteArray,
        CopyTo,
        Chunked,
        OneByte
    }

    // 끝 표시와 상태에 따라 기록 횟수가 정해지고, 읽는 방식(통째, 복사, 덩어리, 1바이트)이 달라도 결과가 같고, 읽는 쪽이 받은 바이트가 원래 바이트와 같다.
    [TestMethod]
    [DynamicData(nameof(EndDetectionCases))]
    public async Task Observe_EndDetection(
        string name,
        UpstreamFormat format,
        string contentType,
        string body,
        string? stopBefore,
        int expectedRecords)
    {
        byte[] original = Encoding.UTF8.GetBytes(body);
        int? limit = stopBefore is null ? null : body.IndexOf(stopBefore, StringComparison.Ordinal);
        if (limit is < 0)
            Assert.Fail($"{name}: stopBefore text is not in the body");

        ReadMode[] modes = limit is null
            ? [ReadMode.ByteArray, ReadMode.CopyTo, ReadMode.Chunked, ReadMode.OneByte]
            : [ReadMode.Chunked, ReadMode.OneByte];

        foreach (ReadMode mode in modes)
        {
            List<RequestUsage> recorded = new List<RequestUsage>();
            using UsageObservingContent content = new UsageObservingContent(
                new ByteArrayContent(original) { Headers = { { "Content-Type", contentType } } },
                format,
                recorded.Add);

            Assert.AreEqual(contentType, content.Headers.ContentType?.MediaType, $"{name} {mode}: content type");

            byte[] received = await ReadAsync(content, mode, limit);

            Assert.AreEqual(expectedRecords, recorded.Count, $"{name} {mode}: record count");
            CollectionAssert.AreEqual(
                limit is null ? original : original[..limit.Value],
                received,
                $"{name} {mode}: bytes");
        }
    }

    // 사용량 값은 형식별 읽기로 넘어간다(스트림에서 합친 값, 캐시 읽기를 뺀 입력).
    [TestMethod]
    public async Task Observe_RecordsUsageValues()
    {
        List<RequestUsage> recorded = new List<RequestUsage>();
        using UsageObservingContent anthropic = new UsageObservingContent(
            new StringContent(AnthropicStart + AnthropicDelta + AnthropicStop, Encoding.UTF8, EventStream),
            UpstreamFormat.AnthropicMessages,
            recorded.Add);
        await anthropic.ReadAsByteArrayAsync();

        using UsageObservingContent chat = new UsageObservingContent(
            new StringContent(ChatChunk + ChatUsageChunk + ChatDone, Encoding.UTF8, EventStream),
            UpstreamFormat.OpenAiChat,
            recorded.Add);
        await chat.ReadAsByteArrayAsync();

        Assert.AreEqual(2, recorded.Count);
        Assert.AreEqual(new RequestUsage(10, 7, 0, 100, 0), recorded[0]);
        Assert.AreEqual(new RequestUsage(100, 20, 30, 0, 0), recorded[1]);
    }

    private static async Task<byte[]> ReadAsync(HttpContent content, ReadMode mode, int? limit)
    {
        switch (mode)
        {
            case ReadMode.ByteArray:
                return await content.ReadAsByteArrayAsync();

            case ReadMode.CopyTo:
                using (MemoryStream copy = new MemoryStream())
                {
                    await content.CopyToAsync(copy);
                    return copy.ToArray();
                }

            default:
                int bufferSize = mode == ReadMode.OneByte ? 1 : 4096;
                int remaining = limit ?? int.MaxValue;
                using (MemoryStream received = new MemoryStream())
                {
                    Stream stream = await content.ReadAsStreamAsync();
                    byte[] buffer = new byte[bufferSize];
                    while (remaining > 0)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(bufferSize, remaining)));
                        if (read == 0)
                            break;
                        received.Write(buffer, 0, read);
                        remaining -= read;
                    }

                    // 끝 표시 전에 읽는 쪽이 그만두는 경우: 스트림을 닫는다.
                    if (limit is not null)
                        await stream.DisposeAsync();

                    return received.ToArray();
                }
        }
    }
}
