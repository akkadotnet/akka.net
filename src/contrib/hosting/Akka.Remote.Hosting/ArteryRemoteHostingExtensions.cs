// -----------------------------------------------------------------------
// <copyright file="ArteryRemoteHostingExtensions.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.IO;
using Akka.Remote.Artery;

namespace Akka.Remote.Hosting
{
    /// <summary>Akka.Hosting extensions for configuring Artery remoting.</summary>
    public static class ArteryRemoteHostingExtensions
    {
        // Keep in sync with ArteryFrameParser.MaxAllowedFrameLength in Akka.Remote.
        private const int MaxAllowedFrameLength = 0x00FF_FFFF;

        /// <summary>Adds Artery remoting and optional node-level TLS settings to this actor system.</summary>
        /// <param name="builder">The Akka.Hosting builder.</param>
        /// <param name="configure">A delegate that configures the Artery options.</param>
        /// <returns>The same builder instance.</returns>
        public static AkkaConfigurationBuilder WithArteryRemoting(
            this AkkaConfigurationBuilder builder, Action<ArteryRemoteOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(configure);

            var options = new ArteryRemoteOptions();
            configure(options);
            return builder.WithArteryRemoting(options);
        }

        /// <summary>Adds Artery remoting with the supplied options to this actor system.</summary>
        /// <param name="builder">The Akka.Hosting builder.</param>
        /// <param name="options">The Artery options. Null properties leave the corresponding configuration in place.</param>
        /// <returns>The same builder instance.</returns>
        public static AkkaConfigurationBuilder WithArteryRemoting(
            this AkkaConfigurationBuilder builder, ArteryRemoteOptions options)
        {
            ArgumentNullException.ThrowIfNull(builder);
            ArgumentNullException.ThrowIfNull(options);
            Validate(options);
            var tls = options.Tls ?? (options.TlsOptions is { } tlsOptions ? BuildTlsSettings(tlsOptions) : null);

            var existingConfig = builder.Configuration.GetOrElse(Config.Empty);
            var hocon = new StringBuilder("akka.remote.artery.enabled = on\n");
            if (options.HostName is not null)
                hocon.Append("akka.remote.artery.canonical.hostname = \"")
                    .Append(EscapeHoconString(options.HostName))
                    .AppendLine("\"");
            if (options.Port.HasValue)
                hocon.Append("akka.remote.artery.canonical.port = ").AppendLine(options.Port.ToHocon());
            if (options.BindHostName is not null)
                hocon.Append("akka.remote.artery.bind.hostname = \"")
                    .Append(EscapeHoconString(options.BindHostName))
                    .AppendLine("\"");
            if (options.BindPort.HasValue)
                hocon.Append("akka.remote.artery.bind.port = ").AppendLine(options.BindPort.ToHocon());
            if (options.MaximumFrameSize.HasValue)
                hocon.Append("akka.remote.artery.advanced.maximum-frame-size = ").AppendLine(options.MaximumFrameSize.ToHocon());
            if (options.MaximumLargeFrameSize.HasValue)
                hocon.Append("akka.remote.artery.advanced.maximum-large-frame-size = ").AppendLine(options.MaximumLargeFrameSize.ToHocon());
            if (options.LargeMessageDestinations is not null)
                hocon.Append("akka.remote.artery.large-message-destinations = [")
                    .Append(string.Join(", ", options.LargeMessageDestinations.Select(destination => destination.ToHocon())))
                    .AppendLine("]");
            if (options.OutboundMessageQueueSize.HasValue)
                hocon.Append("akka.remote.artery.advanced.outbound-message-queue-size = ").AppendLine(options.OutboundMessageQueueSize.ToHocon());
            if (options.HandshakeTimeout.HasValue)
                hocon.Append("akka.remote.artery.advanced.handshake-timeout = ").AppendLine(options.HandshakeTimeout.ToHocon());

            builder.AddHocon(ConfigurationFactory.ParseString(hocon.ToString()), HoconAddMode.Prepend);

            if (tls is not null)
            {
                builder.Setups.RemoveWhere(setup => setup is ArteryTlsSetup);
                builder.AddSetup(new ArteryTlsSetup(tls));
            }

            builder.RegisterRemotingConfiguration(nameof(WithArteryRemoting));

            if (builder.ActorRefProvider.HasValue)
            {
                if (builder.ActorRefProvider.Value is ProviderSelection.Local)
                    builder.WithActorRefProvider(ProviderSelection.Remote.Instance);
            }
            else if (!existingConfig.HasPath("akka.actor.provider") ||
                     IsLocalProvider(existingConfig.GetString("akka.actor.provider")))
            {
                builder.WithActorRefProvider(ProviderSelection.Remote.Instance);
            }

            return builder;
        }

