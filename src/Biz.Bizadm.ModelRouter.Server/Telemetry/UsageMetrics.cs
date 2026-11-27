using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Biz.Bizadm.ModelRouter.Server.Telemetry
{
    /// <summary>
    /// 사용량 지표(C01-I2)를 기록한다. 토큰 지표 <c>claude_code.token.usage</c>와 비용 지표 <c>claude_code.cost.usage</c>를 가진다.
    /// 기록은 메모리에서 끝나고, 전송은 OpenTelemetry 내보내기가 주기마다 따로 한다.
    /// </summary>
    public sealed class UsageMetrics
    {
        public const string MeterName = "Biz.Bizadm.ModelRouter.Usage";

        public const string TokenCounterName = "claude_code.token.usage";

        public const string CostCounterName = "claude_code.cost.usage";

        private const decimal TokensPerPriceUnit = 1_000_000m;

        private readonly Counter<long> _tokens;
        private readonly Counter<double> _cost;

        public UsageMetrics(IMeterFactory meterFactory)
        {
            Meter meter = meterFactory.Create(MeterName);
            _tokens = meter.CreateCounter<long>(TokenCounterName, unit: "tokens");
            _cost = meter.CreateCounter<double>(CostCounterName, unit: "USD");
        }

        /// <summary>
        /// 요청 하나의 사용량을 기록한다. 토큰 지표에는 값이 0인 종류도 더한다.
        /// <paramref name="pricing"/>이 null이면 비용 지표를 기록하지 않는다(R01-R7).
        /// </summary>
        public void Record(string user, string model, Configuration.PricingConfiguration? pricing, RequestUsage usage)
        {
            AddTokens(user, model, "input", usage.Input);
            AddTokens(user, model, "output", usage.Output);
            AddTokens(user, model, "cacheRead", usage.CacheRead);
            AddTokens(user, model, "cacheCreation", usage.CacheCreation);

            if (pricing is not null)
            {
                _cost.Add(
                    (double)CalculateCost(pricing, usage),
                    new KeyValuePair<string, object?>("user.id", user),
                    new KeyValuePair<string, object?>("model", model));
            }
        }

        /// <summary>종류마다 (토큰 수 × 그 종류의 100만 토큰당 단가 ÷ 1,000,000)의 합. 없는 단가는 0으로 본다(R01-R8).</summary>
        internal static decimal CalculateCost(Configuration.PricingConfiguration pricing, RequestUsage usage)
            => (usage.Input * pricing.InputOrZero()
                + usage.Output * pricing.OutputOrZero()
                + usage.CacheRead * pricing.CacheReadOrZero()
                + usage.CacheCreation5m * pricing.CacheCreation5mOrZero()
                + usage.CacheCreation1h * pricing.CacheCreation1hOrZero())
               / TokensPerPriceUnit;

        private void AddTokens(string user, string model, string type, long value)
        {
            TagList tags = new TagList
            {
                { "user.id", user },
                { "model", model },
                { "type", type }
            };
            _tokens.Add(value, tags);
        }
    }
}
