using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Biz.Bizadm.ModelRouter.Tests;

/// <summary>가짜 upstream이 돌려주는 응답. 형식(Anthropic, OpenAI chat, OpenAI responses)과 스트림 여부별로 만든다.</summary>
internal static class UpstreamResponses
{
    // 입력 100, 출력 20, 캐시 읽기 30(R01-A1). chat·responses는 입력에 캐시 읽기가 들어 있어 130이다.
    public const string AnthropicUsage = """{"input_tokens":100,"output_tokens":20,"cache_read_input_tokens":30}""";
    public const string ChatUsage = """{"prompt_tokens":130,"completion_tokens":20,"total_tokens":150,"prompt_tokens_details":{"cached_tokens":30}}""";
    public const string ResponsesUsage = """{"input_tokens":130,"output_tokens":20,"total_tokens":150,"input_tokens_details":{"cached_tokens":30}}""";

    /// <summary>요청 경로와 스트림 여부에 맞춰 사용량이 든 정상 응답을 돌려준다. <paramref name="withHeaders"/>이면 옮겨 쓰는 헤더를 붙인다(R01-A25).</summary>
    public static Func<UpstreamRequest, HttpResponseMessage> Default(bool withHeaders = false)
        => request =>
        {
            HttpResponseMessage response = ForRequest(request);
            if (withHeaders)
            {
                response.Headers.TryAddWithoutValidation("Retry-After", "1");
                response.Headers.TryAddWithoutValidation("request-id", "req_1");
                response.Headers.TryAddWithoutValidation("anthropic-ratelimit-requests-remaining", "9");
            }
            return response;
        };

    private static HttpResponseMessage ForRequest(UpstreamRequest request)
    {
        string path = request.Path;
        if (path.EndsWith("/count_tokens", StringComparison.Ordinal))
            return Json("""{"input_tokens":12}""");
        if (path.EndsWith("/v1/messages", StringComparison.Ordinal))
            return request.Stream ? Sse(AnthropicStream(AnthropicUsage)) : Json(AnthropicJson(AnthropicUsage));
        if (path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
            return request.Stream ? Sse(ChatStream(ChatUsage)) : Json(ChatJson(ChatUsage));
        if (path.EndsWith("/v1/responses", StringComparison.Ordinal))
            return request.Stream ? Sse(ResponsesStream(ResponsesEvent("response.completed", "completed", ResponsesUsage))) : Json(ResponsesJson("completed", ResponsesUsage));
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Sse(string sse)
        => new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };

    public static string Frame(string? eventName, string data)
        => (eventName is null ? string.Empty : $"event: {eventName}\n") + $"data: {data}\n\n";

    // ---------- Anthropic ----------

    public static string AnthropicJson(string? usageJson)
        => """{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"hi"}]"""
           + (usageJson is null ? string.Empty : ",\"usage\":" + usageJson) + "}";

    public static string AnthropicStart(string startUsageJson)
        => Frame("message_start", """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5-5","content":[],"usage":""" + startUsageJson + "}}");

    public static string AnthropicText()
        => Frame("content_block_start", """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""")
           + Frame("content_block_delta", """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hi"}}""");

    public static string AnthropicDelta(string deltaUsageJson)
        => Frame("content_block_stop", """{"type":"content_block_stop","index":0}""")
           + Frame("message_delta", """{"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":""" + deltaUsageJson + "}");

    public static string AnthropicStop() => Frame("message_stop", """{"type":"message_stop"}""");

    /// <summary>
    /// 정상 Anthropic 스트림. 사용량의 입력·캐시 읽기는 <c>message_start</c>에, 출력은 <c>message_delta</c>에 나눠 싣는다(나중 값이 이긴다).
    /// </summary>
    public static string AnthropicStream(string usageJson)
    {
        JsonObject usage = (JsonObject)JsonNode.Parse(usageJson)!;
        JsonObject start = (JsonObject)usage.DeepClone();
        start["output_tokens"] = 1;
        JsonObject delta = new() { ["output_tokens"] = usage["output_tokens"]?.DeepClone() ?? 0 };
        return AnthropicStart(start.ToJsonString()) + AnthropicText() + AnthropicDelta(delta.ToJsonString()) + AnthropicStop();
    }

    /// <summary><c>message_start</c>와 <c>message_delta</c> 어디에도 사용량이 없고 <c>message_stop</c>으로 끝나는 Anthropic 스트림.</summary>
    public static string AnthropicStreamWithoutUsage()
        => Frame("message_start", """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-sonnet-5-5","content":[]}}""")
           + AnthropicText()
           + Frame("content_block_stop", """{"type":"content_block_stop","index":0}""")
           + Frame("message_delta", """{"type":"message_delta","delta":{"stop_reason":"end_turn"}}""")
           + AnthropicStop();

    // ---------- OpenAI chat ----------

    public static string ChatJson(string? usageJson)
        => """{"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"gpt-6-luna","choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"hi"}}]"""
           + (usageJson is null ? string.Empty : ",\"usage\":" + usageJson) + "}";

    public static string ChatChunks()
        => Frame(null, """{"id":"chatcmpl-1","object":"chat.completion.chunk","created":1,"model":"gpt-6-luna","choices":[{"index":0,"delta":{"role":"assistant","content":"hi"},"finish_reason":null}],"usage":null}""")
           + Frame(null, """{"id":"chatcmpl-1","object":"chat.completion.chunk","created":1,"model":"gpt-6-luna","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":null}""");

    public static string ChatUsageChunk(string usageJson)
        => Frame(null, """{"id":"chatcmpl-1","object":"chat.completion.chunk","created":1,"model":"gpt-6-luna","choices":[],"usage":""" + usageJson + "}");

    public const string ChatDone = "data: [DONE]\n\n";

    /// <summary>사용량 조각과 <c>[DONE]</c>이 있는 정상 chat 스트림. <paramref name="usageJson"/>이 null이면 사용량 조각이 없다.</summary>
    public static string ChatStream(string? usageJson)
        => ChatChunks() + (usageJson is null ? string.Empty : ChatUsageChunk(usageJson)) + ChatDone;

    // ---------- OpenAI responses ----------

    public static string ResponsesJson(string? status, string? usageJson, string? incompleteReason = null)
    {
        StringBuilder builder = new("""{"id":"resp_1","model":"gpt-6.1-sol","output":[{"type":"message","id":"msg_1","role":"assistant","content":[{"type":"output_text","text":"hi"}]}]""");
        if (status is not null)
            builder.Append(",\"status\":\"").Append(status).Append('"');
        if (incompleteReason is not null)
            builder.Append(",\"incomplete_details\":{\"reason\":\"").Append(incompleteReason).Append("\"}");
        if (usageJson is not null)
            builder.Append(",\"usage\":").Append(usageJson);
        return builder.Append('}').ToString();
    }

    public static string ResponsesEvent(string type, string status, string? usageJson, string? incompleteReason = null)
    {
        StringBuilder builder = new("{\"type\":\"" + type + "\",\"response\":{\"id\":\"resp_1\",\"model\":\"gpt-6.1-sol\",\"status\":\"" + status + "\",\"output\":[]");
        if (incompleteReason is not null)
            builder.Append(",\"incomplete_details\":{\"reason\":\"").Append(incompleteReason).Append("\"}");
        if (usageJson is not null)
            builder.Append(",\"usage\":").Append(usageJson);
        builder.Append("}}");
        return Frame(type, builder.ToString());
    }

    public static string ResponsesStream(string terminalEvent)
        => Frame("response.created", """{"type":"response.created","response":{"id":"resp_1","model":"gpt-6.1-sol"}}""")
           + Frame("response.output_text.delta", """{"type":"response.output_text.delta","delta":"hi"}""")
           + terminalEvent;
}

/// <summary>요청 본문과 입력 경로 조합(R01-A1의 일곱 조합).</summary>
internal static class UsageRequests
{
    public sealed record Combo(string Path, string Model, bool Tools);

