//-----------------------------------------------------------------------
// <copyright file="MessageAttributes.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;

namespace Akka.Serialization.V2;

/// <summary>
/// Marks a type that should be handled by a generated serializer.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class AkkaSerializableAttribute : Attribute
{
    /// <summary>
    /// Stable serializer-owned manifest for top-level protocol messages.
    /// </summary>
    public string? Manifest { get; init; }

    /// <summary>
    /// Opts a deliberately fieldless message into codegen. By default, an <see cref="AkkaSerializableAttribute"/>
    /// type with no <see cref="AkkaFieldAttribute"/> properties or fields is rejected (AKKASG004): almost always a mistake
    /// (a forgotten <see cref="AkkaFieldAttribute"/>), but some protocol messages are legitimately fieldless --
    /// for example, a heartbeat whose arrival IS the signal, with no payload to carry. Set this to
    /// <see langword="true"/> to generate an empty-map write and a skip-loop read (tolerating unknown fields for
    /// forward compatibility) instead of failing compilation.
    /// </summary>
    public bool AllowEmpty { get; init; }
}

/// <summary>
/// Marks a property or field as a serialized field with a stable field index.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class AkkaFieldAttribute : Attribute
{
    public AkkaFieldAttribute(int index)
    {
        Index = index;
    }

    /// <summary>
    /// Stable zero-based field index.
    /// </summary>
    public int Index { get; }
}
