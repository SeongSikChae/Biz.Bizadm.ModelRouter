using System.Configuration;
using System.Configuration.Annotation;
using Biz.Bizadm.ModelRouter.Server.Models.Provider.Azure.Foundry;

namespace Biz.Bizadm.ModelRouter.Server
{
    public enum ProviderType
    {
        AzureFoundry = 0,
        OpenAI = 1,
        Anthropic = 2
    }

    public enum ApiProtocol
    {
        OpenAI = 0,
        Anthropic = 1
    }

    public sealed class Configuration : IValidatableConfiguration
    {
        [Property(PropertyType.STRING, required: true)]
        public string ContentRootPath { get; set; } = null!;

        [Property(PropertyType.USHORT, required: true)]
        public ushort? Port { get; set; }

        public SslConfiguration? Ssl { get; set; }

        /// <summary>
        /// 공급자 이름 → 공급자 설정. 요청 model은 모든 공급자의 Models[].Name 중 하나와 일치해야 한다.
        /// </summary>
        public Dictionary<string, ProviderConfiguration> Providers { get; set; } = null!;

        public KmsConfiguration Kms { get; set; } = null!;

        /// <summary>
        /// 모델별 reasoning 정책.
        /// YAML 예:
        /// ReasoningByModel:
        ///   Bizadm-GPT-6-LUNA:
        ///     Effort: medium
        ///     ChatToolsMode: BridgeToResponses
        ///     SupportsNone: true
        ///   Bizadm-GPT-6.1-SOL:
        ///     Effort: medium
        ///     ChatToolsMode: BridgeToResponses
        ///     SupportsNone: false
        /// </summary>
        public Dictionary<string, ModelReasoningOptions>? ReasoningByModel { get; set; }

        /// <summary>
        /// 사용량 지표 전송 설정. 객체가 없거나 Endpoint가 없으면 지표를 보내지 않는다.
        /// </summary>
        public TelemetryConfiguration? Telemetry { get; set; }

        public void Validate()
        {
            if (Ssl is not null)
                ConfigurationValidator.Validate(Ssl);

            if (Providers is null || Providers.Count == 0)
                throw new Exception("config field 'Providers' must contain at least one provider");

            HashSet<string> modelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach ((string name, ProviderConfiguration? provider) in Providers)
            {
                if (provider is null)
                    throw new Exception($"provider '{name}' must be provided");

                ConfigurationValidator.Validate(provider);
                provider.Validate();

                foreach (ProviderModelConfiguration model in provider.Models!)
                {
                    if (!modelNames.Add(model.Name))
                        throw new Exception($"model '{model.Name}' is defined in more than one provider");
                }
            }

            if (Kms is null)
                throw new Exception("config field 'Kms' must be provided");
            ConfigurationValidator.Validate(Kms);

            Telemetry?.Validate();
        }

        public sealed class TelemetryConfiguration
        {
            /// <summary>생략 시 내보내기 주기(초).</summary>
            public const int DefaultExportIntervalSeconds = 60;

            /// <summary>받는 서버의 주소. http 또는 https 절대 URI이며 경로 없이 쓴다. 시스템이 /v1/metrics를 붙여 보낸다.</summary>
            public string? Endpoint { get; set; }

            /// <summary>내보내기 주기(초). 1 이상. 생략하면 60.</summary>
            public int? ExportIntervalSeconds { get; set; }

            /// <summary>
            /// 생략한 주기의 기본값을 돌려준다. 공개 get 전용 속성으로 두면 설정 파일 다시 쓰기 때
            /// 파일에 들어가 다음 기동에서 읽지 못하므로, 기존 Resolve* 메서드와 같은 방식으로 둔다.
            /// </summary>
            public int ResolveExportInterval()
                => ExportIntervalSeconds ?? DefaultExportIntervalSeconds;

            public void Validate()
            {
                if (ExportIntervalSeconds is < 1)
                    throw new Exception($"config field 'Telemetry.ExportIntervalSeconds' must be 1 or greater: {ExportIntervalSeconds}");

                if (string.IsNullOrWhiteSpace(Endpoint))
                    return;

                if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out Uri? uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    throw new Exception($"config field 'Telemetry.Endpoint' must be an absolute http(s) URI: {Endpoint}");

                if (uri.AbsolutePath != "/")
                    throw new Exception($"config field 'Telemetry.Endpoint' must not include a path; the system appends /v1/metrics: {Endpoint}");
            }
        }

        public sealed class PricingConfiguration
        {
            /// <summary>입력 토큰 100만 개당 USD.</summary>
            public decimal? Input { get; set; }

            /// <summary>출력 토큰 100만 개당 USD.</summary>
            public decimal? Output { get; set; }

            /// <summary>캐시 읽기 토큰 100만 개당 USD.</summary>
            public decimal? CacheRead { get; set; }

            /// <summary>5분 보관 캐시 생성 토큰 100만 개당 USD.</summary>
            public decimal? CacheCreation5m { get; set; }

            /// <summary>1시간 보관 캐시 생성 토큰 100만 개당 USD.</summary>
            public decimal? CacheCreation1h { get; set; }

