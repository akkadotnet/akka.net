//-----------------------------------------------------------------------
// <copyright file="ExternalTypeFormatterExample.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Immutable;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;

// <ExternalType>
namespace ThirdParty.Billing
{
    // Stands in for a type from a NuGet package you cannot edit. It has no Akka attributes.
    public class Money
    {
        public Money(decimal amount, string currency)
        {
            Amount = amount;
            Currency = currency;
        }

        public decimal Amount { get; }

        public string Currency { get; }
    }
}
// </ExternalType>

namespace DocsExamples.SourceGenerated
{
    using ThirdParty.Billing;

    // <Formatter>
    public sealed class MoneyFormatter : IAkkaMessagePackFormatter<Money>
    {
        // Wire keys are permanent. Never reuse or renumber one.
        private const int AmountKey = 1;
        private const int CurrencyKey = 2;

        public void Write(ref MessagePackWriter writer, Money value)
        {
            // One top-level value: a map with integer keys.
            writer.WriteMapHeader(2);

            writer.Write(AmountKey);
            WriteDecimal(ref writer, value.Amount);

            writer.Write(CurrencyKey);
            writer.Write(value.Currency);
        }

        public Money Read(ref MessagePackReader reader)
        {
            decimal? amount = null;
            string? currency = null;

            var entries = reader.ReadMapHeader();
            for (var i = 0; i < entries; i++)
            {
                switch (reader.ReadInt32())
                {
                    case AmountKey:
                        amount = ReadDecimal(ref reader);
                        break;
                    case CurrencyKey:
                        currency = reader.ReadString();
                        break;
                    default:
                        // A key from a newer version of this formatter. Skip its value.
                        reader.Skip();
                        break;
                }
            }

            if (amount is null)
                throw new SerializationException("A Money payload has no amount (key 1).");
            if (currency is null)
                throw new SerializationException("A Money payload has no currency (key 2).");

            return new Money(amount.Value, currency);
        }

        public int SizeOf(Money value) =>
            MessagePackSizes.SizeOfMapHeader(2)
            + MessagePackSizes.SizeOfInt32(AmountKey)
            + MessagePackSizes.SizeOfDecimal(value.Amount)
            + MessagePackSizes.SizeOfInt32(CurrencyKey)
            + MessagePackSizes.SizeOfString(value.Currency);

        // A decimal travels as its four int32 parts: the same encoding generated serializers
        // use. ToString() would depend on the current culture.
        private static void WriteDecimal(ref MessagePackWriter writer, decimal value)
        {
            var bits = decimal.GetBits(value);
            writer.WriteArrayHeader(4);
            foreach (var part in bits)
                writer.Write(part);
        }

        private static decimal ReadDecimal(ref MessagePackReader reader)
        {
            var count = reader.ReadArrayHeader();
            if (count != 4)
                throw new SerializationException($"Expected 4 decimal parts, got {count}.");

            var bits = new[] { reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32() };
            return new decimal(bits);
        }
    }
    // </Formatter>

    // <Messages>
    public interface IBillingProtocol
    {
    }

    // A message you own, with the external type as a field.
    [AkkaSerializable(Manifest = "invoice-v1")]
    public sealed record Invoice(
        [property: AkkaField(1)] string InvoiceId,
        [property: AkkaField(2)] Money Total) : IBillingProtocol;
    // </Messages>

    // <Serializer>
    [AkkaSerializer<IBillingProtocol>("billing", 120301)]
    [AkkaSerializerIncludes<Money>(Manifest = "money-v1")]
    [AkkaSerializerFormatter<Money, MoneyFormatter>]
    public sealed partial class BillingSerializer : AkkaSerializer
    {
        public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
    }
    // </Serializer>

    public static class BillingSystem
    {
        // <Registration>
        public static ActorSystemSetup CreateSetup() =>
            ActorSystemSetup.Create(SerializationSetup.Create(system =>
                ImmutableHashSet.Create(BillingSerializer.CreateSerializerDetails(system))));

        public static ActorSystem Create() => ActorSystem.Create("billing", CreateSetup());
        // </Registration>
    }
}
