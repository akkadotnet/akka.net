// -----------------------------------------------------------------------
//  <copyright file="AkkaRemoteHostingExtensions.cs" company="Akka.NET Project">
//      Copyright (C) 2013-2022 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System;
using System.Text;
using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;

namespace Akka.Remote.Hosting
{
    public static class AkkaRemoteHostingExtensions
    {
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
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        /// <remarks>
        /// Load HOCON selecting a cluster or custom provider before calling this method.
        /// WithRemoting selects the remote provider if the provider is unset or local.
        /// </remarks>
        public static AkkaConfigurationBuilder WithRemoting(
            this AkkaConfigurationBuilder builder,
            RemoteOptions options)
        {
            options.Build(builder);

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
                // A typed provider would override a cluster or custom provider from HOCON.
                var provider = builder.Configuration.GetOrElse(Config.Empty).GetString("akka.actor.provider", null);
                if (!string.IsNullOrWhiteSpace(provider) && !IsLocalProvider(provider))
                    return builder;
            }

            return builder.WithActorRefProvider(ProviderSelection.Remote.Instance);
        }

        private static bool IsLocalProvider(string provider)
        {
            if (string.Equals(provider, "local", StringComparison.OrdinalIgnoreCase))
                return true;

            var comma = provider.IndexOf(',');
            var typeName = (comma < 0 ? provider : provider.Substring(0, comma)).Trim();
            return string.Equals(typeName, typeof(LocalActorRefProvider).FullName, StringComparison.Ordinal);
        }
    }
}