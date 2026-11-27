using Biz.Bizadm.ModelRouter.Server;
using YamlDotNet.Serialization;

namespace Biz.Bizadm.ModelRouter.Tests;

[TestClass]
public sealed class TelemetryConfigurationTests
{
    private const string Providers = """
        Providers:
          p:
            Type: OpenAI
            Endpoint: https://api.example
            Key: k
            Models:
              - Name: m1
        """;

    private static string ProvidersWithPricing(string pricingLines) =>
        "Providers:\n  p:\n    Type: OpenAI\n    Endpoint: https://api.example\n    Key: k\n"
        + "    Models:\n      - Name: m1\n        Pricing:\n" + pricingLines;

    private static Configuration Load(string providers, string? telemetry = null)
    {
        string yaml = ProviderSupportTests.CreateYaml(providers);
        if (telemetry is not null)
            yaml += telemetry;
        return ProviderSupportTests.DeserializeConfiguration(yaml);
    }

    private static string TelemetryYaml(string endpoint) => $"Telemetry:\n  Endpoint: \"{endpoint}\"\n";

    // R01-A17
    [TestMethod]
    [DataRow("ftp://host")]
    [DataRow("host:4318")]
    [DataRow("not a uri")]
    public void Validate_EndpointNotHttpAbsoluteUri_Throws(string endpoint)
    {
        Exception exception = Assert.ThrowsExactly<Exception>(() => Load(Providers, TelemetryYaml(endpoint)));

        StringAssert.Contains(exception.Message, "Telemetry.Endpoint");
    }

    [TestMethod]
    [DataRow("http://127.0.0.1:4318")]
    [DataRow("https://host/")]
    public void Validate_EndpointHttpAbsoluteUri_Passes(string endpoint)
    {
        Configuration configuration = Load(Providers, TelemetryYaml(endpoint));

        Assert.AreEqual(endpoint, configuration.Telemetry!.Endpoint);
    }

    // R01-A18
    [TestMethod]
    public void Validate_NegativePricing_Throws()
    {
        Exception exception = Assert.ThrowsExactly<Exception>(
            () => Load(ProvidersWithPricing("          CacheRead: -0.1\n")));

        StringAssert.Contains(exception.Message, "m1");
        StringAssert.Contains(exception.Message, "Pricing.CacheRead");
    }

    [TestMethod]
    public void Validate_ZeroPricing_Passes()
    {
        Configuration configuration = Load(ProvidersWithPricing(
            "          Input: 0\n          Output: 0\n          CacheRead: 0\n          CacheCreation5m: 0\n          CacheCreation1h: 0\n"));

        Assert.AreEqual(0m, configuration.Providers["p"].Models![0].Pricing!.CacheRead);
    }

    // R01-A23
    [TestMethod]
    [DataRow(0)]
    [DataRow(-5)]
    public void Validate_ExportIntervalBelowOne_Throws(int seconds)
    {
        Exception exception = Assert.ThrowsExactly<Exception>(
            () => Load(Providers, $"Telemetry:\n  Endpoint: http://host\n  ExportIntervalSeconds: {seconds}\n"));

        StringAssert.Contains(exception.Message, "Telemetry.ExportIntervalSeconds");
    }

    [TestMethod]
    public void Validate_ExportIntervalBelowOneWithoutEndpoint_Throws()
    {
        // Endpoint가 없어도 주기는 검사한다.
        Exception exception = Assert.ThrowsExactly<Exception>(
            () => Load(Providers, "Telemetry:\n  ExportIntervalSeconds: 0\n"));

        StringAssert.Contains(exception.Message, "Telemetry.ExportIntervalSeconds");
    }

    [TestMethod]
    public void Validate_ExportIntervalOne_Passes()
    {
        Configuration configuration = Load(Providers, "Telemetry:\n  Endpoint: http://host\n  ExportIntervalSeconds: 1\n");

        Assert.AreEqual(1, configuration.Telemetry!.ResolveExportInterval());
    }

