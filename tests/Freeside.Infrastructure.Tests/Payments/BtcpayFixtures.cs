namespace Freeside.Infrastructure.Tests.Payments;

/// <summary>The captured BTCPay 2.5.1 webhooks (tests/Fixtures/README.md).</summary>
internal static class BtcpayFixtures
{
    public const string Secret = "regtest-fixture-webhook-secret-0001";
    public const string StoreId = "8tey1pkxQoeLdaVs1o7eu6kW5xsaMuPUbArs9BfEChkv";

    private static readonly string _directory = Path.Combine(AppContext.BaseDirectory, "Fixtures", "btcpay-2.5.1");

    public static IEnumerable<string> Names =>
        Directory.EnumerateFiles(_directory, "*.json").Select(Path.GetFileNameWithoutExtension).Order().Cast<string>();

    public static byte[] Body(string name) => File.ReadAllBytes(Path.Combine(_directory, name + ".json"));

    public static string Signature(string name) => File.ReadAllText(Path.Combine(_directory, name + ".sig")).Trim();
}
