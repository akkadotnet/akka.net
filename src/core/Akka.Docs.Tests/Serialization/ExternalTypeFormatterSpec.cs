//-----------------------------------------------------------------------
// <copyright file="ExternalTypeFormatterSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.Serialization;
using System.Text;
using Akka.Actor.Setup;
using Akka.Serialization;
using Akka.TestKit.Xunit;
using FluentAssertions;
using FluentAssertions.Equivalency;
using MessagePack;
using ThirdParty.Billing;
using Xunit;

namespace DocsExamples.SourceGenerated
{
    /// <summary>
    /// Tests for the formatter examples on the source-generated serialization page. The generator side
    /// (dispatch, binding, diagnostics) is covered by FormatterBackedIncludeSpec in the V2 test project.
    /// </summary>
    public sealed class ExternalTypeFormatterSpec : TestKit
    {
        public ExternalTypeFormatterSpec(ITestOutputHelper output)
            : base(ActorSystemSetup.Create(SerializationSetup.Create(system => ImmutableHashSet.Create(
                BillingSerializer.CreateSerializerDetails(system),
                ChargeSerializer.CreateSerializerDetails(system)))), "external-type-spec", output)
        {
        }

        private sealed class UnknownCharge : Charge
        {
            public UnknownCharge() : base("u", 1m)
            {
            }
        }

        private sealed class DiscountedMoney : Money
        {
            public DiscountedMoney() : base(10m, "EUR")
            {
            }
        }

        public static TheoryData<object, string> Messages => new()
        {
            { new Money(1234.5600m, "EUR"), "money-v1" },
            { new Money(-0.07m, "USD"), "money-v1" },
            { new Invoice("inv-1", new Money(99.99m, "GBP")), "invoice-v1" },
            { new Charge("c-1", 12.50m), "charge-v1" },
            { new RecurringCharge("c-2", 3m, 30), "charge-v1" },
            { new ChargeBatch(new RecurringCharge("c-3", 2m, 7)), "charge-batch-v1" },
        };

        // One value per formatter. The formatters are checked directly, without a serializer around them.
        public static IEnumerable<object[]> Values => new[]
        {
            new object[] { new Money(1234.5600m, "A currency label that is well past the fixstr limit") },
            new object[] { new MoneyWithMemo(-1m, "USD", "a memo") },
            new object[] { new Charge("c-1", 12.50m) },
            new object[] { new RecurringCharge("c-2", 3m, 100000) },
        };

        // Records would compare with Equals, which is reference equality for the package types inside them.
        private static EquivalencyAssertionOptions<object> Same(EquivalencyAssertionOptions<object> options) =>
            options.RespectingRuntimeTypes().ComparingByMembers<ChargeBatch>().ComparingByMembers<Invoice>();

        private static decimal AmountOf(object message) => message switch
        {
            Money money => money.Amount,
            Invoice invoice => invoice.Total.Amount,
            ChargeBatch batch => batch.First.Amount,
            _ => ((Charge)message).Amount,
        };

