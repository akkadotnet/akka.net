//-----------------------------------------------------------------------
// <copyright file="RemoteException.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using Akka.Actor;

namespace Akka.Remote
{
    /// <summary>
    /// An exception that happened on another node. Remote exceptions arrive as this type, so match on
    /// <see cref="OriginalTypeName"/> to tell them apart. The message, source, stack trace text and inner
    /// exceptions of the original are kept; any further state it had is not.
    /// </summary>
    public sealed class RemoteException : AkkaException
    {
        /// <summary>
        /// Creates a stand-in for a remote exception.
        /// </summary>
        /// <param name="originalTypeName">The assembly-qualified name of the exception type on the sending node.</param>
        /// <param name="message">The remote exception's message.</param>
        /// <param name="innerException">The remote exception's inner exception, if any.</param>
        public RemoteException(string originalTypeName, string? message, Exception? innerException)
            : base(message, innerException)
        {
            OriginalTypeName = originalTypeName;
        }

        /// <summary>
        /// The assembly-qualified name of the exception type on the sending node.
        /// </summary>
        public string OriginalTypeName { get; }

        /// <inheritdoc/>
        public override string ToString() => $"[{OriginalTypeName}] {base.ToString()}";
    }
}
