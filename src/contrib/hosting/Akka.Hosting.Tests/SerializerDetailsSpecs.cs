#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Akka.Hosting.Tests
{
    public class SerializerDetailsSpecs
    {
        public interface IUseCustomSerializer
        {
        }

        public sealed class CustomSerializedMessage : IUseCustomSerializer
        {
            public static readonly CustomSerializedMessage Instance = new CustomSerializedMessage();

            private CustomSerializedMessage()
            {
            }
        }

        public sealed class CustomSerializer : SerializerWithStringManifest
        {
            public CustomSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => 435;

            public override byte[] ToBinary(object obj)
            {
                throw new NotImplementedException();
            }

            public override object FromBinary(byte[] bytes, string manifest)
            {
                throw new NotImplementedException();
            }

            public override string Manifest(object o)
            {
                throw new NotImplementedException();
            }
        }

        [Fact(DisplayName = "Should_RegisterGeneratedBindings_When_ComposedWithCustomSerializer")]
        public void Should_RegisterGeneratedBindings_When_ComposedWithCustomSerializer()
        {
            var services = new ServiceCollection();
            services.AddAkka("GeneratedSerializerSys", builder =>
            {
                builder.WithCustomSerializer(HostingGeneratedSerializer.CreateSerializerDetails)
                    .Should().BeSameAs(builder);
                builder.WithCustomSerializer("existing", new[] { typeof(IUseCustomSerializer) },
                    system => new CustomSerializer(system));
            });

            using var provider = services.BuildServiceProvider();
            using var system = provider.GetRequiredService<ActorSystem>();
            var serializer = system.Serialization.FindSerializerFor(new HostingGeneratedMessage());
            serializer.Should().BeOfType<HostingGeneratedSerializer>();
            serializer.Identifier.Should().Be(120001);
            system.Serialization.FindSerializerFor(new HostingAdditionalMessage()).Should().BeSameAs(serializer);
            system.Serialization.FindSerializerFor(CustomSerializedMessage.Instance).Should().BeOfType<CustomSerializer>();
        }

        [Fact(DisplayName = "Should_RoundTripMessages_When_GeneratedSerializerPassedAsTypeArgument")]
        public void Should_RoundTripMessages_When_GeneratedSerializerPassedAsTypeArgument()
        {
            var services = new ServiceCollection();
            services.AddAkka("GenericSerializerSys", builder =>
            {
                builder.WithCustomSerializer<HostingGeneratedSerializer>().Should().BeSameAs(builder);
            });

            using var provider = services.BuildServiceProvider();
            using var system = provider.GetRequiredService<ActorSystem>();
            var message = new HostingGreeting("hello");
            var serializer = system.Serialization.FindSerializerFor(message);
            serializer.Should().BeOfType<HostingGeneratedSerializer>();
            serializer.Identifier.Should().Be(120001);
            system.Serialization.FindSerializerFor(new HostingAdditionalMessage()).Should().BeSameAs(serializer);

            var bytes = serializer.ToBinary(message);
            var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, message);
            system.Serialization.Deserialize(bytes, serializer.Identifier, manifest).Should().Be(message);
        }

        [Fact]
        public void ShouldAddCustomSerializer()
        {
            var serviceCollection = new ServiceCollection();

            serviceCollection.AddAkka("TestSys", (builder, provider) =>
            {
                builder.WithCustomSerializer("my-serializer", new[] { typeof(IUseCustomSerializer) },
                    system => new CustomSerializer(system));
            });
            using var sp = serviceCollection.BuildServiceProvider();
            using var actorSystem = sp.GetRequiredService<ActorSystem>();
            var serializer = actorSystem.Serialization.FindSerializerFor(CustomSerializedMessage.Instance);
            serializer.Should().BeOfType<CustomSerializer>();
        }

        [Theory(DisplayName = "Should_ApplyUserSerializationSetupAndCustomSerializers_When_BothRegistered")]
        [InlineData(true)]
        [InlineData(false)]
        public void Should_ApplyUserSerializationSetupAndCustomSerializers_When_BothRegistered(bool setupFirst)
        {
            var setupCalls = 0;
            var setup = SerializationSetup.Create(system =>
            {
                setupCalls++;
                return ImmutableHashSet.Create(
                    Details(system, "from-setup", 9001, typeof(SetupOnlyMessage), typeof(SharedMessage)));
            });

            var services = new ServiceCollection();
            services.AddAkka("MergedSerializerSys", builder =>
            {
                if (setupFirst)
                    builder.AddSetup(setup);
                builder.WithCustomSerializer(system =>
                    Details(system, "from-builder", 9002, typeof(BuilderOnlyMessage), typeof(SharedMessage)));
                if (!setupFirst)
                    builder.AddSetup(setup);
            });
            setupCalls.Should().Be(0);

            using var provider = services.BuildServiceProvider();
            using var system = provider.GetRequiredService<ActorSystem>();

            system.Serialization.FindSerializerFor(new SetupOnlyMessage()).Identifier.Should().Be(9001);
            system.Serialization.FindSerializerFor(new BuilderOnlyMessage()).Identifier.Should().Be(9002);
            system.Serialization.FindSerializerFor(new SharedMessage()).Identifier.Should().Be(9002);
            setupCalls.Should().Be(1);
        }

        // many contested types per test: without an order, every one of them would have to come out right by luck
        private static readonly Type[] ContestedTypes = new[]
        {
            typeof(bool), typeof(byte), typeof(sbyte), typeof(char), typeof(short), typeof(ushort), typeof(int),
            typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal),
            typeof(Guid), typeof(DateTime), typeof(TimeSpan)
        }.Select(t => typeof(Contested<>).MakeGenericType(t)).ToArray();

        [Fact(DisplayName = "Should_UseLastRegistration_When_CustomSerializersBindTheSameType")]
        public void Should_UseLastRegistration_When_CustomSerializersBindTheSameType()
        {
            var services = new ServiceCollection();
            services.AddAkka("LastWinsSerializerSys", builder =>
            {
                for (var i = 0; i < ContestedTypes.Length; i++)
                {
                    var type = ContestedTypes[i];
                    var id = 9100 + i * 2;
                    builder.WithCustomSerializer(system => Details(system, $"first-{id}", id, type));
                    builder.WithCustomSerializer(system => Details(system, $"last-{id}", id + 1, type));
                }
            });

            using var provider = services.BuildServiceProvider();
            using var system = provider.GetRequiredService<ActorSystem>();

            ContestedTypes.Select(t => system.Serialization.FindSerializerForType(t).Identifier)
                .Should().Equal(Enumerable.Range(0, ContestedTypes.Length).Select(i => 9101 + i * 2));
        }

        [Fact(DisplayName = "Should_UseLastRegistration_When_AliasAndIdAreRegisteredAgain")]
        public void Should_UseLastRegistration_When_AliasAndIdAreRegisteredAgain()
        {
            var services = new ServiceCollection();
            var last = new Serializer[ContestedTypes.Length];
            services.AddAkka("ReplacedSerializerSys", builder =>
            {
                for (var i = 0; i < ContestedTypes.Length; i++)
                {
                    var index = i;
                    builder.WithCustomSerializer(system => Details(system, $"replaced-{index}", 9200 + index, ContestedTypes[index]));
                    builder.WithCustomSerializer(system =>
                    {
                        var details = Details(system, $"replaced-{index}", 9200 + index, ContestedTypes[index]);
                        last[index] = details.Serializer;
                        return details;
                    });
                }
            });

            using var provider = services.BuildServiceProvider();
            using var system = provider.GetRequiredService<ActorSystem>();

            for (var i = 0; i < ContestedTypes.Length; i++)
            {
                system.Serialization.FindSerializerForType(ContestedTypes[i]).Should().BeSameAs(last[i]);
                // the id lookup used to deserialize has to agree with the binding used to serialize
                system.Serialization.Deserialize(Array.Empty<byte>(), 9200 + i, "").Should().BeSameAs(last[i]);
            }
        }

        [Fact(DisplayName = "Should_UseRepeatedFactory_When_RegisteredAgainAfterAnother")]
        public void Should_UseRepeatedFactory_When_RegisteredAgainAfterAnother()
        {
            var calls = 0;
            var services = new ServiceCollection();
            services.AddAkka("RepeatedSerializerSys", builder =>
            {
                for (var i = 0; i < ContestedTypes.Length; i++)
                {
                    var type = ContestedTypes[i];
                    var id = 9300 + i * 2;
                    Func<ExtendedActorSystem, SerializerDetails> repeated = system =>
                    {
                        calls++;
                        return Details(system, $"repeated-{id}", id, type);
                    };
                    builder.WithCustomSerializer(repeated);
                    builder.WithCustomSerializer(system => Details(system, $"other-{id}", id + 1, type));
                    builder.WithCustomSerializer(repeated);
                }
            });

            using var provider = services.BuildServiceProvider();
            using var system = provider.GetRequiredService<ActorSystem>();

            ContestedTypes.Select(t => system.Serialization.FindSerializerForType(t).Identifier)
                .Should().Equal(Enumerable.Range(0, ContestedTypes.Length).Select(i => 9300 + i * 2));
            calls.Should().Be(ContestedTypes.Length);
        }

        [Fact(DisplayName = "Should_StartActorSystem_When_UserSerializationSetupReturnsNull")]
        public void Should_StartActorSystem_When_UserSerializationSetupReturnsNull()
        {
            var services = new ServiceCollection();
            services.AddAkka("NullSetupSys", builder => builder
                .AddSetup(SerializationSetup.Create(_ => null!))
                .WithCustomSerializer(system => Details(system, "from-builder", 9002, typeof(BuilderOnlyMessage))));

            using var provider = services.BuildServiceProvider();
            using var system = provider.GetRequiredService<ActorSystem>();

            system.Serialization.FindSerializerFor(new BuilderOnlyMessage()).Identifier.Should().Be(9002);
        }

        private static SerializerDetails Details(ExtendedActorSystem system, string alias, int id,
            params Type[] types)
            => SerializerDetails.Create(alias, new TaggedSerializer(system, id), types.ToImmutableHashSet());

        public sealed class SetupOnlyMessage;

        public sealed class BuilderOnlyMessage;

        public sealed class SharedMessage;

        public sealed class Contested<T>;

        /// <summary>
        /// Deserializes to itself, so a test can tell which instance owns an id.
        /// </summary>
        public sealed class TaggedSerializer(ExtendedActorSystem system, int id) : SerializerWithStringManifest(system)
        {
            public override int Identifier => id;

            public override byte[] ToBinary(object obj) => Array.Empty<byte>();

            public override object FromBinary(byte[] bytes, string manifest) => this;

            public override string Manifest(object o) => "";
        }
    }

    public interface IHostingGeneratedMessage;

    [AkkaSerializable(Manifest = "generated", AllowEmpty = true)]
    public sealed class HostingGeneratedMessage : IHostingGeneratedMessage;

    [AkkaSerializable(Manifest = "greeting")]
    public sealed record HostingGreeting([property: AkkaField(1)] string Text) : IHostingGeneratedMessage;

    [AkkaSerializable(Manifest = "additional", AllowEmpty = true)]
    public sealed class HostingAdditionalMessage;

    [AkkaSerializer<IHostingGeneratedMessage>("hosting-generated", 120001)]
    [AkkaSerializerIncludes<HostingAdditionalMessage>]
    public sealed partial class HostingGeneratedSerializer : AkkaSerializer
    {
        public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
    }
}
