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

namespace ThirdParty.Billing
{
    // <ExternalHierarchy>
    // Another pretend package type: an unsealed base class and one subclass.
    public class Charge
    {
        public Charge(string id, decimal amount)
        {
            Id = id;
            Amount = amount;
        }

        public string Id { get; }

        public decimal Amount { get; }
    }

    public sealed class RecurringCharge : Charge
    {
        public RecurringCharge(string id, decimal amount, int periodDays) : base(id, amount)
        {
            PeriodDays = periodDays;
        }

        public int PeriodDays { get; }
    }
    // </ExternalHierarchy>

    // The same Money after a package update added an optional memo.
    public class MoneyWithMemo
    {
        public MoneyWithMemo(decimal amount, string currency, string? memo)
        {
            Amount = amount;
            Currency = currency;
            Memo = memo;
        }

        public decimal Amount { get; }

        public string Currency { get; }

        public string? Memo { get; }
    }
}

namespace DocsExamples.SourceGenerated
{
    using ThirdParty.Billing;

    // <Formatter>
    // A decimal as its four int32 parts. Unlike ToString() and Parse, this doesn't depend on the
    // current culture, and it keeps the decimal's scale. Generated serializers write decimals this way.
    internal static class DecimalCodec
    {
        public static void Write(ref MessagePackWriter writer, decimal value)
        {
            writer.WriteArrayHeader(4);
            foreach (var part in decimal.GetBits(value))
                writer.WriteInt32(part);
        }

        public static decimal Read(ref MessagePackReader reader)
        {
            var count = reader.ReadArrayHeader();
            if (count != 4)
                throw new SerializationException($"Expected 4 decimal parts, got {count}.");

            return new decimal(new[] { reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32() });
        }

        public static int SizeOf(decimal value) => MessagePackSizes.SizeOfDecimal(value);
    }

    public sealed class MoneyFormatter : IAkkaMessagePackFormatter<Money>
    {
        // Wire keys are permanent. Never reuse or renumber one.
        private const int AmountKey = 1;
        private const int CurrencyKey = 2;

