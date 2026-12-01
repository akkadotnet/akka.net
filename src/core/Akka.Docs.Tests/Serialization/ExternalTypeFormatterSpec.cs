//-----------------------------------------------------------------------
// <copyright file="ExternalTypeFormatterSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization;
using Akka.TestKit.Xunit;
using FluentAssertions;
using MessagePack;
using ThirdParty.Billing;
using Xunit;

namespace DocsExamples.SourceGenerated
{
    public sealed class ExternalTypeFormatterSpec : TestKit
    {
        private const string MoneyManifest = "money-v1";

        public ExternalTypeFormatterSpec(ITestOutputHelper output)
            : base(BillingSystem.CreateSetup(), "billing-spec", output)
        {
        }

        private (byte[] Bytes, int SerializerId, string Manifest) Serialize(object message)
        {
            var serializer = Sys.Serialization.FindSerializerFor(message);
            return (Sys.Serialization.Serialize(message), serializer.Identifier, Serialization.ManifestFor(serializer, message));
        }

        private delegate void WriteAction(ref MessagePackWriter writer);

        private static byte[] Pack(WriteAction write)
        {
            var buffer = new ArrayBufferWriter<byte>();
            var writer = new MessagePackWriter(buffer);
            write(ref writer);
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }

        [Fact(DisplayName = "Should_RoundTripMoney_When_SentAsTopLevelMessage_WithStringManifest")]
        public async Task Should_RoundTripMoney_When_SentAsTopLevelMessage_WithStringManifest()
        {
            var original = new Money(1234.5600m, "EUR");
            var (bytes, id, manifest) = Serialize(original);

            manifest.Should().Be(MoneyManifest);
            var result = Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), id, manifest);

            var probe = CreateTestProbe();
            probe.Ref.Tell(result);
            var received = await probe.ExpectMsgAsync<Money>(TimeSpan.FromSeconds(3));
            received.Amount.Should().Be(original.Amount);
            // 1234.5600m and 1234.56m are equal but differ in scale; the scale must survive.
            decimal.GetBits(received.Amount).Should().Equal(decimal.GetBits(original.Amount));
            received.Currency.Should().Be("EUR");
        }

        [Fact(DisplayName = "Should_RoundTripMoney_When_SentAsTopLevelMessage_WithUtf8Manifest")]
        public void Should_RoundTripMoney_When_SentAsTopLevelMessage_WithUtf8Manifest()
        {
            var original = new Money(-0.07m, "USD");
            var (bytes, id, manifest) = Serialize(original);

            var result = Sys.Serialization.Deserialize(
                new ReadOnlySequence<byte>(bytes), id, new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest)));

            var received = result.Should().BeOfType<Money>().Subject;
            received.Amount.Should().Be(original.Amount);
            received.Currency.Should().Be("USD");
        }

        [Fact(DisplayName = "Should_RoundTripInvoice_When_MoneyIsAFieldOfAnOwnedMessage")]
        public void Should_RoundTripInvoice_When_MoneyIsAFieldOfAnOwnedMessage()
        {
            var original = new Invoice("inv-1", new Money(99.99m, "GBP"));
            var (bytes, id, manifest) = Serialize(original);

            manifest.Should().Be("invoice-v1");
            ((SerializerV2)Sys.Serialization.FindSerializerFor(original)).SizeHint(original).Should().Be(bytes.Length);
            foreach (var result in new[]
                     {
                         Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), id, manifest),
                         Sys.Serialization.Deserialize(
                             new ReadOnlySequence<byte>(bytes), id, new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(manifest)))
                     })
            {
                var invoice = result.Should().BeOfType<Invoice>().Subject;
                invoice.InvoiceId.Should().Be("inv-1");
                invoice.Total.Amount.Should().Be(99.99m);
                invoice.Total.Currency.Should().Be("GBP");
            }
        }

        [Fact(DisplayName = "Should_ReturnExactSize_When_FormatterSizesAMoney")]
        public void Should_ReturnExactSize_When_FormatterSizesAMoney()
        {
            foreach (var money in new[]
                     {
                         new Money(0m, ""),
                         new Money(1234.5600m, "EUR"),
                         new Money(decimal.MaxValue, "A long currency label, well past the fixstr limit"),
                         new Money(decimal.MinValue, "USD"),
                     })
            {
                var formatter = new MoneyFormatter();
                var written = Pack((ref MessagePackWriter writer) => formatter.Write(ref writer, money));
                formatter.SizeOf(money).Should().Be(written.Length);

                var serializer = (SerializerV2)Sys.Serialization.FindSerializerFor(money);
                serializer.SizeHint(money).Should().Be(written.Length);
                Sys.Serialization.Serialize(money).Should().Equal(written, "the payload is exactly what the formatter writes");
            }
        }

        [Fact(DisplayName = "Should_SkipUnknownKey_When_PayloadComesFromANewerFormatter")]
        public void Should_SkipUnknownKey_When_PayloadComesFromANewerFormatter()
        {
            var bytes = Pack((ref MessagePackWriter writer) =>
            {
                writer.WriteMapHeader(3);
                writer.Write(9); // a key this version does not know, with a value of any shape
                writer.WriteArrayHeader(2);
                writer.Write("a");
                writer.Write(1L);
                writer.Write(1);
                writer.WriteArrayHeader(4);
                foreach (var part in decimal.GetBits(5m))
                    writer.Write(part);
                writer.Write(2);
                writer.Write("CHF");
            });
            var id = Sys.Serialization.FindSerializerFor(new Money(1m, "X")).Identifier;

            var result = Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), id, MoneyManifest);

            var money = result.Should().BeOfType<Money>().Subject;
            money.Amount.Should().Be(5m);
            money.Currency.Should().Be("CHF");
        }

        [Fact(DisplayName = "Should_ThrowSerializationException_When_RequiredKeyIsMissing")]
        public void Should_ThrowSerializationException_When_RequiredKeyIsMissing()
        {
            var bytes = Pack((ref MessagePackWriter writer) =>
            {
                writer.WriteMapHeader(1);
                writer.Write(2);
                writer.Write("CHF");
            });
            var id = Sys.Serialization.FindSerializerFor(new Money(1m, "X")).Identifier;

            var act = () => Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), id, MoneyManifest);

            act.Should().Throw<SerializationException>();
        }

        // Money is deliberately not sealed (it stands in for a package type). A subclass instance is
        // accepted and written by the same formatter as a plain Money, so the subclass's own state is lost.
        private sealed class DiscountedMoney : Money
        {
            public DiscountedMoney(decimal amount, string currency, decimal discount) : base(amount, currency)
            {
                Discount = discount;
            }

            public decimal Discount { get; }
        }

        [Fact(DisplayName = "Should_WriteSubclassAsMoney_When_SubclassOfIncludedTypeIsSerialized")]
        public void Should_WriteSubclassAsMoney_When_SubclassOfIncludedTypeIsSerialized()
        {
            var (bytes, id, manifest) = Serialize(new DiscountedMoney(10m, "EUR", 2m));

            manifest.Should().Be(MoneyManifest);
            var result = Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), id, manifest);

            result.GetType().Should().Be(typeof(Money), "the formatter only knows Money, so the subclass comes back as a plain Money");
            ((Money)result).Amount.Should().Be(10m);
        }
    }
}
