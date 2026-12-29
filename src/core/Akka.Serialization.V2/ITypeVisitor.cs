// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable

namespace Akka.Serialization.V2;

/// <summary>
/// Receives a type owned by a source-generated serializer as a generic argument.
/// </summary>
/// <typeparam name="TResult">The result of the visit.</typeparam>
public interface ITypeVisitor<out TResult>
{
    /// <summary>Visits a type with a compiled codec in the serializer.</summary>
    /// <typeparam name="T">The message type for the selected manifest.</typeparam>
    TResult Visit<T>() where T : notnull;
}
