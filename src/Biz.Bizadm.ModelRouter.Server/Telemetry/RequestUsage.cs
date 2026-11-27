using System.Text.Json.Nodes;
using Biz.Bizadm.ModelRouter.Server.Models.Conversion;

namespace Biz.Bizadm.ModelRouter.Server.Telemetry
{
    /// <summary>
    /// 요청 하나의 upstream 응답에서 읽은 토큰 수(C01-E2). 지표로 보내기 전의 모양이다.
    /// 모든 값은 0 이상이다.
    /// </summary>
    public sealed record RequestUsage(long Input, long Output, long CacheRead, long CacheCreation5m, long CacheCreation1h)
    {
        /// <summary>토큰 지표의 캐시 생성 종류 값. 보관 시간별 구분은 비용 계산에만 쓴다.</summary>
        public long CacheCreation => CacheCreation5m + CacheCreation1h;

        /// <summary>upstream이 준 형식에 맞춰 사용량 객체를 읽는다.</summary>
        public static RequestUsage Read(UpstreamFormat format, JsonNode? usage) => format switch
        {
            UpstreamFormat.AnthropicMessages => ReadAnthropic(usage),
            UpstreamFormat.OpenAiChat => ReadOpenAiChat(usage),
            UpstreamFormat.OpenAiResponses => ReadOpenAiResponses(usage),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unknown upstream format")
        };

        /// <summary>
        /// Anthropic 사용량. 보관 시간별 항목(<c>cache_creation</c>)이 없으면 캐시 생성 전부가 5분 보관이다.
        /// </summary>
        public static RequestUsage ReadAnthropic(JsonNode? usage)
        {
            long cacheCreation1h = NonNegative(usage?["cache_creation"], "ephemeral_1h_input_tokens");
            long cacheCreationTotal = NonNegative(usage, "cache_creation_input_tokens");

            return new RequestUsage(
                NonNegative(usage, "input_tokens"),
                NonNegative(usage, "output_tokens"),
                NonNegative(usage, "cache_read_input_tokens"),
                Math.Max(0, cacheCreationTotal - cacheCreation1h),
                cacheCreation1h);
        }

        /// <summary>OpenAI chat 사용량. 입력은 캐시 읽기를 뺀 값이다.</summary>
        public static RequestUsage ReadOpenAiChat(JsonNode? usage)
        {
            long cacheRead = NonNegative(usage?["prompt_tokens_details"], "cached_tokens");
            return new RequestUsage(
                Math.Max(0, NonNegative(usage, "prompt_tokens") - cacheRead),
                NonNegative(usage, "completion_tokens"),
                cacheRead,
                0,
                0);
        }

        /// <summary>OpenAI responses 사용량. 입력은 캐시 읽기를 뺀 값이다.</summary>
        public static RequestUsage ReadOpenAiResponses(JsonNode? usage)
        {
            long cacheRead = NonNegative(usage?["input_tokens_details"], "cached_tokens");
            return new RequestUsage(
                Math.Max(0, NonNegative(usage, "input_tokens") - cacheRead),
                NonNegative(usage, "output_tokens"),
                cacheRead,
                0,
                0);
        }

        /// <summary>
        /// Anthropic 스트림의 <c>message_start</c>·<c>message_delta</c> 사용량을 항목 이름마다 나중에 온 값으로 덮어써 합친다.
        /// 값이 객체인 항목(<c>cache_creation</c>)도 덮어쓴다. 값이 null인 항목은 오지 않은 것으로 보고 앞의 값을 둔다.
        /// 사용량 객체가 한 번도 오지 않았으면(delta가 객체가 아니고 합친 값도 없으면) null을 돌려준다. 이 경우 호출하는 쪽은 기록하지 않는다.
        /// 기존 <c>AnthropicToOpenAiStream.MergeUsage</c>는 객체를 옮기지 않으므로 쓰지 않는다.
        /// </summary>
        public static JsonObject? MergeAnthropicStream(JsonObject? merged, JsonNode? delta)
        {
            if (delta is not JsonObject deltaObject)
                return merged;

            merged ??= new JsonObject();
            foreach ((string name, JsonNode? value) in deltaObject)
            {
                if (value is not null)
                    merged[name] = value.DeepClone();
            }
            return merged;
        }

        // 없는 항목이나 숫자가 아닌 항목은 0으로 읽는다(UsageMap.Int와 같은 방식). 음수는 0으로 본다.
        private static long NonNegative(JsonNode? node, string name) => Math.Max(0, UsageMap.Int(node, name));
    }
}
