//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.FSharpUnions.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Akka.Serialization.V2.Generators;

public sealed partial class AkkaSerializerGenerator
{
    // SourceConstructFlags values from FSharp.Core's public metadata contract.
    private const int FSharpKindMask = 31;
    private const int FSharpSumType = 1;
    private const int FSharpField = 4;
    private const int FSharpUnionCase = 8;
    private const int FSharpNonPublicRepresentation = 32;

    private static readonly SymbolDisplayFormat FSharpUnionTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.ExpandValueTuple);

    private static bool IsFSharpUnion(INamedTypeSymbol type)
        => (GetFSharpMappingFlags(type) & FSharpKindMask) == FSharpSumType;

    private static int GetFSharpMappingFlags(ISymbol symbol)
        => GetFSharpMapping(symbol)?.ConstructorArguments[0].Value is int flags ? flags : 0;

    private static AttributeData? GetFSharpMapping(ISymbol symbol)
        => symbol.GetAttributes().FirstOrDefault(IsFSharpMapping);

    private static bool IsFSharpMapping(AttributeData attribute)
        => attribute.AttributeClass is { Name: "CompilationMappingAttribute" } type
            && type.ContainingAssembly?.Name == "FSharp.Core"
            && type.ContainingNamespace.ToDisplayString() == "Microsoft.FSharp.Core"
            && attribute.ConstructorArguments.Length > 0;

    private static TypeMapping? TryMapBuiltInType(INamedTypeSymbol type, KnownTypes knownTypes)
    {
        var definition = type.OriginalDefinition;
        if (definition.ContainingAssembly?.Name == "FSharp.Core"
            && definition.ContainingNamespace.ToDisplayString() == "Microsoft.FSharp.Core")
        {
            switch (definition.MetadataName)
            {
                case "Unit":
                    return new TypeMapping(FieldKind.FSharpUnit);
                case "FSharpOption`1":
                    return new TypeMapping(FieldKind.FSharpOption,
                        declaredTypeName: GetAnnotatedTypeName(type),
                        typeArguments: ImmutableArray.Create(MapCollectionElement(type.TypeArguments[0], knownTypes)));
                case "FSharpValueOption`1":
                case "FSharpResult`2":
                    // These have the same Tag, compiled case factories and field mappings as
                    // user-defined struct unions. Only registration is implicit.
                    var identity = TypeKey.FromSymbol(type, includeDisplayName: false);
                    var key = new TypeKey(identity.MetadataName, identity.TypeArguments, type.ToDisplayString(FSharpUnionTypeFormat));
                    var schema = ExtractFSharpUnion(type, key, string.Empty, knownTypes,
                        string.Empty, ImmutableArray<FormatterInfo>.Empty);
                    return new TypeMapping(FieldKind.Object, key, isValueType: true,
                        isGenericConstruction: true, embeddedSchema: schema);
            }
        }

        var tuple = type.TupleUnderlyingType ?? type;
        if (IsSystemTuple(tuple, knownTypes))
        {
            // The CLR constructors require the eighth argument to be a tuple of the same family.
            if (tuple.Arity == 8 && (tuple.TypeArguments[7] is not INamedTypeSymbol rest
                || rest.Name != tuple.Name || !IsSystemTuple(rest, knownTypes)))
                return new TypeMapping(FieldKind.Unsupported);

            return new TypeMapping(FieldKind.Tuple, isValueType: tuple.IsValueType,
                declaredTypeName: GetAnnotatedTypeName(tuple),
                typeArguments: tuple.TypeArguments.Select(argument => MapCollectionElement(argument, knownTypes)).ToImmutableArray())
            {
                TupleNames = type.IsTupleType && type.TupleElements.Any(element => element.IsExplicitlyNamedTupleElement)
                    ? "(" + string.Join(",", type.TupleElements.Select(element => element.Name)) + ")" : string.Empty
            };
        }

        return null;
    }

    private static bool IsSystemTuple(INamedTypeSymbol type, KnownTypes knownTypes)
        => type.Name is "Tuple" or "ValueTuple"
            && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, knownTypes.ObjectAssembly)
            && type.ContainingNamespace.ToDisplayString() == "System";

    private static IEnumerable<MessageInfo> EnumerateEmbeddedSchemas(MessageInfo message)
    {
        foreach (var unionCase in message.FSharpCases)
            foreach (var schema in EnumerateEmbeddedSchemas(unionCase))
                yield return schema;

        foreach (var field in message.Fields)
            foreach (var schema in EnumerateEmbeddedSchemas(field.Mapping))
                yield return schema;
    }

    private static IEnumerable<MessageInfo> EnumerateEmbeddedSchemas(TypeMapping mapping)
    {
        if (mapping.EmbeddedSchema is { } embedded)
        {
            yield return embedded;
            foreach (var nested in EnumerateEmbeddedSchemas(embedded))
                yield return nested;
        }

        foreach (var argument in mapping.TypeArguments)
            foreach (var nested in EnumerateEmbeddedSchemas(argument))
                yield return nested;
    }

    private static IEnumerable<FieldInfo> EnumerateSchemaFields(MessageInfo message)
    {
        foreach (var field in message.Fields)
            yield return field;

        foreach (var unionCase in message.FSharpCases)
            foreach (var field in unionCase.Fields)
                yield return field;

        foreach (var schema in EnumerateEmbeddedSchemas(message))
            foreach (var unionCase in schema.FSharpCases)
                foreach (var field in unionCase.Fields)
                    yield return field;
    }

    private static MessageInfo ExtractFSharpUnion(
        INamedTypeSymbol symbol, TypeKey key, string manifest, KnownTypes knownTypes,
        string definitionFullName, ImmutableArray<FormatterInfo> formatters)
    {
        var cases = ImmutableArray.CreateBuilder<MessageInfo>();
        var members = ImmutableArray<FieldInfo>.Empty;
        var construction = ConstructionPlan.Empty;
        var error = ExtractFSharpCases(symbol, key, knownTypes, formatters, cases);
        if (error != null)
        {
            construction = new ConstructionPlan(ImmutableArray<ConstructorArgumentPlan>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty, ImmutableArray.Create(error));
            cases.Clear();
        }
        else
        {
            var unionMembers = cases.Select(c => new UnionMemberInfo(c.Key, c.IsValueType, isSupported: true,
                isSealed: true, isAbstract: false, foreignAssemblyName: string.Empty)).ToImmutableArray();
            members = ImmutableArray.Create(new FieldInfo(0, string.Empty, key.DisplayName,
                new TypeMapping(FieldKind.Union, key, isValueType: symbol.IsValueType), false, unionMembers: unionMembers));
        }

        return new MessageInfo(symbol.Name, key, manifest, members, GetProtocolNames(symbol), allowEmpty: true,
            invalidFields: ImmutableArray<InvalidFieldInfo>.Empty, constructionPlan: construction,
            definitionFullName: definitionFullName, isSealed: true, isValueType: symbol.IsValueType,
            foreignAssemblyName: GetForeignAssemblyName(symbol, knownTypes), inaccessibleReason: DescribeInaccessibleDeclaration(symbol),
            formatters: formatters, fSharpCases: cases.ToImmutable());
    }

    private static string? ExtractFSharpCases(
        INamedTypeSymbol symbol, TypeKey key, KnownTypes knownTypes, ImmutableArray<FormatterInfo> formatters,
        ImmutableArray<MessageInfo>.Builder cases)
    {
        if ((GetFSharpMappingFlags(symbol) & FSharpNonPublicRepresentation) != 0)
            return "F# union cases must have a public representation";

        if (!symbol.GetMembers("Tag").OfType<IPropertySymbol>().Any(property =>
                !property.IsStatic && property.GetMethod?.DeclaredAccessibility == Accessibility.Public
                && property.Type.SpecialType == SpecialType.System_Int32))
            return "F# unions require a public instance Tag property. Unions compiled with UseNullAsTrueValue are unsupported";

        // F# stores the case tag on the factory (or on the getter for a fieldless case).
        // Payload getters live on the union itself for struct and single-case unions.
        var receivers = symbol.GetTypeMembers()
            .Where(type => type.DeclaredAccessibility == Accessibility.Public
                && SymbolEqualityComparer.Default.Equals(type.BaseType, symbol))
            .Prepend(symbol);
        var fieldsByTag = receivers.SelectMany(type => type.GetMembers().OfType<IPropertySymbol>())
            .Where(property => !property.IsStatic && property.GetMethod?.DeclaredAccessibility == Accessibility.Public)
            // Struct cases can share a property. F# puts one mapping on it per case.
            .SelectMany(property => property.GetAttributes()
                .Where(attribute => IsFSharpMapping(attribute) && attribute.ConstructorArguments is { Length: 3 } args
                    && args[0].Value is FSharpField && args[1].Value is int && args[2].Value is int)
                .Select(attribute => (Property: property, Tag: (int)attribute.ConstructorArguments[1].Value!,
                    Position: (int)attribute.ConstructorArguments[2].Value!)))
            .ToLookup(field => field.Tag);

        foreach (var factory in symbol.GetMembers().OfType<IMethodSymbol>().OrderBy(method => method.Name, StringComparer.Ordinal))
        {
            if (!factory.IsStatic || factory.DeclaredAccessibility != Accessibility.Public
                || !SymbolEqualityComparer.Default.Equals(factory.ReturnType, symbol)
                || GetFSharpMapping(factory)?.ConstructorArguments is not { Length: 2 } mapping
                || mapping[0].Value is not FSharpUnionCase || mapping[1].Value is not int tag)
                continue;

            var property = factory.AssociatedSymbol as IPropertySymbol;
            if (property == null && (factory.MethodKind != MethodKind.Ordinary || !factory.Name.StartsWith("New", StringComparison.Ordinal)))
                return $"F# union tag {tag} has no supported public case factory";

            var caseName = property?.Name ?? factory.Name.Substring(3);
            var fields = ImmutableArray.CreateBuilder<FieldInfo>();
            var arguments = ImmutableArray.CreateBuilder<ConstructorArgumentPlan>();
            var receiver = symbol;
            foreach (var (field, _, position) in fieldsByTag[tag].OrderBy(field => field.Position))
            {
                if (position != fields.Count || position >= factory.Parameters.Length
                    || !SymbolEqualityComparer.Default.Equals(field.Type, factory.Parameters[position].Type)
                    || (position > 0 && !SymbolEqualityComparer.Default.Equals(field.ContainingType, receiver)))
                    return $"F# union case '{caseName}' must expose one public getter for each factory parameter";

                receiver = field.ContainingType;
                fields.Add(ExtractField(field, position + 1, knownTypes));
                arguments.Add(new ConstructorArgumentPlan(factory.Parameters[position].Name, field.Name));
            }

            if (fields.Count != factory.Parameters.Length)
                return $"F# union case '{caseName}' must expose one public getter for each factory parameter";

            var receiverKey = SymbolEqualityComparer.Default.Equals(receiver, symbol) ? key : TypeKey.FromSymbol(receiver);
            var caseKey = new TypeKey(receiverKey.MetadataName + "|" + caseName, key.TypeArguments, receiverKey.DisplayName);
            var plan = new ConstructionPlan(arguments.ToImmutable(), ImmutableArray<string>.Empty,
                ImmutableArray<string>.Empty, ImmutableArray<string>.Empty);
            cases.Add(new MessageInfo(caseName, caseKey, caseName, fields.ToImmutable(), ImmutableArray<string>.Empty,
                allowEmpty: true, invalidFields: ImmutableArray<InvalidFieldInfo>.Empty, constructionPlan: plan,
                isSealed: true, isValueType: symbol.IsValueType, foreignAssemblyName: GetForeignAssemblyName(symbol, knownTypes),
                formatters: formatters, fSharpCase: new FSharpCaseInfo(tag, key.DisplayName, property?.Name ?? factory.Name, property != null)));
        }

        return cases.Count == 0 ? "F# unions require public case factories or static case properties" : null;
    }
}
