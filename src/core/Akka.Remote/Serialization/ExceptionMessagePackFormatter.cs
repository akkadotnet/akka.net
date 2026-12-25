//-----------------------------------------------------------------------
// <copyright file="ExceptionMessagePackFormatter.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Runtime.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;

namespace Akka.Remote.Serialization;

/// <summary>
/// Carries the portable exception state that the legacy remoting reader exposes. Both formats
/// use the same exception reconstruction rules.
/// </summary>
internal sealed class ExceptionMessagePackFormatter : IAkkaMessagePackFormatter<Exception>
{
    private const int FieldCount = 5;
    private const int MaxDepth = 100;

    public void Write(ref BufferWriterWriteBuffer writer, Exception value) => Write(ref writer, value, 0);

    // Inner exceptions past MaxDepth are dropped. Failing the write would stall the system-message stream.

    private static void Write(ref BufferWriterWriteBuffer writer, Exception value, int depth)
    {
        writer.WriteArrayHeader(FieldCount);
        writer.WriteString(ExceptionSupport.GetOriginalTypeName(value));
        writer.WriteString(value.Message);
        writer.WriteString(value.Source);
        writer.WriteString(value.StackTrace);

        if (depth + 1 < MaxDepth && value.InnerException is { } inner)
            Write(ref writer, inner, depth + 1);
        else
            writer.WriteNil();
    }

    public Exception Read(ref MessagePackReader reader) => Read(ref reader, 0);

    private static Exception Read(ref MessagePackReader reader, int depth)
    {
        if (depth >= MaxDepth)
            throw new SerializationException($"Remote exception nesting exceeded the maximum depth of {MaxDepth}.");

        var count = reader.ReadArrayHeader();
        if (count < FieldCount)
            throw new SerializationException($"Expected at least {FieldCount} exception fields, got {count}.");

        var originalTypeName = reader.ReadString();
        if (string.IsNullOrEmpty(originalTypeName))
            throw new SerializationException("Missing remote exception type name.");

        var message = reader.ReadString();
        var source = reader.ReadString();
        var stackTrace = reader.ReadString();
        var inner = reader.TryReadNil() ? null : Read(ref reader, depth + 1);
        for (var index = FieldCount; index < count; index++)
            reader.Skip();

        return ExceptionSupport.RestoreException(originalTypeName, message, source, stackTrace, inner);
    }

    public int SizeOf(Exception value) => SerializerV2.UnknownSize;
}
