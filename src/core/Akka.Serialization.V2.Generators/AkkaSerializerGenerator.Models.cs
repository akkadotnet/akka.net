//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.Models.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Akka.Serialization.V2.Generators;
public sealed partial class AkkaSerializerGenerator
{
    /// <summary>
    /// Structural-equality helpers shared by the cached pipeline models below.
    /// </summary>
    private static class ValueEquality
    {
        public static bool SequenceEquals<T>(ImmutableArray<T> left, ImmutableArray<T> right)
        {
            if (left.IsDefault || right.IsDefault)
                return left.IsDefault && right.IsDefault;

            if (left.Length != right.Length)
                return false;

            for (var i = 0; i < left.Length; i++)
            {
                if (!EqualityComparer<T>.Default.Equals(left[i], right[i]))
                    return false;
            }

            return true;
        }

        public const int Seed = 17;

        public static int Combine(int hash, int value) => unchecked(hash * 31 + value);

        public static int Combine(int hash, bool value) => Combine(hash, value ? 1 : 0);

        public static int Combine(int hash, string? value)
            => Combine(hash, value == null ? 0 : StringComparer.Ordinal.GetHashCode(value));

        public static int Combine<T>(int hash, ImmutableArray<T> values)
        {
            if (values.IsDefault)
                return Combine(hash, -1);

            hash = Combine(hash, values.Length);
            foreach (var value in values)
                hash = Combine(hash, value == null ? 0 : EqualityComparer<T>.Default.GetHashCode(value));

            return hash;
        }

        /// <summary>
        /// Value equality for an <see cref="ImmutableDictionary{TKey,TValue}"/>-shaped cached model
        /// member (<see cref="ResolvedSerializer.ResolvedMessagesByType"/>): same key set, same value
        /// (by <see cref="IEquatable{T}"/>/<see cref="EqualityComparer{T}.Default"/>) for every key.
        /// <see cref="ImmutableDictionary{TKey,TValue}"/> has no such built-in equality of its own (its
        /// default <c>Equals</c> is reference equality on the underlying node), so every dictionary-typed
        /// model member must be compared through this helper instead of a bare <c>==</c>/<c>Equals</c>.
        /// Generic over the key type (<c>string</c> or <see cref="TypeKey"/>) so the same helper serves
        /// every dictionary-shaped model member regardless of key kind.
        /// </summary>
        public static bool DictionaryEquals<TKey, TValue>(ImmutableDictionary<TKey, TValue> left, ImmutableDictionary<TKey, TValue> right)
            where TKey : notnull
        {
            if (ReferenceEquals(left, right))
                return true;

            if (left.Count != right.Count)
                return false;

            foreach (var pair in left)
            {
                if (!right.TryGetValue(pair.Key, out var otherValue) || !EqualityComparer<TValue>.Default.Equals(pair.Value, otherValue))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Order-independent hash companion to <see cref="DictionaryEquals{TKey,TValue}"/>: entries are
        /// combined with an order-insensitive operator (addition) so two dictionaries holding the same
        /// key/value pairs in a different enumeration order still hash equal, honoring the
        /// Equals/GetHashCode contract <see cref="DictionaryEquals{TKey,TValue}"/> establishes.
        /// </summary>
        public static int CombineDictionary<TKey, TValue>(int hash, ImmutableDictionary<TKey, TValue> dictionary)
            where TKey : notnull
        {
            hash = Combine(hash, dictionary.Count);

            var entriesHash = 0;
            foreach (var pair in dictionary)
            {
                var entryHash = Combine(Combine(Seed, EqualityComparer<TKey>.Default.GetHashCode(pair.Key)), pair.Value == null ? 0 : EqualityComparer<TValue>.Default.GetHashCode(pair.Value));
                unchecked
                {
                    entriesHash += entryHash;
                }
            }

            return Combine(hash, entriesHash);
        }

        /// <summary>
        /// Value equality for an <see cref="ImmutableDictionary{TKey,TValue}"/>-shaped cached model
        /// member whose VALUE is itself an <see cref="ImmutableArray{T}"/> (<see cref="CompilationFacts"/>'s
        /// two implementor-by-protocol maps): same key set, and for each key, the same ORDERED
        /// element sequence via <see cref="SequenceEquals{T}"/> -- deliberately NOT
        /// <see cref="DictionaryEquals{TKey,TValue}"/>'s <c>EqualityComparer&lt;TValue&gt;.Default</c>,
        /// which for <c>TValue</c> = <see cref="ImmutableArray{T}"/> would resolve to
        /// <see cref="ImmutableArray{T}"/>'s OWN <see cref="IEquatable{T}"/> implementation --
        /// reference equality on the wrapped array, not a structural compare -- and would wrongly
        /// treat two independently-built arrays with identical content as unequal.
        /// </summary>
        public static bool ArrayDictionaryEquals<TKey, TValue>(ImmutableDictionary<TKey, ImmutableArray<TValue>> left, ImmutableDictionary<TKey, ImmutableArray<TValue>> right)
            where TKey : notnull
        {
            if (ReferenceEquals(left, right))
                return true;

            if (left.Count != right.Count)
                return false;

            foreach (var pair in left)
            {
                if (!right.TryGetValue(pair.Key, out var otherValue) || !SequenceEquals(pair.Value, otherValue))
                    return false;
            }

            return true;
        }

        /// <summary>Order-independent hash companion to <see cref="ArrayDictionaryEquals{TKey,TValue}"/>, mirroring <see cref="CombineDictionary{TKey,TValue}"/>.</summary>
        public static int CombineArrayDictionary<TKey, TValue>(int hash, ImmutableDictionary<TKey, ImmutableArray<TValue>> dictionary)
            where TKey : notnull
        {
            hash = Combine(hash, dictionary.Count);

            var entriesHash = 0;
            foreach (var pair in dictionary)
            {
                var entryHash = Combine(Combine(Seed, EqualityComparer<TKey>.Default.GetHashCode(pair.Key)), pair.Value);
                unchecked
                {
                    entriesHash += entryHash;
                }
            }

            return Combine(hash, entriesHash);
        }
    }

    /// <summary>
    /// A type's identity for every dictionary key and equality check in the pipeline, replacing the
    /// former scheme of keying off a type's own fully-qualified DISPLAY name (a plain <c>string</c>).
    /// <see cref="MetadataName"/> is built from exactly what <see cref="INamedTypeSymbol"/> exposes
    /// through its own <see cref="ISymbol.MetadataName"/> (the CLR metadata name, arity suffix
    /// included -- e.g. <c>Wrapper`1</c>) walked up its <see cref="INamedTypeSymbol.ContainingType"/>
    /// chain joined by <c>+</c> (matching real CLR nested-type metadata names), then its containing
    /// namespace joined by <c>.</c>. Two types whose DISPLAY STRING happens to render identically --
    /// a nested type <c>A.Outer+Inner</c> and an unrelated namespace-qualified type <c>A.Outer.Inner</c>
    /// both render as <c>"A.Outer.Inner"</c> -- no longer collide as a dictionary key: their
    /// <see cref="MetadataName"/>s differ ("A.Outer+Inner" vs "A.Outer.Inner"). <see cref="TypeArguments"/>
    /// carries the same key, recursively, for the type arguments of the construction and its
    /// containing types, so <c>Wrapper&lt;int&gt;.Inner</c> and <c>Wrapper&lt;string&gt;.Inner</c>
    /// never collide even though they share one <see cref="MetadataName"/>.
    /// <see cref="DisplayName"/> is carried verbatim -- the EXACT string the generator has always
    /// rendered for this type -- so emitted text and diagnostics do not move, but it plays NO part in
    /// <see cref="Equals(TypeKey)"/>/<see cref="GetHashCode"/>: two keys with the same metadata
    /// identity are equal regardless of what (if anything) their <see cref="DisplayName"/> carries.
    /// That is what lets a purely comparison-scoped key skip building a display string entirely (see
    /// <see cref="FromSymbol"/>'s <c>includeDisplayName</c> parameter, used by the AKKASG029 protocol
    /// coverage scan to avoid formatting every interface of every candidate type just to test it
    /// against the serializer's own protocol type).
    /// </summary>
    internal readonly struct TypeKey : IEquatable<TypeKey>
    {
        public TypeKey(string metadataName, ImmutableArray<TypeKey> typeArguments, string displayName)
        {
            MetadataName = metadataName;
            TypeArguments = typeArguments.IsDefault ? ImmutableArray<TypeKey>.Empty : typeArguments;
            DisplayName = displayName;
        }

        /// <summary>The CLR metadata name (arity suffix included), containing types joined by '+', containing namespace joined by '.'.</summary>
        public string MetadataName { get; }

        /// <summary>Value-equal child keys for the construction's type arguments, outermost containing type first.</summary>
        public ImmutableArray<TypeKey> TypeArguments { get; }

        /// <summary>The exact fully-qualified display string the generator has always rendered for this type. Carried verbatim; never compared.</summary>
        public string DisplayName { get; }

        public string Fold() => FoldTypeName(DisplayName ?? string.Empty);

        public override string ToString() => DisplayName ?? string.Empty;

        // Equality is METADATA-based only: MetadataName plus TypeArguments. DisplayName is carried for
        // rendering, never compared -- see the type's own doc comment for why that split is what
        // closes the nested-vs-dotted collision and lets a display-free comparison key exist at all.
        public bool Equals(TypeKey other)
        {
            return string.Equals(MetadataName, other.MetadataName, StringComparison.Ordinal)
                && ValueEquality.SequenceEquals(TypeArguments, other.TypeArguments);
        }

        public override bool Equals(object? obj) => obj is TypeKey other && Equals(other);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, MetadataName);
            hash = ValueEquality.Combine(hash, TypeArguments);
            return hash;
        }

        /// <summary>
        /// Builds a key from a live symbol -- the only place a <see cref="TypeKey"/> is ever produced,
        /// since extraction is the only phase with symbols. <paramref name="includeDisplayName"/> is
        /// false only for a transient, single-compilation-pass comparison that never crosses an
        /// incremental boundary and never needs a display string of its own: the AKKASG029 protocol
        /// coverage scan builds a throwaway key per candidate interface purely to test it against the
        /// serializer's own protocol key, and skipping <see cref="ISymbol.ToDisplayString(SymbolDisplayFormat)"/>
        /// there is exactly the saving that replaces the old "format every interface of every type" scan.
        /// </summary>
        public static TypeKey FromSymbol(ITypeSymbol type, bool includeDisplayName = true)
        {
            if (type is INamedTypeSymbol named)
            {
                var metadataName = BuildMetadataName(named);

                if (!named.IsGenericType)
                {
                    // Non-generic (the overwhelming common case): GetFullyQualifiedTypeName's own
                    // dot-joined, arity-less text is IDENTICAL to ToDisplayString(FullyQualifiedFormat)
                    // for any non-generic type, nested or not -- both are "global::" plus the
                    // namespace plus each containing type's simple name, dot-joined; a generic type's
                    // OWN type-parameter list is the only thing ToDisplayString would add that this
                    // does not produce, and this branch never runs for one. Reusing it here avoids
                    // paying for a second, independent Roslyn symbol-display pass just to populate
                    // DisplayName, on top of the walk BuildMetadataName already did.
                    var displayName = includeDisplayName ? GetFullyQualifiedTypeName(named) : string.Empty;
                    return new TypeKey(metadataName, ImmutableArray<TypeKey>.Empty, displayName);
                }

                var genericDisplayName = includeDisplayName ? named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) : string.Empty;
                var typeArguments = BuildTypeArguments(named, includeDisplayName);
                return new TypeKey(metadataName, typeArguments, genericDisplayName);
            }

            // A type argument that is not itself a named type (array, pointer, type parameter,
            // dynamic, ...) has no CLR metadata name of its own to key on; its identity degrades to
            // its display string, exactly as it already did before this type existed -- these shapes
            // were never distinguishable from their own display string in the first place.
            var fallbackName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            return new TypeKey(fallbackName, ImmutableArray<TypeKey>.Empty, includeDisplayName ? fallbackName : string.Empty);
        }