    /// <summary>① chat→gpt-chat(그대로 복사) ② chat→gpt-bridge(Responses 우회) ③ chat→claude(변환) ④ responses→gpt-chat ⑤ messages→claude ⑥ messages→gpt-chat(변환) ⑦ messages→gpt-bridge(변환 + 우회).</summary>
    public static Combo ComboOf(int number) => number switch
    {
        1 => new Combo("/v1/chat/completions", "gpt-chat", false),
        2 => new Combo("/v1/chat/completions", "gpt-bridge", true),
        3 => new Combo("/v1/chat/completions", "claude-sonnet-5-5", false),
        4 => new Combo("/v1/responses", "gpt-chat", false),
        5 => new Combo("/v1/messages", "claude-sonnet-5-5", false),
        6 => new Combo("/v1/messages", "gpt-chat", false),
        7 => new Combo("/v1/messages", "gpt-bridge", true),
        _ => throw new ArgumentOutOfRangeException(nameof(number))
    };

    public static string NewUser(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

    public static string Build(Combo combo, string? user, bool stream, bool includeUsage = false)
        => Build(combo.Path, combo.Model, user, stream, includeUsage, combo.Tools);

    public static string Build(string path, string model, string? user, bool stream = false, bool includeUsage = false, bool tools = false)
    {
        JsonObject body = new() { ["model"] = model };
        switch (path)
        {
            case "/v1/chat/completions":
                if (user is not null)
                    body["user"] = user;
                body["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" });
                if (tools)
                {
                    body["tools"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "function",
                        ["function"] = new JsonObject
                        {
                            ["name"] = "lookup",
                            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                        }
                    });
                }
                if (includeUsage)
                    body["stream_options"] = new JsonObject { ["include_usage"] = true };
                break;

            case "/v1/responses":
                if (user is not null)
                    body["user"] = user;
                body["input"] = "hi";
                break;

            default:
                body["max_tokens"] = 50;
                if (user is not null)
                    body["metadata"] = new JsonObject { ["user_id"] = user };
                body["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" });
                if (tools)
                {
                    body["tools"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "lookup",
                        ["input_schema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
                    });
                }
                break;
        }

        if (stream)
            body["stream"] = true;
        return body.ToJsonString();
    }
}