        public void Write(ref MessagePackWriter writer, Money value)
        {
            Check(value);

            // One top-level value: a map with integer keys.
            writer.WriteMapHeader(2);

            writer.WriteInt32(AmountKey);
            DecimalCodec.Write(ref writer, value.Amount);

            writer.WriteInt32(CurrencyKey);
            writer.WriteString(value.Currency);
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
                        amount = DecimalCodec.Read(ref reader);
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

        public int SizeOf(Money value)
        {
            Check(value);

            return MessagePackSizes.SizeOfMapHeader(2)
                + MessagePackSizes.SizeOfInt32(AmountKey)
                + DecimalCodec.SizeOf(value.Amount)
                + MessagePackSizes.SizeOfInt32(CurrencyKey)
                + MessagePackSizes.SizeOfString(value.Currency);
        }

        // The package has no null checks, but Read rejects a missing currency. Refuse null here too,
        // in both Write and SizeOf, so a value that can't be read back is never written.
        private static void Check(Money? value)
        {
            if (value is null || value.Currency is null)
                throw new SerializationException("Cannot write a null Money or a Money with a null currency.");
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

    // Same keys 1 and 2 as MoneyFormatter. Key 3 is new and optional.
    public sealed class MoneyWithMemoFormatter : IAkkaMessagePackFormatter<MoneyWithMemo>
    {
        private const int AmountKey = 1;
        private const int CurrencyKey = 2;
        private const int MemoKey = 3;

        public void Write(ref MessagePackWriter writer, MoneyWithMemo value)
        {
            Check(value);
            writer.WriteMapHeader(value.Memo is null ? 2 : 3);

            writer.WriteInt32(AmountKey);
            DecimalCodec.Write(ref writer, value.Amount);

            writer.WriteInt32(CurrencyKey);
            writer.WriteString(value.Currency);

            // <MemoWrite>
            if (value.Memo is not null)
            {
                writer.WriteInt32(MemoKey);
                writer.WriteString(value.Memo);
            }
            // </MemoWrite>
        }

        public MoneyWithMemo Read(ref MessagePackReader reader)
        {
            decimal? amount = null;
            string? currency = null;
            string? memo = null;

            var entries = reader.ReadMapHeader();
            for (var i = 0; i < entries; i++)
            {
                switch (reader.ReadInt32())
                {
                    case AmountKey:
                        amount = DecimalCodec.Read(ref reader);
                        break;
                    case CurrencyKey:
                        currency = reader.ReadString();
                        break;
                    // <MemoRead>
                    case MemoKey:
                        memo = reader.ReadString();
                        break;
                    // </MemoRead>
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (amount is null)
                throw new SerializationException("A Money payload has no amount (key 1).");
            if (currency is null)
                throw new SerializationException("A Money payload has no currency (key 2).");

            return new MoneyWithMemo(amount.Value, currency, memo);
        }

        public int SizeOf(MoneyWithMemo value)
        {
            Check(value);

            return MessagePackSizes.SizeOfMapHeader(value.Memo is null ? 2 : 3)
                + MessagePackSizes.SizeOfInt32(AmountKey)
                + DecimalCodec.SizeOf(value.Amount)
                + MessagePackSizes.SizeOfInt32(CurrencyKey)
                + MessagePackSizes.SizeOfString(value.Currency)
                // <MemoSize>
                + (value.Memo is null ? 0 : MessagePackSizes.SizeOfInt32(MemoKey) + MessagePackSizes.SizeOfString(value.Memo));
                // </MemoSize>
        }

        private static void Check(MoneyWithMemo? value)
        {
            if (value is null || value.Currency is null)
                throw new SerializationException("Cannot write a null MoneyWithMemo or one with a null currency.");
        }
    }

    // <HierarchyFormatter>
    public sealed class ChargeFormatter : IAkkaMessagePackFormatter<Charge>
    {
        private const int TagKey = 1;
        private const int IdKey = 2;
        private const int AmountKey = 3;
        private const int PeriodKey = 4; // only for RecurringCharge

        private const int PlainCharge = 0;
        private const int RecurringChargeTag = 1;

        // The formatter receives the real object, so it can tell the subclasses apart. Compare the
        // exact type: a subclass of RecurringCharge must not be written as a RecurringCharge.
        // A type it doesn't know is refused, instead of being written as a plain Charge.
        // Write and SizeOf both call this, so both refuse the same values.
        private static int TagOf(Charge? value)
        {
            if (value is null || value.Id is null)
                throw new SerializationException("Cannot write a null Charge or a Charge with a null id.");

            var type = value.GetType();
            if (type == typeof(Charge))
                return PlainCharge;
            if (type == typeof(RecurringCharge))
                return RecurringChargeTag;

            throw new SerializationException($"ChargeFormatter cannot write [{type}].");
        }

        public void Write(ref MessagePackWriter writer, Charge value)
        {
            var tag = TagOf(value);

            writer.WriteMapHeader(tag == RecurringChargeTag ? 4 : 3);
            writer.WriteInt32(TagKey);
            writer.WriteInt32(tag);
            writer.WriteInt32(IdKey);
            writer.WriteString(value.Id);
            writer.WriteInt32(AmountKey);
            DecimalCodec.Write(ref writer, value.Amount);

            if (tag == RecurringChargeTag)
            {
                writer.WriteInt32(PeriodKey);
                writer.WriteInt32(((RecurringCharge)value).PeriodDays);
            }
        }

        public Charge Read(ref MessagePackReader reader)
        {
            int? tag = null;
            string? id = null;
            decimal? amount = null;
            int? periodDays = null;

            var entries = reader.ReadMapHeader();
            for (var i = 0; i < entries; i++)
            {
                switch (reader.ReadInt32())
                {
                    case TagKey:
                        tag = reader.ReadInt32();
                        break;
                    case IdKey:
                        id = reader.ReadString();
                        break;
                    case AmountKey:
                        amount = DecimalCodec.Read(ref reader);
                        break;
                    case PeriodKey:
                        periodDays = reader.ReadInt32();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (tag is null || id is null || amount is null)
                throw new SerializationException("A Charge payload is missing its tag, id or amount.");

            return tag switch
            {
                PlainCharge => new Charge(id, amount.Value),
                RecurringChargeTag when periodDays is not null => new RecurringCharge(id, amount.Value, periodDays.Value),
                RecurringChargeTag => throw new SerializationException("A recurring charge payload has no period (key 4)."),
                _ => throw new SerializationException($"Unknown Charge tag [{tag}].")
            };
        }

        public int SizeOf(Charge value)
        {
            var tag = TagOf(value);
            var size = MessagePackSizes.SizeOfMapHeader(tag == RecurringChargeTag ? 4 : 3)
                + MessagePackSizes.SizeOfInt32(TagKey) + MessagePackSizes.SizeOfInt32(tag)
                + MessagePackSizes.SizeOfInt32(IdKey) + MessagePackSizes.SizeOfString(value.Id)
                + MessagePackSizes.SizeOfInt32(AmountKey) + DecimalCodec.SizeOf(value.Amount);

            if (tag == RecurringChargeTag)
                size += MessagePackSizes.SizeOfInt32(PeriodKey) + MessagePackSizes.SizeOfInt32(((RecurringCharge)value).PeriodDays);

            return size;
        }
    }

    public interface IChargeProtocol
    {
    }

    [AkkaSerializable(Manifest = "charge-batch-v1")]
    public sealed record ChargeBatch([property: AkkaField(1)] Charge First) : IChargeProtocol;

    [AkkaSerializer<IChargeProtocol>("charges", 120302)]
    [AkkaSerializerIncludes<Charge>(Manifest = "charge-v1")]
    [AkkaSerializerFormatter<Charge, ChargeFormatter>]
    public sealed partial class ChargeSerializer : AkkaSerializer
    {
        public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
    }
    // </HierarchyFormatter>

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
