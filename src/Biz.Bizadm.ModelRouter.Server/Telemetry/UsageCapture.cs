using System.Net;
using Biz.Bizadm.ModelRouter.Server.Models.Provider;

namespace Biz.Bizadm.ModelRouter.Server.Telemetry
{
    /// <summary>
    /// 요청 하나의 사용자·모델·단가를 들고 upstream 응답을 감싸는 객체. 공급자 클라이언트가 upstream 응답을 받은 곳에서
    /// <see cref="Observe"/>를 불러 본문을 지나가는 그대로 읽게 하고, 끝까지 받은 응답의 사용량이 <see cref="Record"/>로 기록된다.
    /// </summary>
    public sealed class UsageCapture
    {
        private readonly UsageMetrics _metrics;
        private readonly string _user;
        private readonly string _model;
        private readonly Configuration.PricingConfiguration? _pricing;

        public UsageCapture(
            UsageMetrics metrics,
            string user,
            string model,
            Configuration.PricingConfiguration? pricing)
        {
            _metrics = metrics;
            _user = user;
            _model = model;
            _pricing = pricing;
        }

        /// <summary>
        /// upstream 상태가 2xx이면 <paramref name="upstream"/>의 본문을 <see cref="UsageObservingContent"/>로 바꾸고,
        /// 아니면 그대로 둔다(R01-A2). 같은 응답 객체를 돌려준다.
        /// </summary>
        public HttpResponseMessage Observe(HttpResponseMessage upstream, UpstreamFormat format)
        {
            if (upstream.IsSuccessStatusCode)
                upstream.Content = new UsageObservingContent(upstream.Content, format, Record);

            return upstream;
        }

        public void Record(RequestUsage usage)
            => _metrics.Record(_user, _model, _pricing, usage);
    }

    /// <summary>요청마다 <see cref="UsageCapture"/>를 만든다. 전송 설정이 없으면 만들지 않는다(R01-R9).</summary>
    public sealed class UsageCaptureFactory
    {
        /// <summary>사용자 값이 없을 때 쓰는 값. 받는 쪽이 사용자 속성이 없을 때 쓰는 값과 같다.</summary>
        private const string UnknownUser = "unknown";

        private readonly Configuration _configuration;
        private readonly UsageMetrics _metrics;

        public UsageCaptureFactory(Configuration configuration, UsageMetrics metrics)
        {
            _configuration = configuration;
            _metrics = metrics;
        }

        /// <summary>전송 설정이 켜져 있는지(받는 곳 주소가 있는지). 꺼져 있으면 호출하는 쪽이 사용자 값을 읽으려고 본문을 다시 파싱하지 않아도 된다.</summary>
        public bool Enabled => !string.IsNullOrWhiteSpace(_configuration.Telemetry?.Endpoint);

        /// <summary>
        /// 사용자는 <paramref name="bodyUser"/>, 없으면 연결의 원격 IP 주소(IPv4에 대응된 IPv6 주소면 IPv4로 바꾼 값), 그것도 없으면 <c>unknown</c>이다.
        /// 전송 설정이 없으면 null을 돌려준다.
        /// </summary>
        public UsageCapture? Create(HttpContext context, ModelRoute route, string? bodyUser)
        {
            if (!Enabled)
                return null;

            return new UsageCapture(_metrics, ResolveUser(context, bodyUser), route.Name, route.Pricing);
        }

        private static string ResolveUser(HttpContext context, string? bodyUser)
        {
            if (!string.IsNullOrEmpty(bodyUser))
                return bodyUser;

            IPAddress? address = context.Connection.RemoteIpAddress;
            if (address is null)
                return UnknownUser;

            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            return address.ToString();
        }
    }
}
