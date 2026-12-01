//-----------------------------------------------------------------------
// <copyright file="ExternalTypeHierarchyFormatterSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using System.Text;
using Akka.Serialization;
using Akka.TestKit.Xunit;
using FluentAssertions;
using MessagePack;
using ThirdParty.Billing;
using Xunit;

namespace DocsExamples.SourceGenerated
{
    public sealed class ExternalTypeHierarchyFormatterSpec : TestKit
    {
        public ExternalTypeHierarchyFormatterSpec(ITestOutputHelper output)
            : base(BillingSystem.CreateChargeSetup(), "charges-spec", output)
        {
        }

        private object RoundTrip(object message, bool utf8Manifest)
        {
            var serializer = Sys.Serialization.FindSerializerFor(message);
            var bytes = Sys.Serialization.Serialize(message);
            var manifest = Serialization.ManifestFor(serializer, message);
            return utf8Manifest
                ? Sys.Serialization.Deserialize(
                    new ReadOnlySequence<byte>(bytes), serializer.Identifier, new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest)))
                : Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), serializer.Identifier, manifest);
        }

        [Theory(DisplayName = "Should_RoundTripBaseAndSubclass_When_SentAsTheMessage")]
        [InlineData(false)]
        [InlineData(true)]
        public void Should_RoundTripBaseAndSubclass_When_SentAsTheMessage(bool utf8Manifest)
        {
            RoundTrip(new Charge("c-1", 12.50m), utf8Manifest).Should().BeOfType<Charge>()
                .Which.Should().BeEquivalentTo(new { Id = "c-1", Amount = 12.50m });

            RoundTrip(new RecurringCharge("c-2", 3m, 30), utf8Manifest).Should().BeOfType<RecurringCharge>()
                .Which.Should().BeEquivalentTo(new { Id = "c-2", Amount = 3m, PeriodDays = 30 });
        }

        [Theory(DisplayName = "Should_RoundTripBaseAndSubclass_When_UsedAsAFieldOfAnOwnedMessage")]
        [InlineData(false)]
        [InlineData(true)]
        public void Should_RoundTripBaseAndSubclass_When_UsedAsAFieldOfAnOwnedMessage(bool utf8Manifest)
        {
            RoundTrip(new ChargeBatch(new Charge("c-1", 1m)), utf8Manifest).Should().BeOfType<ChargeBatch>()
                .Which.First.Should().BeOfType<Charge>();

            var batch = RoundTrip(new ChargeBatch(new RecurringCharge("c-2", 2m, 7)), utf8Manifest).Should().BeOfType<ChargeBatch>().Subject;
            batch.First.Should().BeOfType<RecurringCharge>().Which.PeriodDays.Should().Be(7);
        }

        [Fact(DisplayName = "Should_ReturnExactSize_When_FormatterSizesBaseAndSubclass")]
        public void Should_ReturnExactSize_When_FormatterSizesBaseAndSubclass()
        {
            var formatter = new ChargeFormatter();
            foreach (var charge in new Charge[] { new("c-1", 12.50m), new RecurringCharge("c-2", 3m, 100000) })
            {
                var buffer = new ArrayBufferWriter<byte>();
                var writer = new MessagePackWriter(buffer);
                formatter.Write(ref writer, charge);
                writer.Flush();

                formatter.SizeOf(charge).Should().Be(buffer.WrittenCount);
                ((SerializerV2)Sys.Serialization.FindSerializerFor(charge)).SizeHint(charge).Should().Be(buffer.WrittenCount);
            }
        }

        [Fact(DisplayName = "Should_ThrowSerializationException_When_PayloadHasAnUnknownTag")]
        public void Should_ThrowSerializationException_When_PayloadHasAnUnknownTag()
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            writer.WriteMapHeader(3);
            writer.Write(1);
            writer.Write(9); // a tag this version does not know
            writer.Write(2);
            writer.Write("c-3");
            writer.Write(3);
            DecimalCodec.Write(ref writer, 1m);
            writer.Flush();
            var id = Sys.Serialization.FindSerializerFor(new Charge("x", 1m)).Identifier;

            var act = () => Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(buffer.WrittenMemory), id, "charge-v1");

            act.Should().Throw<SerializationException>();
        }

        private sealed class UnknownCharge : Charge
        {
            public UnknownCharge() : base("u", 1m)
            {
            }
        }

        [Fact(DisplayName = "Should_RefuseToWrite_When_SubclassIsNotOneTheFormatterKnows")]
        public void Should_RefuseToWrite_When_SubclassIsNotOneTheFormatterKnows()
        {
            var act = () => Sys.Serialization.Serialize(new UnknownCharge());

            act.Should().Throw<SerializationException>();
        }
    }

    public sealed class FormatterEvolutionSpec
    {
        private delegate void WriteAction(ref MessagePackWriter writer);

        private static byte[] Pack(WriteAction write)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            write(ref writer);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        [Fact(DisplayName = "Should_ReadNewBytesAndIgnoreMemo_When_OldFormatterReadsPayloadWithMemo")]
        public void Should_ReadNewBytesAndIgnoreMemo_When_OldFormatterReadsPayloadWithMemo()
        {
            var v2 = new MoneyWithMemoFormatter();
            var bytes = Pack((ref MessagePackWriter w) => v2.Write(ref w, new MoneyWithMemo(4.25m, "EUR", "invoice 17")));

            var reader = new MessagePackReader(bytes);
            var money = new MoneyFormatter().Read(ref reader);

            money.Amount.Should().Be(4.25m);
            money.Currency.Should().Be("EUR");
            reader.End.Should().BeTrue("the old reader consumed the whole payload, including the key it skipped");
        }

        [Fact(DisplayName = "Should_ReadOldBytesWithNoMemo_When_NewFormatterReadsPayloadFromOldWriter")]
        public void Should_ReadOldBytesWithNoMemo_When_NewFormatterReadsPayloadFromOldWriter()
        {
            var v1 = new MoneyFormatter();
            var bytes = Pack((ref MessagePackWriter w) => v1.Write(ref w, new Money(4.25m, "EUR")));

            var reader = new MessagePackReader(bytes);
            var money = new MoneyWithMemoFormatter().Read(ref reader);

            money.Amount.Should().Be(4.25m);
            money.Currency.Should().Be("EUR");
            money.Memo.Should().BeNull();
        }

        [Fact(DisplayName = "Should_ReturnExactSize_When_NewFormatterWritesWithAndWithoutMemo")]
        public void Should_ReturnExactSize_When_NewFormatterWritesWithAndWithoutMemo()
        {
            var v2 = new MoneyWithMemoFormatter();
            foreach (var value in new[] { new MoneyWithMemo(1m, "USD", null), new MoneyWithMemo(1m, "USD", "a memo") })
            {
                var bytes = Pack((ref MessagePackWriter w) => v2.Write(ref w, value));
                v2.SizeOf(value).Should().Be(bytes.Length);
            }
        }
    }
}