    // R01-A24
    [TestMethod]
    [DataRow("http://host:4318/v1/metrics")]
    [DataRow("http://host/otel")]
    public void Validate_EndpointWithPath_Throws(string endpoint)
    {
        Exception exception = Assert.ThrowsExactly<Exception>(() => Load(Providers, TelemetryYaml(endpoint)));

        StringAssert.Contains(exception.Message, "Telemetry.Endpoint");
        StringAssert.Contains(exception.Message, "must not include a path");
        StringAssert.Contains(exception.Message, "/v1/metrics");
    }

    // 설정 파일 다시 쓰기(평문 보안정보 암호화 등)에서 새 항목이 사라지거나 파일을 못 읽게 되면 안 된다.
    [TestMethod]
    public void SerializeThenDeserialize_KeepsTelemetryAndPricing()
    {
        string yaml = ProviderSupportTests.CreateYaml("""
            Providers:
              p:
                Type: OpenAI
                Endpoint: https://api.example
                Key: k
                Models:
                  - Name: m1
                    Pricing:
                      Input: 3
                      Output: 15
                      CacheRead: 0.3
                      CacheCreation5m: 3.75
                      CacheCreation1h: 6
            """) + "Telemetry:\n  Endpoint: http://host:4318\n  ExportIntervalSeconds: 5\n";

        Configuration original = new Deserializer().Deserialize<Configuration>(yaml);
        string rewritten = Program.CreateConfigurationSerializer().Serialize(original);
        Configuration reloaded = new Deserializer().Deserialize<Configuration>(rewritten);

        Assert.AreEqual("http://host:4318", reloaded.Telemetry!.Endpoint);
        Assert.AreEqual(5, reloaded.Telemetry.ExportIntervalSeconds);
        Configuration.PricingConfiguration pricing = reloaded.Providers["p"].Models![0].Pricing!;
        Assert.AreEqual(3m, pricing.Input);
        Assert.AreEqual(15m, pricing.Output);
        Assert.AreEqual(0.3m, pricing.CacheRead);
        Assert.AreEqual(3.75m, pricing.CacheCreation5m);
        Assert.AreEqual(6m, pricing.CacheCreation1h);
    }

    // 생략한 값을 파일에 써 넣지 않는다(속성 기본값은 null, 기본값은 메서드로만 돌려준다).
    [TestMethod]
    public void SerializeThenDeserialize_OmittedTelemetryValuesStayOmitted()
    {
        Configuration original = new Deserializer().Deserialize<Configuration>(
            ProviderSupportTests.CreateYaml(Providers) + "Telemetry:\n  Endpoint: http://host\n");

        string rewritten = Program.CreateConfigurationSerializer().Serialize(original);
        Configuration reloaded = new Deserializer().Deserialize<Configuration>(rewritten);

        StringAssert.DoesNotMatch(rewritten, new System.Text.RegularExpressions.Regex("ExportIntervalSeconds|Pricing"));
        Assert.IsNull(reloaded.Telemetry!.ExportIntervalSeconds);
        Assert.IsNull(reloaded.Providers["p"].Models![0].Pricing);
    }

    // C01-I1: 생략하면 60, 값이 있으면 그 값.
    [TestMethod]
    public void ResolveExportInterval_OmittedIs60AndExplicitIsKept()
    {
        Configuration omitted = Load(Providers, "Telemetry:\n  Endpoint: http://host\n");
        Configuration explicitValue = Load(Providers, "Telemetry:\n  Endpoint: http://host\n  ExportIntervalSeconds: 5\n");

        Assert.AreEqual(60, omitted.Telemetry!.ResolveExportInterval());
        Assert.AreEqual(5, explicitValue.Telemetry!.ResolveExportInterval());
    }

    [TestMethod]
    public void PricingOrZero_MissingFieldsAreZero()
    {
        Configuration configuration = Load(ProvidersWithPricing("          Input: 3\n"));
        Configuration.PricingConfiguration pricing = configuration.Providers["p"].Models![0].Pricing!;

        Assert.AreEqual(3m, pricing.InputOrZero());
        Assert.AreEqual(0m, pricing.OutputOrZero());
        Assert.AreEqual(0m, pricing.CacheReadOrZero());
        Assert.AreEqual(0m, pricing.CacheCreation5mOrZero());
        Assert.AreEqual(0m, pricing.CacheCreation1hOrZero());
    }
}
