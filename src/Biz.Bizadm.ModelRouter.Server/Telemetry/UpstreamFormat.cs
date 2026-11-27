namespace Biz.Bizadm.ModelRouter.Server.Telemetry
{
    /// <summary>upstream 응답의 형식. 사용량을 읽는 방법과 "끝까지 받음"의 기준이 형식마다 다르다(C01-E2).</summary>
    public enum UpstreamFormat
    {
        /// <summary>Anthropic messages 형식.</summary>
        AnthropicMessages,

        /// <summary>OpenAI chat completions 형식.</summary>
        OpenAiChat,

        /// <summary>OpenAI responses 형식.</summary>
        OpenAiResponses
    }
}
