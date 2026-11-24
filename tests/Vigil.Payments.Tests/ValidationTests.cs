using Vigil.Payments;
using Xunit;

namespace Vigil.Payments.Tests;

public sealed class ValidationTests
{
    private static CreatePaymentRequest Valid() => new(Guid.NewGuid(), Guid.NewGuid(), 100, "PLN", "rent", null, null);

    [Fact]
    public void Accepts_a_valid_request() => Assert.Empty(PaymentsApi.Validate(Valid(), "key-1"));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Requires_an_idempotency_key(string? key) =>
        Assert.Contains(PaymentsApi.IdempotencyHeader, PaymentsApi.Validate(Valid(), key).Keys);

    [Fact]
    public void Rejects_non_positive_amounts() =>
        Assert.Contains("AmountMinor", PaymentsApi.Validate(Valid() with { AmountMinor = 0 }, "k").Keys);

    [Theory]
    [InlineData("PL")]
    [InlineData("PL1")]
    [InlineData("EURO")]
    public void Rejects_malformed_currency(string currency) =>
        Assert.Contains("Currency", PaymentsApi.Validate(Valid() with { Currency = currency }, "k").Keys);

    [Fact]
    public void Rejects_paying_yourself()
    {
        Guid account = Guid.NewGuid();
        Assert.Contains("PayeeAccountId", PaymentsApi.Validate(Valid() with { PayerAccountId = account, PayeeAccountId = account }, "k").Keys);
    }

    [Fact]
    public void Rejects_long_memo() =>
        Assert.Contains("Memo", PaymentsApi.Validate(Valid() with { Memo = new string('x', 141) }, "k").Keys);
}
