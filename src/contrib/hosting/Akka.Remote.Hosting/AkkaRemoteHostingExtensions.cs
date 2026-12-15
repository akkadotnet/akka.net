// -----------------------------------------------------------------------
//  <copyright file="AkkaRemoteHostingExtensions.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2022 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Linq;
using System.Text;
using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Remote.Serialization;
using Google.Protobuf.Reflection;

namespace Akka.Remote.Hosting
{
    public static class AkkaRemoteHostingExtensions
    {
        /// <summary>
        /// Registers generated Protobuf message types for deserialization without dynamic type loading.
        /// Repeated calls add to the same registration.
        /// </summary>
        /// <param name="builder">The actor system configuration builder.</param>
        /// <param name="messageDescriptors">Descriptors for each Protobuf message type this system receives.</param>
        /// <returns>The same configuration builder.</returns>
        public static AkkaConfigurationBuilder WithProtobufSerializer(
            this AkkaConfigurationBuilder builder, params MessageDescriptor[] messageDescriptors)
        {
            ArgumentNullException.ThrowIfNull(messageDescriptors);
            var existing = builder.Setups.OfType<ProtobufSerializerSetup>().FirstOrDefault();
            var updated = ProtobufSerializerSetup.Create(existing is null
                ? messageDescriptors
                : [.. existing.MessageDescriptors, .. messageDescriptors]);

            builder.AddSetup(updated);

            // Once the builder has started, AddSetup leaves registrations as they were.
            if (existing is not null && builder.Setups.Contains(updated))
                builder.Setups.Remove(existing);

            return builder;
        }

        /// <summary>
        /// Adds Akka.Remote support to this <see cref="ActorSystem"/>.
        /// </summary>
        /// <param name="builder">A configuration delegate.</param>
        /// <param name="hostname">Optional. The hostname to bind Akka.Remote upon. <b>Default</b>: "0.0.0.0"</param>
        /// <param name="port">Optional. The port to bind Akka.Remote upon. <b>Default</b>: 2552</param>
        /// <param name="publicHostname">Optional. If using hostname aliasing, this is the host we will advertise.</param>
        /// <param name="publicPort">Optional. If using port aliasing, this is the port we will advertise.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRemoting(
            this AkkaConfigurationBuilder builder,
            string? hostname = null,
            int? port = null,
            string? publicHostname = null,
            int? publicPort = null)
            => builder.WithRemoting(new RemoteOptions
            {
                HostName = hostname,
                Port = port,
                PublicHostName = publicHostname,
                PublicPort = publicPort
            });

        /// <summary>
        /// Adds Akka.Remote support to this <see cref="ActorSystem"/>.
        /// </summary>
        /// <param name="builder">A configuration delegate.</param>
        /// <param name="configure">
        ///     An <see cref="Action{T}"/> delegate used to configure an <see cref="RemoteOptions"/>
        ///     instance to configure Akka.Remote
        /// </param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRemoting(
            this AkkaConfigurationBuilder builder,
            Action<RemoteOptions> configure)
        {
            var options = new RemoteOptions();
            configure(options);
            return builder.WithRemoting(options);
        }

        /// <summary>
        /// Adds Akka.Remote support to this <see cref="ActorSystem"/>.
        /// </summary>
        /// <param name="builder">A configuration delegate.</param>
        /// <param name="options">
        ///     A <see cref="RemoteOptions"/> instance to configure Akka.Remote
        /// </param>
        /// <remarks>
        /// Load HOCON that selects a cluster or custom provider before calling this method.
        /// If no provider has been selected or the selected provider is local, remoting selects the remote provider.
        /// </remarks>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRemoting(
            this AkkaConfigurationBuilder builder,
            RemoteOptions options)
        {
            options.Build(builder);
            builder.RegisterRemotingConfiguration(nameof(WithRemoting));

            if (builder.ActorRefProvider.HasValue)
            {
                switch (builder.ActorRefProvider.Value)
                {
                    case ProviderSelection.Cluster _:
                    case ProviderSelection.Remote _:
                    case ProviderSelection.Custom _:
                        return builder; // no-op
                }
            }
            else
            {
                // A typed provider wins over akka.actor.provider, so selecting Remote here would silently
                // replace a cluster or custom provider configured through HOCON or appsettings.
                var hoconProvider = builder.Configuration.GetOrElse(Config.Empty)
                    .GetString("akka.actor.provider", null);
                if (!string.IsNullOrWhiteSpace(hoconProvider) &&
                    !ArteryRemoteHostingExtensions.IsLocalProvider(hoconProvider))
                {
                    return builder;
                }
            }

            return builder.WithActorRefProvider(ProviderSelection.Remote.Instance);
        }
    }
}
