// -----------------------------------------------------------------------
// <copyright file="ArteryRemoteOptions.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;

namespace Akka.Remote.Hosting
{
    /// <summary>Options for configuring Artery remoting through Akka.Hosting.</summary>
    public sealed class ArteryRemoteOptions
    {
        /// <summary>
        /// The hostname or IP address advertised to peers (<c>artery.canonical.hostname</c>).
        /// Use a reachable address here and set <see cref="BindHostName"/> for a wildcard listener.
        /// </summary>
        public string? HostName { get; set; }

        /// <summary>The advertised port (<c>artery.canonical.port</c>). Zero advertises the actual bound port.</summary>
        public int? Port { get; set; }

        /// <summary>The optional code-only TLS profile shared by all Artery TCP channels.</summary>
        /// <remarks>
        /// To rotate certificates without a restart, build the profile from a <see cref="Akka.IO.TlsCertificateSource"/>
        /// with <see cref="Akka.Remote.Artery.ArteryTlsSettings.Mutual(Akka.IO.TlsCertificateSource, Akka.IO.TlsPeerPolicy)"/>
        /// or <see cref="Akka.Remote.Artery.ArteryTlsSettings.ServerOnly(Akka.IO.TlsCertificateSource, Akka.IO.TlsPeerPolicy)"/>.
        /// A profile holds either a fixed certificate or a source, never both.
        /// </remarks>
        public Akka.Remote.Artery.ArteryTlsSettings? Tls { get; set; }

        /// <summary>Configuration-bindable TLS options.</summary>
        /// <remarks>
        /// <see cref="Tls"/> takes precedence. If both are omitted, a directly supplied
        /// <see cref="Akka.Remote.Artery.ArteryTlsSetup"/> is preserved; otherwise Artery uses plaintext.
        /// </remarks>
        public ArteryTlsOptions? TlsOptions { get; set; }

        /// <summary>The local hostname or IP address (<c>artery.bind.hostname</c>), for example <c>0.0.0.0</c>.
        /// An empty string uses the canonical hostname. Null leaves the configured value in place.</summary>
        public string? BindHostName { get; set; }

        /// <summary>The local port (<c>artery.bind.port</c>). Zero binds to an available port.
        /// Null leaves the configured value in place, which defaults to the canonical port.</summary>
        public int? BindPort { get; set; }

        /// <summary>The maximum frame size in bytes (<c>artery.advanced.maximum-frame-size</c>).</summary>
        public long? MaximumFrameSize { get; set; }

        /// <summary>The maximum large frame size in bytes (<c>artery.advanced.maximum-large-frame-size</c>).</summary>
        public long? MaximumLargeFrameSize { get; set; }

        /// <summary>
        /// Actor path patterns routed over the large-message stream (<c>artery.large-message-destinations</c>).
        /// A <c>*</c> wildcard must be a whole path segment, as in <c>/user/large/*</c>.
        /// </summary>
        public IReadOnlyList<string>? LargeMessageDestinations { get; set; }

        /// <summary>The ordinary outbound queue capacity (<c>artery.advanced.outbound-message-queue-size</c>).</summary>
        public int? OutboundMessageQueueSize { get; set; }

        /// <summary>The timeout for an Artery handshake (<c>artery.advanced.handshake-timeout</c>).</summary>
        public TimeSpan? HandshakeTimeout { get; set; }
    }
}
