using System.Globalization;
using System.Net.Http.Headers;

namespace Biz.Bizadm.ModelRouter.Server.Controllers
{
    /// <summary>Azure 공급자의 429 응답에서 클라이언트에게 보낼 Retry-After 값을 정한다. 60초보다 짧거나 읽을 수 없으면 60을 보낸다.</summary>
    internal static class RateLimitRetryAfter
    {
        private const string MinimumSeconds = "60";
        private const int MinimumSecondsValue = 60;

        public static string[] Resolve(HttpResponseHeaders upstreamHeaders, DateTimeOffset now)
        {
            if (!upstreamHeaders.TryGetValues("Retry-After", out IEnumerable<string>? values))
                return [MinimumSeconds];

            string[] list = values.ToArray();
            if (list.Length != 1)
                return [MinimumSeconds];

            string value = list[0];
            if (IsDigitsOnly(value))
            {
                bool shorter = int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int seconds)
                    && seconds < MinimumSecondsValue;
                return shorter ? [MinimumSeconds] : [value];
            }

            if (RetryConditionHeaderValue.TryParse(value, out RetryConditionHeaderValue? condition)
                && condition.Date is DateTimeOffset date)
            {
                return date - now < TimeSpan.FromSeconds(MinimumSecondsValue) ? [MinimumSeconds] : [value];
            }

            return [MinimumSeconds];
        }

        private static bool IsDigitsOnly(string value)
        {
            if (value.Length == 0)
                return false;

            foreach (char c in value)
            {
                if (c < '0' || c > '9')
                    return false;
            }
            return true;
        }
    }
}
