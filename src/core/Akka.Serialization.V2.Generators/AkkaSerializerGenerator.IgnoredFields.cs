//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.IgnoredFields.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Akka.Serialization.V2.Generators;

public sealed partial class AkkaSerializerGenerator
{
    internal readonly record struct IgnoredFieldDeclaration(TypeKey Key, LocationBag Locations);

    /// <summary>
    /// Whether <paramref name="node"/> is a record parameter with a <c>[property: ...]</c> attribute on
    /// a record that isn't visibly <c>[AkkaSerializable]</c>. The transform behind this predicate binds
    /// every match again on each edit, so ordinary message records are filtered out by name here. A
    /// record marked some other way (an alias, another partial declaration) still reaches the
    /// transform, which checks the real symbols.
    /// </summary>
    private static bool MayBeIgnoredFieldRecordParameter(SyntaxNode node)
    {
        if (node is not ParameterSyntax { AttributeLists.Count: > 0, Parent.Parent: RecordDeclarationSyntax record } parameter)
            return false;

        var hasPropertyAttribute = false;
        foreach (var list in parameter.AttributeLists)
            hasPropertyAttribute |= list.Target?.Identifier.ValueText == "property";
        if (!hasPropertyAttribute)
            return false;

        foreach (var list in record.AttributeLists)
        {
            foreach (var attribute in list.Attributes)
            {
                if (attribute.Name is IdentifierNameSyntax { Identifier.ValueText: "AkkaSerializable" or "AkkaSerializableAttribute" })
                    return false;
            }
        }

        return true;
    }

    private static IgnoredFieldDeclaration? ExtractIgnoredFieldDeclaration(
        SemanticModel semanticModel, SyntaxNode node, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var symbol = semanticModel.GetDeclaredSymbol(node, cancellationToken);
        var property = symbol is IPropertySymbol or IFieldSymbol ? symbol : null;
        if (symbol is IParameterSymbol parameter && parameter.ContainingType is { IsRecord: true } recordType)
            property = recordType.GetMembers(parameter.Name).OfType<IPropertySymbol>().FirstOrDefault();
        if (property == null)
            return null;

        var knownTypes = GetKnownTypes(semanticModel.Compilation);
        if (!property.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, knownTypes.FieldAttribute)))
            return null;

        var type = property.ContainingType;
        // An abstract class keeps [AkkaField] members so that [AkkaSerializable] types deriving from it
        // can inherit them.
        if (type.IsAbstract)
            return null;
        foreach (var attribute in type.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, knownTypes.SerializableAttribute))
                return null;
        }

        var key = TypeKey.FromSymbol(type);
        return new IgnoredFieldDeclaration(key, BuildTypeOnlyLocationBag(type, key));
    }

    /// <summary>
    /// Whether any class declared in this compilation derives from the type named by
    /// <paramref name="key"/> and is itself <c>[AkkaSerializable]</c>. Runs only for the rare unmarked
    /// concrete type that carries <c>[AkkaField]</c> members, never on the hot extraction path.
    /// </summary>
    private static bool HasSerializableDerivedType(Compilation compilation, TypeKey key, KnownTypes knownTypes)
    {
        var target = compilation.GetTypeByMetadataName(key.MetadataName);
        if (target == null || knownTypes.SerializableAttribute == null)
            return false;

        var pending = new Stack<INamespaceOrTypeSymbol>();
        pending.Push(compilation.Assembly.GlobalNamespace);
        while (pending.Count > 0)
        {
            foreach (var member in pending.Pop().GetMembers())
            {
                if (member is INamespaceSymbol)
                {
                    pending.Push((INamespaceSymbol)member);
                    continue;
                }

                if (member is not INamedTypeSymbol type)
                    continue;
                pending.Push(type);
                if (type.TypeKind != TypeKind.Class || !type.GetAttributes().Any(attribute =>
                        SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, knownTypes.SerializableAttribute)))
                    continue;

                for (var baseType = type.BaseType; baseType != null; baseType = baseType.BaseType)
                {
                    if (SymbolEqualityComparer.Default.Equals(baseType.OriginalDefinition, target.OriginalDefinition))
                        return true;
                }
            }
        }

        return false;
    }
}
