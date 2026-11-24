using System.Security.Cryptography;
using System.Text;

namespace Vigil.Contracts;

/// <summary>
/// Deterministic synthetic accounts for local runs, load tests and the lab. The ledger seeds them when
/// <c>Ledger:SeedDemoAccounts</c> is on; the payments API lists them so test clients can find them.
/// </summary>
public static class DemoAccounts
{
    public const string Currency = "PLN";

    /// <summary>Opening balance of every demo customer: 1,000,000.00 PLN.</summary>
    public const long OpeningBalanceMinor = 100_000_000;

    // Enough payers that a load test does not trip the velocity rule for everyone: at 300 payments/s over seven
    // minutes, 5 000 payers average about 25 payments each instead of 550 (the first lab run used 200).
    public static IReadOnlyList<Guid> Customers { get; } = Make("customer", 5000);
    public static IReadOnlyList<Guid> Merchants { get; } = Make("merchant", 20);

    private static Guid[] Make(string kind, int count) =>
        Enumerable.Range(1, count).Select(i => DeterministicGuid($"vigil-demo-{kind}-{i:D4}")).ToArray();

    /// <summary>A stable GUID from a name (first 16 bytes of SHA-256, version 8 / RFC 9562 custom).</summary>
    public static Guid DeterministicGuid(string name)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(name), hash);
        Span<byte> bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // version 8
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true);
    }
}
