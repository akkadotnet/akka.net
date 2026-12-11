// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Runtime.Serialization;

namespace Akka.DistributedData.Serialization;

internal static class DDataMessagePackReadErrors
{
    // A nested serializer can run its own constructors and formatters. Normalize
    // their input failures alongside our own readers' errors at the wire boundary.
    internal static bool ShouldWrap(Exception error)
        => error is not (SerializationException or OutOfMemoryException or StackOverflowException
            or AccessViolationException or OperationCanceledException);
}
