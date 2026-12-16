//-----------------------------------------------------------------------
// <copyright file="JournalPayloadSerializationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.Journal;
using Akka.Persistence.Tests.Serialization;
using Akka.TestKit;
using Akka.Util;
using FluentAssertions;
using Xunit;

namespace Akka.Persistence.Tests.Journal;

public sealed class JournalPayloadSerializationSpec : AkkaSpec
{
    private const string JournalPath = "akka.persistence.journal.payload-test";

    public JournalPayloadSerializationSpec(ITestOutputHelper output)
        : base(ConfigurationFactory.ParseString($"""
            {JournalPath}.class = "{typeof(PayloadJournal).AssemblyQualifiedName}"
            {JournalPath}.plugin-dispatcher = "akka.actor.default-dispatcher"
            """).WithFallback(PersistenceMessageSerializerSpec.CustomSerializers), output)
    {
    }

    [Theory(DisplayName = "A journal plugin appends legacy and native V2 payloads with storage metadata")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_AppendPayloadAndReturnMetadata_When_PluginSerializes(bool useV2)
    {
        const string value = "événement";
        object payload = useV2 ? new MyV2Payload(value) : new MyPayload(value);
        var journal = Persistence.Instance.Apply(Sys).JournalFor(JournalPath);
        journal.Tell(new WritePayload(payload), TestActor);

        var result = await ExpectMsgAsync<WrittenPayload>(TimeSpan.FromSeconds(3));
        var expectedManifest = useV2 ? MyV2PayloadSerializer.PayloadManifest : typeof(MyPayload).TypeQualifiedName();
        result.Manifest.Should().Be(expectedManifest);
        result.SerializerId.Should().Be(useV2 ? 77124 : 77123);
        result.BytesWritten.Should().Be(Encoding.UTF8.GetByteCount(useV2 ? value : "." + value));
        result.Bytes.Should().Equal(Encoding.UTF8.GetBytes("prefix:" + (useV2 ? value : "." + value)));

        var payloadBytes = new ReadOnlySequence<byte>(result.Bytes.AsMemory("prefix:".Length));
        var restored = Sys.Serialization.Deserialize(payloadBytes, result.SerializerId, result.Manifest);
        if (useV2)
            restored.Should().Be(payload);
        else
            restored.Should().BeOfType<MyPayload>().Which.Data.Should().Be("." + value + ".");
    }

    private sealed record WritePayload(object Payload) : INoSerializationVerificationNeeded;

    private sealed record WrittenPayload(byte[] Bytes, int SerializerId, string Manifest, int BytesWritten)
        : INoSerializationVerificationNeeded;

    public sealed class PayloadJournal : MemoryJournal
    {
        protected override bool ReceivePluginInternal(object message)
        {
            if (message is not WritePayload request)
                return base.ReceivePluginInternal(message);

            var writer = new ArrayBufferWriter<byte>();
            writer.Write("prefix:"u8);
            var (serializerId, manifest, bytesWritten) = SerializePayload(request.Payload, writer);
            Sender.Tell(new WrittenPayload(writer.WrittenSpan.ToArray(), serializerId, manifest, bytesWritten));
            return true;
        }
    }
}
