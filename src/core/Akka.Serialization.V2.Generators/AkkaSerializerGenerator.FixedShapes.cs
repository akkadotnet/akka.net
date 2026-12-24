//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.FixedShapes.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Collections.Immutable;
using System.Globalization;

namespace Akka.Serialization.V2.Generators;

public sealed partial class AkkaSerializerGenerator
{
    private static bool IsFixedShape(FieldKind kind)
        => kind is FieldKind.FSharpOption or FieldKind.FSharpUnit or FieldKind.Tuple;

    private static string FixedShapeMember(TypeMapping mapping, int position)
        => mapping.Kind == FieldKind.FSharpOption ? "Value"
            : position == 7 ? "Rest"
            : "Item" + (position + 1).ToString(CultureInfo.InvariantCulture);

    private static void EmitWriteFixedShape(CodeWriter w, ImmutableDictionary<string, string> unionHelpers,
        TypeMapping mapping, ValueExpr value, NameAlloc alloc, WriteFieldSite site)
    {
        if (mapping.Kind == FieldKind.FSharpUnit)
        {
            w.Line("writer.WriteNil();");
            return;
        }

        void WriteArray(ValueExpr payload)
        {
            w.Raw("writer.WriteArrayHeader(").Number(mapping.TypeArguments.Length).Line(");");
            for (var i = 0; i < mapping.TypeArguments.Length; i++)
                EmitWriteElement(w, unionHelpers, mapping.TypeArguments[i], payload.Member(FixedShapeMember(mapping, i)), alloc, site);
        }

        if (mapping.IsValueType && !mapping.IsNullable)
        {
            WriteArray(value);
            return;
        }

        w.Raw("if (").Value(value).Line(" is null)");
        using (w.Indented())
            w.Line("writer.WriteNil();");
        w.Line("else");
        using (w.Block())
            WriteArray(mapping.IsValueType ? value.Member("Value") : value);
    }

    private static void EmitReadFixedShape(CodeWriter w, ImmutableDictionary<string, string> unionHelpers,
        TypeMapping mapping, Local target, NameAlloc alloc)
    {
        if (mapping.Kind == FieldKind.FSharpUnit)
        {
            w.Line("if (!reader.TryReadNil())");
            using (w.Indented())
                w.Line("throw new global::MessagePack.MessagePackSerializationException(\"Expected nil for F# unit.\");");
            w.Local(target).Line(" = null;");
            return;
        }

        void ReadArray()
        {
            var arguments = mapping.TypeArguments;
            w.Raw("if (reader.ReadArrayHeader() != ").Number(arguments.Length).Line(")");
            using (w.Indented())
                w.Line("throw new global::System.Runtime.Serialization.SerializationException(\"Unexpected array length for a tuple or F# option.\");");

            var items = new Local[arguments.Length];
            for (var i = 0; i < items.Length; i++)
            {
                items[i] = alloc.Next("item");
                EmitReadElement(w, unionHelpers, arguments[i], items[i], alloc);
            }

            w.Local(target).Raw(" = ");
            if (mapping.Kind == FieldKind.FSharpOption)
                w.Type(TypeName.Global(mapping.DeclaredTypeName)).Raw(".Some(");
            else
                w.Raw("new ").Type(TypeName.Global(mapping.DeclaredTypeName.TrimEnd('?'))).Raw("(");

            for (var i = 0; i < items.Length; i++)
            {
                if (i > 0)
                    w.Raw(", ");
                w.Value(ElementStore(arguments[i], items[i]));
            }
            w.Line(");");
        }

        if (mapping.IsValueType && !mapping.IsNullable)
        {
            ReadArray();
            return;
        }

        w.Line("if (reader.TryReadNil())");
        using (w.Indented())
            w.Local(target).Line(" = null;");
        w.Line("else");
        using (w.Block())
            ReadArray();
    }

    private static void EmitSizeFixedShape(CodeWriter w, ImmutableDictionary<string, string> unionHelpers,
        TypeMapping mapping, ValueExpr value, Local size, NameAlloc alloc)
    {
        if (mapping.Kind == FieldKind.FSharpUnit)
        {
            w.Local(size).Line(" += SizeOfNil();");
            return;
        }

        void SizeArray(ValueExpr payload)
        {
            w.Local(size).Raw(" += SizeOfArrayHeader(").Number(mapping.TypeArguments.Length).Line(");");
            for (var i = 0; i < mapping.TypeArguments.Length; i++)
                EmitSizeElement(w, unionHelpers, mapping.TypeArguments[i], payload.Member(FixedShapeMember(mapping, i)), size, alloc);
        }

        if (mapping.IsValueType && !mapping.IsNullable)
        {
            SizeArray(value);
            return;
        }

        w.Raw("if (").Value(value).Line(" is null)");
        using (w.Indented())
            w.Local(size).Line(" += SizeOfNil();");
        w.Line("else");
        using (w.Block())
            SizeArray(mapping.IsValueType ? value.Member("Value") : value);
    }
}
