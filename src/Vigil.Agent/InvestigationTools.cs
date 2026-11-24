using System.Text.Json;
using Anthropic.Models.Messages;

namespace Vigil.Agent;

/// <summary>Runs one of the agent's tools. Production reads the APIs; evals use recorded fixtures.</summary>
public interface IInvestigationTools
{
    Task<string> RunAsync(string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct);
}

/// <summary>
/// The agent's tools. All read-only HTTP GETs against the payments and cases APIs: there is no tool that changes
/// state, so a fooled model can at worst give bad advice to a human (ADR-006).
/// </summary>
public sealed class InvestigationTools(IHttpClientFactory http) : IInvestigationTools
{
    public const string PaymentsClient = "payments";
    public const string CasesClient = "cases";

    public static IReadOnlyList<ToolUnion> Definitions { get; } =
    [
        Define("payer_recent_payments", "Recent payments SENT by an account (newest first): payee, amount, status, risk score.", "account_id"),
        Define("payee_incoming_payments", "Recent payments RECEIVED by an account (newest first). Many different payers in a short time can mean a mule account.", "account_id"),
        Define("payer_previous_cases", "Earlier review cases of a payer and how analysts decided them.", "account_id"),
    ];

    public async Task<string> RunAsync(string name, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!input.TryGetValue("account_id", out JsonElement value) || !Guid.TryParse(value.GetString(), out Guid account))
        {
            return Error("account_id must be an account id (GUID)");
        }
        (string client, string path) = name switch
        {
            "payer_recent_payments" => (PaymentsClient, $"/accounts/{account}/payments?role=payer&limit=20"),
            "payee_incoming_payments" => (PaymentsClient, $"/accounts/{account}/payments?role=payee&limit=20"),
            "payer_previous_cases" => (CasesClient, $"/cases?payer={account}"),
            _ => ("", ""),
        };
        if (client.Length == 0)
        {
            return Error($"unknown tool {name}");
        }
        using HttpResponseMessage response = await http.CreateClient(client).GetAsync(new Uri(path, UriKind.Relative), ct);
        string body = await response.Content.ReadAsStringAsync(ct);
        return response.IsSuccessStatusCode ? body : Error($"HTTP {(int)response.StatusCode}");
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });

    private static Tool Define(string name, string description, string parameter) => new()
    {
        Name = name,
        Description = description,
        InputSchema = new()
        {
            Properties = new Dictionary<string, JsonElement>
            {
                [parameter] = JsonSerializer.SerializeToElement(new { type = "string", description = "Account id (GUID)" }),
            },
            Required = [parameter],
        },
    };
}
