#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Akka.Remote.Serialization;
using FluentAssertions;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Akka.Remote.Hosting.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class DynamicTypeLoadingCollection
{
    public const string Name = "Akka.DynamicTypeLoading";
}

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ProtobufSerializerSpecs
{
    [Fact(DisplayName = "WithProtobufSerializer should accumulate registrations across calls when dynamic type loading is off")]
    public async Task Should_AccumulateDescriptors_When_RegisteredSeparately()
    {
        const string switchName = "Akka.DynamicTypeLoading";
        var hadSwitch = AppContext.TryGetSwitch(switchName, out var previous);
        AppContext.SetSwitch(switchName, false);
        try
        {
            using var host = new HostBuilder().ConfigureServices(services =>
                services.AddAkka("protobuf-hosting", builder =>
                {
                    builder.WithRemoting(hostname: "127.0.0.1", port: 0);
                    builder.WithProtobufSerializer(StringValue.Descriptor).Should().BeSameAs(builder);
                    builder.WithProtobufSerializer(Int32Value.Descriptor).Should().BeSameAs(builder);
                })).Build();
            await host.StartAsync();
            try
            {
                var system = host.Services.GetRequiredService<ActorSystem>();
                IMessage[] messages = [new StringValue { Value = "hosting" }, new Int32Value { Value = 42 }];
                foreach (var message in messages)
                {
                    var serializer = system.Serialization.FindSerializerFor(message);
                    serializer.Should().BeOfType<ProtobufSerializer>();
                    system.Serialization.Deserialize(serializer.ToBinary(message), serializer.Identifier, serializer.Manifest(message))
                        .Should().Be(message);
                }
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            AppContext.SetSwitch(switchName, !hadSwitch || previous);
        }
    }
}
