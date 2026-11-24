using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using Vigil.Payments;
using Xunit;

namespace Vigil.Payments.Tests;

/// <summary>
/// The payments API against a real Postgres. Background services (Kafka consumer, outbox relay, sweeper) are
/// removed, so the test sees exactly what one request commits.
/// </summary>
public sealed class IdempotencyApiTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private WebApplicationFactory<PaymentsApiMarker> _factory = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        _factory = new WebApplicationFactory<PaymentsApiMarker>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:paymentsdb", _postgres.GetConnectionString());
            b.UseSetting("ConnectionStrings:kafka", "localhost:1"); // never contacted: no background services
            b.ConfigureTestServices(s => s.RemoveAll<IHostedService>());
        });
        _client = _factory.CreateClient();
    }

    [Fact]
    public async Task Concurrent_requests_with_one_key_create_one_payment()
    {
        var body = new CreatePaymentRequest(Guid.NewGuid(), Guid.NewGuid(), 4_200, "pln", "rent", null, null);

        HttpResponseMessage[] responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Post("key-concurrent", body)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        var ids = await Task.WhenAll(responses.Select(r => r.Content.ReadFromJsonAsync<PaymentAccepted>(TestContext.Current.CancellationToken)));
        Assert.Single(ids.Select(i => i!.PaymentId).Distinct());
        Assert.Equal(19, responses.Count(r => r.Headers.Contains("Idempotent-Replayed")));

        await using NpgsqlConnection c = new(_postgres.GetConnectionString());
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM payments WHERE idempotency_key = 'key-concurrent'"));
        // One PaymentInitiated and one ReserveFunds, not twenty of each.
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("SELECT count(*) FROM outbox WHERE correlation_id = @id", new { id = ids[0]!.PaymentId.ToString() }));
    }

    [Fact]
    public async Task Same_key_with_a_different_body_is_rejected()
    {
        var body = new CreatePaymentRequest(Guid.NewGuid(), Guid.NewGuid(), 100, "PLN", null, null, null);
        Assert.Equal(HttpStatusCode.Accepted, (await Post("key-conflict", body)).StatusCode);

        HttpResponseMessage second = await Post("key-conflict", body with { AmountMinor = 101 });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
    }

    [Fact]
    public async Task Accepted_payment_is_readable_and_waits_for_ledger_and_risk()
    {
        var body = new CreatePaymentRequest(Guid.NewGuid(), Guid.NewGuid(), 100, "PLN", null, null, null);
        var accepted = await (await Post("key-read", body)).Content.ReadFromJsonAsync<PaymentAccepted>(TestContext.Current.CancellationToken);

        var view = await _client.GetFromJsonAsync<PaymentView>($"/payments/{accepted!.PaymentId}", TestContext.Current.CancellationToken);

        Assert.Equal("Initiated", view!.Status);
        Assert.False(view.FundsReserved);
        Assert.Null(view.RiskBand);
    }

    [Fact]
    public async Task Missing_key_is_a_validation_error()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync("/payments",
            new CreatePaymentRequest(Guid.NewGuid(), Guid.NewGuid(), 100, "PLN", null, null, null), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private Task<HttpResponseMessage> Post(string key, CreatePaymentRequest body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/payments") { Content = JsonContent.Create(body) };
        request.Headers.Add(PaymentsApi.IdempotencyHeader, key);
        return _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}

internal static class ServiceCollectionTestExtensions
{
    public static void RemoveAll<T>(this IServiceCollection services)
    {
        foreach (ServiceDescriptor d in services.Where(d => d.ServiceType == typeof(T)).ToList())
        {
            services.Remove(d);
        }
    }
}
