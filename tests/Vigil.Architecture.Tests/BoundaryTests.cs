using System.Reflection;
using NetArchTest.Rules;
using Vigil.Agent;
using Vigil.Cases;
using Vigil.Ledger;
using Vigil.Payments;
using Vigil.Risk;
using Xunit;

namespace Vigil.Architecture.Tests;

/// <summary>The boundaries of ADR-001 and ADR-006, checked on every build.</summary>
public sealed class BoundaryTests
{
    private static readonly Assembly[] Services =
        [typeof(PaymentSaga).Assembly, typeof(LedgerStore).Assembly, typeof(RiskRules).Assembly, typeof(CaseHandler).Assembly, typeof(AgentHandler).Assembly];

    [Fact]
    public void Services_share_only_contracts_and_infrastructure()
    {
        string[] serviceNames = Services.Select(a => a.GetName().Name!).ToArray();
        foreach (Assembly service in Services)
        {
            string[] references = service.GetReferencedAssemblies().Select(r => r.Name!).ToArray();
            Assert.Empty(references.Intersect(serviceNames));
        }
    }

    [Fact]
    public void Payment_saga_is_pure_domain_code()
    {
        NetArchTest.Rules.TestResult result = Types.InAssembly(typeof(PaymentSaga).Assembly)
            .That().HaveName(nameof(PaymentSaga))
            .ShouldNot().HaveDependencyOnAny("Npgsql", "Dapper", "Confluent.Kafka", "Microsoft.AspNetCore")
            .GetResult();

        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void Agent_has_no_database_or_write_path()
    {
        // ADR-006: the agent reads through GET-only tools and publishes advice; it cannot touch a database.
        NetArchTest.Rules.TestResult result = Types.InAssembly(typeof(AgentHandler).Assembly)
            .ShouldNot().HaveDependencyOnAny("Npgsql", "Dapper")
            .GetResult();

        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }

    [Fact]
    public void Risk_rules_have_no_io()
    {
        NetArchTest.Rules.TestResult result = Types.InAssembly(typeof(RiskRules).Assembly)
            .That().HaveName(nameof(RiskRules))
            .ShouldNot().HaveDependencyOnAny("StackExchange.Redis", "Confluent.Kafka", "System.Net.Http")
            .GetResult();

        Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
    }
}
