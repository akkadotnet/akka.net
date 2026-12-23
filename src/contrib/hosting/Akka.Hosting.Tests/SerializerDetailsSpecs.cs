#nullable enable
using System;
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

        public sealed class WrongFactorySerializer : SerializerWithStringManifest
        {
            public WrongFactorySerializer(ExtendedActorSystem system) : base(system)
            {
            }

            // Right name and parameter, wrong return type.
            public static Serializer CreateSerializerDetails(ExtendedActorSystem system) =>
                new WrongFactorySerializer(system);

            public override int Identifier => 436;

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

        [Fact(DisplayName = "Should_Throw_When_TypeArgumentHasNoSerializerDetailsFactory")]
        public void Should_Throw_When_TypeArgumentHasNoSerializerDetailsFactory()
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");

            var act = () => builder.WithCustomSerializer<CustomSerializer>();

            act.Should().Throw<InvalidOperationException>()
                .WithMessage($"{typeof(CustomSerializer).FullName} has no public static method " +
                             "'SerializerDetails CreateSerializerDetails(ExtendedActorSystem system)'*");
        }

        [Fact(DisplayName = "Should_Throw_When_SerializerDetailsFactoryHasWrongReturnType")]
        public void Should_Throw_When_SerializerDetailsFactoryHasWrongReturnType()
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");

            var act = () => builder.WithCustomSerializer<WrongFactorySerializer>();

            act.Should().Throw<InvalidOperationException>()
                .WithMessage($"{typeof(WrongFactorySerializer).FullName} has no public static method*");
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
