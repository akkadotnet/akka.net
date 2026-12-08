//-----------------------------------------------------------------------
// <copyright file="FSharpCoreValuesSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------


#nullable enable

using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization.V2.FSharp.TestTypes;
using MessagePack;
using Microsoft.FSharp.Core;

namespace Akka.Serialization.V2.Tests;

[AkkaSerializer<IFSharpCoreValues>("fsharp-core", 130106)]
[AkkaSerializerIncludes<CoreValues>]
[AkkaSerializerFormatter<FSharpOption<int>, IntOptionFormatter>]
[AkkaSerializerFormatter<FSharpValueOption<int>, IntValueOptionFormatter>]
[AkkaSerializerFormatter<FSharpResult<int, string>, IntResultFormatter>]
[AkkaSerializerFormatter<Unit, UnitFormatter>]
public sealed partial class FSharpCoreValuesSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

public interface IFSharpCoreValues;

internal sealed class IntOptionFormatter : IAkkaMessagePackFormatter<FSharpOption<int>>
{
    public void Write(ref MessagePackWriter writer, FSharpOption<int> value)
    {
        if (value is null)
            writer.WriteNil();
        else
            writer.Write(value.Value);
    }

    public FSharpOption<int> Read(ref MessagePackReader reader) =>
        reader.TryReadNil() ? FSharpOption<int>.None : FSharpOption<int>.Some(reader.ReadInt32());

    public int SizeOf(FSharpOption<int> value) =>
        value is null ? MessagePackSizes.SizeOfNil() : MessagePackSizes.SizeOfInt32(value.Value);
}

internal sealed class IntValueOptionFormatter : IAkkaMessagePackFormatter<FSharpValueOption<int>>
{
    public void Write(ref MessagePackWriter writer, FSharpValueOption<int> value)
    {
        if (value.IsSome)
            writer.Write(value.Value);
        else
            writer.WriteNil();
    }

    public FSharpValueOption<int> Read(ref MessagePackReader reader) =>
        reader.TryReadNil() ? FSharpValueOption<int>.ValueNone : FSharpValueOption<int>.NewValueSome(reader.ReadInt32());

    public int SizeOf(FSharpValueOption<int> value) =>
        value.IsSome ? MessagePackSizes.SizeOfInt32(value.Value) : MessagePackSizes.SizeOfNil();
}

internal sealed class IntResultFormatter : IAkkaMessagePackFormatter<FSharpResult<int, string>>
{
    public void Write(ref MessagePackWriter writer, FSharpResult<int, string> value)
    {
        writer.WriteArrayHeader(2);
        writer.Write(value.IsOk);
        if (value.IsOk)
            writer.Write(value.ResultValue);
        else
            writer.Write(value.ErrorValue);
    }

    public FSharpResult<int, string> Read(ref MessagePackReader reader)
    {
        if (reader.ReadArrayHeader() != 2)
            throw new SerializationException("Expected an F# Result marker and value.");

        return reader.ReadBoolean()
            ? FSharpResult<int, string>.NewOk(reader.ReadInt32())
            : FSharpResult<int, string>.NewError(reader.ReadString()!);
    }

    public int SizeOf(FSharpResult<int, string> value) => MessagePackSizes.SizeOfArrayHeader(2) + 1 +
        (value.IsOk ? MessagePackSizes.SizeOfInt32(value.ResultValue) : MessagePackSizes.SizeOfString(value.ErrorValue));
}

internal sealed class UnitFormatter : IAkkaMessagePackFormatter<Unit>
{
    public void Write(ref MessagePackWriter writer, Unit value) => writer.WriteNil();

    public Unit Read(ref MessagePackReader reader)
    {
        reader.ReadNil();
        return null!;
    }

    public int SizeOf(Unit value) => MessagePackSizes.SizeOfNil();
}
