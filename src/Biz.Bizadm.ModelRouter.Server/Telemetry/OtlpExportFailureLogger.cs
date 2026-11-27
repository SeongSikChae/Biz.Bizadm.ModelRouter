using System.Diagnostics.Tracing;

namespace Biz.Bizadm.ModelRouter.Server.Telemetry
{
    /// <summary>
    /// OTLP exporter의 전송 실패 이벤트(<c>HttpRequestFailed</c>, <c>FailedToReachCollector</c>, <c>RequestTimedOut</c> 등)를
    /// 서버 로그로 옮긴다(R01-R10). exporter의 EventSource는 프로세스에 하나라서 같은 프로세스의 모든 exporter 이벤트를 받는다.
    /// </summary>
    public sealed class OtlpExportFailureLogger : EventListener
    {
        private const string ExporterEventSourceName = "OpenTelemetry-Exporter-OpenTelemetryProtocol";

        // EventListener는 기반 생성자 안에서 OnEventSourceCreated를 부르므로 그 시점에는 이 필드가 아직 비어 있다.
        private readonly ILogger<OtlpExportFailureLogger>? _logger;

        public OtlpExportFailureLogger(ILogger<OtlpExportFailureLogger> logger)
        {
            _logger = logger;
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            // 기반 생성자 안에서도 불리므로 이름만 보고 켠다. 로거는 쓰지 않는다.
            if (eventSource.Name == ExporterEventSourceName)
                EnableEvents(eventSource, EventLevel.Warning);

            base.OnEventSourceCreated(eventSource);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            // 생성자가 끝나기 전에 온 이벤트는 로거가 없으므로 버린다.
            ILogger<OtlpExportFailureLogger>? logger = _logger;
            if (logger is null || eventData.EventSource.Name != ExporterEventSourceName)
                return;

            string payload = eventData.Payload is null ? string.Empty : string.Join(", ", eventData.Payload);
            switch (eventData.Level)
            {
                case EventLevel.Critical:
                case EventLevel.Error:
                    logger.LogError("OTLP export failure Event={EventName} Payload={Payload}", eventData.EventName, payload);
                    break;
                case EventLevel.Warning:
                    logger.LogWarning("OTLP export failure Event={EventName} Payload={Payload}", eventData.EventName, payload);
                    break;
            }
        }
    }
}
