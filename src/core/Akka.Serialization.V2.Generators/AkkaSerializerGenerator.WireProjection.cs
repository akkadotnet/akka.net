//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.WireProjection.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Akka.Serialization.V2.Generators;

public sealed partial class AkkaSerializerGenerator
{
    private static ImmutableArray<WireEntry>? ProjectWireContract(SourceProductionContext context,
        ResolvedSerializer resolved, LocationBag locations, Compilation compilation)
    {
        var serializer = resolved.Serializer;
        var entries = ImmutableArray.CreateBuilder<WireEntry>();
        var serializerSource = new LocationKey(serializer.Key, string.Empty);
        entries.Add(new WireEntry("serializer-id", "", serializer.SerializerId.ToString(CultureInfo.InvariantCulture), serializerSource));

        var projection = new WireProjection(context, resolved, locations, compilation, entries);
        foreach (var member in resolved.TopLevelMessages.Members.OrderBy(m => m.Manifest, StringComparer.Ordinal))
        {
            var message = resolved.ResolvedMessagesByType[member.Key];
            var source = MessageTypeLocationKey(serializer, message);
            if (message.ForeignAssemblyName.Length > 0 && source.Owner.Equals(message.Key))
                source = serializerSource;

            var manifest = Uri.EscapeDataString(member.Manifest);
            var site = new WireSite("message " + manifest, manifest, source);
            var position = entries.Count;
            var shape = projection.Message(message, site, 0);
            if (shape is null)
                return null;
            entries.Insert(position, new WireEntry(site.Key, WireTypeName(member.Key), shape, source, "message"));
        }

        return entries.ToImmutable();
    }

    // Key is the enclosing baseline row. Path can descend through a type argument [n] or
    // union case {manifest} within that row. Neither uses a CLR name or declaration position.
    // The row's value starts with the CLR name so that swapping two members of the same shape shows.
    private readonly record struct WireSite(string Key, string Path, LocationKey Source);

    private sealed class WireProjection(SourceProductionContext context, ResolvedSerializer resolved,
        LocationBag locations, Compilation compilation, ImmutableArray<WireEntry>.Builder entries)
    {
        private readonly Dictionary<TypeKey, int> _ancestors = new();
        private int _nodes;

        public string? Message(MessageInfo message, WireSite site, int depth)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (message.BackingFormatter is { } formatter)
                return WireFormatter(formatter);

            // A back edge names an enclosing map by distance. Expanding a shared subtree at
            // each sibling path lets the siblings evolve independently without renumbering.
            if (_ancestors.TryGetValue(message.Key, out var ancestor))
                return "Ref<" + (_ancestors.Count - ancestor).ToString(CultureInfo.InvariantCulture) + ">";

            _ancestors.Add(message.Key, _ancestors.Count);
            string? shape;
            if (message.IsTopLevelUnion)
                shape = Mapping(message.Fields[0].Mapping, site, depth + 1, message.Fields[0]);
            else
            {
                shape = depth == 0 ? "map" : "Map";
                foreach (var field in message.Fields.OrderBy(f => f.Index))
                {
                    var path = site.Path + (depth == 0 ? " " : ".") + field.Index.ToString(CultureInfo.InvariantCulture);
                    var key = "field " + path;
                    var source = new LocationKey(message.Key, field.Name);
                    if (!locations.TryGetLocation(source, out _))
                        source = site.Source;
                    var position = entries.Count;
                    var fieldShape = Mapping(field.Mapping, new WireSite(key, path, source), depth + 1, field);
                    if (fieldShape is null)
                        return null;

                    var value = message.ConstructionPlan.GetConstructorDefault(field.Name);
                    var required = IsRequired(field) && value is null;
                    // Extraction marks Akka.Util.Option<T> nullable: Some writes bare T and
                    // None writes nil. F# option retains its one-element array in Mapping.
                    if (field.IsNullable)
                        fieldShape += " nullable";
                    else if (!field.RejectsNull && field.Mapping.Kind is FieldKind.Object or FieldKind.Tuple && IsReferenceLike(field))
                        fieldShape += "?"; // An oblivious reference still admits nil, unlike a struct.
                    if (field.RejectsNull && field.Mapping.Kind is not (FieldKind.FSharpOption or FieldKind.FSharpUnit))
                        fieldShape += " reject-null";
                    fieldShape += value is not null ? " default(" + WireDefault(field.Mapping.Kind, value) + ")"
                        : required ? " required" : " optional";
                    entries.Insert(position, new WireEntry(key, field.Name, fieldShape, source, "field " + site.Path, required ? site.Key : null));
                }
            }

            _ancestors.Remove(message.Key);
            return shape;
        }

        private string? Mapping(TypeMapping mapping, WireSite site, int depth, FieldInfo? field = null)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            // Bound both deep chains and the exponential expansion of densely shared schemas.
            if (depth > 128 || ++_nodes > 100_000)
                return Unsupported(site, "a contract exceeding the projection limit");

            if (mapping.Kind == FieldKind.Object)
                return Message(resolved.ResolvedMessagesByType[mapping.Key], site, depth);

            if (mapping.Kind == FieldKind.Formatted)
                return WireFormatter((field?.Formatter ?? mapping.Formatter)!);

