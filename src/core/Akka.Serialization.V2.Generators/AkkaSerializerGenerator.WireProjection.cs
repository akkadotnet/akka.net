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
    // Each top-level message, nested type and enum is recorded once, and a field names the record it
    // uses. A top-level message is keyed by its manifest. Any other type has no identity on the wire,
    // so it is keyed by its CLR name.
    private static ImmutableArray<WireEntry>? ProjectWireContract(SourceProductionContext context,
        ResolvedSerializer resolved, LocationBag locations, Compilation compilation)
    {
        var serializer = resolved.Serializer;
        var entries = ImmutableArray.CreateBuilder<WireEntry>();
        var serializerSource = new LocationKey(serializer.Key, string.Empty);
        entries.Add(new WireEntry("serializer-id", "", serializer.SerializerId.ToString(CultureInfo.InvariantCulture), serializerSource));

        var members = resolved.TopLevelMessages.Members.OrderBy(m => m.Manifest, StringComparer.Ordinal).ToArray();
        var topLevel = new Dictionary<TypeKey, string>();
        foreach (var member in members)
        {
            if (!topLevel.ContainsKey(member.Key))
                topLevel.Add(member.Key, Uri.EscapeDataString(member.Manifest));
        }

        var projection = new WireProjection(context, resolved, locations, compilation, entries, topLevel);
        foreach (var member in members)
        {
            var message = resolved.ResolvedMessagesByType[member.Key];
            var source = MessageTypeLocationKey(serializer, message);
            if (message.ForeignAssemblyName.Length > 0 && source.Owner.Equals(message.Key))
                source = serializerSource;

            var manifest = Uri.EscapeDataString(member.Manifest);
            var site = new WireSite("message " + manifest, manifest, source);
            var position = entries.Count;
            var shape = projection.TopLevel(message, site);
            if (shape is null)
                return null;
            entries.Insert(position, new WireEntry(site.Key, WireTypeName(member.Key), shape, source, "message"));
        }

        return projection.Finish() ? entries.ToImmutable() : null;
    }

    // Key is the enclosing baseline row. Path can descend through a type argument [n] or union case
    // {manifest} within that row. The row's value starts with the CLR name so that swapping two
    // members of the same shape shows.
    private readonly record struct WireSite(string Key, string Path, LocationKey Source);

    private sealed class WireProjection(SourceProductionContext context, ResolvedSerializer resolved,
        LocationBag locations, Compilation compilation, ImmutableArray<WireEntry>.Builder entries,
        Dictionary<TypeKey, string> topLevel)
    {
        private readonly Dictionary<TypeKey, string> _types = new();
        private readonly HashSet<string> _names = new(topLevel.Values, StringComparer.Ordinal);
        private readonly Queue<(MessageInfo Message, LocationKey Source)> _pending = new();
        private readonly SortedDictionary<string, ImmutableArray<WireEntry>.Builder> _records = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, ImmutableArray<WireEntry>> _enums = new(StringComparer.Ordinal);
        private readonly ImmutableArray<WireEntry>.Builder _entries = entries;
        private ImmutableArray<WireEntry>.Builder _rows = entries;
        private int _nodes;

        public string? TopLevel(MessageInfo message, WireSite site)
        {
            return message.BackingFormatter is { } formatter ? WireFormatter(formatter) : Record(message, site, "map");
        }

        // Writes each nested type referenced so far, which may reference more, then all enums.
        public bool Finish()
        {
            while (_pending.Count > 0)
            {
                var (message, source) = _pending.Dequeue();
                var key = _types[message.Key];
                var declared = MessageTypeLocationKey(resolved.Serializer, message);
                if (locations.TryGetLocation(declared, out _))
                    source = declared;
                _rows = ImmutableArray.CreateBuilder<WireEntry>();
                var site = new WireSite("type " + key, key, source);
                var shape = Record(message, site, "Map");
                if (shape is null)
                    return false;
                _rows.Insert(0, new WireEntry(site.Key, "", shape, source, "type"));
                _records.Add(key, _rows);
            }

            foreach (var record in _records.Values)
                _entries.AddRange(record);
            foreach (var members in _enums.Values)
                _entries.AddRange(members);
            return true;
        }

        // A nested message is a reference to its record, which Finish writes once.
        private string? Message(MessageInfo message, WireSite site)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (message.BackingFormatter is { } formatter)
                return WireFormatter(formatter);
            if (topLevel.TryGetValue(message.Key, out var name))
                return "Type<" + name + ">";
            if (!_types.TryGetValue(message.Key, out name))
            {
                name = WireTypeName(message.Key);
                if (HasUnsafeName(message.Key))
                    return Unsupported(site, $"the name '{name}', which has a space, brace or angle bracket,");
                // An escaped manifest can look like a CLR name.
                if (!_names.Add(name))
                    return Unsupported(site, $"two records named '{name}'");
                _types.Add(message.Key, name);
                _pending.Enqueue((message, site.Source));
            }

            return "Type<" + name + ">";
        }

        private string? Record(MessageInfo message, WireSite site, string map)
        {
            if (message.IsTopLevelUnion)
                return Mapping(message.Fields[0].Mapping, site, 1, message.Fields[0]);

            foreach (var field in message.Fields.OrderBy(f => f.Index))
            {
                var path = site.Path + " " + field.Index.ToString(CultureInfo.InvariantCulture);
                var key = "field " + path;
                var source = new LocationKey(message.Key, field.Name);
                if (!locations.TryGetLocation(source, out _))
                    source = site.Source;
                var position = _rows.Count;
                var fieldShape = Mapping(field.Mapping, new WireSite(key, path, source), 1, field);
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
                _rows.Insert(position, new WireEntry(key, field.Name, fieldShape, source, "field " + site.Path, required ? site.Key : null));
            }

            return map;
        }

        private string? Mapping(TypeMapping mapping, WireSite site, int depth, FieldInfo? field = null)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            // Bound deep chains and very large contracts.
            if (depth > 128 || ++_nodes > 100_000)
                return Unsupported(site, "a contract exceeding the projection limit");

            if (mapping.Kind == FieldKind.Object)
                return Message(resolved.ResolvedMessagesByType[mapping.Key], site);

            if (mapping.Kind == FieldKind.Formatted)
                return WireFormatter((field?.Formatter ?? mapping.Formatter)!);

            if (mapping.Kind == FieldKind.Union)
            {
                var signature = field is null ? BuildUnionSignature(mapping) : BuildUnionSignature(field);
                var helper = resolved.UnionPlan.Helpers.First(h => h.Signature == signature);
                // Track each dispatch tag independently. Its payload is the record of the case's type.
                foreach (var member in helper.Members.Members.OrderBy(m => m.Manifest, StringComparer.Ordinal))
                {
                    var path = site.Path + "{" + Uri.EscapeDataString(member.Manifest) + "}";
                    var message = resolved.ResolvedMessagesByType[member.Key];
                    var source = MessageTypeLocationKey(resolved.Serializer, message);
                    if (!locations.TryGetLocation(source, out _))
                        source = site.Source;
                    var child = new WireSite("case " + path, path, source);
                    var position = _rows.Count;
                    var payload = Message(message, child);
                    if (payload is null)
                        return null;
                    _rows.Insert(position, new WireEntry(child.Key, WireTypeName(member.Key), payload, source, "case " + site.Path));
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

                var name = WireTypeName(mapping.Key);
                if (HasUnsafeName(mapping.Key))
                    return Unsupported(site, $"the name '{name}', which has a space, brace or angle bracket,");
                if (!_enums.ContainsKey(name))
                {
                    var members = type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)
                        .Select(member => new WireEntry("enum " + name + " " + member.Name, "",
                            Convert.ToString(member.ConstantValue, CultureInfo.InvariantCulture)!, site.Source, "enum " + name))
                        .ToImmutableArray();
                    // An enum with no members has one line, so that Shipped can show that it shipped empty.
                    _enums.Add(name, members.IsEmpty ? [new WireEntry("enum " + name, "", EmptyEnum, site.Source, "enum " + name)] : members);
                }

                return "Enum<" + name + ">";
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
        "Formatter<" + FormatterTypeName(formatter.FormatterTypeKey) + ">";

    // An F# union case is keyed "Union|Case", or "Union+Case|Case" when the case has fields and so a
    // nested class. Either way it is named "Union+Case", as the CLR names a nested class, so that two
    // unions can share a case name.
    private static string WireTypeName(TypeKey type)
    {
        var name = type.MetadataName;
        var bar = name.IndexOf('|');
        if (bar >= 0)
        {
            var union = name.Substring(0, bar);
            var nested = "+" + name.Substring(bar + 1);
            name = union.EndsWith(nested, StringComparison.Ordinal) ? union : union + nested;
        }

        return type.TypeArguments.IsEmpty ? name : name + "<" + string.Join(",", type.TypeArguments.Select(WireTypeName)) + ">";
    }

    // Keys and values are split at spaces and braces, and names in Type<> are balanced by angle brackets.
    // An F# name in double backticks can have any of them.
    private static bool HasUnsafeName(TypeKey type) =>
        type.MetadataName.IndexOfAny([' ', '{', '}', '<', '>']) >= 0 || type.TypeArguments.Any(HasUnsafeName);

    // Formatter keys start with an assembly identity, whose version changes with every release.
    private static string FormatterTypeName(TypeKey type)
    {
        var name = type.MetadataName.Substring(type.MetadataName.IndexOf('|') + 1);
        return type.TypeArguments.IsEmpty ? name : name + "<" + string.Join(",", type.TypeArguments.Select(FormatterTypeName)) + ">";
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