        private static (int Size, byte[] Bytes) Encode(object value)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter();
            try
            {
                int size;
                switch (value)
                {
                    case Money m:
                        size = new MoneyFormatter().SizeOf(m);
                        new MoneyFormatter().Write(ref writer, m);
                        break;
                    case MoneyWithMemo m:
                        size = new MoneyWithMemoFormatter().SizeOf(m);
                        new MoneyWithMemoFormatter().Write(ref writer, m);
                        break;
                    default:
                        size = new ChargeFormatter().SizeOf((Charge)value);
                        new ChargeFormatter().Write(ref writer, (Charge)value);
                        break;
                }

                writer.WriteTo(buffer);
                return (size, buffer.WrittenSpan.ToArray());
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static object Decode(object like, byte[] bytes)
        {
            var reader = new MessagePackReader((ReadOnlyMemory<byte>)bytes);
            try
            {
                return like switch
                {
                    Money => new MoneyFormatter().Read(ref reader),
                    MoneyWithMemo => new MoneyWithMemoFormatter().Read(ref reader),
                    _ => new ChargeFormatter().Read(ref reader),
                };
            }
            finally
            {
                reader.Dispose();
            }
        }

        // Rebuilds a formatter's map payload, optionally without one key and optionally with an
        // array-valued unknown key (9) placed first.
        private static byte[] Reshape(byte[] bytes, int? dropKey = null, bool addUnknownKey = false)
        {
            using var reader = new MessagePackReader((ReadOnlyMemory<byte>)bytes);
            var count = reader.ReadMapHeader();
            var kept = new List<(int Start, int End)>();
            for (var i = 0; i < count; i++)
            {
                var start = (int)reader.BytesConsumed;
                var key = reader.ReadInt32();
                reader.Skip();
                if (key != dropKey)
                    kept.Add((start, (int)reader.BytesConsumed));
            }

            using var writer = new MessagePackWriter();
            writer.WriteMapHeader(kept.Count + (addUnknownKey ? 1 : 0));
            if (addUnknownKey)
            {
                writer.WriteInt32(9);
                writer.WriteArrayHeader(2);
                writer.WriteString("a");
                writer.WriteInt64(1L);
            }

            foreach (var (start, end) in kept)
                writer.WriteRaw(bytes.AsSpan(start, end - start));
            return writer.ToArray();
        }

        [Theory(DisplayName = "Should_RoundTrip_When_MessageGoesThroughTheActorSystem")]
        [MemberData(nameof(Messages))]
        public void Should_RoundTrip_When_MessageGoesThroughTheActorSystem(object original, string expectedManifest)
        {
            var serializer = Sys.Serialization.FindSerializerFor(original);
            var bytes = Sys.Serialization.Serialize(original);
            var manifest = Serialization.ManifestFor(serializer, original);

            manifest.Should().Be(expectedManifest);
            var results = new[]
            {
                Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), serializer.Identifier, manifest),
                Sys.Serialization.Deserialize(
                    new ReadOnlySequence<byte>(bytes), serializer.Identifier, new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest))),
            };
            foreach (var result in results)
            {
                result.GetType().Should().Be(original.GetType());
                result.Should().BeEquivalentTo(original, Same);
                // A decimal's scale doesn't take part in equality, so compare it directly.
                decimal.GetBits(AmountOf(result)).Should().Equal(decimal.GetBits(AmountOf(original)));
                Sys.Serialization.Serialize(result).Should().Equal(bytes);
            }
        }

        [Theory(DisplayName = "Should_ReturnExactSize_When_FormatterSizesAValue")]
        [MemberData(nameof(Values))]
        public void Should_ReturnExactSize_When_FormatterSizesAValue(object value)
        {
            var (size, bytes) = Encode(value);

            size.Should().Be(bytes.Length);
        }

        [Theory(DisplayName = "Should_SkipTheValue_When_PayloadHasAKeyTheReaderDoesNotKnow")]
        [MemberData(nameof(Values))]
        public void Should_SkipTheValue_When_PayloadHasAKeyTheReaderDoesNotKnow(object value)
        {
            var (_, bytes) = Encode(value);

            var result = Decode(value, Reshape(bytes, addUnknownKey: true));

            result.GetType().Should().Be(value.GetType());
            result.Should().BeEquivalentTo(value, Same);
        }

        [Theory(DisplayName = "Should_ThrowSerializationException_When_ARequiredKeyIsMissing")]
        [InlineData(0, 1)] // Money: amount
        [InlineData(0, 2)] // Money: currency
        [InlineData(1, 1)] // MoneyWithMemo: amount
        [InlineData(1, 2)] // MoneyWithMemo: currency
        [InlineData(2, 1)] // Charge: tag
        [InlineData(2, 2)] // Charge: id
        [InlineData(2, 3)] // Charge: amount
        [InlineData(3, 4)] // RecurringCharge: period
        public void Should_ThrowSerializationException_When_ARequiredKeyIsMissing(int valueIndex, int missingKey)
        {
            var value = new object[]
            {
                new Money(1m, "EUR"), new MoneyWithMemo(1m, "EUR", null), new Charge("c", 1m), new RecurringCharge("c", 1m, 7)
            }[valueIndex];
            var (_, bytes) = Encode(value);

            var act = () => Decode(value, Reshape(bytes, dropKey: missingKey));

            act.Should().Throw<SerializationException>();
        }

        [Fact(DisplayName = "Should_ThrowSerializationException_When_PayloadHasAnUnknownTag")]
        public void Should_ThrowSerializationException_When_PayloadHasAnUnknownTag()
        {
            // The payload is: map header, key 1, tag. Overwrite the tag (0, a plain Charge) with 9.
            var (_, bytes) = Encode(new Charge("c", 1m));
            var tagIndex = Array.IndexOf(bytes, (byte)0); // map header, key 1, then the tag value 0
            bytes[tagIndex].Should().Be(0);
            bytes[tagIndex] = 9;

            var act = () => Decode(new Charge("c", 1m), bytes);

            act.Should().Throw<SerializationException>();
        }

        [Theory(DisplayName = "Should_RefuseToWriteAndSize_When_ValueIsNullHasNullMemberOrIsAnUnknownSubclass")]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        public void Should_RefuseToWriteAndSize_When_ValueIsNullHasNullMemberOrIsAnUnknownSubclass(int index)
        {
            var value = new object?[]
            {
                new Money(1m, null!),
                new MoneyWithMemo(1m, null!, null),
                new Charge(null!, 1m),
                new UnknownCharge(),
                null,
            }[index];

            Action write = () => Encode(value!);
            Action size = () =>
            {
                switch (index)
                {
                    case 0:
                        new MoneyFormatter().SizeOf((Money)value!);
                        break;
                    case 1:
                        new MoneyWithMemoFormatter().SizeOf((MoneyWithMemo)value!);
                        break;
                    default:
                        new ChargeFormatter().SizeOf((Charge)value!);
                        break;
                }
            };

            write.Should().Throw<SerializationException>();
            size.Should().Throw<SerializationException>();
        }

        [Fact(DisplayName = "Should_RefuseToSend_When_ActorSystemSerializesAnUnknownSubclass")]
        public void Should_RefuseToSend_When_ActorSystemSerializesAnUnknownSubclass()
        {
            var act = () => Sys.Serialization.Serialize(new UnknownCharge());

            act.Should().Throw<SerializationException>();
        }

        [Fact(DisplayName = "Should_WriteSubclassAsBase_When_FormatterIgnoresSubclasses")]
        public void Should_WriteSubclassAsBase_When_FormatterIgnoresSubclasses()
        {
            // MoneyFormatter knows nothing about subclasses: it accepts one and writes it as a Money.
            var subclass = new DiscountedMoney();
            var serializer = Sys.Serialization.FindSerializerFor(subclass);

            var manifest = Serialization.ManifestFor(serializer, subclass);
            var result = Sys.Serialization.Deserialize(
                new ReadOnlySequence<byte>(Sys.Serialization.Serialize(subclass)), serializer.Identifier, manifest);

            manifest.Should().Be("money-v1");
            result.GetType().Should().Be(typeof(Money));
        }

        [Fact(DisplayName = "Should_ReadEachOthersBytes_When_FormatterGainsAnOptionalField")]
        public void Should_ReadEachOthersBytes_When_FormatterGainsAnOptionalField()
        {
            var (_, newBytes) = Encode(new MoneyWithMemo(4.25m, "EUR", "invoice 17"));
            var (_, oldBytes) = Encode(new Money(4.25m, "EUR"));

            var oldReader = new MessagePackReader((ReadOnlyMemory<byte>)newBytes);
            try
            {
                var oldResult = new MoneyFormatter().Read(ref oldReader);
                var newReader = new MessagePackReader((ReadOnlyMemory<byte>)oldBytes);
                try
                {
                    var newResult = new MoneyWithMemoFormatter().Read(ref newReader);

                    oldResult.Should().BeEquivalentTo(new { Amount = 4.25m, Currency = "EUR" });
                    oldReader.End.Should().BeTrue("the old reader consumes the whole payload, including the key it skips");
                    newResult.Should().BeEquivalentTo(new { Amount = 4.25m, Currency = "EUR", Memo = (string?)null });
                }
                finally
                {
                    newReader.Dispose();
                }
            }
            finally
            {
                oldReader.Dispose();
            }
        }
    }
}