            if (mapping.Kind == FieldKind.Union)
            {
                var signature = field is null ? BuildUnionSignature(mapping) : BuildUnionSignature(field);
                var helper = resolved.UnionPlan.Helpers.First(h => h.Signature == signature);
                // Track each dispatch tag independently. A new case can introduce required
                // fields until that case ships, even when the enclosing union already shipped.
                foreach (var member in helper.Members.Members.OrderBy(m => m.Manifest, StringComparer.Ordinal))
                {
                    var path = site.Path + "{" + Uri.EscapeDataString(member.Manifest) + "}";
                    var message = resolved.ResolvedMessagesByType[member.Key];
                    var source = MessageTypeLocationKey(resolved.Serializer, message);
                    if (!locations.TryGetLocation(source, out _))
                        source = site.Source;
                    var child = new WireSite("case " + path, path, source);
                    var position = entries.Count;
                    var payload = Message(message, child, depth + 1);
                    if (payload is null)
                        return null;
                    entries.Insert(position, new WireEntry(child.Key, WireTypeName(member.Key), payload, source, "case " + site.Path));
                }

                return "Union";
            }

            if (IsCollectionKind(mapping.Kind) || mapping.Kind is FieldKind.Tuple or FieldKind.FSharpOption)
            {
                var framing = mapping.Kind switch
                {
                    FieldKind.Tuple => "Tuple",
                    FieldKind.FSharpOption => "Option",
                    _ => IsMapLikeKind(mapping.Kind) ? "Map" : "Array"
                };
                var arguments = new List<string>();
                for (var i = 0; i < mapping.TypeArguments.Length; i++)
                {
                    var argument = mapping.TypeArguments[i];
                    var element = site with { Path = site.Path + "[" + i.ToString(CultureInfo.InvariantCulture) + "]" };
                    var shape = Mapping(argument, element, depth + 1);
                    if (shape is null)
                        return null;
                    // Like EmitReadElement, ignore annotations on reference elements. A nil guard varies only
                    // for scalars and the struct forms of objects, tuples and formatter targets.
                    var nullable = argument.Kind is FieldKind.Object or FieldKind.Tuple or FieldKind.Formatted
                        ? !argument.IsValueType || argument.IsNullable
                        : IsScalarValueKind(argument.Kind) && argument.IsNullable;
                    arguments.Add(nullable ? shape + "?" : shape);
                }

                return framing + "<" + string.Join(",", arguments) + ">" + mapping.TupleNames;
            }

            if (mapping.Kind == FieldKind.Enum)
            {
                // The wire carries only the number, so record what each number means.
                var type = compilation.GetTypesByMetadataName(mapping.Key.MetadataName)
                    .FirstOrDefault(candidate => compilation.IsSymbolAccessibleWithin(candidate, compilation.Assembly));
                if (type is null)
                    return Unsupported(site, $"the enum '{mapping.Key.MetadataName}'");

                // A .NET enum can gain members between target frameworks, which would leave a
                // multi-targeted project with no baseline that satisfies every target.
                if (type.ContainingAssembly.Identity is { IsStrongName: true } assembly && assembly.Name.StartsWith("System.", StringComparison.Ordinal))
                    return "Int32";

                foreach (var member in type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue))
                    entries.Add(new WireEntry("enum " + site.Path + " " + member.Name, "",
                        Convert.ToString(member.ConstantValue, CultureInfo.InvariantCulture)!, site.Source, "enum " + site.Path));
            }

            return WireType(mapping.Kind) ?? Unsupported(site, $"a '{mapping.Kind}' value");
        }

        private string? Unsupported(WireSite site, string reason)
        {
            context.ReportDiagnostic(Diagnostic.Create(UnsupportedWireBaselineShape,
                WireSourceLocation(site.Source, locations), $"{reason} at '{site.Path}'"));
            return null;
        }
    }

    // A handwritten formatter owns its bytes, so the name is all the generator can compare.
    private static string WireFormatter(FormatterInfo formatter) =>
        "Formatter<" + WireTypeName(formatter.FormatterTypeKey) + ">";

    private static string WireTypeName(TypeKey type)
    {
        // Formatter keys start with an assembly identity, whose version changes with every release.
        var name = type.MetadataName.Substring(type.MetadataName.IndexOf('|') + 1);
        return type.TypeArguments.IsEmpty ? name : name + "<" + string.Join(",", type.TypeArguments.Select(WireTypeName)) + ">";
    }

    private static string WireDefault(FieldKind kind, string literal)
    {
        // FormatDefaultLiteral wraps enum values in a fully qualified C# cast. Only the
        // underlying integer matters to a reader filling a missing key.
        if (kind == FieldKind.Enum)
        {
            var start = literal.LastIndexOf('(') + 1;
            if (start > 0 && literal.EndsWith(")", StringComparison.Ordinal))
                return literal.Substring(start, literal.Length - start - 1);
        }

        if (kind is FieldKind.Single or FieldKind.Double && literal.StartsWith("global::", StringComparison.Ordinal))
            return literal.Substring(literal.LastIndexOf('.') + 1);

        return literal;
    }

    // Baseline tokens must survive internal enum renames.
    private static string? WireType(FieldKind kind) => kind switch
    {
        FieldKind.String => "String",
        FieldKind.ByteArray => "ByteArray",
        FieldKind.Boolean => "Boolean",
        FieldKind.Char => "Char",
        FieldKind.SByte => "SByte",
        FieldKind.Byte => "Byte",
        FieldKind.Int16 => "Int16",
        FieldKind.UInt16 => "UInt16",
        FieldKind.Int32 or FieldKind.Enum => "Int32",
        FieldKind.FSharpUnit => "Nil",
        FieldKind.UInt32 => "UInt32",
        FieldKind.Int64 => "Int64",
        FieldKind.UInt64 => "UInt64",
        FieldKind.Single => "Single",
        FieldKind.Double => "Double",
        FieldKind.Decimal => "Decimal",
        FieldKind.Guid => "Guid",
        FieldKind.TimeSpan => "TimeSpan",
        FieldKind.DateTime => "DateTime",
        FieldKind.DateTimeOffset => "DateTimeOffset",
        FieldKind.ActorRef => "ActorRef",
        FieldKind.EnvelopePayload => "EnvelopePayload",
        _ => null
    };
}
