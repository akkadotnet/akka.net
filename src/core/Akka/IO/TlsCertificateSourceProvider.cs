// -----------------------------------------------------------------------
// <copyright file="TlsCertificateSourceProvider.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Akka.Event;

namespace Akka.IO
{
    /// <summary>
    /// Adapts a certificate source for one TLS role and rate-limits connection failures.
    /// </summary>
    internal sealed class TlsCertificateSourceProvider
    {
        private readonly TlsCertificateRotation _rotation = new TlsCertificateRotation();

        internal TlsCertificateSourceProvider(TlsCertificateSource certificateSource, TlsCertificateRole role)
        {
            Source = certificateSource ?? throw new ArgumentNullException(nameof(certificateSource));
            Role = role;
        }

        internal TlsCertificateSource Source { get; }

        internal TlsCertificateRole Role { get; }

        internal bool NeedsPolling => Source.LooksUp;

        internal X509Certificate2 Present(TlsConnectionDirection direction, string remotePeer, ILoggingAdapter log)
        {
            try
            {
                return Source.GetCertificate(Role, log);
            }
            catch (Exception ex)
            {
                throw ReportFailure(ex, direction, remotePeer, log);
            }
        }

        internal async ValueTask<X509Certificate2> PresentOutboundAsync(string remotePeer, ILoggingAdapter log,
            CancellationToken cancellationToken)
        {
            if (!NeedsPolling)
                return Present(TlsConnectionDirection.Outbound, remotePeer, log);

            try
            {
                return await Source.GetCertificateAsync(Role, log, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw ReportFailure(ex, TlsConnectionDirection.Outbound, remotePeer, log);
            }
        }

        private TlsCertificateUnavailableException ReportFailure(Exception ex, TlsConnectionDirection direction,
            string remotePeer, ILoggingAdapter log)
        {
            if (direction == TlsConnectionDirection.Outbound)
                _rotation.ReportOutboundFailure(ex, remotePeer, log);
            else
                _rotation.ReportInboundFailure(ex, remotePeer, log);

            // The wrapper tells Akka.IO to log the failed connection at Debug because the cause was already reported.
            return new TlsCertificateUnavailableException(ex);
        }

        internal Task CheckAtStartupAsync(ILoggingAdapter log, CancellationToken cancellationToken = default) =>
            TlsCertificateRotation.CheckAtStartupAsync(Source, Role, log, cancellationToken);

        internal void Poll(ILoggingAdapter log) => TlsCertificateRotation.Poll(() => Source.Poll(Role, log), log);
    }
}