            // 값이 없는 필드는 0으로 읽는다. 속성이 아닌 메서드로 두어 설정 파일 다시 쓰기에 들어가지 않게 한다.
            public decimal InputOrZero() => Input ?? 0m;

            public decimal OutputOrZero() => Output ?? 0m;

            public decimal CacheReadOrZero() => CacheRead ?? 0m;

            public decimal CacheCreation5mOrZero() => CacheCreation5m ?? 0m;

            public decimal CacheCreation1hOrZero() => CacheCreation1h ?? 0m;

            public void Validate(string modelName)
            {
                ValidateField(modelName, nameof(Input), Input);
                ValidateField(modelName, nameof(Output), Output);
                ValidateField(modelName, nameof(CacheRead), CacheRead);
                ValidateField(modelName, nameof(CacheCreation5m), CacheCreation5m);
                ValidateField(modelName, nameof(CacheCreation1h), CacheCreation1h);
            }

            private static void ValidateField(string modelName, string fieldName, decimal? value)
            {
                if (value is < 0m)
                    throw new Exception($"model '{modelName}' field 'Pricing.{fieldName}' must be 0 or greater: {value}");
            }
        }

        public sealed class SslConfiguration
        {
            [Property(PropertyType.BOOL, DefaultValue = "false")]
            public bool? UseSsl { get; set; } = null!;

            [Property(PropertyType.STRING, required: true, Parent = "UseSsl")]
            public string ServerCertificate { get; set; } = null!;

            [Property(PropertyType.STRING, required: true, Parent = "UseSsl")]
            public string ServerCertificatePassword { get; set; } = null!;

            [Property(PropertyType.STRING, required: false)]
            public string? CertificateChain { get; set; }

            [Property(PropertyType.STRING, required: false)]
            public string? IncludeCipherSuites { get; set; }
        }

        public sealed class ProviderConfiguration
        {
            /// <summary>필수. 생략 시 enum 기본값으로 조용히 바뀌지 않도록 nullable로 둔다.</summary>
            public ProviderType? Type { get; set; }

            [Property(PropertyType.STRING, required: true)]
            public string Endpoint { get; set; } = null!;

            [Property(PropertyType.STRING, required: true)]
            public string Key { get; set; } = null!;

            public List<ProviderModelConfiguration>? Models { get; set; }

            public void Validate()
            {
                if (Type is null || !Enum.IsDefined(Type.Value))
                    throw new ArgumentOutOfRangeException(nameof(Type), Type, "Provider 'Type' must be Anthropic, AzureFoundry or OpenAI.");

                if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out Uri? uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    throw new Exception($"provider 'Endpoint' must be an absolute http(s) URI: {Endpoint}");

                if (Models is null || Models.Count == 0)
                    throw new Exception("provider must define at least one model in 'Models'");

                foreach (ProviderModelConfiguration? model in Models)
                {
                    if (model is null || string.IsNullOrWhiteSpace(model.Name))
                        throw new Exception("model 'Name' must be provided");
                    if (AzureFoundryChatClient.TrySplitModelEffortSuffix(model.Name, out _, out _))
                        throw new Exception($"model name '{model.Name}' must not end with an effort suffix (-none, -low, -medium, -high, -xhigh, -max)");
                    ResolveApi(model);
                    model.Pricing?.Validate(model.Name);
                }
            }

            public ApiProtocol ResolveApi(ProviderModelConfiguration model)
            {
                return (Type!.Value, model.Api) switch
                {
                    (ProviderType.AzureFoundry, ApiProtocol api) => api,
                    (ProviderType.AzureFoundry, null) => ApiProtocol.OpenAI,
                    (ProviderType.OpenAI, null or ApiProtocol.OpenAI) => ApiProtocol.OpenAI,
                    (ProviderType.Anthropic, null or ApiProtocol.Anthropic) => ApiProtocol.Anthropic,
                    _ => throw new Exception($"Api '{model.Api}' is not supported by provider type '{Type}'")
                };
            }
        }

        public sealed class ProviderModelConfiguration
        {
            /// <summary>클라이언트가 요청 model로 보내는 이름. 모든 공급자에서 고유해야 한다.</summary>
            public string Name { get; set; } = null!;

            /// <summary>upstream에 보낼 실제 모델 ID/배포명. 생략하면 Name. 공급자 간 중복 허용.</summary>
            public string? UpstreamModel { get; set; }

            /// <summary>AzureFoundry에서만 선택. 생략 시 Type 기본값.</summary>
            public ApiProtocol? Api { get; set; }

            /// <summary>모델 단가(100만 토큰당 USD). 없으면 단가가 없는 모델이다.</summary>
            public PricingConfiguration? Pricing { get; set; }

            public string ResolveUpstreamModel()
                => string.IsNullOrWhiteSpace(UpstreamModel) ? Name : UpstreamModel;
        }

        public sealed class KmsConfiguration
        {
            [Property(PropertyType.STRING, required: true)]
            public string DekFilePath { get; set; } = null!;

            [Property(PropertyType.STRING, required: false)]
            public string? KekSalt { get; set; }

            [Property(PropertyType.INT, required: false, DefaultValue = "600000")]
            public int? KekIterations { get; set; }

            [Property(PropertyType.STRING, required: false)]
            public string? CredentialStore { get; set; }
        }
    }
}
