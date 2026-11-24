using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace Vigil.Contracts;

/// <summary>
/// Maps the <c>ce_type</c> header (the Protobuf full name, e.g. <c>vigil.ledger.v1.FundsReserved</c>) to a parser.
/// </summary>
public static class MessageTypes
{
    private static readonly TypeRegistry Registry = TypeRegistry.FromFiles(
        Common.V1.MoneyReflection.Descriptor,
        Payments.V1.EventsReflection.Descriptor,
        Ledger.V1.CommandsReflection.Descriptor,
        Ledger.V1.EventsReflection.Descriptor,
        Risk.V1.EventsReflection.Descriptor,
        Cases.V1.EventsReflection.Descriptor,
        Agent.V1.EventsReflection.Descriptor);

    public static string TypeName(IMessage message) => message.Descriptor.FullName;

    public static IMessage? Parse(string typeName, ReadOnlySpan<byte> payload)
    {
        MessageDescriptor? descriptor = Registry.Find(typeName);
        return descriptor?.Parser.ParseFrom(payload);
    }
}
