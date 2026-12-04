using System.Text;
using System.Text.Json.Nodes;
using Biz.Bizadm.ModelRouter.Server.Models.Conversion;
using Biz.Bizadm.ModelRouter.Server.Models.Provider;
using Biz.Bizadm.ModelRouter.Server.Telemetry;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Biz.Bizadm.ModelRouter.Server.Controllers
{
    [ApiController]
    [Route("v1")]
    public sealed class ChatCompletionsController : ControllerBase
    {
        private readonly ModelRouteResolver _resolver;
        private readonly ProviderClientRegistry _registry;
        private readonly UsageCaptureFactory _usageFactory;

        public ChatCompletionsController(
            ModelRouteResolver resolver,
            ProviderClientRegistry registry,
            UsageCaptureFactory usageFactory)
        {
            _resolver = resolver;
            _registry = registry;
            _usageFactory = usageFactory;
        }

        [AllowAnonymous]
        [HttpPost("chat/completions")]
        public async Task ChatCompletions(CancellationToken cancellationToken)
        {
            byte[] body = await RequestBody.ReadAllAsync(Request.Body, cancellationToken);
            string? model = RequestBody.TryGetModel(body);
            ModelRoute? route = _resolver.Resolve(model);
            if (route is null)
            {
                await RouteErrors.WriteModelNotFoundAsync(Response, ApiProtocol.OpenAI, model, cancellationToken);
                return;
            }

            // 전송 설정이 켜졌을 때만 사용자 값을 읽는다. 꺼졌으면 본문을 다시 파싱하지 않는다.
            string? bodyUser = null;
            if (_usageFactory.Enabled)
            {
                // model을 읽었으므로 본문은 JSON 객체다.
                RequestBody.TryParseObject(body, out JsonObject? root);
                bodyUser = root is null ? null : RequestBody.TryGetUser(root, ApiProtocol.OpenAI);
            }
            UsageCapture? usage = _usageFactory.Create(HttpContext, route, bodyUser);

            if (route.Api == ApiProtocol.Anthropic)
            {
                await ForwardToAnthropicAsync(body, model!, route, usage, cancellationToken);
                return;
            }

            using HttpResponseMessage upstream = await _registry.GetOpenAi(route).ForwardChatCompletionsAsync(
                new MemoryStream(body),
                Request.ContentType,
                cancellationToken,
                HttpContext.TraceIdentifier,
                route.UpstreamModel,
                usage);

            await UpstreamResponseWriter.CopyAsync(HttpContext, upstream, cancellationToken, route.Provider.Type == ProviderType.AzureFoundry);
        }

        /// <summary>chat/completions → Anthropic messages 변환 경로 (설계 3.1).</summary>
        private async Task ForwardToAnthropicAsync(
            byte[] body,
            string model,
            ModelRoute route,
            UsageCapture? usage,
            CancellationToken cancellationToken)
        {
            // model을 읽었으므로 본문은 JSON 객체다.
            RequestBody.TryParseObject(body, out JsonObject? chat);
            AnthropicToolIdMapper ids = new AnthropicToolIdMapper();

            JsonObject message;
            try
            {
                message = OpenAiToAnthropicRequest.Convert(chat!, ids);
            }
            catch (ConversionException e)
            {
                await RouteErrors.WriteInvalidRequestAsync(Response, ApiProtocol.OpenAI, e.Message, cancellationToken);
                return;
            }

            bool includeUsage = chat!["stream_options"]?["include_usage"] is JsonValue value
                && value.TryGetValue(out bool enabled)
                && enabled;

            using HttpResponseMessage upstream = await _registry.GetAnthropic(route).ForwardMessagesAsync(
                Encoding.UTF8.GetBytes(message.ToJsonString()),
                "application/json",
                anthropicVersion: null,
                anthropicBeta: null,
                route.UpstreamModel,
                cancellationToken,
                usage);

            await ConvertedResponseWriter.WriteOpenAiFromAnthropicAsync(HttpContext, upstream, model, includeUsage, ids, route.Provider.Type == ProviderType.AzureFoundry, cancellationToken);
        }
    }
}
