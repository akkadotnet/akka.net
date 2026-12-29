// -----------------------------------------------------------------------
// <copyright file="ArteryTlsOptions.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using Akka.IO;

namespace Akka.Remote.Hosting
{
    /// <summary>Configuration-bindable options for an Artery TLS profile.</summary>
    public sealed class ArteryTlsOptions
    {
        /// <summary>The TLS authentication mode. Defaults to <see cref="ArteryTlsMode.Mutual"/>.</summary>
        public ArteryTlsMode? Mode { get; set; }

        /// <summary>The folder or store lookup that supplies the node's certificate.</summary>
        public ArteryCertificateOptions Certificate { get; set; } = new();

        /// <summary>
        /// Thumbprints of peer certificates to trust. In <see cref="ArteryTlsMode.ServerOnly"/> mode, pins validate
        /// remote servers on outgoing connections and inbound clients are anonymous.
        /// </summary>
        /// <remarks>
        /// An omitted or empty list trusts valid system-rooted chains without checking hostname or subject.
        /// For identity checks, use pins or configure <see cref="ArteryRemoteOptions.Tls"/> with
        /// <see cref="TlsCertificateValidation.ValidateSubject"/> or <see cref="TlsCertificateValidation.ValidateHostname"/>.
        /// </remarks>
        public IReadOnlyList<string>? PinnedThumbprints { get; set; }
    }

    /// <summary>Controls which peers present a certificate during the TLS handshake.</summary>
    public enum ArteryTlsMode
    {
        /// <summary>Both client and server present a certificate.</summary>
        Mutual,

        /// <summary>Only the server presents a certificate.</summary>
        ServerOnly
    }

    /// <summary>Identifies a <see cref="TlsCertificateSource"/> so renewed certificates are picked up without a restart.</summary>
    public sealed class ArteryCertificateOptions
    {
        /// <summary>A folder of PKCS#12 or PEM files. Specify either this or <see cref="CommonName"/>.</summary>
        public string? Folder { get; set; }

        /// <summary>Password for PKCS#12 files and encrypted PEM keys in <see cref="Folder"/>.</summary>
        public string? Password { get; set; }

        /// <summary>Common name to look up in a certificate store. Specify either this or <see cref="Folder"/>.</summary>
        public string? CommonName { get; set; }

        /// <summary>Store name for <see cref="CommonName"/>. Defaults to <c>My</c>.</summary>
        public string? StoreName { get; set; }

        /// <summary>Store location for <see cref="CommonName"/>. Defaults to <c>CurrentUser</c>.</summary>
        public StoreLocation? StoreLocation { get; set; }
    }
}