        internal static bool IsLocalProvider(string provider)
        {
            if (string.Equals(provider, "local", StringComparison.OrdinalIgnoreCase))
                return true;

            var comma = provider.IndexOf(',');
            var typeName = (comma < 0 ? provider : provider.Substring(0, comma)).Trim();
            return string.Equals(typeName, "Akka.Actor.LocalActorRefProvider", StringComparison.Ordinal);
        }

        private static void Validate(ArteryRemoteOptions options)
        {
            if (options.HostName is not null)
            {
                ValidateHostname(options.HostName, "Artery hostname", nameof(options));
                if (IPAddress.TryParse(options.HostName, out var canonicalIp) &&
                    (canonicalIp.Equals(IPAddress.Any) || canonicalIp.Equals(IPAddress.IPv6Any)))
                    throw new ArgumentException("HostName must be reachable by peers. Use BindHostName for a wildcard listener.",
                        nameof(options.HostName));
            }
            if (options.BindHostName is { Length: > 0 })
                ValidateHostname(options.BindHostName, "Artery bind hostname", nameof(options.BindHostName));

            if (options.Port is < 0 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(options), options.Port,
                    "The Artery port must be between 0 and 65535.");
            if (options.BindPort is < 0 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(options.BindPort), options.BindPort,
                    "The Artery bind port must be between 0 and 65535.");
            if (options.MaximumFrameSize is <= 0 or > MaxAllowedFrameLength)
                throw new ArgumentOutOfRangeException(nameof(options.MaximumFrameSize),
                    $"The frame size must be between 1 and {MaxAllowedFrameLength} bytes.");
            if (options.MaximumLargeFrameSize is <= 0 or > MaxAllowedFrameLength)
                throw new ArgumentOutOfRangeException(nameof(options.MaximumLargeFrameSize),
                    $"The large frame size must be between 1 and {MaxAllowedFrameLength} bytes.");
            if (options.MaximumLargeFrameSize < options.MaximumFrameSize)
                throw new ArgumentOutOfRangeException(nameof(options.MaximumLargeFrameSize),
                    "The large frame size must be at least the ordinary frame size.");
            if (options.LargeMessageDestinations?.Any(string.IsNullOrWhiteSpace) == true)
                throw new ArgumentException("Large-message destinations must contain non-blank actor paths.",
                    nameof(options.LargeMessageDestinations));
            if (options.OutboundMessageQueueSize is <= 0)
                throw new ArgumentOutOfRangeException(nameof(options.OutboundMessageQueueSize), "The outbound queue size must be greater than zero.");
            if (options.HandshakeTimeout is { } timeout && timeout <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(options.HandshakeTimeout), "The handshake timeout must be greater than zero.");
        }

        private static ArteryTlsSettings BuildTlsSettings(ArteryTlsOptions options)
        {
            var certificate = options.Certificate;
            ArgumentNullException.ThrowIfNull(certificate);
            if ((certificate.Folder is null) == (certificate.CommonName is null))
                throw new ArgumentException("Specify exactly one of Folder or CommonName.", nameof(options.Certificate));

            TlsCertificateSource source;
            if (certificate.CommonName is { } commonName)
            {
                if (certificate.Password is not null)
                    throw new ArgumentException("Password can only be set with Folder.", nameof(certificate.Password));

                source = TlsCertificateSource.FromStore(commonName, certificate.StoreName ?? "My",
                    certificate.StoreLocation ?? StoreLocation.CurrentUser);
            }
            else
            {
                if (certificate.StoreName is not null || certificate.StoreLocation is not null)
                    throw new ArgumentException("StoreName and StoreLocation can only be set with CommonName.", nameof(options.Certificate));

                source = TlsCertificateSource.FromFolder(certificate.Folder!, certificate.Password);
            }

            var policy = options.PinnedThumbprints is { Count: > 0 } thumbprints
                ? TlsPeerPolicy.PinnedCertificates(thumbprints.ToArray())
                : TlsPeerPolicy.SystemTrust();

            return options.Mode switch
            {
                null or ArteryTlsMode.Mutual => ArteryTlsSettings.Mutual(source, policy),
                ArteryTlsMode.ServerOnly => ArteryTlsSettings.ServerOnly(source, policy),
                _ => throw new ArgumentOutOfRangeException(nameof(options.Mode), options.Mode, "Unknown Artery TLS mode.")
            };
        }

        private static void ValidateHostname(string hostname, string label, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(hostname))
                throw new ArgumentException($"The {label} cannot be empty or whitespace.", parameterName);
            if (hostname.Any(char.IsControl))
                throw new ArgumentException($"The {label} cannot contain control characters.", parameterName);
        }

        private static string EscapeHoconString(string value) =>
            value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