        private static readonly SymbolDisplayFormat FormatterSimpleTypeDisplayFormat =
            SymbolDisplayFormat.FullyQualifiedFormat.RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes);
        private static readonly SymbolDisplayFormat FormatterGenericTypeDisplayFormat =
            SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.ExpandValueTuple);

        // Formatter matching also needs assembly identity and constructed containing-type arguments.
        public static TypeKey FromFormatterSymbol(ITypeSymbol type, bool includeDisplayName = true, TypeKey schemaKey = default)
        {
            var displayName = includeDisplayName
                ? type.ToDisplayString(type is INamedTypeSymbol { IsGenericType: false }
                    ? FormatterSimpleTypeDisplayFormat
                    : FormatterGenericTypeDisplayFormat)
                : string.Empty;

            if (type is INamedTypeSymbol named)
            {
                var metadataName = schemaKey.MetadataName ?? BuildMetadataName(named);
                var assemblyName = named.ContainingAssembly?.Identity.GetDisplayName() ?? string.Empty;
                var arguments = ImmutableArray<TypeKey>.Empty;
                if (named.IsGenericType)
                {
                    var builder = ImmutableArray.CreateBuilder<TypeKey>();
                    AddFormatterTypeArguments(named, builder);
                    arguments = builder.ToImmutable();
                }

                return new TypeKey(assemblyName + "|" + metadataName, arguments, displayName);
            }

            if (type is IArrayTypeSymbol array)
            {
                var shape = array.IsSZArray ? "[]" : "[" + array.Rank.ToString(CultureInfo.InvariantCulture) + "]";
                return new TypeKey(shape, ImmutableArray.Create(FromFormatterSymbol(array.ElementType, includeDisplayName: false)), displayName);
            }

            return new TypeKey(type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), ImmutableArray<TypeKey>.Empty, displayName);
        }

        private static void AddFormatterTypeArguments(INamedTypeSymbol type, ImmutableArray<TypeKey>.Builder arguments)
        {
            if (type.ContainingType is { IsGenericType: true } containing)
                AddFormatterTypeArguments(containing, arguments);

            foreach (var argument in type.TypeArguments)
                arguments.Add(FromFormatterSymbol(argument, includeDisplayName: false));
        }

        private static ImmutableArray<TypeKey> BuildTypeArguments(INamedTypeSymbol symbol, bool includeDisplayName)
        {
            var argumentCount = symbol.TypeArguments.Length;
            for (var containing = symbol.ContainingType; containing is { IsGenericType: true }; containing = containing.ContainingType)
                argumentCount += containing.TypeArguments.Length;

            var arguments = ImmutableArray.CreateBuilder<TypeKey>(argumentCount);
            AddTypeArguments(symbol, includeDisplayName, arguments);
            return arguments.MoveToImmutable();
        }

        private static void AddTypeArguments(INamedTypeSymbol symbol, bool includeDisplayName, ImmutableArray<TypeKey>.Builder arguments)
        {
            if (symbol.ContainingType is { IsGenericType: true } containing)
                AddTypeArguments(containing, includeDisplayName, arguments);

            foreach (var argument in symbol.TypeArguments)
                arguments.Add(FromSymbol(argument, includeDisplayName));
        }

        private static string BuildMetadataName(INamedTypeSymbol symbol)
        {
            // Fast path: a non-nested type -- by far the common case -- needs no containing-type
            // walk (or Stack allocation) at all; the general path below produces the identical
            // string for this shape too, just at needless extra cost.
            if (symbol.ContainingType == null)
            {
                var ns0 = GetNamespace(symbol);
                return ns0.Length == 0 ? symbol.MetadataName : ns0 + "." + symbol.MetadataName;
            }

            var parts = new Stack<string>();
            INamedTypeSymbol? current = symbol;
            while (current != null)
            {
                parts.Push(current.MetadataName);
                current = current.ContainingType;
            }

            var ns = GetNamespace(symbol);
            var nested = string.Join("+", parts);
            return string.IsNullOrEmpty(ns) ? nested : ns + "." + nested;
        }
    }

    internal enum SerializerDetailsDeclaration
    {
        Absent,
        Partial,
        Invalid
    }

    internal sealed class SerializerInfo : IEquatable<SerializerInfo>
    {
        public SerializerInfo(
            string ns,
            string className,
            TypeKey key,
            string fullyQualifiedName,
            string name,
            int serializerId,
            TypeKey protocolTypeKey,
            bool protocolTypeIsInterface,
            Accessibility declaredAccessibility,
            ImmutableArray<FormatterInfo> formatters,
            ImmutableArray<ClosedGenericRegistrationInfo> closedGenericRegistrations,
            ImmutableArray<MessageInfo> closedGenericSchemas,
            bool isPartial,
            bool isGeneric,
            bool derivesFromAkkaSerializerBase,
            string compilationAssemblyName = "",
            ImmutableArray<PrefixExpansionSpec> prefixExpansions = default,
            ImmutableArray<ExplicitTargetManifest> explicitManifestsByTarget = default,
            bool canGenerateUtf8Deserialize = false,
            SerializerDetailsDeclaration detailsDeclaration = SerializerDetailsDeclaration.Absent,
            ImmutableArray<TypeKey> ordinalStringCollectionWriters = default)
        {
            Namespace = ns;
            ClassName = className;
            Key = key;
            FullyQualifiedName = fullyQualifiedName;
            Name = name;
            SerializerId = serializerId;
            ProtocolTypeKey = protocolTypeKey;
            ProtocolTypeIsInterface = protocolTypeIsInterface;
            DeclaredAccessibility = declaredAccessibility;
            Formatters = formatters;
            ClosedGenericRegistrations = closedGenericRegistrations;
            ClosedGenericSchemas = closedGenericSchemas.IsDefault ? ImmutableArray<MessageInfo>.Empty : closedGenericSchemas;
            IsPartial = isPartial;
            IsGeneric = isGeneric;
            DerivesFromAkkaSerializerBase = derivesFromAkkaSerializerBase;
            CompilationAssemblyName = compilationAssemblyName;
            CanGenerateUtf8Deserialize = canGenerateUtf8Deserialize;
            DetailsDeclaration = detailsDeclaration;
            OrdinalStringCollectionWriters = ordinalStringCollectionWriters.IsDefault
                ? ImmutableArray<TypeKey>.Empty
                : ordinalStringCollectionWriters;
            PrefixExpansions = prefixExpansions.IsDefault ? ImmutableArray<PrefixExpansionSpec>.Empty : prefixExpansions;
            ExplicitManifestsByTarget = explicitManifestsByTarget.IsDefault ? ImmutableArray<ExplicitTargetManifest>.Empty : explicitManifestsByTarget;
        }

        public string Namespace { get; }
        public string ClassName { get; }

        /// <summary>
        /// This serializer's own type key -- what a serializer-level <see cref="DiagnosticSpec.At"/>
        /// (its <c>[AkkaSerializer&lt;TProtocol&gt;]</c> attribute, a formatter registration, or a
        /// closed-generic registration) is keyed against in the location bag. See
        /// <see cref="LocationKey"/>.
        /// </summary>
        public TypeKey Key { get; }

        public string FullyQualifiedName { get; }
        public string Name { get; }
        public int SerializerId { get; }

        /// <summary>
        /// Key of the <c>[AkkaSerializer&lt;TProtocol&gt;]</c> type argument; default when the type
        /// argument was not a named type. All protocol matching runs on this key -- the symbol itself
        /// is never retained.
        /// </summary>
        public TypeKey ProtocolTypeKey { get; }

        /// <summary>
        /// Fully-qualified display name of the protocol type, derived from <see cref="ProtocolTypeKey"/>
        /// -- the single source of truth for anywhere this is read for display or ordinal string
        /// matching against <see cref="MessageInfo.Protocols"/>. Empty when the type argument was not
        /// a named type.
        /// </summary>
        public string ProtocolTypeFullName => ProtocolTypeKey.DisplayName ?? string.Empty;

        /// <summary>Whether the protocol type argument is an interface. See AKKASG033.</summary>
        public bool ProtocolTypeIsInterface { get; }

        public Accessibility DeclaredAccessibility { get; }
        public ImmutableArray<FormatterInfo> Formatters { get; }

        /// <summary>
        /// This serializer's <c>[AkkaSerializerIncludes&lt;T&gt;]</c> registrations, as light specs: what to
        /// target, its manifest, and whether an empty schema is allowed. The full extracted schema for
        /// each VALID registration lives beside this array, in <see cref="ClosedGenericSchemas"/>, keyed
        /// the same way as every other message -- not embedded inside the registration itself.
        /// </summary>
        public ImmutableArray<ClosedGenericRegistrationInfo> ClosedGenericRegistrations { get; }

        /// <summary>
        /// The full <see cref="MessageInfo"/> for each VALID closed-generic registration's construction,
        /// extracted once at extraction time (the only phase with symbols) through the same
        /// <c>ExtractMessageCore</c> routine every other schema goes through. One entry per valid
        /// registration in <see cref="ClosedGenericRegistrations"/> (invalid registrations have no
        /// entry here); the resolve stage folds these into its own schema table alongside every
        /// declared message.
        /// </summary>
        public ImmutableArray<MessageInfo> ClosedGenericSchemas { get; }

        /// <summary>Whether every syntax declaration of this class carries 'partial'. See AKKASG032.</summary>
        public bool IsPartial { get; }

        /// <summary>Whether the serializer class itself is a generic type definition. See AKKASG032.</summary>
        public bool IsGeneric { get; }

        /// <summary>Whether the class derives (directly or transitively) from <c>Akka.Serialization.V2.AkkaSerializer</c>. See AKKASG032.</summary>
        public bool DerivesFromAkkaSerializerBase { get; }

        /// <summary>
        /// This compilation's own assembly name (<c>Compilation.AssemblyName</c>), captured once at
        /// extraction. Used only by Decision 19's Rule 4 (the improved "unsupported generated
        /// serializer type" runtime exception text): the generated message names both the failing
        /// value's own runtime assembly (known only at run time, via <c>obj.GetType().Assembly</c>)
        /// and the assembly this serializer was generated in (known at build time, here). Never
        /// consulted for anything else -- a purely local, build-time fact that cannot affect
        /// cross-serializer or incremental-caching behavior.
        /// </summary>
        public string CompilationAssemblyName { get; }

        /// <summary>Explicitly sealed input with no user-provided borrowed-manifest dispatch.</summary>
        public bool CanGenerateUtf8Deserialize { get; }

        public SerializerDetailsDeclaration DetailsDeclaration { get; }

        /// <summary>Message types with a partial writer for ordinal ordering of string maps and sets.</summary>
        public ImmutableArray<TypeKey> OrdinalStringCollectionWriters { get; }

        /// <summary>
        /// The light, symbol-free specs for this serializer's own <c>ManifestPrefix</c> registrations
        /// that could not be resolved to a fixed error at extraction time (see <see cref="PrefixExpansionSpec"/>'s
        /// own doc comment): everything the transform can read straight off the attribute and the
        /// target's own definition, with no whole-compilation walk. Consumed only by
        /// <see cref="AkkaSerializerGenerator.ComputeClosedGenericExpansions"/>, the S7 per-compilation
        /// expansion stage (AkkaSerializerGenerator.Expansion.cs) -- nothing downstream of that stage
        /// reads this array directly, since its own output (merged into <see cref="ClosedGenericRegistrations"/>/
        /// <see cref="ClosedGenericSchemas"/> by <see cref="WithClosedGenericExpansion"/>) already carries
        /// everything else needs.
        /// </summary>
        public ImmutableArray<PrefixExpansionSpec> PrefixExpansions { get; }

        /// <summary>
        /// Every <c>[AkkaSerializerIncludes&lt;T&gt;(Manifest = ...)]</c> registration this serializer
        /// declares, keyed by its own (possibly invalid) target -- read straight off each attribute
        /// application, regardless of whether that registration turned out to be valid. Decision 18's
        /// override rule ("an explicit registration for this exact construction wins") needs this
        /// exact set, built once here at extraction time from the SAME small, fixed attribute list
        /// <see cref="ClosedGenericRegistrations"/> is built from -- not recomputed from that array,
        /// since an invalid registration's own (non-empty) attribute manifest would otherwise be lost
        /// (<see cref="ClosedGenericRegistrationInfo.Manifest"/> is empty for an invalid target).
        /// </summary>
        public ImmutableArray<ExplicitTargetManifest> ExplicitManifestsByTarget { get; }

        /// <summary>
        /// Returns a copy of this serializer with <paramref name="expansionGroups"/> -- the S7
        /// expansion stage's own output for this serializer's key (<see cref="AkkaSerializerGenerator.PrefixExpansionTable.GetForSerializer"/>)
        /// -- SPLICED into <see cref="ClosedGenericRegistrations"/>/<see cref="ClosedGenericSchemas"/>
        /// at each group's own insertion point (<see cref="AkkaSerializerGenerator.SpliceExpansionGroups{T}"/>),
        /// reproducing the exact interleaved order F2/F3's inline expansion left them in -- see
        /// <see cref="PrefixExpansionSpec.RegistrationInsertionIndex"/>'s own doc comment. Every OTHER
        /// consumer of either property (<see cref="AkkaSerializerGenerator.ResolveSerializerMessages"/>,
        /// validation, location resolution, placement diagnostics, Decision 16's metadata-schema seed
        /// scan) keeps reading them exactly as before; this is the one, single merge point that makes
        /// that possible without threading the expansion table through every one of those call sites.
        /// Returns <c>this</c>, unchanged, when there is nothing to merge -- the overwhelming common
        /// case (no <c>ManifestPrefix</c> registration on this serializer at all).
        /// </summary>
        public SerializerInfo WithClosedGenericExpansion(ImmutableArray<PrefixExpansionGroup> expansionGroups)
        {
            if (expansionGroups.IsDefaultOrEmpty)
                return this;

            return new SerializerInfo(
                Namespace,
                ClassName,
                Key,
                FullyQualifiedName,
                Name,
                SerializerId,
                ProtocolTypeKey,
                ProtocolTypeIsInterface,
                DeclaredAccessibility,
                Formatters,
                AkkaSerializerGenerator.SpliceExpansionGroups(ClosedGenericRegistrations, expansionGroups, static group => group.RegistrationInsertionIndex, static group => group.Registrations),
                AkkaSerializerGenerator.SpliceExpansionGroups(ClosedGenericSchemas, expansionGroups, static group => group.SchemaInsertionIndex, static group => group.Schemas),
                IsPartial,
                IsGeneric,
                DerivesFromAkkaSerializerBase,
                CompilationAssemblyName,
                PrefixExpansions,
                ExplicitManifestsByTarget,
                CanGenerateUtf8Deserialize,
                DetailsDeclaration,
                OrdinalStringCollectionWriters);
        }

        public bool Equals(SerializerInfo? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return string.Equals(Namespace, other.Namespace, StringComparison.Ordinal)
                && string.Equals(ClassName, other.ClassName, StringComparison.Ordinal)
                && Key.Equals(other.Key)
                && string.Equals(FullyQualifiedName, other.FullyQualifiedName, StringComparison.Ordinal)
                && string.Equals(Name, other.Name, StringComparison.Ordinal)
                && SerializerId == other.SerializerId
                && ProtocolTypeKey.Equals(other.ProtocolTypeKey)
                && ProtocolTypeIsInterface == other.ProtocolTypeIsInterface
                && DeclaredAccessibility == other.DeclaredAccessibility
                && IsPartial == other.IsPartial
                && IsGeneric == other.IsGeneric
                && DerivesFromAkkaSerializerBase == other.DerivesFromAkkaSerializerBase
                && CanGenerateUtf8Deserialize == other.CanGenerateUtf8Deserialize
                && DetailsDeclaration == other.DetailsDeclaration
                && ValueEquality.SequenceEquals(OrdinalStringCollectionWriters, other.OrdinalStringCollectionWriters)
                && string.Equals(CompilationAssemblyName, other.CompilationAssemblyName, StringComparison.Ordinal)
                && ValueEquality.SequenceEquals(Formatters, other.Formatters)
                && ValueEquality.SequenceEquals(ClosedGenericRegistrations, other.ClosedGenericRegistrations)
                && ValueEquality.SequenceEquals(ClosedGenericSchemas, other.ClosedGenericSchemas)
                && ValueEquality.SequenceEquals(PrefixExpansions, other.PrefixExpansions)
                && ValueEquality.SequenceEquals(ExplicitManifestsByTarget, other.ExplicitManifestsByTarget);
        }

        public override bool Equals(object? obj) => Equals(obj as SerializerInfo);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Namespace);
            hash = ValueEquality.Combine(hash, ClassName);
            hash = ValueEquality.Combine(hash, Key.GetHashCode());
            hash = ValueEquality.Combine(hash, FullyQualifiedName);
            hash = ValueEquality.Combine(hash, Name);
            hash = ValueEquality.Combine(hash, SerializerId);
            hash = ValueEquality.Combine(hash, ProtocolTypeKey.GetHashCode());
            hash = ValueEquality.Combine(hash, ProtocolTypeIsInterface);
            hash = ValueEquality.Combine(hash, (int)DeclaredAccessibility);
            hash = ValueEquality.Combine(hash, IsPartial);
            hash = ValueEquality.Combine(hash, IsGeneric);
            hash = ValueEquality.Combine(hash, DerivesFromAkkaSerializerBase);
            hash = ValueEquality.Combine(hash, CanGenerateUtf8Deserialize);
            hash = ValueEquality.Combine(hash, (int)DetailsDeclaration);
            hash = ValueEquality.Combine(hash, OrdinalStringCollectionWriters);
            hash = ValueEquality.Combine(hash, CompilationAssemblyName);
            hash = ValueEquality.Combine(hash, Formatters);
            hash = ValueEquality.Combine(hash, ClosedGenericRegistrations);
            hash = ValueEquality.Combine(hash, ClosedGenericSchemas);
            hash = ValueEquality.Combine(hash, PrefixExpansions);
            hash = ValueEquality.Combine(hash, ExplicitManifestsByTarget);
            return hash;
        }
    }

    internal sealed record FSharpCaseInfo(int Tag, string UnionType, string Factory, bool IsProperty);

    internal sealed class MessageInfo : IEquatable<MessageInfo>
    {
        public MessageInfo(
            string simpleName,
            TypeKey key,
            string manifest,
            ImmutableArray<FieldInfo> fields,
            ImmutableArray<string> protocols,
            bool allowEmpty,
            ImmutableArray<InvalidFieldInfo> invalidFields,
            ConstructionPlan constructionPlan,
            bool isGenericDefinition = false,
            string definitionFullName = "",
            bool isSealed = false,
            bool isAbstract = false,
            bool isValueType = false,
            string foreignAssemblyName = "",
            ImmutableArray<string> baseTypeNames = default,
            string inaccessibleReason = "",
            FormatterInfo? backingFormatter = null,
            ImmutableArray<FormatterInfo> formatters = default,
            ImmutableArray<string> witnessBaseTypes = default,
            ImmutableArray<MessageInfo> fSharpCases = default,
            FSharpCaseInfo? fSharpCase = null)
        {
            WitnessBaseTypes = witnessBaseTypes.IsDefault ? ImmutableArray<string>.Empty : witnessBaseTypes;
            Formatters = formatters.IsDefault ? ImmutableArray<FormatterInfo>.Empty : formatters;
            SimpleName = simpleName;
            Key = key;
            Manifest = manifest;
            Fields = fields;
            Protocols = protocols;
            AllowEmpty = allowEmpty;
            InvalidFields = invalidFields;
            ConstructionPlan = constructionPlan;
            IsGenericDefinition = isGenericDefinition;
            DefinitionFullName = definitionFullName;
            IsSealed = isSealed;
            IsAbstract = isAbstract;
            IsValueType = isValueType;
            ForeignAssemblyName = foreignAssemblyName;
            BaseTypeNames = baseTypeNames.IsDefault ? ImmutableArray<string>.Empty : baseTypeNames;
            InaccessibleReason = inaccessibleReason;
            BackingFormatter = backingFormatter;
            FSharpCases = fSharpCases.IsDefault ? ImmutableArray<MessageInfo>.Empty : fSharpCases;
            FSharpCase = fSharpCase;
        }

        public string SimpleName { get; }

        /// <summary>This message's own type key -- the dictionary key every message table in the pipeline is keyed by.</summary>
        public TypeKey Key { get; }

        /// <summary>Fully-qualified display name of this message's type, derived from <see cref="Key"/> -- the single source of truth for display and emission.</summary>
        public string FullyQualifiedName => Key.DisplayName ?? string.Empty;

        public string Manifest { get; }
        public ImmutableArray<FieldInfo> Fields { get; }
        public ImmutableArray<FormatterInfo> Formatters { get; }

        // A synthetic unnamed field lets the existing reachability and union validation pipeline
        // process the union's cases. It is emitted directly, without a message-field map.
        public bool IsTopLevelUnion => !FSharpCases.IsEmpty
            || (Fields.Length == 1 && Fields[0].Name.Length == 0 && Fields[0].IsCSharpUnion);

        public ImmutableArray<MessageInfo> FSharpCases { get; }
        public FSharpCaseInfo? FSharpCase { get; }

        /// <summary>
        /// Fully-qualified display names of every implemented interface (see
        /// <see cref="GetProtocolNames"/>) -- the symbol-free protocol list matched ordinally
        /// against <see cref="SerializerInfo.ProtocolTypeFullName"/> for top-level dispatch.
        /// </summary>
        public ImmutableArray<string> Protocols { get; }

        public bool AllowEmpty { get; }

        /// <summary>
        /// [AkkaField] properties excluded from <see cref="Fields"/> because they are structurally
        /// unusable (static, or an inaccessible getter) -- see AKKASG028. Empty for a valid message.
        /// </summary>
        public ImmutableArray<InvalidFieldInfo> InvalidFields { get; }

        /// <summary>
        /// How the read method reconstructs this type on deserialize: the chosen constructor's
        /// NAMED-argument bindings plus any leftover object-initializer assignments, or the reasons
        /// no plan could be built (AKKASG026/027). See <see cref="ConstructionPlan"/>.
        /// </summary>
        public ConstructionPlan ConstructionPlan { get; }

        /// <summary>
        /// True for a generic <c>[AkkaSerializable]</c> DEFINITION (e.g. <c>Wrapper&lt;T&gt;</c>):
        /// a placeholder that is never serialized, never top-level, and never reachable -- it exists
        /// only so AKKASG022 can fire when the definition implements a serializer protocol but has
        /// no registered closed constructions.
        /// </summary>
        public bool IsGenericDefinition { get; }

        /// <summary>
        /// For a registered closed construction: the arity-less fully-qualified name of its generic
        /// definition, linking the registration back to the definition for the AKKASG022 check.
        /// Empty for ordinary non-generic messages.
        /// </summary>
        public string DefinitionFullName { get; }

        /// <summary>
        /// Whether this message's type is sealed (or a struct/enum, always effectively sealed).
        /// Captured once at extraction so an implicit protocol/union closed set (Decision 18: a
        /// field typed as the serializer's own protocol interface, or any other union base) can be
        /// turned into <see cref="UnionMemberInfo"/> entries at resolve time with no symbol access.
        /// </summary>
        public bool IsSealed { get; }

        /// <summary>Whether this message's type is abstract. See <see cref="IsSealed"/>'s doc comment.</summary>
        public bool IsAbstract { get; }

        /// <summary>Whether this message's type is a value type. See <see cref="IsSealed"/>'s doc comment.</summary>
        public bool IsValueType { get; }

        /// <summary>
        /// This message's declaring assembly name, but only when it is not the compilation this
        /// generator is producing output for. Empty otherwise. See <see cref="IsSealed"/>'s doc
        /// comment; mirrors <see cref="UnionMemberInfo.ForeignAssemblyName"/>.
        /// </summary>
        public string ForeignAssemblyName { get; }

        /// <summary>
        /// Fully-qualified display names of every base class (direct and transitive, excluding
        /// <c>object</c>) of this message's type. Decision 21: a union base can be an abstract or
        /// closed class as well as an interface, and <see cref="Protocols"/> (built from
        /// <c>AllInterfaces</c>) never contains a class. This is the class-hierarchy counterpart
        /// consulted for that case; empty for the common case of a type with no base class of its
        /// own (or one whose only base is <c>object</c>).
        /// </summary>
        public ImmutableArray<string> BaseTypeNames { get; }

        public ImmutableArray<string> WitnessBaseTypes { get; }

        /// <summary>
        /// Why generated code cannot name this message's type, for a type declared in THIS
        /// compilation: the narrowest declaration, this type or a type that contains it, that is
        /// private, protected, or private protected (for example <c>Outer.Inner is private</c>).
        /// Generated serializer code lives in a separate class, so it would fail with CS0122 on
        /// such a type; AKKASG045 reports it instead. Empty when the type is accessible. A
        /// referenced-assembly type never sets this: AKKASG039 covers that case.
        /// </summary>
        public string InaccessibleReason { get; }

        /// <summary>
        /// For a message that is an unannotated type adopted with <c>[AkkaSerializerIncludes&lt;T&gt;]</c>
        /// because the same serializer registers <c>[AkkaSerializerFormatter&lt;T, TFormatter&gt;]</c>
        /// for exactly <c>T</c>: that formatter. The message has no <see cref="Fields"/> and no map
        /// framing; its generated Write/Read/SizeOf helpers delegate to the formatter. Null for every
        /// ordinary <c>[AkkaSerializable]</c> message.
        /// </summary>
        public FormatterInfo? BackingFormatter { get; }

        /// <summary>Whether this message is written, read and sized by <see cref="BackingFormatter"/>.</summary>
        public bool IsFormatterBacked => BackingFormatter != null;

        /// <summary>
        /// Used by formatter resolution to swap in fields with a resolved <see cref="TypeMapping"/>.
        /// <see cref="ConstructionPlan"/> is keyed by field NAME, not by <see cref="FieldInfo"/>
        /// reference, so it stays valid across this substitution without needing to be rebuilt.
        /// </summary>
        public MessageInfo WithFields(ImmutableArray<FieldInfo> fields)
        {
            return new MessageInfo(SimpleName, Key, Manifest, fields, Protocols, AllowEmpty, InvalidFields,
                ConstructionPlan, IsGenericDefinition, DefinitionFullName, IsSealed, IsAbstract, IsValueType,
                ForeignAssemblyName, BaseTypeNames, InaccessibleReason, BackingFormatter, Formatters,
                WitnessBaseTypes, FSharpCases, FSharpCase);
        }

        public bool Equals(MessageInfo? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return string.Equals(SimpleName, other.SimpleName, StringComparison.Ordinal)
                && Key.Equals(other.Key)
                && string.Equals(Manifest, other.Manifest, StringComparison.Ordinal)
                && AllowEmpty == other.AllowEmpty
                && IsGenericDefinition == other.IsGenericDefinition
                && string.Equals(DefinitionFullName, other.DefinitionFullName, StringComparison.Ordinal)
                && IsSealed == other.IsSealed
                && IsAbstract == other.IsAbstract
                && IsValueType == other.IsValueType
                && string.Equals(ForeignAssemblyName, other.ForeignAssemblyName, StringComparison.Ordinal)
                && string.Equals(InaccessibleReason, other.InaccessibleReason, StringComparison.Ordinal)
                && ConstructionPlan.Equals(other.ConstructionPlan)
                && ValueEquality.SequenceEquals(Fields, other.Fields)
                && ValueEquality.SequenceEquals(Protocols, other.Protocols)
                && ValueEquality.SequenceEquals(InvalidFields, other.InvalidFields)
                && ValueEquality.SequenceEquals(BaseTypeNames, other.BaseTypeNames)
                && ValueEquality.SequenceEquals(WitnessBaseTypes, other.WitnessBaseTypes)
                && Equals(BackingFormatter, other.BackingFormatter)
                && ValueEquality.SequenceEquals(Formatters, other.Formatters)
                && ValueEquality.SequenceEquals(FSharpCases, other.FSharpCases)
                && Equals(FSharpCase, other.FSharpCase);
        }

        public override bool Equals(object? obj) => Equals(obj as MessageInfo);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, SimpleName);
            hash = ValueEquality.Combine(hash, Key.GetHashCode());
            hash = ValueEquality.Combine(hash, Manifest);
            hash = ValueEquality.Combine(hash, AllowEmpty);
            hash = ValueEquality.Combine(hash, IsGenericDefinition);
            hash = ValueEquality.Combine(hash, DefinitionFullName);
            hash = ValueEquality.Combine(hash, IsSealed);
            hash = ValueEquality.Combine(hash, IsAbstract);
            hash = ValueEquality.Combine(hash, IsValueType);
            hash = ValueEquality.Combine(hash, ForeignAssemblyName);
            hash = ValueEquality.Combine(hash, InaccessibleReason);
            hash = ValueEquality.Combine(hash, ConstructionPlan.GetHashCode());
            hash = ValueEquality.Combine(hash, Fields);
            hash = ValueEquality.Combine(hash, Protocols);
            hash = ValueEquality.Combine(hash, InvalidFields);
            hash = ValueEquality.Combine(hash, BaseTypeNames);
            hash = ValueEquality.Combine(hash, WitnessBaseTypes);
            hash = ValueEquality.Combine(hash, BackingFormatter?.GetHashCode() ?? 0);
            hash = ValueEquality.Combine(hash, Formatters);
            hash = ValueEquality.Combine(hash, FSharpCases);
            hash = ValueEquality.Combine(hash, FSharpCase?.GetHashCode() ?? 0);
            return hash;
        }
    }

    /// <summary>
    /// A single <c>[AkkaField]</c> property found unusable during extraction: static, or its getter
    /// is not accessible to the generated code. See AKKASG028.
    /// </summary>
    internal sealed class InvalidFieldInfo : IEquatable<InvalidFieldInfo>
    {
        public InvalidFieldInfo(string propertyName, string reason)
        {
            PropertyName = propertyName;
            Reason = reason;
        }

        public string PropertyName { get; }

        /// <summary>Free-text reason, e.g. "is static; ..." or "has no accessible getter".</summary>
        public string Reason { get; }

        public bool Equals(InvalidFieldInfo? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return string.Equals(PropertyName, other.PropertyName, StringComparison.Ordinal)
                && string.Equals(Reason, other.Reason, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as InvalidFieldInfo);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, PropertyName);
            hash = ValueEquality.Combine(hash, Reason);
            return hash;
        }
    }

    /// <summary>
    /// How a message's constructor is called on deserialize. <see cref="Arguments"/> supplies NAMED
    /// constructor arguments (parameter name -&gt; field name); <see cref="InitializerFieldNames"/>
    /// lists [AkkaField] properties assigned afterward via object initializer. Both are non-empty only
    /// when <see cref="IsValid"/>; otherwise <see cref="Errors"/> explains what could not be satisfied
    /// (AKKASG026). <see cref="UncoveredDefaultedParameters"/> is advisory (AKKASG027) and can be
    /// non-empty even when <see cref="IsValid"/> is true.
    /// </summary>
    internal sealed class ConstructionPlan : IEquatable<ConstructionPlan>
    {
        public static readonly ConstructionPlan Empty = new(
            ImmutableArray<ConstructorArgumentPlan>.Empty,
            ImmutableArray<string>.Empty,
            ImmutableArray<string>.Empty,
            ImmutableArray<string>.Empty);

        public ConstructionPlan(
            ImmutableArray<ConstructorArgumentPlan> arguments,
            ImmutableArray<string> initializerFieldNames,
            ImmutableArray<string> uncoveredDefaultedParameters,
            ImmutableArray<string> errors,
            string sharedInstanceName = "")
        {
            Arguments = arguments;
            InitializerFieldNames = initializerFieldNames;
            UncoveredDefaultedParameters = uncoveredDefaultedParameters;
            Errors = errors;
            SharedInstanceName = sharedInstanceName;
        }

        /// <summary>
        /// Name of the static <c>Instance</c> field or property the read path returns instead of
        /// constructing the type; empty when the type has none. Only ever set for a message with no
        /// [AkkaField] fields, and only when the member is declared on the message type itself, is of
        /// exactly that type, and is accessible from the generated serializer. When set, no
        /// constructor is selected, so a private constructor raises no AKKASG026.
        /// </summary>
        public string SharedInstanceName { get; }

        public ImmutableArray<ConstructorArgumentPlan> Arguments { get; }
        public ImmutableArray<string> InitializerFieldNames { get; }
        public ImmutableArray<string> UncoveredDefaultedParameters { get; }

        /// <summary>The C# literal used when <paramref name="fieldName"/> is a constructor argument whose key is missing, or null when it has none.</summary>
        public string? GetConstructorDefault(string fieldName)
        {
            foreach (var argument in Arguments)
            {
                if (string.Equals(argument.FieldName, fieldName, StringComparison.Ordinal))
                    return argument.DefaultLiteral;
            }

            return null;
        }

        /// <summary>Human-readable reasons construction is impossible; empty when valid.</summary>
        public ImmutableArray<string> Errors { get; }

        public bool Equals(ConstructionPlan? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return ValueEquality.SequenceEquals(Arguments, other.Arguments)
                && ValueEquality.SequenceEquals(InitializerFieldNames, other.InitializerFieldNames)
                && ValueEquality.SequenceEquals(UncoveredDefaultedParameters, other.UncoveredDefaultedParameters)
                && ValueEquality.SequenceEquals(Errors, other.Errors)
                && string.Equals(SharedInstanceName, other.SharedInstanceName, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as ConstructionPlan);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Arguments);
            hash = ValueEquality.Combine(hash, InitializerFieldNames);
            hash = ValueEquality.Combine(hash, UncoveredDefaultedParameters);
            hash = ValueEquality.Combine(hash, Errors);
            hash = ValueEquality.Combine(hash, SharedInstanceName);
            return hash;
        }
    }

    /// <summary>A single NAMED constructor argument: <see cref="ParameterName"/> supplied from the field named <see cref="FieldName"/>.</summary>
    internal readonly struct ConstructorArgumentPlan : IEquatable<ConstructorArgumentPlan>
    {
        public ConstructorArgumentPlan(string parameterName, string fieldName, string? defaultLiteral = null)
        {
            ParameterName = parameterName;
            FieldName = fieldName;
            DefaultLiteral = defaultLiteral;
        }

        public string ParameterName { get; }
        public string FieldName { get; }

        /// <summary>The parameter's explicit default as a C# literal, passed when the key is missing; null when it has none (or none we can safely emit).</summary>
        public string? DefaultLiteral { get; }

        public bool Equals(ConstructorArgumentPlan other)
        {
            return string.Equals(ParameterName, other.ParameterName, StringComparison.Ordinal)
                && string.Equals(FieldName, other.FieldName, StringComparison.Ordinal)
                && string.Equals(DefaultLiteral, other.DefaultLiteral, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => obj is ConstructorArgumentPlan other && Equals(other);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, ParameterName);
            hash = ValueEquality.Combine(hash, FieldName);
            hash = ValueEquality.Combine(hash, DefaultLiteral);
            return hash;
        }
    }

    /// <summary>
    /// A single <c>[AkkaSerializerIncludes&lt;T&gt;]</c> registration, as a light spec: what to target, its
    /// manifest, and whether an empty schema is allowed -- nothing else. The full schema for a VALID
    /// target lives beside this registration, in <see cref="SerializerInfo.ClosedGenericSchemas"/>,
    /// keyed by <see cref="Target"/> the same way as every other message; a target with no matching
    /// entry there (not a type, non-generic, unbound, or its definition lacks <c>[AkkaSerializable]</c>)
    /// is invalid, so AKKASG020 fires instead of the registration silently vanishing.
    /// </summary>
    internal sealed class ClosedGenericRegistrationInfo : IEquatable<ClosedGenericRegistrationInfo>
    {
        public ClosedGenericRegistrationInfo(
            TypeKey target,
            string manifest,
            bool allowEmpty,
            string expansionGroup = "",
            string manifestPrefix = "",
            string expansionError = "",
            string misplacedManifest = "")
        {
            Target = target;
            Manifest = manifest;
            AllowEmpty = allowEmpty;
            ExpansionGroup = expansionGroup;
            ManifestPrefix = manifestPrefix;
            ExpansionError = expansionError;
            MisplacedManifest = misplacedManifest;
        }

        public TypeKey Target { get; }

        /// <summary>Display name of <see cref="Target"/>, derived -- read only for diagnostics.</summary>
        public string TargetDisplayName => Target.DisplayName ?? string.Empty;

        public string Manifest { get; }
        public bool AllowEmpty { get; }

        /// <summary>
        /// Empty for a directly-written <c>[AkkaSerializerIncludes&lt;T&gt;]</c> registration. For a
        /// construction synthesized by Decision 18's <c>ManifestPrefix</c> expansion, the display
        /// name of the base registration's own type argument (for example
        /// <c>"Envelope&lt;ICommsMessage&gt;"</c>) -- the group every construction expanded from the
        /// same attribute shares, used to attribute the AKKASG042 construction-count diagnostic and
        /// to resolve every expanded member's own location back to that one base attribute (see
        /// <see cref="AkkaSerializerGenerator.ClosedGenericLocationMember"/>).
        /// </summary>
        public string ExpansionGroup { get; }

        /// <summary>
        /// The <c>ManifestPrefix</c> named argument, empty when not set. Only ever non-empty on a
        /// BASE registration entry (<see cref="ExpansionGroup"/> empty); a synthesized expansion
        /// member never carries its own prefix.
        /// </summary>
        public string ManifestPrefix { get; }

        /// <summary>
        /// Non-empty on a BASE entry when <see cref="ManifestPrefix"/> was set but the registration
        /// cannot expand: the type argument is not generic, or one of its type arguments has no
        /// closed member set. Drives AKKASG040. Empty for a valid registration, expanding or not.
        /// </summary>
        public string ExpansionError { get; }

        /// <summary>
        /// The <c>Manifest</c> named argument when it was set on a registration of a NON-generic type,
        /// which takes its manifest from its own <c>[AkkaSerializable]</c> instead; empty otherwise.
        /// Drives AKKASG053.
        /// </summary>
        public string MisplacedManifest { get; }

        public bool Equals(ClosedGenericRegistrationInfo? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return Target.Equals(other.Target)
                && string.Equals(Manifest, other.Manifest, StringComparison.Ordinal)
                && AllowEmpty == other.AllowEmpty
                && string.Equals(ExpansionGroup, other.ExpansionGroup, StringComparison.Ordinal)
                && string.Equals(ManifestPrefix, other.ManifestPrefix, StringComparison.Ordinal)
                && string.Equals(ExpansionError, other.ExpansionError, StringComparison.Ordinal)
                && string.Equals(MisplacedManifest, other.MisplacedManifest, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as ClosedGenericRegistrationInfo);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Target.GetHashCode());
            hash = ValueEquality.Combine(hash, Manifest);
            hash = ValueEquality.Combine(hash, AllowEmpty);
            hash = ValueEquality.Combine(hash, ExpansionGroup);
            hash = ValueEquality.Combine(hash, ManifestPrefix);
            hash = ValueEquality.Combine(hash, ExpansionError);
            hash = ValueEquality.Combine(hash, MisplacedManifest);
            return hash;
        }
    }

    /// <summary>One <c>[AkkaSerializerIncludes&lt;T&gt;(Manifest = ...)]</c> registration's own target and manifest, read straight off its attribute regardless of validity. See <see cref="SerializerInfo.ExplicitManifestsByTarget"/>.</summary>
    internal readonly record struct ExplicitTargetManifest(TypeKey Target, string Manifest);

    /// <summary>
    /// What kind of candidate set a <c>ManifestPrefix</c> target's own type-argument position
    /// resolves to (Decision 18). See <see cref="PrefixArgumentPosition"/>.
    /// </summary>
    internal enum PrefixArgumentKind
    {
        /// <summary>A single, already-known candidate: an ordinary concrete type's own manifest, or a nested generic construction's sibling registration. See <c>TryResolveFixedArgumentManifest</c>.</summary>
        Fixed,

        /// <summary>The serializer's own protocol interface, or an interface, abstract class, or closed hierarchy (see <c>IsInferredUnionBase</c>): its member set must be discovered from <see cref="CompilationFacts"/>' own closed-set buckets at expansion time.</summary>
        DiscoveredClosedSet
    }

    /// <summary>
    /// One (symbol, manifest) candidate for a <c>ManifestPrefix</c> target's own type-argument
    /// position -- either resolved fully at extraction time (<see cref="PrefixArgumentKind.Fixed"/>),
    /// or one member of a
    /// <see cref="PrefixArgumentKind.DiscoveredClosedSet"/> position's own <see cref="CompilationFacts"/>
    /// closed set, resolved by <see cref="AkkaSerializerGenerator.ComputeClosedGenericExpansions"/> at
    /// expansion time. <see cref="Argument"/> is re-resolved to a symbol via
    /// <see cref="Microsoft.CodeAnalysis.Compilation.GetTypeByMetadataName"/> there -- the same
    /// technique <see cref="AkkaSerializerGenerator.ComputeMetadataSchemas"/> already uses for a
    /// referenced-assembly type key.
    /// </summary>
    internal readonly record struct PrefixArgumentCandidate(TypeKey Argument, string Manifest);

    /// <summary>
    /// One type-argument position of a <c>ManifestPrefix</c> target, classified entirely from data
    /// the target's own type argument carries -- no walk of the compilation's declared types. Built
    /// once, per position, by <c>AkkaSerializerGenerator.TryClassifyPrefixArgumentPosition</c>
    /// (AkkaSerializerGenerator.Extraction.cs) inside the per-node serializer extraction transform.
    /// </summary>
    internal sealed class PrefixArgumentPosition : IEquatable<PrefixArgumentPosition>
    {
        public PrefixArgumentPosition(PrefixArgumentKind kind, TypeKey discoveredKey, ImmutableArray<PrefixArgumentCandidate> candidates)
        {
            Kind = kind;
            DiscoveredKey = discoveredKey;
            Candidates = candidates.IsDefault ? ImmutableArray<PrefixArgumentCandidate>.Empty : candidates;
        }

        public PrefixArgumentKind Kind { get; }

        /// <summary>
        /// The closed-set key to look up in <see cref="CompilationFacts.LocalMarkedImplementorsByClosedSetKey"/>/
        /// <see cref="CompilationFacts.ReferencedAssemblyImplementorsByProtocol"/> at expansion time.
        /// Meaningful only when <see cref="Kind"/> is <see cref="PrefixArgumentKind.DiscoveredClosedSet"/>;
        /// default otherwise.
        /// </summary>
        public TypeKey DiscoveredKey { get; }

        /// <summary>
        /// This position's already-known candidates: the single candidate for
        /// <see cref="PrefixArgumentKind.Fixed"/>. Always empty for
        /// <see cref="PrefixArgumentKind.DiscoveredClosedSet"/> -- that position's own candidates come
        /// entirely from <see cref="CompilationFacts"/> at expansion time.
        /// </summary>
        public ImmutableArray<PrefixArgumentCandidate> Candidates { get; }

        public bool Equals(PrefixArgumentPosition? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return Kind == other.Kind
                && DiscoveredKey.Equals(other.DiscoveredKey)
                && ValueEquality.SequenceEquals(Candidates, other.Candidates);
        }

        public override bool Equals(object? obj) => Equals(obj as PrefixArgumentPosition);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, (int)Kind);
            hash = ValueEquality.Combine(hash, DiscoveredKey.GetHashCode());
            hash = ValueEquality.Combine(hash, Candidates);
            return hash;
        }
    }

    /// <summary>
    /// The light, symbol-free spec for one <c>ManifestPrefix</c> registration that DID classify
    /// (every type-argument position resolved to a <see cref="PrefixArgumentPosition"/>, and at least
    /// one is closed-set-flavored) -- recorded by the serializer extraction transform, consumed by
    /// <see cref="AkkaSerializerGenerator.ComputeClosedGenericExpansions"/>, the S7 per-compilation
    /// expansion stage (AkkaSerializerGenerator.Expansion.cs). A registration that could not classify
    /// at all (an invalid target, an argument with no closed set and no fixed manifest, or no
    /// closed-set-flavored position anywhere) never reaches here: its AKKASG040 error entry is added
    /// directly to <see cref="SerializerInfo.ClosedGenericRegistrations"/> by the transform, exactly as
    /// before this hoist -- see <c>BuildPrefixExpansionSpec</c>'s own doc comment.
    /// </summary>
    internal sealed class PrefixExpansionSpec : IEquatable<PrefixExpansionSpec>
    {
        public PrefixExpansionSpec(
            TypeKey targetDefinitionKey,
            string baseTargetDisplayName,
            string manifestPrefix,
            bool allowEmpty,
            ImmutableArray<PrefixArgumentPosition> positions,
            int registrationInsertionIndex,
            int schemaInsertionIndex)
        {
            TargetDefinitionKey = targetDefinitionKey;
            BaseTargetDisplayName = baseTargetDisplayName;
            ManifestPrefix = manifestPrefix;
            AllowEmpty = allowEmpty;
            Positions = positions.IsDefault ? ImmutableArray<PrefixArgumentPosition>.Empty : positions;
            RegistrationInsertionIndex = registrationInsertionIndex;
            SchemaInsertionIndex = schemaInsertionIndex;
        }

        /// <summary>The target's own OPEN GENERIC DEFINITION key (e.g. <c>Envelope\`1</c>) -- re-resolved via <see cref="Microsoft.CodeAnalysis.Compilation.GetTypeByMetadataName"/> at expansion time, then <c>Construct()</c>-ed per combination.</summary>
        public TypeKey TargetDefinitionKey { get; }

        /// <summary>Display name of the registration's own (unexpanded) target, e.g. <c>"Envelope&lt;ICommsMessage&gt;"</c> -- becomes every expanded member's <see cref="ClosedGenericRegistrationInfo.ExpansionGroup"/>.</summary>
        public string BaseTargetDisplayName { get; }

        public string ManifestPrefix { get; }
        public bool AllowEmpty { get; }

        /// <summary>This target's own type arguments, one position per argument, in declaration order.</summary>
        public ImmutableArray<PrefixArgumentPosition> Positions { get; }

        /// <summary>
        /// <see cref="SerializerInfo.ClosedGenericRegistrations"/>' own length at the moment this
        /// registration's attribute was processed by the extraction transform (see
        /// <c>BuildPrefixExpansionSpec</c>'s caller) -- where this spec's own expanded members must be
        /// SPLICED back in for the pre-S7 attribute-declaration interleaving (literal-then-expansion,
        /// per attribute, in class declaration order) to come out byte-identical. Pre-S7, F2/F3
        /// expanded a registration'S OWN members INLINE, in the SAME loop iteration that added its
        /// literal entry (if any); post-S7, the transform records only this INSERTION POINT, and
        /// <see cref="AkkaSerializerGenerator.SpliceExpansionGroups{T}"/> (called from
        /// <see cref="SerializerInfo.WithClosedGenericExpansion"/>) puts each spec's own expanded
        /// members back at it.
        /// </summary>
        public int RegistrationInsertionIndex { get; }

        /// <summary>
        /// <see cref="SerializerInfo.ClosedGenericSchemas"/>' own length at the same moment
        /// <see cref="RegistrationInsertionIndex"/> was captured -- kept SEPARATE from it because the
        /// two arrays are not index-aligned (a registration with an invalid target has an entry in
        /// <see cref="SerializerInfo.ClosedGenericRegistrations"/> but none in
        /// <see cref="SerializerInfo.ClosedGenericSchemas"/>).
        /// </summary>
        public int SchemaInsertionIndex { get; }

        public bool Equals(PrefixExpansionSpec? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return TargetDefinitionKey.Equals(other.TargetDefinitionKey)
                && string.Equals(BaseTargetDisplayName, other.BaseTargetDisplayName, StringComparison.Ordinal)
                && string.Equals(ManifestPrefix, other.ManifestPrefix, StringComparison.Ordinal)
                && AllowEmpty == other.AllowEmpty
                && RegistrationInsertionIndex == other.RegistrationInsertionIndex
                && SchemaInsertionIndex == other.SchemaInsertionIndex
                && ValueEquality.SequenceEquals(Positions, other.Positions);
        }

        public override bool Equals(object? obj) => Equals(obj as PrefixExpansionSpec);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, TargetDefinitionKey.GetHashCode());
            hash = ValueEquality.Combine(hash, BaseTargetDisplayName);
            hash = ValueEquality.Combine(hash, ManifestPrefix);
            hash = ValueEquality.Combine(hash, AllowEmpty);
            hash = ValueEquality.Combine(hash, RegistrationInsertionIndex);
            hash = ValueEquality.Combine(hash, SchemaInsertionIndex);
            hash = ValueEquality.Combine(hash, Positions);
            return hash;
        }
    }

    /// <summary>
    /// One <c>ManifestPrefix</c> registration's own expanded output: the constructions synthesized
    /// from ONE <see cref="PrefixExpansionSpec"/>, carried alongside the two insertion points that
    /// splice them back into <see cref="SerializerInfo.ClosedGenericRegistrations"/>/<see cref="SerializerInfo.ClosedGenericSchemas"/>
    /// at the exact position F2/F3's inline expansion used to leave them (see
    /// <see cref="PrefixExpansionSpec.RegistrationInsertionIndex"/>/<see cref="PrefixExpansionSpec.SchemaInsertionIndex"/>'s
    /// own doc comments). One group per <see cref="SerializerInfo.PrefixExpansions"/> entry that
    /// produced at least one construction; a spec whose every combination was skipped (an explicit
    /// override on this serializer already covers it, or its closed set resolved to zero members)
    /// contributes no group at all. See <see cref="PrefixExpansionEntry"/>.
    /// </summary>
    internal sealed class PrefixExpansionGroup : IEquatable<PrefixExpansionGroup>
    {
        public PrefixExpansionGroup(
            int registrationInsertionIndex,
            int schemaInsertionIndex,
            ImmutableArray<ClosedGenericRegistrationInfo> registrations,
            ImmutableArray<MessageInfo> schemas)
        {
            RegistrationInsertionIndex = registrationInsertionIndex;
            SchemaInsertionIndex = schemaInsertionIndex;
            Registrations = registrations.IsDefault ? ImmutableArray<ClosedGenericRegistrationInfo>.Empty : registrations;
            Schemas = schemas.IsDefault ? ImmutableArray<MessageInfo>.Empty : schemas;
        }

        public int RegistrationInsertionIndex { get; }
        public int SchemaInsertionIndex { get; }
        public ImmutableArray<ClosedGenericRegistrationInfo> Registrations { get; }
        public ImmutableArray<MessageInfo> Schemas { get; }

        public bool Equals(PrefixExpansionGroup? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return RegistrationInsertionIndex == other.RegistrationInsertionIndex
                && SchemaInsertionIndex == other.SchemaInsertionIndex
                && ValueEquality.SequenceEquals(Registrations, other.Registrations)
                && ValueEquality.SequenceEquals(Schemas, other.Schemas);
        }

        public override bool Equals(object? obj) => Equals(obj as PrefixExpansionGroup);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, RegistrationInsertionIndex);
            hash = ValueEquality.Combine(hash, SchemaInsertionIndex);
            hash = ValueEquality.Combine(hash, Registrations);
            hash = ValueEquality.Combine(hash, Schemas);
            return hash;
        }
    }

    /// <summary>
    /// One serializer's own expanded <c>ManifestPrefix</c> output: one <see cref="PrefixExpansionGroup"/>
    /// per registration that expanded to at least one construction, in
    /// <see cref="SerializerInfo.PrefixExpansions"/>' own (attribute declaration) order -- which is
    /// also, by construction, non-decreasing order of each group's own insertion indices. See
    /// <see cref="PrefixExpansionTable"/>.
    /// </summary>
    internal sealed class PrefixExpansionEntry : IEquatable<PrefixExpansionEntry>
    {
        public static readonly PrefixExpansionEntry Empty = new(ImmutableArray<PrefixExpansionGroup>.Empty);

        public PrefixExpansionEntry(ImmutableArray<PrefixExpansionGroup> groups)
        {
            Groups = groups.IsDefault ? ImmutableArray<PrefixExpansionGroup>.Empty : groups;
        }

        public ImmutableArray<PrefixExpansionGroup> Groups { get; }

        public bool Equals(PrefixExpansionEntry? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return ValueEquality.SequenceEquals(Groups, other.Groups);
        }

        public override bool Equals(object? obj) => Equals(obj as PrefixExpansionEntry);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Groups);
            return hash;
        }
    }

    /// <summary>
    /// The S7 expansion stage's cached output (see <see cref="AkkaSerializerGenerator.ComputeClosedGenericExpansions"/>):
    /// every serializer's own expanded <c>ManifestPrefix</c> registrations and schemas, keyed by the
    /// serializer's own <see cref="TypeKey"/>. <see cref="AkkaSerializerGenerator.MergeSerializerClosedGenericExpansions"/>
    /// merges this back into each <see cref="SerializerInfo"/> (via <see cref="SerializerInfo.WithClosedGenericExpansion"/>)
    /// immediately after this stage runs, so nothing downstream of that merge point needs to know this
    /// table exists at all. Symbol-free and value-equatable like every other cached pipeline model --
    /// omits a serializer's own entry entirely when it has nothing to expand, so a compilation with no
    /// <c>ManifestPrefix</c> registration anywhere produces a genuinely empty table.
    /// </summary>
    internal sealed class PrefixExpansionTable : IEquatable<PrefixExpansionTable>
    {
        public static readonly PrefixExpansionTable Empty = new(ImmutableDictionary<TypeKey, PrefixExpansionEntry>.Empty);

        public PrefixExpansionTable(ImmutableDictionary<TypeKey, PrefixExpansionEntry> entriesBySerializer)
        {
            EntriesBySerializer = entriesBySerializer;
        }

        public ImmutableDictionary<TypeKey, PrefixExpansionEntry> EntriesBySerializer { get; }

        /// <summary>This serializer's own expansion entry, or <see cref="PrefixExpansionEntry.Empty"/> when it registered nothing to expand.</summary>
        public PrefixExpansionEntry GetForSerializer(TypeKey serializerKey)
        {
            return EntriesBySerializer.TryGetValue(serializerKey, out var entry) ? entry : PrefixExpansionEntry.Empty;
        }

        public bool Equals(PrefixExpansionTable? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return ValueEquality.DictionaryEquals(EntriesBySerializer, other.EntriesBySerializer);
        }

        public override bool Equals(object? obj) => Equals(obj as PrefixExpansionTable);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.CombineDictionary(hash, EntriesBySerializer);
            return hash;
        }
    }

    /// <summary>
    /// One place a union appears in a field: the field's own type, or a collection element or
    /// dictionary value inside it. Validation, reachability, closed-set discovery, and helper planning
    /// treat the two positions identically, so they all walk <see cref="FieldInfo.EnumerateUnionSites"/>.
    /// Never cached by the pipeline (derived from <see cref="FieldInfo"/> on demand), but it still
    /// carries real value equality like every other model type.
    /// </summary>
    internal readonly struct UnionSite : IEquatable<UnionSite>
    {
        public UnionSite(TypeKey key, string typeFullName, ImmutableArray<UnionMemberInfo> members, bool isDiscovered, bool isCSharpUnion)
        {
            Key = key;
            TypeFullName = typeFullName;
            Members = members;
            IsDiscovered = isDiscovered;
            IsCSharpUnion = isCSharpUnion;
        }

        /// <summary>The union's own static-type key.</summary>
        public TypeKey Key { get; }

        /// <summary>The type name the union helper is declared over.</summary>
        public string TypeFullName { get; }

        public ImmutableArray<UnionMemberInfo> Members { get; }

        public bool IsDiscovered { get; }

        public bool IsCSharpUnion { get; }

        public bool Equals(UnionSite other)
        {
            return Key.Equals(other.Key)
                && string.Equals(TypeFullName, other.TypeFullName, StringComparison.Ordinal)
                && IsDiscovered == other.IsDiscovered
                && IsCSharpUnion == other.IsCSharpUnion
                && ValueEquality.SequenceEquals(Members, other.Members);
        }

        public override bool Equals(object? obj) => obj is UnionSite other && Equals(other);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Key.GetHashCode());
            hash = ValueEquality.Combine(hash, TypeFullName);
            hash = ValueEquality.Combine(hash, IsDiscovered);
            hash = ValueEquality.Combine(hash, IsCSharpUnion);
            hash = ValueEquality.Combine(hash, Members);
            return hash;
        }
    }

    internal sealed class FieldInfo : IEquatable<FieldInfo>
    {
        public FieldInfo(int index, string name, string typeFullName, TypeMapping mapping, bool isNullable, FormatterInfo? formatter = null, ImmutableArray<UnionMemberInfo> unionMembers = default, bool isDiscoveredUnion = false, string optionTypeFullName = "", bool rejectsNull = false, TypeKey optionFormatterTarget = default)
        {
            Index = index;
            Name = name;
            TypeFullName = typeFullName;
            Mapping = mapping;
            IsNullable = isNullable;
            Formatter = formatter;
            UnionMembers = unionMembers.IsDefault ? ImmutableArray<UnionMemberInfo>.Empty : unionMembers;
            IsDiscoveredUnion = isDiscoveredUnion;
            OptionTypeFullName = optionTypeFullName;
            RejectsNull = rejectsNull;
            OptionFormatterTarget = optionFormatterTarget;
        }

        /// <summary>
        /// Every union this field carries: the field itself when it is a <see cref="FieldKind.Union"/>,
        /// otherwise each <see cref="FieldKind.Union"/> collection element or dictionary value inside
        /// it, at any depth. Empty for a field with no union.
        /// </summary>
        public IEnumerable<UnionSite> EnumerateUnionSites()
        {
            if (Mapping.Kind == FieldKind.Union)
            {
                yield return new UnionSite(Mapping.Key, UnionTypeFullName, UnionMembers, IsDiscoveredUnion, IsCSharpUnion);
                yield break;
            }

            foreach (var site in EnumerateElementUnionSites(Mapping))
                yield return site;
        }

        /// <summary>The union collection elements and dictionary values inside a collection mapping, at any depth.</summary>
        public static IEnumerable<UnionSite> EnumerateElementUnionSites(TypeMapping mapping)
        {
            foreach (var argument in mapping.TypeArguments)
            {
                if (argument.Kind == FieldKind.Union)
                    yield return new UnionSite(argument.Key, argument.UnionTypeFullName, argument.UnionMembers, argument.IsDiscoveredUnion, argument.IsCSharpUnion);
                else
                {
                    foreach (var nested in EnumerateElementUnionSites(argument))
                        yield return nested;
                }
            }
        }

        public int Index { get; }
        public string Name { get; }
        public string TypeFullName { get; }
        public TypeMapping Mapping { get; }
        public bool IsNullable { get; }

        /// <summary>
        /// True when the member is a reference type declared non-nullable in an enabled nullable context
        /// (Roslyn <c>NotAnnotated</c>): a null value is rejected on write. Nullable-oblivious members,
        /// type parameters and everything whose nullability is unknown are false and write nil.
        /// </summary>
        public bool RejectsNull { get; }
        public FormatterInfo? Formatter { get; }

        /// <summary>
        /// The field's declared <c>Akka.Util.Option&lt;T&gt;</c> type (fully qualified) when it is an
        /// option field, empty otherwise. For an option field <see cref="TypeFullName"/> and
        /// <see cref="Mapping"/> describe the inner <c>T</c> -- written exactly as a non-nullable
        /// field of type <c>T</c> -- and <see cref="IsNullable"/> is true (None is the absent value).
        /// </summary>
        public string OptionTypeFullName { get; }

        /// <summary>
        /// Formatter target key for the <c>Option&lt;T&gt;</c> wrapper type itself when a formatter
        /// targets <c>Option&lt;T&gt;</c> directly rather than the unwrapped inner <c>T</c>.
        /// </summary>
        public TypeKey OptionFormatterTarget { get; }

        public bool IsOption => OptionTypeFullName.Length > 0;

        /// <summary>
        /// True when a formatter for <c>Option&lt;T&gt;</c> itself writes this field. The formatter owns the
        /// encoding of <c>None</c>, but the field is still optional: a missing one reads back as <c>None</c>.
        /// </summary>
        public bool IsFormattedOption => !IsOption && Formatter != null && OptionFormatterTarget.MetadataName != null;

        /// <summary>The type as written in source: the option type for an option field, else <see cref="TypeFullName"/>.</summary>
        public string DeclaredTypeFullName => IsOption ? OptionTypeFullName : TypeFullName;

        /// <summary>
        /// For an option field, the same field as a plain non-nullable field of the inner type, so
        /// the emitters can reuse the ordinary value paths for the <c>Some</c> case.
        /// </summary>
        public FieldInfo AsOptionInner()
        {
            return new FieldInfo(Index, Name, TypeFullName, Mapping, false, Formatter, UnionMembers, IsDiscoveredUnion, rejectsNull: true);
        }

        /// <summary>Declared members for a <see cref="FieldKind.Union"/> field; empty otherwise.</summary>
        public ImmutableArray<UnionMemberInfo> UnionMembers { get; }

        /// <summary>
        /// True when this <see cref="FieldKind.Union"/> field's member set was DISCOVERED from the
        /// [AkkaSerializable] types that derive from or implement its static type (an interface,
        /// abstract class, or closed hierarchy other than the serializer's own protocol), after
        /// <see cref="AkkaSerializerGenerator.ResolveMessages"/> has filled the set in. Validation needs
        /// the distinction: a discovered set silently drops any implementor that lacks
        /// <c>[AkkaSerializable]</c> (AKKASG048), which a C# union's cases or the protocol set (already
        /// covered by AKKASG029) never do.
        /// </summary>
        public bool IsDiscoveredUnion { get; }

        /// <summary>
        /// True for a field whose type is a C# 15 <c>union</c> (a struct implementing
        /// <c>System.Runtime.CompilerServices.IUnion</c>): its members are the union's cases, and
        /// generated code dispatches on the union's <c>Value</c> instead of on the field value itself.
        /// </summary>
        public bool IsCSharpUnion => Mapping.Kind == FieldKind.Union && Mapping.IsValueType;

        /// <summary>
        /// The union's own static type: for a C# union, the union struct even when the field is a
        /// <c>Nullable&lt;TUnion&gt;</c>; otherwise the field's declared type.
        /// </summary>
        public string UnionTypeFullName => IsCSharpUnion ? Mapping.TypeFullName : TypeFullName;

        /// <summary>
        /// Replaces this field's mapping, keeping everything else. Used by formatter resolution when a
        /// registered formatter swaps a collection's element, key, or value mapping for a
        /// <see cref="FieldKind.Formatted"/> one -- the field itself stays an ordinary collection field.
        /// </summary>
        public FieldInfo WithMapping(TypeMapping mapping)
        {
            return new FieldInfo(Index, Name, TypeFullName, mapping, IsNullable, Formatter, UnionMembers, IsDiscoveredUnion, OptionTypeFullName, RejectsNull, OptionFormatterTarget);
        }

        public FieldInfo WithFormatter(TypeMapping mapping, FormatterInfo formatter)
        {
            // A formatter owns the whole position: an extracted C# union case list no longer applies.
            return new FieldInfo(Index, Name, TypeFullName, mapping, IsNullable, formatter, optionTypeFullName: OptionTypeFullName, rejectsNull: RejectsNull, optionFormatterTarget: OptionFormatterTarget);
        }

        /// <summary>
        /// Replaces an unwrapped <c>Option&lt;T&gt;</c> field with a direct formatted <c>Option&lt;T&gt;</c>
        /// field when a formatter explicitly targets <c>Option&lt;T&gt;</c>.
        /// </summary>
        public FieldInfo WithOptionFormatter(TypeMapping mapping, FormatterInfo formatter)
        {
            return new FieldInfo(Index, Name, OptionTypeFullName, mapping, isNullable: false, formatter, optionTypeFullName: string.Empty, rejectsNull: false, optionFormatterTarget: OptionFormatterTarget);
        }

        /// <summary>
        /// Fills in this union field's member set. Used only by
        /// <see cref="AkkaSerializerGenerator.ResolveMessages"/>, once the closed set behind the field's
        /// static type (the serializer's own protocol, or any other union base) is known.
        /// </summary>
        /// <remarks>
        /// <paramref name="isDiscovered"/> marks a set discovered from a non-protocol union base.
        /// The static-type key (<see cref="TypeMapping.Key"/>) is kept so validation can look the
        /// closed-set key back up in <see cref="CompilationFacts"/>.
        /// </remarks>
        public FieldInfo WithUnion(ImmutableArray<UnionMemberInfo> unionMembers, bool isDiscovered = false)
        {
            return new FieldInfo(Index, Name, TypeFullName, new TypeMapping(FieldKind.Union, Mapping.Key, annotatedTypeName: Mapping.AnnotatedTypeName), IsNullable, Formatter, unionMembers, isDiscoveredUnion: isDiscovered, optionTypeFullName: OptionTypeFullName, rejectsNull: RejectsNull, optionFormatterTarget: OptionFormatterTarget);
        }

        public bool Equals(FieldInfo? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return Index == other.Index
                && string.Equals(Name, other.Name, StringComparison.Ordinal)
                && string.Equals(TypeFullName, other.TypeFullName, StringComparison.Ordinal)
                && Mapping.Equals(other.Mapping)
                && IsNullable == other.IsNullable
                && RejectsNull == other.RejectsNull
                && IsDiscoveredUnion == other.IsDiscoveredUnion
                && string.Equals(OptionTypeFullName, other.OptionTypeFullName, StringComparison.Ordinal)
                && OptionFormatterTarget.Equals(other.OptionFormatterTarget)
                && Equals(Formatter, other.Formatter)
                && ValueEquality.SequenceEquals(UnionMembers, other.UnionMembers);
        }

        public override bool Equals(object? obj) => Equals(obj as FieldInfo);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Index);
            hash = ValueEquality.Combine(hash, Name);
            hash = ValueEquality.Combine(hash, TypeFullName);
            hash = ValueEquality.Combine(hash, Mapping.GetHashCode());
            hash = ValueEquality.Combine(hash, IsNullable);
            hash = ValueEquality.Combine(hash, RejectsNull);
            hash = ValueEquality.Combine(hash, IsDiscoveredUnion);
            hash = ValueEquality.Combine(hash, OptionTypeFullName);
            hash = ValueEquality.Combine(hash, OptionFormatterTarget.GetHashCode());
            hash = ValueEquality.Combine(hash, Formatter?.GetHashCode() ?? 0);
            hash = ValueEquality.Combine(hash, UnionMembers);
            return hash;
        }
    }

    internal readonly struct TypeMapping : IEquatable<TypeMapping>
    {
        public TypeMapping(
            FieldKind kind,
            TypeKey key = default,
            bool isValueType = false,
            string declaredTypeName = "",
            bool isNullable = false,
            ImmutableArray<TypeMapping> typeArguments = default,
            string enumUnderlyingTypeName = "",
            string foreignAssemblyName = "",
            bool suggestsEnvelopeOrUnion = false,
            bool isGenericConstruction = false,
            FormatterInfo? formatter = null,
            ImmutableArray<UnionMemberInfo> unionMembers = default,
            bool isDiscoveredUnion = false,
            string annotatedTypeName = "",
            TypeKey formatterTarget = default,
            MessageInfo? embeddedSchema = null)
        {
            FormatterTarget = formatterTarget;
            EmbeddedSchema = embeddedSchema;
            Kind = kind;
            Key = key;
            IsValueType = isValueType;
            DeclaredTypeName = declaredTypeName;
            AnnotatedTypeName = annotatedTypeName;
            IsNullable = isNullable;
            TypeArguments = typeArguments.IsDefault ? ImmutableArray<TypeMapping>.Empty : typeArguments;
            EnumUnderlyingTypeName = enumUnderlyingTypeName;
            ForeignAssemblyName = foreignAssemblyName;
            SuggestsEnvelopeOrUnion = suggestsEnvelopeOrUnion;
            IsGenericConstruction = isGenericConstruction;
            Formatter = formatter;
            UnionMembers = unionMembers.IsDefault ? ImmutableArray<UnionMemberInfo>.Empty : unionMembers;
            IsDiscoveredUnion = isDiscoveredUnion;
        }

        public FieldKind Kind { get; }

        /// <summary>A built-in union schema extracted directly from the field's closed type.</summary>
        public MessageInfo? EmbeddedSchema { get; }

        /// <summary>
        /// This mapping's type key, for a kind that names a type (Object, Formatted, Enum,
        /// MissingSerializableDefinition, UnsupportedEnumUnderlyingType); default for every
        /// scalar/collection kind. For Union, carries the field's own static-type key (set at
        /// extraction time whether the member set comes from a C# union's cases or is discovered)
        /// -- consulted only when <see cref="FieldInfo.UnionMembers"/> is still empty
        /// after extraction, the discovered-mode signal <c>ResolveMessages</c> resolves against
        /// <see cref="CompilationFacts"/>' closed-set data.
        /// </summary>
        public TypeKey Key { get; }

        /// <summary>Fully-qualified display name derived from <see cref="Key"/> -- the single source of truth for display, emission, and dictionary-key matching by display text.</summary>
        public string TypeFullName => Key.DisplayName ?? string.Empty;

        /// <summary>
        /// For <see cref="FieldKind.Object"/>: whether the annotated <c>[AkkaSerializable]</c> nested
        /// type is a value type (for example, a <c>readonly record struct</c>). Mirrors
        /// <see cref="FormatterInfo.IsTargetValueType"/>, which threads the same distinction for
        /// <see cref="FieldKind.Formatted"/> foreign-type formatter targets. Unused for every other kind.
        /// </summary>
        public bool IsValueType { get; }

        /// <summary>
        /// The exact fully-qualified C# type name (from <see cref="SymbolDisplayFormat.FullyQualifiedFormat"/>)
        /// used to declare read temporaries and construct collection instances when this mapping is a
        /// collection element/key/value. Populated only for mappings produced by <c>MapCollectionElement</c>.
        /// For a <c>Nullable&lt;T&gt;</c> value element it includes the trailing <c>?</c> (for example
        /// <c>int?</c>); for a reference element it is the non-nullable form.
        /// </summary>
        public string DeclaredTypeName { get; }

        /// <summary>
        /// For a union or an included closed generic whose type arguments carry nullable annotations
        /// (<c>IEvt&lt;string?&gt;</c>): the type as written, with those annotations. Such a type is identified
        /// by, and shares its generated helper under, its unannotated name (<see cref="DeclaredTypeName"/>),
        /// so every place the annotated and unannotated forms meet bridges with a null-forgiving
        /// <c>!</c> instead of splitting the helper. Empty when the two forms are identical.
        /// </summary>
        public string AnnotatedTypeName { get; }

        /// <summary>Whether this mapping needs the nullable-annotation bridge described on <see cref="AnnotatedTypeName"/>.</summary>
        public bool NeedsNullabilityBridge => AnnotatedTypeName.Length > 0;

        /// <summary>
        /// For a collection element/key/value mapping: whether the element may be MessagePack <c>nil</c>.
        /// True for a <c>Nullable&lt;T&gt;</c> value element or a nullable-annotated reference element.
        /// Reference objects and nested collections are always nil-guarded regardless of this flag; it is
        /// only load-bearing for distinguishing <c>T?</c> from <c>T</c> among value-type elements.
        /// </summary>
        public bool IsNullable { get; }

        /// <summary>
        /// Child mappings for a collection kind: a single element mapping for every single-type-argument
        /// kind (<see cref="FieldKind.Array"/>, <see cref="FieldKind.List"/>, <see cref="FieldKind.ReadOnlyList"/>,
        /// <see cref="FieldKind.ReadOnlyCollection"/>, <see cref="FieldKind.ImmutableArray"/>,
        /// <see cref="FieldKind.ImmutableList"/>, <see cref="FieldKind.ImmutableHashSet"/>), and [key, value]
        /// for every key/value kind (<see cref="FieldKind.Dictionary"/>, <see cref="FieldKind.ReadOnlyDictionary"/>,
        /// <see cref="FieldKind.ImmutableDictionary"/>). Empty for every non-collection kind.
        /// </summary>
        public ImmutableArray<TypeMapping> TypeArguments { get; }

        /// <summary>
        /// For <see cref="FieldKind.UnsupportedEnumUnderlyingType"/>: the display name of the enum's
        /// underlying type (for example <c>long</c>), carried alongside <see cref="TypeFullName"/> (the
        /// enum itself) so AKKASG014 can name both. Empty for every other kind.
        /// </summary>
        public string EnumUnderlyingTypeName { get; }

        // For Object/MissingSerializableDefinition: the type's declaring assembly name, but only
        // when it is not the one this generator is producing output for. Empty otherwise. Drives
        // the AKKASG007 cross-assembly hint.
        public string ForeignAssemblyName { get; }

        // For Unsupported: whether the static type is an interface, abstract class, or type
        // parameter. Drives the AKKASG003 hint (a union cannot be a dictionary key or a framework type; type it object for an envelope payload).
        public bool SuggestsEnvelopeOrUnion { get; }

        /// <summary>
        /// For <see cref="FieldKind.Object"/>: whether the type is a closed construction of a generic
        /// <c>[AkkaSerializable]</c> definition (for example <c>Wrapper&lt;int&gt;</c>), from
        /// <c>INamedTypeSymbol.IsGenericType</c>. Picks AKKASG023 versus AKKASG007 when the type is
        /// missing from this compilation's message table. False for every other kind.
        /// </summary>
        public bool IsGenericConstruction { get; }

        /// <summary>
        /// For a <see cref="FieldKind.Formatted"/> collection element/key/value: the registered
        /// formatter that reads and writes it. Set only by formatter resolution (see
        /// <see cref="AkkaSerializerGenerator.ResolveMessages"/>) -- never at extraction time, because
        /// the final formatter depends on both the serializer and the declaring message. A <see cref="FieldKind.Formatted"/>
        /// FIELD keeps its formatter on <see cref="FieldInfo.Formatter"/> instead, so every field-position
        /// model stays exactly as it was; null for every other mapping.
        /// </summary>
        public FormatterInfo? Formatter { get; }

        /// <summary>
        /// For a <see cref="FieldKind.Union"/> collection element or dictionary value: the declared member
        /// set. A C# 15 union's cases are filled in at extraction time; an inferred union (interface,
        /// abstract class, or closed hierarchy) stays empty until <see cref="AkkaSerializerGenerator.ResolveMessages"/>
        /// resolves it against the compilation's closed-set data, exactly as an empty
        /// <see cref="FieldInfo.UnionMembers"/> does at field position. Empty for every other mapping.
        /// </summary>
        public ImmutableArray<UnionMemberInfo> UnionMembers { get; }

        /// <summary>For a <see cref="FieldKind.Union"/> element: whether the member set was discovered (mirrors <see cref="FieldInfo.IsDiscoveredUnion"/>).</summary>
        public bool IsDiscoveredUnion { get; }

        /// <summary>For a <see cref="FieldKind.Union"/> element: whether it is a C# 15 union struct (mirrors <see cref="FieldInfo.IsCSharpUnion"/>).</summary>
        public bool IsCSharpUnion => Kind == FieldKind.Union && IsValueType;

        /// <summary>
        /// For a <see cref="FieldKind.Union"/> element: the type name the union helper is declared over, so
        /// an element and a property of the same union share one helper (see <c>BuildUnionSignature</c>).
        /// A C# union is named by its key (an element declared <c>TUnion?</c> must not carry the
        /// <c>Nullable</c> wrapper); a hierarchy union by its declared type, the same text a property
        /// of that type uses.
        /// </summary>
        public string UnionTypeFullName => IsCSharpUnion ? TypeFullName : DeclaredTypeName;

        public TypeKey FormatterTarget { get; }

        public TypeMapping WithFormatterTarget(TypeKey key, TypeKey formatterTarget)
            => new(Kind, key, IsValueType, DeclaredTypeName, IsNullable, TypeArguments, EnumUnderlyingTypeName, ForeignAssemblyName, SuggestsEnvelopeOrUnion, IsGenericConstruction, Formatter, UnionMembers, IsDiscoveredUnion, AnnotatedTypeName, formatterTarget, EmbeddedSchema);

        public TypeMapping AsCollectionElement(string declaredTypeName, bool isNullable, string annotatedTypeName = "")
            => new(Kind, Key, IsValueType, declaredTypeName, isNullable, TypeArguments, EnumUnderlyingTypeName, ForeignAssemblyName, SuggestsEnvelopeOrUnion, IsGenericConstruction, Formatter, UnionMembers, IsDiscoveredUnion, annotatedTypeName, FormatterTarget, EmbeddedSchema);

        /// <summary>Sets <see cref="AnnotatedTypeName"/>, keeping everything else.</summary>
        public TypeMapping WithAnnotatedTypeName(string annotatedTypeName)
            => new(Kind, Key, IsValueType, DeclaredTypeName, IsNullable, TypeArguments, EnumUnderlyingTypeName, ForeignAssemblyName, SuggestsEnvelopeOrUnion, IsGenericConstruction, Formatter, UnionMembers, IsDiscoveredUnion, annotatedTypeName, FormatterTarget, EmbeddedSchema);

        /// <summary>Replaces the child mappings of a collection kind, keeping everything else.</summary>
        public TypeMapping WithTypeArguments(ImmutableArray<TypeMapping> typeArguments)
            => new(Kind, Key, IsValueType, DeclaredTypeName, IsNullable, typeArguments, EnumUnderlyingTypeName, ForeignAssemblyName, SuggestsEnvelopeOrUnion, IsGenericConstruction, Formatter, UnionMembers, IsDiscoveredUnion, AnnotatedTypeName, FormatterTarget);

        /// <summary>Attaches a resolved member set to a <see cref="FieldKind.Union"/> element mapping, keeping everything else.</summary>
        public TypeMapping WithUnion(ImmutableArray<UnionMemberInfo> unionMembers, bool isDiscovered)
            => new(Kind, Key, IsValueType, DeclaredTypeName, IsNullable, TypeArguments, EnumUnderlyingTypeName, ForeignAssemblyName, SuggestsEnvelopeOrUnion, IsGenericConstruction, Formatter, unionMembers, isDiscovered, AnnotatedTypeName, FormatterTarget);

        // Explicit IEquatable implementation: the compiler-provided struct equality would compare
        // the TypeArguments ImmutableArray by underlying-array REFERENCE, breaking value equality
        // for every collection mapping (and with it, incremental caching of any model carrying one).
        public bool Equals(TypeMapping other)
        {
            return Kind == other.Kind
                && Key.Equals(other.Key)
                && IsValueType == other.IsValueType
                && string.Equals(DeclaredTypeName, other.DeclaredTypeName, StringComparison.Ordinal)
                && IsNullable == other.IsNullable
                && string.Equals(AnnotatedTypeName, other.AnnotatedTypeName, StringComparison.Ordinal)
                && string.Equals(EnumUnderlyingTypeName, other.EnumUnderlyingTypeName, StringComparison.Ordinal)
                && string.Equals(ForeignAssemblyName, other.ForeignAssemblyName, StringComparison.Ordinal)
                && SuggestsEnvelopeOrUnion == other.SuggestsEnvelopeOrUnion
                && IsGenericConstruction == other.IsGenericConstruction
                && Equals(Formatter, other.Formatter)
                && IsDiscoveredUnion == other.IsDiscoveredUnion
                && ValueEquality.SequenceEquals(UnionMembers, other.UnionMembers)
                && FormatterTarget.Equals(other.FormatterTarget)
                && Equals(EmbeddedSchema, other.EmbeddedSchema)
                && ValueEquality.SequenceEquals(TypeArguments, other.TypeArguments);
        }

        public override bool Equals(object? obj) => obj is TypeMapping other && Equals(other);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, (int)Kind);
            hash = ValueEquality.Combine(hash, Key.GetHashCode());
            hash = ValueEquality.Combine(hash, IsValueType);
            hash = ValueEquality.Combine(hash, DeclaredTypeName);
            hash = ValueEquality.Combine(hash, IsNullable);
            hash = ValueEquality.Combine(hash, AnnotatedTypeName);
            hash = ValueEquality.Combine(hash, EnumUnderlyingTypeName);
            hash = ValueEquality.Combine(hash, ForeignAssemblyName);
            hash = ValueEquality.Combine(hash, SuggestsEnvelopeOrUnion);
            hash = ValueEquality.Combine(hash, IsGenericConstruction);
            hash = ValueEquality.Combine(hash, Formatter?.GetHashCode() ?? 0);
            hash = ValueEquality.Combine(hash, IsDiscoveredUnion);
            hash = ValueEquality.Combine(hash, UnionMembers);
            hash = ValueEquality.Combine(hash, FormatterTarget.GetHashCode());
            if (EmbeddedSchema != null)
                hash = ValueEquality.Combine(hash, EmbeddedSchema.GetHashCode());
            hash = ValueEquality.Combine(hash, TypeArguments);
            return hash;
        }
    }

    /// <summary>
    /// A formatter registration from a serializer or a message.
    /// </summary>
    internal sealed class FormatterInfo : IEquatable<FormatterInfo>
    {
        public FormatterInfo(TypeKey targetTypeKey, bool isTargetValueType, TypeKey formatterTypeKey, bool isAbstract, FormatterCtorKind ctorKind, bool isTargetSupported, bool isAccessible, bool isMessageDefault)
        {
            TargetTypeKey = targetTypeKey;
            IsTargetValueType = isTargetValueType;
            FormatterTypeKey = formatterTypeKey;
            IsAbstract = isAbstract;
            CtorKind = ctorKind;
            IsTargetSupported = isTargetSupported;
            IsAccessible = isAccessible;
            IsMessageDefault = isMessageDefault;
        }

        /// <summary>Key of the formatter's target type -- what the formatter dictionary in <c>ResolveMessages</c> is keyed by.</summary>
        public TypeKey TargetTypeKey { get; }

        /// <summary>Fully-qualified display name of the target type, derived from <see cref="TargetTypeKey"/> -- read only for diagnostics and the generated formatter field name.</summary>
        public string TargetTypeFullName => TargetTypeKey.DisplayName ?? string.Empty;

        public bool IsTargetValueType { get; }
        public TypeKey FormatterTypeKey { get; }
        public string FormatterTypeFullName => FormatterTypeKey.DisplayName ?? string.Empty;

        /// <summary>
        /// Whether TFormatter is an abstract type. The `where TFormatter :
        /// IAkkaMessagePackFormatter&lt;TTarget&gt;` constraint does not rule this out (there is no
        /// `new()` clause), so it is checked here instead (AKKASG008).
        /// </summary>
        public bool IsAbstract { get; }
        public FormatterCtorKind CtorKind { get; }
        public bool IsTargetSupported { get; }
        public bool IsAccessible { get; }
        public bool IsMessageDefault { get; }

        public bool Equals(FormatterInfo? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return TargetTypeKey.Equals(other.TargetTypeKey)
                && IsTargetValueType == other.IsTargetValueType
                && FormatterTypeKey.Equals(other.FormatterTypeKey)
                && IsAbstract == other.IsAbstract
                && CtorKind == other.CtorKind
                && IsTargetSupported == other.IsTargetSupported
                && IsAccessible == other.IsAccessible
                && IsMessageDefault == other.IsMessageDefault;
        }

        public override bool Equals(object? obj) => Equals(obj as FormatterInfo);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, TargetTypeKey.GetHashCode());
            hash = ValueEquality.Combine(hash, IsTargetValueType);
            hash = ValueEquality.Combine(hash, FormatterTypeKey.GetHashCode());
            hash = ValueEquality.Combine(hash, IsAbstract);
            hash = ValueEquality.Combine(hash, (int)CtorKind);
            hash = ValueEquality.Combine(hash, IsTargetSupported);
            hash = ValueEquality.Combine(hash, IsAccessible);
            hash = ValueEquality.Combine(hash, IsMessageDefault);
            return hash;
        }
    }

    internal enum FormatterCtorKind
    {
        None,
        Parameterless,
        System,
        Serializer
    }

    internal enum FieldKind
    {
        Unsupported,
        String,
        ByteArray,
        Int32,
        Int64,
        Boolean,
        Double,
        Decimal,
        Guid,
        DateTime,
        DateTimeOffset,
        ActorRef,
        EnvelopePayload,
        Enum,
        Object,
        MissingSerializableDefinition,
        Formatted,
        Array,
        List,
        ReadOnlyList,
        Dictionary,
        UnsupportedEnumUnderlyingType,
        Union,
        ReadOnlyCollection,
        ReadOnlyDictionary,
        ImmutableArray,
        ImmutableList,
        ImmutableHashSet,
        ImmutableDictionary,
        Int16,
        SByte,
        Byte,
        UInt16,
        UInt32,
        UInt64,
        Single,
        Char,
        TimeSpan,
        IImmutableList,
        IImmutableSet,
        IImmutableDictionary,
        FSharpList,
        FSharpSet,
        FSharpMap,
        FSharpOption,
        FSharpUnit,
        Tuple
    }

    /// <summary>
    /// A single member of a union field. Carries only strings/bools (no
    /// <see cref="ISymbol"/> references) so it stays cheap across incremental generator passes.
    /// Facts requiring symbol access (value type, sealed, abstract, home assembly) are captured at
    /// extraction time; facts requiring the whole-compilation message set (serializability,
    /// manifests) are resolved later against the serializer's message dictionary.
    /// </summary>
    internal sealed class UnionMemberInfo : IEquatable<UnionMemberInfo>
    {
        public UnionMemberInfo(TypeKey key, bool isValueType, bool isSupported, bool isSealed, bool isAbstract, string foreignAssemblyName = "")
        {
            Key = key;
            IsValueType = isValueType;
            IsSupported = isSupported;
            IsSealed = isSealed;
            IsAbstract = isAbstract;
            ForeignAssemblyName = foreignAssemblyName;
        }

        /// <summary>Message-dictionary key for the member type.</summary>
        public TypeKey Key { get; }

        /// <summary>Fully-qualified display name of the member type, derived from <see cref="Key"/>.</summary>
        public string TypeFullName => Key.DisplayName ?? string.Empty;

        public bool IsValueType { get; }

        /// <summary>False when a C# union case is not a named type (an array, a pointer, a type parameter).</summary>
        public bool IsSupported { get; }

        /// <summary>Whether undeclared subtypes are impossible (sealed class, struct). Advisory AKKASG025 fires otherwise -- unless the member is abstract, which escalates to AKKASG036.</summary>
        public bool IsSealed { get; }

        /// <summary>
        /// Whether the member type is abstract. Exact-runtime-type write dispatch can never select
        /// an abstract member (an abstract type is never a runtime type), so its dispatch branch is
        /// dead code. Advisory AKKASG036 (Warning) fires on it instead of AKKASG025.
        /// </summary>
        public bool IsAbstract { get; }

        // The member type's declaring assembly name, but only when it is not the compilation this
        // generator is producing output for. Empty otherwise. Drives the AKKASG015 cross-assembly hint.
        public string ForeignAssemblyName { get; }

        public bool Equals(UnionMemberInfo? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return Key.Equals(other.Key)
                && IsValueType == other.IsValueType
                && IsSupported == other.IsSupported
                && IsSealed == other.IsSealed
                && IsAbstract == other.IsAbstract
                && string.Equals(ForeignAssemblyName, other.ForeignAssemblyName, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as UnionMemberInfo);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Key.GetHashCode());
            hash = ValueEquality.Combine(hash, IsValueType);
            hash = ValueEquality.Combine(hash, IsSupported);
            hash = ValueEquality.Combine(hash, IsSealed);
            hash = ValueEquality.Combine(hash, IsAbstract);
            hash = ValueEquality.Combine(hash, ForeignAssemblyName);
            return hash;
        }
    }

    /// <summary>
    /// Identifies exactly one <see cref="DiagnosticDescriptor"/> field declared in
    /// AkkaSerializerGenerator.Diagnostics.cs -- by DESCRIPTOR FIELD, not by public diagnostic id.
    /// Key scheme: three ids are each backed by TWO distinct descriptor fields with the same
    /// id/title/severity but different message text (AKKASG003: plain vs. the polymorphic-hint
    /// variant for an interface/abstract/type-parameter field; AKKASG007 and AKKASG015: same-assembly
    /// vs. the cross-assembly-hint variant), so the public id alone cannot tell a
    /// <see cref="DiagnosticSpec"/> apart from its sibling variant. Every member below is named
    /// IDENTICALLY to the descriptor field it resolves to (see the private DiagnosticRegistry in
    /// AkkaSerializerGenerator.Diagnostics.cs), so the 1:1 mapping is obvious at both ends.
    /// </summary>
    internal enum DiagnosticKey
    {
        InvalidSerializerName,
        InvalidSerializerId,
        UnsupportedFieldType,
        UnsupportedFieldTypePolymorphic,
        MissingFields,
        DuplicateFieldIndex,
        MissingManifest,
        MissingNestedSerializableDefinition,
        MissingNestedSerializableDefinitionCrossAssembly,
        InvalidFormatterType,
        DuplicateFormatterRegistration,
        FormatterConstructorNotUsable,
        FormatterTargetNotSupported,
        DuplicateManifest,
        DuplicateSerializerId,
        UnsupportedEnumUnderlyingType,
        UnionMemberNotSerializable,
        UnionMemberNotSerializableCrossAssembly,
        UnionMemberMissingManifest,
        UnionMemberManifestCollision,
        InvalidUnionMemberSet,
        InvalidClosedGenericRegistration,
        DuplicateClosedGenericRegistration,
        GenericSerializableRequiresRegistration,
        UnregisteredClosedGenericField,
        DuplicateGeneratedName,
        UnionMemberNotSealed,
        NoMatchingConstructor,
        ConstructorParameterNotCovered,
        FieldPropertyNotAccessible,
        ProtocolMessageNotSerializable,
        DuplicateProtocolBinding,
        InvalidSerializerShape,
        ProtocolTypeMustBeInterface,
        UnionMemberAbstract,
        ManifestIgnoredOnGenericDefinition,
        NestedFieldNotAccessibleCrossAssembly,
        UnionMemberNotAccessibleCrossAssembly,
        ClosedSetExpansionRequiresClosedSet,
        AdoptedMessageOwnedByMultipleSerializers,
        ClosedSetExpansionCount,
        ProtocolOwnedUpstream,
        SerializerHasNoMessages,
        DuplicateProtocolBindingCrossAssembly,
        MessageTypeNotAccessible,
        PropertyNotSerialized,
        IgnoredFieldAnnotations,
        UnionImplementorNotSerializable,
        SerializableOnCSharpUnion,
        ManifestOnNonGenericInclude,
        NestedValueHasSubclasses,
        RedeclaredAnnotatedMember,
        InheritedFieldMembersSerialized,
        HidesAnnotatedMember,
        FieldNotPublic,
        NestedValueNotSealed,
        FormatterTypeNotAccessible
    }

    /// <summary>
    /// A diagnostic to report, with no live <see cref="Diagnostic"/>, <see cref="Location"/>, or
    /// symbol reference: <see cref="Key"/> (which <see cref="DiagnosticDescriptor"/> field -- see
    /// <see cref="DiagnosticKey"/>), the already display-formatted message arguments (a numeric
    /// argument, e.g. AKKASG002's serializer id or AKKASG005's field index, is converted to its
    /// decimal string ahead of time, since <see cref="MessageArgs"/> is homogeneous), and
    /// <see cref="At"/> -- WHICH declared site this diagnostic belongs to, never WHERE that site is
    /// (see <see cref="LocationKey"/>'s own doc comment for the rule each call site follows to choose
    /// one). Pure validation functions in AkkaSerializerGenerator.Validation.cs return these instead
    /// of calling <c>SourceProductionContext.ReportDiagnostic</c> directly, so validation runs -- and
    /// can be asserted against directly, by <see cref="Key"/>, <see cref="MessageArgs"/>, and
    /// <see cref="At"/> rather than by message substring or live <see cref="Diagnostic"/> -- with no
    /// driver, context, or <see cref="Compilation"/> at all. The private DiagnosticRegistry in
    /// AkkaSerializerGenerator.Diagnostics.cs is the one place a <see cref="DiagnosticSpec"/> is
    /// turned into a real <see cref="Diagnostic"/>: it resolves <see cref="At"/> against the merged
    /// <see cref="LocationBag"/> collected from every serializer/message declaration, falling back to
    /// <see cref="Location.None"/> only when <see cref="At"/> is null or the bag has no entry for it
    /// (a location this generator genuinely could not resolve).
    /// </summary>
    internal sealed class DiagnosticSpec : IEquatable<DiagnosticSpec>
    {
        public DiagnosticSpec(DiagnosticKey key, params string[] messageArgs)
            : this(key, at: null, messageArgs)
        {
        }

        public DiagnosticSpec(DiagnosticKey key, LocationKey? at, params string[] messageArgs)
        {
            Key = key;
            At = at;
            MessageArgs = messageArgs.Length == 0 ? ImmutableArray<string>.Empty : ImmutableArray.Create(messageArgs);
        }

        public DiagnosticKey Key { get; }

        /// <summary>Which declared site this diagnostic belongs to, or null when no site applies (falls back to <see cref="Location.None"/>).</summary>
        public LocationKey? At { get; }

        public ImmutableArray<string> MessageArgs { get; }

        public bool Equals(DiagnosticSpec? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return Key == other.Key && At.Equals(other.At) && ValueEquality.SequenceEquals(MessageArgs, other.MessageArgs);
        }

        public override bool Equals(object? obj) => Equals(obj as DiagnosticSpec);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, (int)Key);
            hash = ValueEquality.Combine(hash, At?.GetHashCode() ?? 0);
            hash = ValueEquality.Combine(hash, MessageArgs);
            return hash;
        }
    }

    /// <summary>
    /// One member of a <see cref="ClosedSet"/>: everything a top-level dispatch switch or a union
    /// write/read/size helper needs to name and call into ONE message's generated methods --
    /// nothing else. Reduced from a full <see cref="MessageInfo"/> (which also carries every field,
    /// irrelevant to dispatch) so a <see cref="ClosedSet"/> stays cheap to hold inside a cached
    /// <see cref="ResolvedSerializer"/>. <see cref="MethodName"/> is the same
    /// <see cref="GetMessageMethodName"/> result the corresponding <c>Write&lt;name&gt;</c>/
    /// <c>Read&lt;name&gt;</c>/<c>SizeOf&lt;name&gt;</c> methods use, computed once so every dispatch
    /// site (top-level or union) agrees on it without recomputing <see cref="FoldTypeName"/>.
    /// </summary>
    internal sealed class ClosedSetMember : IEquatable<ClosedSetMember>
    {
        public ClosedSetMember(TypeKey key, string manifest, string methodName, bool isFieldless = false, string sharedInstanceName = "", int? fSharpTag = null, bool isFSharpUnion = false)
        {
            Key = key;
            Manifest = manifest;
            MethodName = methodName;
            IsFieldless = isFieldless;
            SharedInstanceName = sharedInstanceName;
            FSharpTag = fSharpTag;
            IsFSharpUnion = isFSharpUnion;
        }

        /// <summary>
        /// True for a concrete message with no [AkkaField] fields whose read can be built without a
        /// reader: its whole payload is the single byte 0x80 (an empty map). Only set for top-level
        /// dispatch members; union members keep the default.
        /// </summary>
        public bool IsFieldless { get; }

        /// <summary>Static <c>Instance</c> member the read returns instead of constructing; empty when none. See <see cref="ConstructionPlan.SharedInstanceName"/>.</summary>
        public string SharedInstanceName { get; }

        public int? FSharpTag { get; }
        public bool IsFSharpUnion { get; }

        public TypeKey Key { get; }

        /// <summary>Fully-qualified display name of this member's type, derived from <see cref="Key"/> -- read only for emission.</summary>
        public string TypeFullName => Key.DisplayName ?? string.Empty;

        public string Manifest { get; }
        public string MethodName { get; }

        public bool Equals(ClosedSetMember? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return Key.Equals(other.Key)
                && string.Equals(Manifest, other.Manifest, StringComparison.Ordinal)
                && string.Equals(MethodName, other.MethodName, StringComparison.Ordinal)
                && IsFieldless == other.IsFieldless
                && FSharpTag == other.FSharpTag
                && IsFSharpUnion == other.IsFSharpUnion
                && string.Equals(SharedInstanceName, other.SharedInstanceName, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as ClosedSetMember);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Key.GetHashCode());
            hash = ValueEquality.Combine(hash, Manifest);
            hash = ValueEquality.Combine(hash, MethodName);
            hash = ValueEquality.Combine(hash, IsFieldless);
            hash = ValueEquality.Combine(hash, FSharpTag.GetHashCode());
            hash = ValueEquality.Combine(hash, IsFSharpUnion);
            hash = ValueEquality.Combine(hash, SharedInstanceName);
            return hash;
        }
    }

    /// <summary>
    /// An ORDERED, closed set of <see cref="ClosedSetMember"/>s -- today, a serializer's top-level
    /// dispatch set (<see cref="ResolvedSerializer.TopLevelMessages"/>) and one union field's
    /// declared member set (<see cref="UnionHelperPlan.Members"/>). Order is significant and
    /// preserved exactly as the pipeline has always produced it (declaration order for top-level
    /// messages, discovery or case order for union members) -- emitted switch/dispatch text is
    /// ordered the same way, so re-ordering here would change emitted output. This is Decision 18's
    /// single representation for "a closed, explicitly-enumerated set of message types": later work
    /// on registration expansion is expected to build its own <see cref="ClosedSet"/>s the same way.
    /// </summary>
    internal sealed class ClosedSet : IEquatable<ClosedSet>
    {
        public static readonly ClosedSet Empty = new(ImmutableArray<ClosedSetMember>.Empty);

        public ClosedSet(ImmutableArray<ClosedSetMember> members)
        {
            Members = members;
        }

        public ImmutableArray<ClosedSetMember> Members { get; }

        public bool Equals(ClosedSet? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return ValueEquality.SequenceEquals(Members, other.Members);
        }

        public override bool Equals(object? obj) => Equals(obj as ClosedSet);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Members);
            return hash;
        }
    }

    /// <summary>
    /// One planned union dispatch helper (a Write/Read/SizeOf trio): its dedup identity
    /// (<see cref="Signature"/>, from <see cref="BuildUnionSignature"/>), its generated method-name
    /// suffix (<see cref="HelperName"/>), the union field's static type
    /// (<see cref="FieldTypeFullName"/> -- the helper trio's shared parameter/return type), and its
    /// declared member set already resolved to a <see cref="ClosedSet"/> (see
    /// <see cref="PlanUnionHelpers"/>) so generation never needs to re-consult the message dictionary.
    /// </summary>
    internal sealed class UnionHelperPlan : IEquatable<UnionHelperPlan>
    {
        public UnionHelperPlan(string signature, string helperName, string fieldTypeFullName, ClosedSet members, bool isValueType = false)
        {
            Signature = signature;
            HelperName = helperName;
            FieldTypeFullName = fieldTypeFullName;
            Members = members;
            IsValueType = isValueType;
            UsesFSharpTags = members.Members.Any(member => member.FSharpTag.HasValue);
        }

        /// <summary>
        /// True when <see cref="FieldTypeFullName"/> is a C# 15 union struct: the helpers dispatch on
        /// its <c>Value</c>, construct it from the case on read, and map <c>default</c> to nil.
        /// </summary>
        public bool IsCSharpUnion => IsValueType && !UsesFSharpTags;
        public bool IsValueType { get; }
        public bool UsesFSharpTags { get; }

        /// <summary>The union's dedup identity: static type plus ordered member set. See <see cref="BuildUnionSignature"/>.</summary>
        public string Signature { get; }

        public string HelperName { get; }
        public string FieldTypeFullName { get; }
        public ClosedSet Members { get; }

        public bool Equals(UnionHelperPlan? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return string.Equals(Signature, other.Signature, StringComparison.Ordinal)
                && string.Equals(HelperName, other.HelperName, StringComparison.Ordinal)
                && string.Equals(FieldTypeFullName, other.FieldTypeFullName, StringComparison.Ordinal)
                && IsValueType == other.IsValueType
                && Members.Equals(other.Members);
        }

        public override bool Equals(object? obj) => Equals(obj as UnionHelperPlan);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Signature);
            hash = ValueEquality.Combine(hash, HelperName);
            hash = ValueEquality.Combine(hash, FieldTypeFullName);
            hash = ValueEquality.Combine(hash, IsValueType);
            hash = ValueEquality.Combine(hash, Members.GetHashCode());
            return hash;
        }
    }

    /// <summary>
    /// One serializer's full union dispatch plan: every distinct union helper it needs to generate,
    /// ALREADY ordered by <see cref="UnionHelperPlan.HelperName"/> (the order
    /// <see cref="GenerateUnionHelpers"/> emits them in) -- replaces the pipeline's former
    /// string-keyed <c>ImmutableDictionary&lt;string, (string HelperName, FieldInfo Field)&gt;</c>,
    /// which was neither a named model nor cheaply value-equatable (a <see cref="FieldInfo"/> per
    /// entry pulled in every field of some arbitrary representative message).
    /// </summary>
    internal sealed class UnionPlan : IEquatable<UnionPlan>
    {
        public static readonly UnionPlan Empty = new(ImmutableArray<UnionHelperPlan>.Empty);

        public UnionPlan(ImmutableArray<UnionHelperPlan> helpers)
        {
            Helpers = helpers;
        }

        /// <summary>Ordered by <see cref="UnionHelperPlan.HelperName"/>. See <see cref="PlanUnionHelpers"/>.</summary>
        public ImmutableArray<UnionHelperPlan> Helpers { get; }

        public bool Equals(UnionPlan? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return ValueEquality.SequenceEquals(Helpers, other.Helpers);
        }

        public override bool Equals(object? obj) => Equals(obj as UnionPlan);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Helpers);
            return hash;
        }
    }

    /// <summary>
    /// One serializer, fully resolved: the cached, value-equatable output of
    /// <see cref="ResolveSerializer"/>, and the pipeline's terminal per-serializer model --
    /// <see cref="EmitResolvedSerializer"/> reports its diagnostics and emits its source, PURELY from
    /// this type, with no further symbol/<see cref="Compilation"/> access. Two resolves over equal
    /// inputs produce an EQUAL <see cref="ResolvedSerializer"/> (see <see cref="GeneratorResolveSpec"/>),
    /// which is exactly what lets an unrelated serializer's <c>RegisterSourceOutput</c> report
    /// <see cref="Microsoft.CodeAnalysis.IncrementalStepRunReason.Cached"/> instead of re-emitting
    /// when only ANOTHER serializer's message changed.
    /// </summary>
    /// <remarks>
    /// When <see cref="IsEmittable"/> is false (the serializer's own declaration failed
    /// <see cref="EvaluateGate"/>), every field below <see cref="GateDiagnostics"/> is empty/default:
    /// a serializer that never clears the gate has no message table to resolve in the first place --
    /// see <see cref="NotEmittable"/>.
    /// </remarks>
    internal sealed class ResolvedSerializer : IEquatable<ResolvedSerializer>
    {
        public ResolvedSerializer(
            SerializerInfo serializer,
            bool isEmittable,
            ImmutableArray<DiagnosticSpec> gateDiagnostics,
            ImmutableDictionary<TypeKey, MessageInfo> resolvedMessagesByType,
            ClosedSet topLevelMessages,
            ImmutableArray<MessageInfo> reachableMessages,
            ImmutableDictionary<TypeKey, MessageInfo> closedGenericSchemas,
            ImmutableArray<FormatterInfo> usedFormatters,
            UnionPlan unionPlan,
            ImmutableArray<DiagnosticSpec> validationDiagnostics)
        {
            Serializer = serializer;
            IsEmittable = isEmittable;
            GateDiagnostics = gateDiagnostics;
            ResolvedMessagesByType = resolvedMessagesByType;
            TopLevelMessages = topLevelMessages;
            ReachableMessages = reachableMessages;
            ClosedGenericSchemas = closedGenericSchemas;
            UsedFormatters = usedFormatters;
            UnionPlan = unionPlan;
            ValidationDiagnostics = validationDiagnostics;
        }

        /// <summary>The serializer declaration this model resolves. Never null, even when <see cref="IsEmittable"/> is false.</summary>
        public SerializerInfo Serializer { get; }

        /// <summary>The result of <see cref="EvaluateGate"/>: whether this serializer's own declaration is usable as a codegen target at all.</summary>
        public bool IsEmittable { get; }

        /// <summary>Diagnostics from <see cref="EvaluateGate"/>. Reported unconditionally (gate diagnostics fire whether or not the gate itself passes).</summary>
        public ImmutableArray<DiagnosticSpec> GateDiagnostics { get; }

        /// <summary>Every message this serializer knows about, with formatters resolved. Empty when <see cref="IsEmittable"/> is false.</summary>
        public ImmutableDictionary<TypeKey, MessageInfo> ResolvedMessagesByType { get; }

        /// <summary>This serializer's top-level dispatch set (Manifest/Serialize/Deserialize/SizeHint switches), in declaration order.</summary>
        public ClosedSet TopLevelMessages { get; }

        /// <summary>Every message reachable from a top-level message -- the ones that need generated Write/Read/SizeOf methods.</summary>
        public ImmutableArray<MessageInfo> ReachableMessages { get; }

        /// <summary>
        /// This serializer's own closed-generic registrations, resolved: <see cref="SerializerInfo.ClosedGenericSchemas"/>
        /// with formatters substituted, keyed by <see cref="TypeKey"/> -- the one schema table for this
        /// serializer's own registrations (see <see cref="ResolveClosedGenericSchemas"/>). Built the
        /// same SELF-SCOPED way as <see cref="UsedFormatters"/>: it depends only on this serializer's
        /// own <see cref="SerializerInfo.ClosedGenericSchemas"/> and <see cref="SerializerInfo.Formatters"/>,
        /// never on any other declared message, so an edit to an unrelated message can never change it
        /// (unlike <see cref="ResolvedMessagesByType"/>'s WHOLE-compilation source table, this one never
        /// needs narrowing to stay poison-free).
        /// </summary>
        public ImmutableDictionary<TypeKey, MessageInfo> ClosedGenericSchemas { get; }

        /// <summary>The distinct hand-written formatters actually used by <see cref="ReachableMessages"/>, sorted for deterministic field/constructor emission. See <see cref="CollectUsedFormatters"/>.</summary>
        public ImmutableArray<FormatterInfo> UsedFormatters { get; }

        /// <summary>This serializer's union dispatch helpers. See <see cref="PlanUnionHelpers"/>.</summary>
        public UnionPlan UnionPlan { get; }

        /// <summary>Diagnostics from validating <see cref="ReachableMessages"/>/<see cref="TopLevelMessages"/>. Empty when <see cref="IsEmittable"/> is false (there is nothing to validate).</summary>
        public ImmutableArray<DiagnosticSpec> ValidationDiagnostics { get; }

        /// <summary>A serializer whose own declaration failed <see cref="EvaluateGate"/>: nothing past the gate was ever computed.</summary>
        public static ResolvedSerializer NotEmittable(SerializerInfo serializer, ImmutableArray<DiagnosticSpec> gateDiagnostics)
        {
            return new ResolvedSerializer(
                serializer,
                isEmittable: false,
                gateDiagnostics: gateDiagnostics,
                resolvedMessagesByType: ImmutableDictionary<TypeKey, MessageInfo>.Empty,
                topLevelMessages: ClosedSet.Empty,
                reachableMessages: ImmutableArray<MessageInfo>.Empty,
                closedGenericSchemas: ImmutableDictionary<TypeKey, MessageInfo>.Empty,
                usedFormatters: ImmutableArray<FormatterInfo>.Empty,
                unionPlan: UnionPlan.Empty,
                validationDiagnostics: ImmutableArray<DiagnosticSpec>.Empty);
        }

        /// <summary>A serializer that cleared <see cref="EvaluateGate"/>, with its fully resolved message table and dispatch plans.</summary>
        public static ResolvedSerializer Emittable(
            SerializerInfo serializer,
            ImmutableArray<DiagnosticSpec> gateDiagnostics,
            ImmutableDictionary<TypeKey, MessageInfo> resolvedMessagesByType,
            ClosedSet topLevelMessages,
            ImmutableArray<MessageInfo> reachableMessages,
            ImmutableDictionary<TypeKey, MessageInfo> closedGenericSchemas,
            ImmutableArray<FormatterInfo> usedFormatters,
            UnionPlan unionPlan,
            ImmutableArray<DiagnosticSpec> validationDiagnostics)
        {
            return new ResolvedSerializer(
                serializer,
                isEmittable: true,
                gateDiagnostics,
                resolvedMessagesByType,
                topLevelMessages,
                reachableMessages,
                closedGenericSchemas,
                usedFormatters,
                unionPlan,
                validationDiagnostics);
        }

        public bool Equals(ResolvedSerializer? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return IsEmittable == other.IsEmittable
                && Serializer.Equals(other.Serializer)
                && TopLevelMessages.Equals(other.TopLevelMessages)
                && UnionPlan.Equals(other.UnionPlan)
                && ValueEquality.SequenceEquals(GateDiagnostics, other.GateDiagnostics)
                && ValueEquality.SequenceEquals(ReachableMessages, other.ReachableMessages)
                && ValueEquality.SequenceEquals(UsedFormatters, other.UsedFormatters)
                && ValueEquality.SequenceEquals(ValidationDiagnostics, other.ValidationDiagnostics)
                && ValueEquality.DictionaryEquals(ResolvedMessagesByType, other.ResolvedMessagesByType)
                && ValueEquality.DictionaryEquals(ClosedGenericSchemas, other.ClosedGenericSchemas);
        }

        public override bool Equals(object? obj) => Equals(obj as ResolvedSerializer);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, IsEmittable);
            hash = ValueEquality.Combine(hash, Serializer.GetHashCode());
            hash = ValueEquality.Combine(hash, TopLevelMessages.GetHashCode());
            hash = ValueEquality.Combine(hash, UnionPlan.GetHashCode());
            hash = ValueEquality.Combine(hash, GateDiagnostics);
            hash = ValueEquality.Combine(hash, ReachableMessages);
            hash = ValueEquality.Combine(hash, UsedFormatters);
            hash = ValueEquality.Combine(hash, ValidationDiagnostics);
            hash = ValueEquality.CombineDictionary(hash, ResolvedMessagesByType);
            hash = ValueEquality.CombineDictionary(hash, ClosedGenericSchemas);
            return hash;
        }
    }

    /// <summary>
    /// The S5 compilation-facts stage's cached output (see <see cref="ComputeCompilationFacts"/>):
    /// everything the pipeline needs to know about the WHOLE compilation, computed once per
    /// compilation change and shared by every serializer, rather than recomputed per serializer
    /// inside a diagnostics-only output that also consumed the live <see cref="Compilation"/>
    /// directly (the pre-S5 shape of <c>ValidateProtocolCoverage</c>). Symbol-free and
    /// value-equatable like every other cached pipeline model, so this stage's OUTPUT compares equal
    /// across two compilations that differ only by something none of these facts cares about (an
    /// edit to an unrelated file, a metadata reference that does not touch Akka.Serialization.V2),
    /// keeping the AKKASG029 coverage output -- and, per Decision 19 in
    /// openspec/changes/messagepack-sourcegen-validation/design.md, eventually the resolve stage too
    /// -- cached instead of re-diagnosing on every keystroke. See
    /// <see cref="AkkaSerializerGenerator.TrackingNames.CompilationFacts"/> for why this is NOT yet
    /// combined into <see cref="ResolvedSerializer"/>'s own inputs.
    /// </summary>
    /// <summary>
    /// One <c>[AkkaSerializer&lt;TProtocol&gt;]</c> declaration found while walking a referenced
    /// assembly, for the Decision 19 placement diagnostics: which upstream assembly binds a given
    /// protocol, and under what serializer class name. Symbol-free -- carries only display strings.
    /// </summary>
    internal sealed class UpstreamSerializerBinding : IEquatable<UpstreamSerializerBinding>
    {
        public UpstreamSerializerBinding(string assemblyName, string serializerFullName)
        {
            AssemblyName = assemblyName;
            SerializerFullName = serializerFullName;
        }

        /// <summary>The referenced assembly's own simple name (e.g. "Core").</summary>
        public string AssemblyName { get; }

        /// <summary>Fully-qualified display name of the <c>[AkkaSerializer&lt;TProtocol&gt;]</c> class found there.</summary>
        public string SerializerFullName { get; }

        public bool Equals(UpstreamSerializerBinding? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return string.Equals(AssemblyName, other.AssemblyName, StringComparison.Ordinal)
                && string.Equals(SerializerFullName, other.SerializerFullName, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as UpstreamSerializerBinding);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, AssemblyName);
            hash = ValueEquality.Combine(hash, SerializerFullName);
            return hash;
        }
    }

    internal sealed class CompilationFacts : IEquatable<CompilationFacts>
    {
        public static readonly CompilationFacts Empty = new(
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>>.Empty,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>>.Empty,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>>.Empty,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>>.Empty,
            ImmutableDictionary<TypeKey, ImmutableArray<UpstreamSerializerBinding>>.Empty,
            ImmutableArray<string>.Empty);

        public CompilationFacts(
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> localUnmarkedImplementorsByProtocol,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> localMarkedImplementorsByClosedSetKey,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> referencedAssemblyImplementorsByClosedSetKey,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> referencedAssemblyUnmarkedImplementorsByProtocol,
            ImmutableDictionary<TypeKey, ImmutableArray<UpstreamSerializerBinding>> upstreamSerializerBindingsByProtocol,
            ImmutableArray<string> referencedAssembliesUsingV2,
            UnionHierarchyFacts? unionHierarchies = null)
        {
            UnionHierarchies = unionHierarchies ?? UnionHierarchyFacts.Empty;
            LocalUnmarkedImplementorsByProtocol = localUnmarkedImplementorsByProtocol;
            LocalMarkedImplementorsByClosedSetKey = localMarkedImplementorsByClosedSetKey;
            ReferencedAssemblyImplementorsByProtocol = referencedAssemblyImplementorsByClosedSetKey;
            ReferencedAssemblyUnmarkedImplementorsByProtocol = referencedAssemblyUnmarkedImplementorsByProtocol;
            UpstreamSerializerBindingsByProtocol = upstreamSerializerBindingsByProtocol;
            ReferencedAssembliesUsingV2 = referencedAssembliesUsingV2.IsDefault ? ImmutableArray<string>.Empty : referencedAssembliesUsingV2;
        }

        /// <summary>
        /// Per protocol key, the type keys of every non-abstract class/struct DECLARED IN THIS
        /// COMPILATION that implements the protocol interface without an <c>[AkkaSerializable]</c>
        /// attribute -- the AKKASG029 input (see <see cref="AkkaSerializerGenerator.ValidateProtocolCoverage"/>).
        /// Sorted by <see cref="TypeKey.MetadataName"/> (ordinal) for a deterministic diagnostic
        /// order. One entry per protocol key that at least one collected
        /// <c>[AkkaSerializer&lt;TProtocol&gt;]</c> declares, even when that entry's array is empty
        /// (a protocol with clean coverage) -- see <see cref="AkkaSerializerGenerator.ComputeLocalImplementorFacts"/>.
        /// </summary>
        public ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> LocalUnmarkedImplementorsByProtocol { get; }

        /// <summary>
        /// Per closed-set key (a serializer's own protocol interface, Decision 19, OR any other
        /// interface, abstract class, or closed hierarchy a union field is typed as, Decision 21), the type
        /// keys of every non-generic, non-abstract <c>[AkkaSerializable]</c> implementor DECLARED IN
        /// THIS COMPILATION. Replaces the former per-serializer-node, whole-compilation walk
        /// (<c>ComputeLocalMarkedProtocolImplementors</c>, called once per <c>ManifestPrefix</c>
        /// registration): this dictionary is computed exactly once per compilation change, for
        /// every closed-set key any collected serializer or message actually asks about, and shared
        /// by every consumer (top-level dispatch widening, the implicit protocol/union-base field
        /// rule, and <c>ManifestPrefix</c> expansion). Sorted by <see cref="TypeKey.MetadataName"/>
        /// (ordinal).
        /// </summary>
        public ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> LocalMarkedImplementorsByClosedSetKey { get; }

        /// <summary>
        /// Per closed-set key (see <see cref="LocalMarkedImplementorsByClosedSetKey"/>), the type
        /// keys of every <c>[AkkaSerializable]</c>-marked implementor of that key DECLARED IN A
        /// REFERENCED ASSEMBLY that itself references <c>Akka.Serialization.V2</c> -- Decision 19's
        /// (and, for any other union base, Decision 21's) walk. Real: walks each qualifying
        /// referenced assembly's public type table from metadata exactly once per compilation
        /// change, testing each candidate against every requested key. Sorted by
        /// <see cref="TypeKey.MetadataName"/> (ordinal).
        /// </summary>
        public ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> ReferencedAssemblyImplementorsByProtocol { get; }

        /// <summary>
        /// Per protocol key, the type keys of every non-abstract class/struct DECLARED IN A
        /// REFERENCED ASSEMBLY that implements the protocol interface without an
        /// <c>[AkkaSerializable]</c> attribute -- AKKASG029's Decision 19 widening. Unlike
        /// <see cref="LocalMarkedImplementorsByClosedSetKey"/>, this is scoped to protocol keys
        /// only: a union-base implementor missing the attribute is simply invisible to the
        /// walk (see design.md's Decision 19/21 addenda for why AKKASG029 is not widened for the
        /// union case in this change).
        /// </summary>
        public ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> ReferencedAssemblyUnmarkedImplementorsByProtocol { get; }

        /// <summary>
        /// Per protocol key, every <c>[AkkaSerializer&lt;TProtocol&gt;]</c> declaration found while
        /// walking a referenced assembly that itself references <c>Akka.Serialization.V2</c> -- the
        /// input to the four placement diagnostics (design.md Decision 19's "making the compiler
        /// complain" rules; AKKASG043-AKKASG046).
        /// </summary>
        public ImmutableDictionary<TypeKey, ImmutableArray<UpstreamSerializerBinding>> UpstreamSerializerBindingsByProtocol { get; }

        /// <summary>
        /// The sorted (ordinal) names of every referenced assembly that itself references
        /// Akka.Serialization.V2 -- the set the Decision 19 implementor walk needs to visit. An
        /// assembly that does not reference V2 cannot declare an <c>[AkkaSerializable]</c> type
        /// (the attribute lives in V2), so narrowing to this set first is what keeps that walk cheap.
        /// </summary>
        public ImmutableArray<string> ReferencedAssembliesUsingV2 { get; }

        /// <summary>
        /// What this compilation's own source says about every union field's static type: the
        /// input to AKKASG048 (see <see cref="UnionHierarchyFacts"/>).
        /// </summary>
        public UnionHierarchyFacts UnionHierarchies { get; }

        public bool Equals(CompilationFacts? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return ValueEquality.SequenceEquals(ReferencedAssembliesUsingV2, other.ReferencedAssembliesUsingV2)
                && ValueEquality.ArrayDictionaryEquals(LocalUnmarkedImplementorsByProtocol, other.LocalUnmarkedImplementorsByProtocol)
                && ValueEquality.ArrayDictionaryEquals(LocalMarkedImplementorsByClosedSetKey, other.LocalMarkedImplementorsByClosedSetKey)
                && ValueEquality.ArrayDictionaryEquals(ReferencedAssemblyImplementorsByProtocol, other.ReferencedAssemblyImplementorsByProtocol)
                && ValueEquality.ArrayDictionaryEquals(ReferencedAssemblyUnmarkedImplementorsByProtocol, other.ReferencedAssemblyUnmarkedImplementorsByProtocol)
                && ValueEquality.ArrayDictionaryEquals(UpstreamSerializerBindingsByProtocol, other.UpstreamSerializerBindingsByProtocol)
                && UnionHierarchies.Equals(other.UnionHierarchies);
        }

        public override bool Equals(object? obj) => Equals(obj as CompilationFacts);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, ReferencedAssembliesUsingV2);
            hash = ValueEquality.CombineArrayDictionary(hash, LocalUnmarkedImplementorsByProtocol);
            hash = ValueEquality.CombineArrayDictionary(hash, LocalMarkedImplementorsByClosedSetKey);
            hash = ValueEquality.CombineArrayDictionary(hash, ReferencedAssemblyImplementorsByProtocol);
            hash = ValueEquality.CombineArrayDictionary(hash, ReferencedAssemblyUnmarkedImplementorsByProtocol);
            hash = ValueEquality.CombineArrayDictionary(hash, UpstreamSerializerBindingsByProtocol);
            hash = ValueEquality.Combine(hash, UnionHierarchies.GetHashCode());
            return hash;
        }
    }

    /// <summary>
    /// What this compilation's own source says about the class hierarchies behind union and
    /// nested-value fields: the AKKASG048 and AKKASG052 input (see <c>ComputeLocalImplementorFacts</c>).
    /// Symbol-free and value-equatable, so it can ride inside <see cref="CompilationFacts"/> without
    /// breaking incremental caching. Every type list is sorted by <see cref="TypeKey.MetadataName"/>
    /// (ordinal); a key with nothing to report has no entry.
    /// </summary>
    internal sealed class UnionHierarchyFacts : IEquatable<UnionHierarchyFacts>
    {
        public static readonly UnionHierarchyFacts Empty = new(
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>>.Empty,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>>.Empty);

        public UnionHierarchyFacts(
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> unmarkedImplementorsByKey,
            ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> subclassesByNestedValueKey)
        {
            UnmarkedImplementorsByKey = unmarkedImplementorsByKey;
            SubclassesByNestedValueKey = subclassesByNestedValueKey;
        }

        /// <summary>
        /// Per discovered union static type (see <c>ComputeUnionKeys</c>), the concrete local types that
        /// derive from or implement it but carry no <c>[AkkaSerializable]</c>: invisible to generated
        /// union dispatch (AKKASG048).
        /// </summary>
        public ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> UnmarkedImplementorsByKey { get; }

        /// <summary>
        /// Per non-sealed nested value class (see <c>ComputeNestedValueKeys</c>), every local class that
        /// derives from it: a value of any of them, written to a field typed as the base, would lose its
        /// own fields (AKKASG052).
        /// </summary>
        public ImmutableDictionary<TypeKey, ImmutableArray<TypeKey>> SubclassesByNestedValueKey { get; }

        public bool Equals(UnionHierarchyFacts? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            return other is not null
                && ValueEquality.ArrayDictionaryEquals(UnmarkedImplementorsByKey, other.UnmarkedImplementorsByKey)
                && ValueEquality.ArrayDictionaryEquals(SubclassesByNestedValueKey, other.SubclassesByNestedValueKey);
        }

        public override bool Equals(object? obj) => Equals(obj as UnionHierarchyFacts);

        public override int GetHashCode()
            => ValueEquality.CombineArrayDictionary(ValueEquality.CombineArrayDictionary(ValueEquality.Seed, UnmarkedImplementorsByKey), SubclassesByNestedValueKey);
    }

    /// <summary>
    /// One cross-assembly accessibility problem found while building a metadata schema (Decision 16
    /// in openspec/changes/messagepack-sourcegen-validation/design.md): a referenced type, or one of
    /// its own <c>[AkkaField]</c> properties, that this compilation cannot see. Carries a single
    /// ready-to-render description ("type 'Money' is internal, ..." or "property 'Street' on type
    /// 'Address' is private") instead of the symbol itself, so it stays a plain value the AKKASG039
    /// message text can drop in directly. When the broken member sits one or more levels below the
    /// type a local property names directly (Money is fine, but its own nested field Address is not),
    /// this describes THAT failing type/member, not Money -- see
    /// <see cref="AkkaSerializerGenerator.PropagateNestedFailures"/>.
    /// </summary>
    internal sealed class AccessibilityFailure : IEquatable<AccessibilityFailure>
    {
        public AccessibilityFailure(string description)
        {
            Description = description;
        }

        public string Description { get; }

        public bool Equals(AccessibilityFailure? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return string.Equals(Description, other.Description, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as AccessibilityFailure);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.Combine(hash, Description);
            return hash;
        }
    }

    /// <summary>
    /// The Decision 16 metadata-schema stage's cached output (see
    /// <see cref="AkkaSerializerGenerator.ComputeMetadataSchemas"/>): the schema for every
    /// referenced-assembly type any local message, union field, or closed-generic schema names as a
    /// nested field type or union member type, extracted from that assembly's compiled metadata
    /// through the SAME <c>ExtractMessageCore</c> routine a local type goes through -- so the schema
    /// is identical to what the type's own compilation would have produced for it. Symbol-free and
    /// value-equatable like every other cached pipeline model.
    /// </summary>
    /// <remarks>
    /// <see cref="SchemasByType"/> is merged directly into <see cref="AkkaSerializerGenerator.ResolveSerializerMessages"/>'s
    /// own message table, so every downstream stage (reachability, union planning, emission) treats
    /// a metadata schema exactly like a local or closed-generic one -- no other code needed to change
    /// for a resolved schema to flow through validation and code generation. <see cref="AccessibilityFailuresByType"/>
    /// is consulted ONLY when a lookup against the merged table misses, to tell a genuine "not
    /// [AkkaSerializable] anywhere" gap (unchanged AKKASG007/AKKASG015 behavior) apart from "carries
    /// the attribute, but this compilation cannot see it or one of its members" (the new AKKASG039).
    /// </remarks>
    internal sealed class MetadataSchemaTable : IEquatable<MetadataSchemaTable>
    {
        public static readonly MetadataSchemaTable Empty = new(
            ImmutableDictionary<TypeKey, MessageInfo>.Empty,
            ImmutableDictionary<TypeKey, AccessibilityFailure>.Empty);

        public MetadataSchemaTable(
            ImmutableDictionary<TypeKey, MessageInfo> schemasByType,
            ImmutableDictionary<TypeKey, AccessibilityFailure> accessibilityFailuresByType)
        {
            SchemasByType = schemasByType;
            AccessibilityFailuresByType = accessibilityFailuresByType;
        }

        /// <summary>Every referenced-assembly type successfully extracted, keyed by its own <see cref="TypeKey"/>.</summary>
        public ImmutableDictionary<TypeKey, MessageInfo> SchemasByType { get; }

        /// <summary>
        /// Every referenced-assembly type that carries <c>[AkkaSerializable]</c> but could not be
        /// turned into a schema because this compilation cannot see it, or one of its own
        /// <c>[AkkaField]</c> properties, or a type it itself nests -- keyed by the type a local
        /// message/union field named DIRECTLY (which may differ from the type the failure
        /// description names, when the problem sits one or more levels down).
        /// </summary>
        public ImmutableDictionary<TypeKey, AccessibilityFailure> AccessibilityFailuresByType { get; }

        public bool Equals(MetadataSchemaTable? other)
        {
            if (ReferenceEquals(this, other))
                return true;

            if (other is null)
                return false;

            return ValueEquality.DictionaryEquals(SchemasByType, other.SchemasByType)
                && ValueEquality.DictionaryEquals(AccessibilityFailuresByType, other.AccessibilityFailuresByType);
        }

        public override bool Equals(object? obj) => Equals(obj as MetadataSchemaTable);

        public override int GetHashCode()
        {
            var hash = ValueEquality.Seed;
            hash = ValueEquality.CombineDictionary(hash, SchemasByType);
            hash = ValueEquality.CombineDictionary(hash, AccessibilityFailuresByType);
            return hash;
        }
    }
}
