using System.Text.Json.Nodes;
using Biz.Bizadm.ModelRouter.Server.Models.Provider;
using Biz.Bizadm.ModelRouter.Server.Telemetry;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Biz.Bizadm.ModelRouter.Server.Controllers
{
    [ApiController]
    [Route("v1")]
    public sealed class ResponsesController : ControllerBase
    {
        private readonly ModelRouteResolver _resolver;
        private readonly ProviderClientRegistry _registry;
        private readonly UsageCaptureFactory _usageFactory;

        public ResponsesController(
            ModelRouteResolver resolver,
            ProviderClientRegistry registry,
            UsageCaptureFactory usageFactory)
        {
            _resolver = resolver;
            _registry = registry;
            _usageFactory = usageFactory;
        }

        [AllowAnonymous]
        [HttpPost("responses")]
        public async Task CreateResponse(CancellationToken cancellationToken)
        {
            byte[] body = await RequestBody.ReadAllAsync(Request.Body, cancellationToken);
            string? model = RequestBody.TryGetModel(body);
            ModelRoute? route = _resolver.Resolve(model);
            if (route is null)
            {
                await RouteErrors.WriteModelNotFoundAsync(Response, ApiProtocol.OpenAI, model, cancellationToken);
                return;
            }

            if (route.Api != ApiProtocol.OpenAI)
            {
                await RouteErrors.WriteInvalidRequestAsync(
                    Response,
                    ApiProtocol.OpenAI,
                    $"The model '{model}' uses the Anthropic API and is not supported on /v1/responses. Use /v1/chat/completions or /v1/messages.",
                    cancellationToken);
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

            using HttpResponseMessage upstream = await _registry.GetOpenAi(route).ForwardResponsesAsync(
                new MemoryStream(body),
                Request.ContentType,
                cancellationToken,
                route.UpstreamModel,
                usage);

            await UpstreamResponseWriter.CopyAsync(HttpContext, upstream, cancellationToken, route.Provider.Type == ProviderType.AzureFoundry);
        }
    }
}
