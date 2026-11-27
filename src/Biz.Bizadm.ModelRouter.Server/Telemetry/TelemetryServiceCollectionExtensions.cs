using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;

namespace Biz.Bizadm.ModelRouter.Server.Telemetry
{
    public static class TelemetryServiceCollectionExtensions
    {
        private const string ServiceName = "Biz.Bizadm.ModelRouter";

        /// <summary>전송 한 번의 시간 제한(밀리초). 고정값이며 설정 항목이 아니다(C01-I2).</summary>
        private const int ExportTimeoutMilliseconds = 10000;

        /// <summary>
        /// 사용량 지표 기록과 요청 단위 객체 공장, 전송 실패 로거를 등록한다.
        /// <c>Telemetry.Endpoint</c>가 있을 때만 OpenTelemetry 지표와 OTLP exporter를 등록한다(R01-R9).
        /// 없으면 내보내기와 연결을 만드는 구성 요소가 없다.
        /// </summary>
        public static IServiceCollection AddUsageTelemetry(this IServiceCollection services, Configuration configuration)
        {
            services.AddSingleton<UsageMetrics>();
            services.AddSingleton<UsageCaptureFactory>();
            services.AddSingleton<OtlpExportFailureLogger>();

            Configuration.TelemetryConfiguration? telemetry = configuration.Telemetry;
            if (telemetry is null || string.IsNullOrWhiteSpace(telemetry.Endpoint))
                return services;

            Uri metricsUri = new Uri(new Uri(telemetry.Endpoint), "v1/metrics");

            services.AddOpenTelemetry()
                .ConfigureResource(resource => resource.AddService(ServiceName))
                .WithMetrics(metrics => metrics
                    .AddMeter(UsageMetrics.MeterName)
                    .AddOtlpExporter((exporter, reader) =>
                    {
                        exporter.Endpoint = metricsUri;
                        exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
                        exporter.TimeoutMilliseconds = ExportTimeoutMilliseconds;

                        reader.TemporalityPreference = MetricReaderTemporalityPreference.Delta;
                        reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds =
                            telemetry.ResolveExportInterval() * 1000;
                    }));

            return services;
        }
    }
}
