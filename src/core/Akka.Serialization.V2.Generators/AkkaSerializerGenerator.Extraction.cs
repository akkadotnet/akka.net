//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.Extraction.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Akka.Serialization.V2.Generators;
public sealed partial class AkkaSerializerGenerator
{
    private const string SerializerAttributeFullName = "Akka.Serialization.V2.AkkaSerializerAttribute`1";

    private const string SerializableAttributeFullName = "Akka.Serialization.V2.AkkaSerializableAttribute";

    private const string FieldAttributeFullName = "Akka.Serialization.V2.AkkaFieldAttribute";

    private const string GenericSerializableAttributeFullName = "Akka.Serialization.V2.AkkaSerializerIncludesAttribute`1";

    private const string MessageFormatterAttributeFullName = "Akka.Serialization.V2.AkkaMessageFormatterAttribute`2";
    private const string FormatterAttributeFullName = "Akka.Serialization.V2.AkkaSerializerFormatterAttribute`2";

    private const string ExtendedActorSystemFullName = "Akka.Actor.ExtendedActorSystem";

    private const string AkkaSerializerBaseTypeFullName = "Akka.Serialization.V2.AkkaSerializer";

    private const string CreateSerializerDetailsMethodName = "CreateSerializerDetails";

    private static ExtractedSerializer ExtractSerializer(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var symbol = (INamedTypeSymbol)context.TargetSymbol;

        // Reading only the first attribute is safe: AkkaSerializerAttribute<TProtocol> declares
        // AllowMultiple = false, and empirically (see AkkaSerializerGeneratorDiagnosticsSpec)
        // the C# compiler enforces that against the OPEN generic attribute definition, not each
        // closed construction -- [AkkaSerializer<IA>][AkkaSerializer<IB>] on the same class is
        // rejected with CS0579 ("Duplicate 'AkkaSerializer<>' attribute") even though IA and IB
        // differ, so at most one [AkkaSerializer<T>] ever reaches this method. No AKKASG030 is
        // needed for this case.
        var attribute = context.Attributes[0];
        var compilation = context.SemanticModel.Compilation;
        var knownTypes = GetKnownTypes(compilation);

        // One shared builder for every location entry this serializer contributes: its own
        // attribute, each formatter/closed-generic registration attribute (appended below by
        // BuildSerializerLocationBag), AND every [AkkaField] property of each closed-generic SCHEMA
        // this serializer registers (appended inline by ExtractSerializerCore -> ExtractClosedGenericRegistrations
        // -> ExtractMessageCore, the same inlining ExtractMessage below uses for ordinary messages).
        var locationEntries = ImmutableArray.CreateBuilder<LocationEntry>();
        var info = ExtractSerializerCore(symbol, attribute, compilation, knownTypes, cancellationToken, locationEntries);
        BuildSerializerLocationBag(locationEntries, symbol, attribute, info.Key, knownTypes, cancellationToken);
        return new ExtractedSerializer(info, new LocationBag(locationEntries.ToImmutable()));
    }

    /// <summary>
    /// Test-only entry point: extracts a <see cref="SerializerInfo"/> straight from a symbol and its
    /// <see cref="Compilation"/>, with no <see cref="GeneratorAttributeSyntaxContext"/> syntax hook
    /// to drive it -- the serializer-side counterpart of <see cref="ParseMessageForTests"/>. Finds
    /// the <c>[AkkaSerializer&lt;TProtocol&gt;]</c> attribute directly off the symbol (the only
    /// thing <see cref="GeneratorAttributeSyntaxContext.Attributes"/> would otherwise supply) and
    /// delegates everything else to the same, unmodified <see cref="ExtractSerializerCore"/> routine
    /// the real pipeline uses -- so a snapshot built from this reflects REAL extraction, not a
    /// hand-typed approximation of it (see GeneratorResolvedSerializerSnapshotSpec.cs).
    /// </summary>
    internal static SerializerInfo? ExtractSerializerForTests(INamedTypeSymbol symbol, Compilation compilation)
    {
        var serializerAttributeType = compilation.GetTypeByMetadataName(SerializerAttributeFullName);
        var attribute = symbol.GetAttributes()
            .FirstOrDefault(attr => attr.AttributeClass != null && SymbolEqualityComparer.Default.Equals(attr.AttributeClass.OriginalDefinition, serializerAttributeType));
        if (attribute == null)
            return null;

        return ExtractSerializerCore(symbol, attribute, compilation, GetKnownTypes(compilation), CancellationToken.None);
    }

    private static SerializerInfo ExtractSerializerCore(
        INamedTypeSymbol symbol,
        AttributeData attribute,
        Compilation compilation,
        KnownTypes knownTypes,
        CancellationToken cancellationToken,
        ImmutableArray<LocationEntry>.Builder? locationEntries = null)
    {
        string? name = null;
        var serializerId = 0;

        // AkkaSerializerAttribute<TProtocol>(string name, int serializerId): both arguments are
        // mandatory POSITIONAL constructor arguments now -- the attribute has no settable
        // properties left, so `[AkkaSerializer<T>(Name = "x", SerializerId = 1)]` named-property
        // syntax cannot compile and NamedArguments can never carry either value. A length other
        // than 2 cannot occur for a successfully-compiled use of this attribute.
        if (attribute.ConstructorArguments.Length == 2)
        {
            name = attribute.ConstructorArguments[0].Value as string;
            if (attribute.ConstructorArguments[1].Value is int id)
                serializerId = id;
        }

        // The protocol type symbol is consumed HERE and only here: everything the pipeline needs
        // downstream is its key (dispatch/grouping) and whether it is an interface (AKKASG033).
        // Retaining the INamedTypeSymbol in the cached model would defeat incremental caching
        // outright -- symbols never compare equal across compilations.
        var protocolType = attribute.AttributeClass?.TypeArguments.FirstOrDefault() as INamedTypeSymbol;
        var protocolTypeKey = protocolType != null ? TypeKey.FromSymbol(protocolType) : default;
        var protocolTypeIsInterface = protocolType?.TypeKind == TypeKind.Interface;

        var formatters = ExtractFormatters(symbol, knownTypes.FormatterAttribute, knownTypes.ExtendedActorSystem, compilation);
        var serializerKey = TypeKey.FromSymbol(symbol);
        var (closedGenericRegistrations, closedGenericSchemas, prefixExpansions, explicitManifestsByTarget) =
            ExtractClosedGenericRegistrations(symbol, compilation, knownTypes, protocolType, formatters, cancellationToken, locationEntries);

        return new SerializerInfo
        {
            Namespace = GetNamespace(symbol),
            ClassName = symbol.Name,
            Key = serializerKey,
            FullyQualifiedName = GetFullyQualifiedTypeName(symbol),
            Name = name ?? string.Empty,
            SerializerId = serializerId,
            ProtocolTypeKey = protocolTypeKey,
            ProtocolTypeIsInterface = protocolTypeIsInterface,
            DeclaredAccessibility = symbol.DeclaredAccessibility,
            Formatters = formatters,
            ClosedGenericRegistrations = closedGenericRegistrations,
            ClosedGenericSchemas = closedGenericSchemas,
            IsPartial = IsPartial(symbol),
            IsGeneric = symbol.IsGenericType,
            IsNested = symbol.ContainingType != null,
            DerivesFromAkkaSerializerBase = DerivesFromAkkaSerializerBase(symbol, compilation),
            CompilationAssemblyName = compilation.AssemblyName ?? string.Empty,
            PrefixExpansions = prefixExpansions,
            ExplicitManifestsByTarget = explicitManifestsByTarget,
            CanGenerateUtf8Deserialize = CanGenerateUtf8Deserialize(symbol, compilation),
            DetailsDeclaration = GetSerializerDetailsDeclaration(symbol, knownTypes, serializerKey, locationEntries),
            OrdinalStringCollectionWriters = ExtractOrdinalStringCollectionWriters(symbol, compilation)
        };
    }

    private static ImmutableArray<TypeKey> ExtractOrdinalStringCollectionWriters(INamedTypeSymbol serializer, Compilation compilation)
    {
        var partialWriters = serializer.GetMembers(OrdinalStringCollectionWriter);
        if (partialWriters.IsEmpty || compilation.GetTypeByMetadataName("SerializerFoundation.BufferWriterWriteBuffer") is not { } writerType)
            return ImmutableArray<TypeKey>.Empty;

        return partialWriters.OfType<IMethodSymbol>()
            .Where(method => method.IsPartialDefinition && method.PartialImplementationPart is null &&
                method.ReturnsVoid && !method.IsStatic && method.Arity == 0 &&
                method.DeclaredAccessibility == Accessibility.Private && method.Parameters.Length == 2 &&
                method.Parameters[0].RefKind == RefKind.Ref &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, writerType) &&
                method.Parameters[1].RefKind == RefKind.None)
            .Select(static method => TypeKey.FromSymbol(method.Parameters[1].Type))
            .ToImmutableArray();
    }

    private static SerializerDetailsDeclaration GetSerializerDetailsDeclaration(
        INamedTypeSymbol symbol,
        KnownTypes knownTypes,
        TypeKey serializerKey,
        ImmutableArray<LocationEntry>.Builder? locationEntries)
    {
        // GetMembers includes all parts of the class. Use type identity so aliases and fully
        // qualified names bind the same way.
        var members = symbol.GetMembers(CreateSerializerDetailsMethodName);
        if (members.IsEmpty)
            return SerializerDetailsDeclaration.Absent;

        foreach (var member in members)
        {
            if (member is IMethodSymbol
                {
                    IsPartialDefinition: true,
                    PartialImplementationPart: null,
                    DeclaredAccessibility: Accessibility.Public,
                    IsStatic: true,
                    Arity: 0,
                    RefKind: RefKind.None,
                    Parameters.Length: 1
                } method
                && SymbolEqualityComparer.Default.Equals(method.ReturnType, knownTypes.SerializerDetails)
                && method.Parameters[0].RefKind == RefKind.None
                && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, knownTypes.ExtendedActorSystem))
            {
                return SerializerDetailsDeclaration.Partial;
            }
        }

        if (locationEntries != null)
            AddLocationEntry(locationEntries, new LocationKey(serializerKey, CreateSerializerDetailsMethodName),
                FirstLocationOrNull(members[0].Locations));

        return SerializerDetailsDeclaration.Invalid;
    }

    // Never bypass user dispatch. Requiring an explicitly sealed input also keeps a future
    // unsealed generated serializer's inherited byte overload from bypassing a derived string override.
    private static bool CanGenerateUtf8Deserialize(INamedTypeSymbol symbol, Compilation compilation)
    {
        if (!symbol.IsSealed)
            return false;

        var sequence = compilation.GetTypeByMetadataName("System.Buffers.ReadOnlySequence`1");
        var defaultBase = compilation.GetTypeByMetadataName("Akka.Serialization.SerializerV2");
        if (sequence is null || defaultBase is null)
            return false;
        var bytes = sequence.Construct(compilation.GetSpecialType(SpecialType.System_Byte));
        for (var type = symbol; type is not null && !SymbolEqualityComparer.Default.Equals(type, defaultBase); type = type.BaseType)
        {
            foreach (var method in type.GetMembers("Deserialize").OfType<IMethodSymbol>())
                if (method.Parameters.Length == 2 &&
                    SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, bytes) &&
                    SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, bytes))
                    return false;
        }
        return true;
    }

    /// <summary>
    /// Whether EVERY syntax declaration of <paramref name="symbol"/> carries the 'partial'
    /// modifier -- a class with a single non-partial declaration, or with any one part missing
    /// 'partial', is already a compile error (CS0260) once the generator emits its own partial
    /// declaration of the same class; AKKASG032 replaces that cryptic error with a direct one.
    /// A declaring reference that is not a <see cref="ClassDeclarationSyntax"/> cannot occur here
    /// in practice (the extraction pipeline only targets <see cref="ClassDeclarationSyntax"/>
    /// nodes, and every partial part of one class shares the same declaration kind) and is
    /// conservatively treated as satisfying the check rather than asserted against.
    /// </summary>
    private static bool IsPartial(INamedTypeSymbol symbol)
    {
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is ClassDeclarationSyntax declaration && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether <paramref name="symbol"/> derives (directly or transitively) from
    /// <see cref="AkkaSerializerBaseTypeFullName"/> -- the generated overrides (<c>Identifier</c>,
    /// <c>Manifest</c>, <c>Serialize</c>, <c>Deserialize</c>, <c>SizeHint</c>) require it as a base,
    /// or they fail to compile as overrides (CS0115) against whatever base the class actually has.
    /// </summary>
    private static bool DerivesFromAkkaSerializerBase(INamedTypeSymbol symbol, Compilation compilation)
    {
        var akkaSerializerBaseType = compilation.GetTypeByMetadataName(AkkaSerializerBaseTypeFullName);
        if (akkaSerializerBaseType == null)
            return false;

        for (var baseType = symbol.BaseType; baseType != null; baseType = baseType.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(baseType, akkaSerializerBaseType))
                return true;
        }

        return false;
    }

    private readonly record struct ClosedGenericExtraction(
        ImmutableArray<ClosedGenericRegistrationInfo> Registrations,
        ImmutableArray<MessageInfo> Schemas,
        ImmutableArray<PrefixExpansionSpec> PrefixExpansions,
        ImmutableArray<ExplicitTargetManifest> ExplicitManifestsByTarget);

    /// <summary>
    /// Extracts <c>[AkkaSerializerIncludes&lt;T&gt;]</c> registrations from the serializer class, as light
    /// specs (see <see cref="ClosedGenericRegistrationInfo"/>) plus the full schema for every VALID
    /// literal target (see <see cref="SerializerInfo.ClosedGenericSchemas"/>). Decision 18: a
    /// registration ADOPTS <typeparamref name="TMessage"/> into this serializer -- a closed generic
    /// construction is the common case, not the only one, so a valid target is any type (generic or
    /// not, closed: no unbound generics, no type parameters anywhere in its arguments) whose
    /// definition is annotated <c>[AkkaSerializable]</c>; its schema is built through the SAME
    /// <see cref="ExtractMessageCore"/> routine every other schema goes through, so all field types
    /// arrive already substituted. An invalid target gets a registration with no matching schema
    /// entry, so AKKASG020 fires instead of the registration silently vanishing.
    /// <para>
    /// A registration that also sets <c>ManifestPrefix</c> additionally expands over the closed
    /// member set of one or more of the target's own type arguments (the serializer's protocol
    /// interface, or any other union base), synthesizing one construction --
    /// with its own manifest, from the Decision 18 formula -- per combination. As of S7, THIS METHOD
    /// no longer performs that expansion itself: it classifies each type-argument position from data
    /// the argument's own symbol carries (no walk of the compilation's declared types) and, when the
    /// registration classifies successfully, records a light <see cref="PrefixExpansionSpec"/>
    /// instead. The actual cartesian product, symbol construction, and schema extraction move to
    /// <see cref="ComputeClosedGenericExpansions"/> (AkkaSerializerGenerator.Expansion.cs), a
    /// per-compilation stage that shares <see cref="CompilationFacts"/>' own closed-set buckets
    /// instead of re-walking the compilation once per registration. See
    /// <see cref="BuildPrefixExpansionSpec"/>.
    /// </para>
    /// </summary>
    private static ClosedGenericExtraction ExtractClosedGenericRegistrations(
        INamedTypeSymbol symbol,
        Compilation compilation,
        KnownTypes knownTypes,
        INamedTypeSymbol? protocolType,
        ImmutableArray<FormatterInfo> formatters,
        CancellationToken cancellationToken,
        ImmutableArray<LocationEntry>.Builder? locationEntries = null)
    {
        if (knownTypes.GenericSerializableAttribute == null)
            return new(ImmutableArray<ClosedGenericRegistrationInfo>.Empty, ImmutableArray<MessageInfo>.Empty, ImmutableArray<PrefixExpansionSpec>.Empty, ImmutableArray<ExplicitTargetManifest>.Empty);

        var attributes = symbol.GetAttributes()
            .Where(attr => attr.AttributeClass is { IsGenericType: true } ac && SymbolEqualityComparer.Default.Equals(ac.OriginalDefinition, knownTypes.GenericSerializableAttribute))
            .ToImmutableArray();
        if (attributes.IsEmpty)
            return new(ImmutableArray<ClosedGenericRegistrationInfo>.Empty, ImmutableArray<MessageInfo>.Empty, ImmutableArray<PrefixExpansionSpec>.Empty, ImmutableArray<ExplicitTargetManifest>.Empty);

        // First pass: every EXPLICITLY registered target's own manifest, keyed by TypeKey --
        // Decision 18's nested-construction case ("G<H<M>>" needs H<M> registered separately") looks
        // an argument's manifest up here when the argument is itself a generic construction, so
        // declaration order on the serializer class never matters. Read regardless of the target's
        // own validity (matching the pre-S7 shape exactly): captured below as
        // SerializerInfo.ExplicitManifestsByTarget too, so the S7 expansion stage can rebuild this
        // SAME dictionary for Decision 18's override rule without re-reading the serializer's own
        // attributes itself.
        var explicitManifestByTarget = new Dictionary<TypeKey, string>();
        var explicitManifestsBuilder = ImmutableArray.CreateBuilder<ExplicitTargetManifest>();
        foreach (var attribute in attributes)
        {
            var manifest = ReadStringNamedArgument(attribute, "Manifest");
            if (string.IsNullOrEmpty(manifest))
                continue;

            // Only a closed generic construction takes its manifest from the registration; a
            // non-generic target's manifest is its own (and a Manifest set here is AKKASG053).
            if (attribute.AttributeClass!.TypeArguments[0] is INamedTypeSymbol { IsGenericType: true } explicitTarget)
            {
                var explicitTargetKey = TypeKey.FromSymbol(explicitTarget);
                explicitManifestByTarget[explicitTargetKey] = manifest!;
                explicitManifestsBuilder.Add(new ExplicitTargetManifest(explicitTargetKey, manifest!));
            }
        }

        var registrationsBuilder = ImmutableArray.CreateBuilder<ClosedGenericRegistrationInfo>(attributes.Length);
        var schemasBuilder = ImmutableArray.CreateBuilder<MessageInfo>();
        var prefixExpansionsBuilder = ImmutableArray.CreateBuilder<PrefixExpansionSpec>();
        foreach (var attribute in attributes)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var registrationManifest = ReadStringNamedArgument(attribute, "Manifest") ?? string.Empty;
            var manifestPrefix = ReadStringNamedArgument(attribute, "ManifestPrefix") ?? string.Empty;
            var target = attribute.AttributeClass!.TypeArguments[0] as INamedTypeSymbol;

            // A non-generic type describes itself: its manifest comes from its own
            // [AkkaSerializable(Manifest = ...)], never from the registration, so there is exactly
            // one place to declare it. A Manifest set here anyway is kept aside for AKKASG053. Only a
            // closed generic construction, which has no declaration of its own, takes its manifest
            // from the registration.
            var serializableAttribute = target?.OriginalDefinition.GetAttributes()
                .FirstOrDefault(attr => SymbolEqualityComparer.Default.Equals(attr.AttributeClass, knownTypes.SerializableAttribute));

            // An unannotated, closed target is still valid when THIS serializer registers
            // [AkkaSerializerFormatter<T, TFormatter>] for exactly that type: the formatter decides
            // the bytes, so nothing about the target's shape is inferred. It has no
            // [AkkaSerializable] to supply a manifest, so the registration's own Manifest is the
            // manifest (a missing one is reported as AKKASG006, not AKKASG053).
            var backingFormatter = target is { IsUnboundGenericType: false } && serializableAttribute == null && IsFullyClosed(target)
                ? FindSupportedFormatter(formatters, TypeKey.FromFormatterSymbol(target))
                : null;
            var isNonGenericTarget = target is { IsGenericType: false } && backingFormatter == null;
            var misplacedManifest = isNonGenericTarget ? registrationManifest : string.Empty;
            var manifest = isNonGenericTarget ? GetOwnManifest(target!, knownTypes) ?? string.Empty : registrationManifest;

            // Decision 18: a target no longer needs to be generic to be adopted -- only that its
            // definition (itself, for a non-generic type) carries [AkkaSerializable] and every type
            // argument (if any) is closed.
            var isValidTarget = target is { IsUnboundGenericType: false }
                && IsFullyClosed(target)
                && serializableAttribute != null;
            var isFormatterBacked = backingFormatter != null;

            // "Manifest alone" or "neither property" registers (or attempts to register) the literal
            // target, exactly as before Decision 18. "ManifestPrefix alone" does NOT register the
            // literal construction -- only its expansion, below.
            if (registrationManifest.Length > 0 || manifestPrefix.Length == 0)
            {
                if (isFormatterBacked)
                {
                    var targetTypeKey = TypeKey.FromSymbol(target!);
                    schemasBuilder.Add(CreateFormatterBackedMessage(target!, targetTypeKey, manifest, backingFormatter!, knownTypes, compilation));
                    registrationsBuilder.Add(new ClosedGenericRegistrationInfo(targetTypeKey, manifest, allowEmpty: true, manifestPrefix: manifestPrefix, misplacedManifest: misplacedManifest));
                }
                else if (!isValidTarget)
                {
                    var targetKey = TypeKey.FromSymbol(attribute.AttributeClass!.TypeArguments[0]);
                    registrationsBuilder.Add(new ClosedGenericRegistrationInfo(targetKey, manifest: string.Empty, allowEmpty: false, manifestPrefix: manifestPrefix, misplacedManifest: misplacedManifest));
                }
                else
                {
                    // AllowEmpty travels with the definition's [AkkaSerializable]. The manifest is the
                    // type's own for a non-generic target, the registration's for a construction.
                    var allowEmpty = serializableAttribute!.NamedArguments
                        .Any(argument => argument.Key == "AllowEmpty" && argument.Value.Value is true);
                    var targetTypeKey = TypeKey.FromSymbol(target!);
                    var message = ExtractMessageCore(
                        target!,
                        targetTypeKey,
                        manifest,
                        allowEmpty,
                        knownTypes,
                        compilation,
                        definitionFullName: GetFullyQualifiedTypeName(target!.OriginalDefinition),
                        locationEntries);
                    registrationsBuilder.Add(new ClosedGenericRegistrationInfo(targetTypeKey, manifest, allowEmpty, manifestPrefix: manifestPrefix, misplacedManifest: misplacedManifest));
                    schemasBuilder.Add(message);
                }
            }

            if (manifestPrefix.Length == 0)
                continue;

            // ManifestPrefix on a target with no type argument (not generic at all, so certainly no
            // closed-set argument), or on an otherwise-invalid target, has nothing to expand: record
            // the failure (AKKASG040) instead of silently skipping the expansion. A base entry with
            // ManifestPrefix set was already recorded above only when Manifest was ALSO set; add one
            // here too when it was not, so AKKASG040/AKKASG042 always have a registration entry to
            // attach to.
            if (!isValidTarget || target is not { IsGenericType: true })
            {
                if (registrationManifest.Length == 0)
                {
                    var targetKey = TypeKey.FromSymbol(attribute.AttributeClass!.TypeArguments[0]);
                    registrationsBuilder.Add(new ClosedGenericRegistrationInfo(targetKey, manifest: string.Empty, allowEmpty: false, manifestPrefix: manifestPrefix,
                        expansionError: "the registration's target is not a valid closed generic construction (see AKKASG020)"));
                }

                continue;
            }

            BuildPrefixExpansionSpec(
                target!, manifestPrefix, protocolType, knownTypes,
                explicitManifestByTarget, cancellationToken,
                registrationsBuilder, schemasBuilder, prefixExpansionsBuilder);
        }

        return new(registrationsBuilder.ToImmutable(), schemasBuilder.ToImmutable(), prefixExpansionsBuilder.ToImmutable(), explicitManifestsBuilder.ToImmutable());
    }

    private static FormatterInfo? FindSupportedFormatter(ImmutableArray<FormatterInfo> formatters, TypeKey target)
    {
        foreach (var formatter in formatters)
        {
            if (formatter.IsTargetSupported && formatter.TargetTypeKey.Equals(target))
                return formatter;
        }

        return null;
    }

    /// <summary>
    /// The schema of an unannotated type adopted through <c>[AkkaSerializerIncludes&lt;T&gt;]</c> plus a
    /// registered formatter: no fields (the formatter owns the bytes), <c>AllowEmpty</c> so the
    /// fieldless checks stay quiet, and <see cref="MessageInfo.BackingFormatter"/> telling emission to
    /// delegate Write/Read/SizeOf to it.
    /// </summary>
    private static MessageInfo CreateFormatterBackedMessage(
        INamedTypeSymbol target, TypeKey key, string manifest, FormatterInfo formatter, KnownTypes knownTypes, Compilation compilation)
    {
        return new MessageInfo
        {
            SimpleName = target.Name,
            Key = key,
            Manifest = manifest,
            Fields = ImmutableArray<FieldInfo>.Empty,
            Protocols = GetProtocolNames(target),
            AllowEmpty = true,
            InvalidFields = ImmutableArray<InvalidFieldInfo>.Empty,
            ConstructionPlan = ConstructionPlan.Empty,
            IsGenericDefinition = false,
            DefinitionFullName = string.Empty,
            IsSealed = target.IsSealed || target.TypeKind == TypeKind.Struct,
            IsAbstract = target.IsAbstract,
            IsValueType = target.IsValueType,
            ForeignAssemblyName = GetForeignAssemblyName(target, knownTypes),
            BaseTypeNames = GetBaseTypeNames(target),
            InaccessibleReason = DescribeInaccessibleDeclaration(target),
            BackingFormatter = formatter,
            WitnessBaseTypes = GetWitnessBaseTypes(target, compilation)
        };
    }

    private static string? ReadStringNamedArgument(AttributeData attribute, string name)
    {
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == name && argument.Value.Value is string value)
                return value;
        }

        return null;
    }

    /// <summary>
    /// Builds the light <see cref="PrefixExpansionSpec"/> for one <c>ManifestPrefix</c> registration,
    /// classifying <paramref name="target"/>'s own type arguments (every one of them, not only the
    /// first -- a multi-argument generic expands to the product of its arguments' sets) with
    /// <see cref="TryClassifyPrefixArgumentPosition"/>, WITHOUT walking the compilation's declared
    /// types: a <see cref="PrefixArgumentKind.DiscoveredClosedSet"/> position defers its own member
    /// set to <see cref="ComputeClosedGenericExpansions"/> (AkkaSerializerGenerator.Expansion.cs),
    /// which shares <see cref="CompilationFacts"/>' own closed-set buckets instead of re-walking the
    /// compilation once per registration -- the S7 hoist this method exists for. An invalid target, or
    /// a position that classifies to neither a closed set nor a fixed manifest, is still resolved
    /// entirely HERE and recorded as an AKKASG040 error, exactly as before: those failures depend only
    /// on the target's and its arguments' own symbols, never on a whole-compilation walk.
    /// </summary>
    private static void BuildPrefixExpansionSpec(
        INamedTypeSymbol target,
        string manifestPrefix,
        INamedTypeSymbol? protocolType,
        KnownTypes knownTypes,
        Dictionary<TypeKey, string> explicitManifestByTarget,
        CancellationToken cancellationToken,
        ImmutableArray<ClosedGenericRegistrationInfo>.Builder registrationsBuilder,
        ImmutableArray<MessageInfo>.Builder schemasBuilder,
        ImmutableArray<PrefixExpansionSpec>.Builder prefixExpansionsBuilder)
    {
        var definitionAttribute = target.OriginalDefinition.GetAttributes()
            .FirstOrDefault(attr => SymbolEqualityComparer.Default.Equals(attr.AttributeClass, knownTypes.SerializableAttribute));
        var baseTargetKey = TypeKey.FromSymbol(target);
        var baseTargetDisplayName = baseTargetKey.DisplayName ?? string.Empty;

        if (definitionAttribute == null)
        {
            registrationsBuilder.Add(new ClosedGenericRegistrationInfo(baseTargetKey, manifest: string.Empty, allowEmpty: false, manifestPrefix: manifestPrefix,
                expansionError: $"'{ToDisplayName(GetFullyQualifiedTypeName(target.OriginalDefinition))}' is not [AkkaSerializable]"));
            return;
        }

        var allowEmpty = definitionAttribute.NamedArguments.Any(a => a.Key == "AllowEmpty" && a.Value.Value is true);

        // Per type-argument position: classify up front so a failure on any position reports
        // AKKASG040 once, before any position is even considered closed-set-flavored.
        var positions = ImmutableArray.CreateBuilder<PrefixArgumentPosition>(target.TypeArguments.Length);
        var anyClosedSet = false;
        foreach (var argument in target.TypeArguments)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryClassifyPrefixArgumentPosition(argument, protocolType, knownTypes, explicitManifestByTarget, out var position))
            {
                registrationsBuilder.Add(new ClosedGenericRegistrationInfo(baseTargetKey, manifest: string.Empty, allowEmpty: false, manifestPrefix: manifestPrefix,
                    expansionError: $"type argument '{ToDisplayName(argument.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))}' has no closed member set, and is not itself a registered [AkkaSerializable] type with its own manifest"));
                return;
            }

            if (position.Kind != PrefixArgumentKind.Fixed)
                anyClosedSet = true;

            positions.Add(position);
        }

        if (!anyClosedSet)
        {
            registrationsBuilder.Add(new ClosedGenericRegistrationInfo(baseTargetKey, manifest: string.Empty, allowEmpty: false, manifestPrefix: manifestPrefix,
                expansionError: $"none of '{ToDisplayName(baseTargetDisplayName)}''s type arguments has a closed member set; use the serializer's protocol interface, or an interface, abstract class, or closed hierarchy whose [AkkaSerializable] implementors make up the set"));
            return;
        }

        // The insertion points this spec's own expansion members must be spliced back in at -- see
        // PrefixExpansionSpec.RegistrationInsertionIndex's own doc comment. Captured HERE, at the
        // point this attribute's classification succeeded, so they reflect exactly how many literal
        // registrations/schemas precede this one in class declaration order -- reproducing F2/F3's
        // inline, per-attribute expansion order byte-for-byte after the S7 hoist.
        prefixExpansionsBuilder.Add(new PrefixExpansionSpec(
            TypeKey.FromSymbol(target.OriginalDefinition),
            baseTargetDisplayName,
            manifestPrefix,
            allowEmpty,
            positions.ToImmutable(),
            registrationInsertionIndex: registrationsBuilder.Count,
            schemaInsertionIndex: schemasBuilder.Count));
    }

    /// <summary>
    /// Classifies one <c>ManifestPrefix</c> target's own type-argument position into a
    /// <see cref="PrefixArgumentPosition"/>, using ONLY the argument's own symbol -- no walk of the
    /// compilation's declared types. Mirrors F2's <c>TryGetClosedSetMembers</c>/<c>TryResolveFixedArgumentManifest</c>
    /// fallthrough exactly (a position that is neither a union base nor a resolvable fixed manifest
    /// fails here the same way): the serializer's own protocol interface, or any other union base
    /// (<see cref="IsInferredUnionBase"/>), classifies as
    /// <see cref="PrefixArgumentKind.DiscoveredClosedSet"/> -- its member set is every
    /// <c>[AkkaSerializable]</c> type this compilation can see that derives from or implements it,
    /// resolved later from <see cref="CompilationFacts"/> by <see cref="ComputeClosedGenericExpansions"/>,
    /// not here. Anything else falls back to <see cref="TryResolveFixedArgumentManifest"/> -- an ordinary concrete
    /// type's own manifest, or a nested generic construction's sibling registration.
    /// </summary>
    private static bool TryClassifyPrefixArgumentPosition(
        ITypeSymbol argument,
        INamedTypeSymbol? protocolType,
        KnownTypes knownTypes,
        Dictionary<TypeKey, string> explicitManifestByTarget,
        out PrefixArgumentPosition position)
    {
        if (argument is INamedTypeSymbol namedArgument)
        {
            if (protocolType != null && SymbolEqualityComparer.Default.Equals(namedArgument, protocolType))
            {
                position = new PrefixArgumentPosition(PrefixArgumentKind.DiscoveredClosedSet, TypeKey.FromSymbol(namedArgument), ImmutableArray<PrefixArgumentCandidate>.Empty);
                return true;
            }

            // An open or closed hierarchy base expands the SAME way the protocol interface does
            // above -- every visible [AkkaSerializable] type that derives from or implements it,
            // local and referenced-assembly, discovered later.
            if (IsInferredUnionBase(namedArgument, MapType(namedArgument, knownTypes), knownTypes))
            {
                position = new PrefixArgumentPosition(PrefixArgumentKind.DiscoveredClosedSet, TypeKey.FromSymbol(namedArgument), ImmutableArray<PrefixArgumentCandidate>.Empty);
                return true;
            }
        }

        if (argument is INamedTypeSymbol fixedArgument && TryResolveFixedArgumentManifest(fixedArgument, knownTypes, explicitManifestByTarget, out var fixedManifest))
        {
            position = new PrefixArgumentPosition(PrefixArgumentKind.Fixed, default, ImmutableArray.Create(new PrefixArgumentCandidate(TypeKey.FromSymbol(fixedArgument), fixedManifest)));
            return true;
        }

        position = default!;
        return false;
    }

    /// <summary>A type's own top-level manifest, from its own (non-generic-registration) <c>[AkkaSerializable(Manifest = ...)]</c> attribute. Null when it has none.</summary>
    private static string? GetOwnManifest(INamedTypeSymbol type, KnownTypes knownTypes)
    {
        var attribute = type.GetAttributes().FirstOrDefault(attr => SymbolEqualityComparer.Default.Equals(attr.AttributeClass, knownTypes.SerializableAttribute));
        return attribute == null ? null : ReadStringNamedArgument(attribute, "Manifest");
    }

    /// <summary>
    /// The manifest for a FIXED (non-closed-set) Decision 18 expansion argument position: an ordinary
    /// concrete <c>[AkkaSerializable]</c> type's own manifest, or -- for a nested generic construction
    /// ("G&lt;H&lt;M&gt;&gt;") -- the manifest of a SIBLING literal registration of that exact
    /// construction on this same serializer (a generic definition's own Manifest is always ignored,
    /// AKKASG037, so there is nowhere else H&lt;M&gt;'s manifest could come from).
    /// </summary>
    private static bool TryResolveFixedArgumentManifest(
        INamedTypeSymbol argument, KnownTypes knownTypes, Dictionary<TypeKey, string> explicitManifestByTarget, out string manifest)
    {
        manifest = string.Empty;

        if (argument.IsGenericType)
        {
            if (!IsFullyClosed(argument))
                return false;

            return explicitManifestByTarget.TryGetValue(TypeKey.FromSymbol(argument), out manifest!) && manifest.Length > 0;
        }

        var own = GetOwnManifest(argument, knownTypes);
        if (string.IsNullOrEmpty(own))
            return false;

        manifest = own!;
        return true;
    }

    /// <summary>
    /// Whether every type argument of a construction (recursively) is a concrete type -- i.e. no
    /// type parameter appears anywhere. <c>Wrapper&lt;Foo&gt;</c> and
    /// <c>Wrapper&lt;Pair&lt;Foo, Bar&gt;&gt;</c> qualify; <c>Wrapper&lt;T&gt;</c> inside another
    /// generic declaration does not.
    /// </summary>
    private static bool IsFullyClosed(INamedTypeSymbol type) =>
        !type.IsUnboundGenericType
        && (type.ContainingType == null || IsFullyClosed(type.ContainingType))
        && type.TypeArguments.All(IsClosedTypeArgument);

    private static bool IsClosedTypeArgument(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => false,
        IArrayTypeSymbol array => IsClosedTypeArgument(array.ElementType),
        INamedTypeSymbol named => IsFullyClosed(named),
        _ => true
    };

    private static ImmutableArray<FormatterInfo> ExtractFormatters(
        INamedTypeSymbol symbol,
        INamedTypeSymbol? formatterAttributeType,
        INamedTypeSymbol? extendedActorSystemType,
        Compilation compilation,
        bool isMessageDefault = false)
    {
        if (formatterAttributeType == null)
            return ImmutableArray<FormatterInfo>.Empty;

        ImmutableArray<FormatterInfo>.Builder? formatters = null;
        ISymbol within = isMessageDefault ? compilation.Assembly : symbol;

        // Walk derived-to-base for message defaults so inherited [AkkaMessageFormatter] attributes
        // apply to inherited [AkkaField] members while derived declarations override base ones.
        for (var current = symbol.OriginalDefinition;
             current != null && current.SpecialType != SpecialType.System_Object && current.SpecialType != SpecialType.System_ValueType;
             current = isMessageDefault ? current.BaseType : null)
        {
            // Entries below this index came from more derived classes, and those win.
            var derivedCount = formatters?.Count ?? 0;
            foreach (var attribute in current.GetAttributes())
            {
                if (attribute.AttributeClass is not { IsGenericType: true } attributeClass
                    || !SymbolEqualityComparer.Default.Equals(attributeClass.OriginalDefinition, formatterAttributeType))
                    continue;

                var target = attributeClass.TypeArguments[0];
                var formatter = attributeClass.TypeArguments[1];
                var targetKey = TypeKey.FromFormatterSymbol(target);
                var isShadowed = false;
                for (var i = 0; i < derivedCount; i++)
                    isShadowed |= formatters![i].TargetTypeKey.Equals(targetKey);

                if (isShadowed)
                    continue;

                var formatterNamedType = formatter as INamedTypeSymbol;
                formatters ??= ImmutableArray.CreateBuilder<FormatterInfo>();
                formatters.Add(new FormatterInfo
                {
                    TargetTypeKey = targetKey,
                    IsTargetValueType = target.IsValueType,
                    FormatterTypeKey = TypeKey.FromFormatterSymbol(formatter),
                    IsAbstract = formatterNamedType?.IsAbstract ?? false,
                    CtorKind = formatterNamedType != null
                        ? GetFormatterCtorKind(formatterNamedType, extendedActorSystemType, isMessageDefault ? null : symbol)
                        : FormatterCtorKind.None,
                    IsTargetSupported = IsFormatterTarget(target),
                    IsAccessible = IsFormatterTypeNameable(formatter, compilation, within) && IsFormatterTypeNameable(target, compilation, within),
                    IsMessageDefault = isMessageDefault
                });
            }
        }

        return formatters?.ToImmutable() ?? ImmutableArray<FormatterInfo>.Empty;
    }

    /// <summary>
    /// Appends the built-in <c>SourceRefFormatter&lt;T&gt;</c>/<c>SinkRefFormatter&lt;T&gt;</c> for every closed
    /// <c>ISourceRef&lt;T&gt;</c>/<c>ISinkRef&lt;T&gt;</c> the message's fields mention (directly, or as a collection
    /// element, dictionary key or value, or option/nullable position), exactly as if the message carried the matching
    /// <c>[AkkaMessageFormatter]</c>. They go after the declared message formatters, so a declared formatter for the same
    /// target wins; a serializer-level registration wins over both (see <see cref="FindFormatter"/>).
    /// </summary>
    private static ImmutableArray<FormatterInfo> AddBuiltInStreamRefFormatters(
        ImmutableArray<FormatterInfo> declared,
        List<ISymbol> fieldSymbols,
        KnownTypes knownTypes,
        Compilation compilation)
    {
        if (knownTypes.SourceRefOfT == null && knownTypes.SinkRefOfT == null)
            return declared;

        ImmutableArray<FormatterInfo>.Builder? builtIn = null;
        HashSet<TypeKey>? seen = null;
        foreach (var member in fieldSymbols)
            CollectBuiltInStreamRefFormatters(GetMemberType(member), knownTypes, compilation, declared, ref seen, ref builtIn);

        if (builtIn == null)
            return declared;

        return declared.IsDefaultOrEmpty ? builtIn.ToImmutable() : declared.AddRange(builtIn);
    }

    private static void CollectBuiltInStreamRefFormatters(
        ITypeSymbol type,
        KnownTypes knownTypes,
        Compilation compilation,
        ImmutableArray<FormatterInfo> declared,
        ref HashSet<TypeKey>? seen,
        ref ImmutableArray<FormatterInfo>.Builder? builtIn)
    {
        if (type is IArrayTypeSymbol array)
        {
            CollectBuiltInStreamRefFormatters(array.ElementType, knownTypes, compilation, declared, ref seen, ref builtIn);
            return;
        }

        if (type is not INamedTypeSymbol { IsGenericType: true } named)
            return;

        var definition = named.OriginalDefinition;
        var formatterDefinition = SymbolEqualityComparer.Default.Equals(definition, knownTypes.SourceRefOfT)
            ? knownTypes.SourceRefFormatterOfT
            : SymbolEqualityComparer.Default.Equals(definition, knownTypes.SinkRefOfT)
                ? knownTypes.SinkRefFormatterOfT
                : null;

        if (formatterDefinition != null)
        {
            if (!IsFormatterTarget(named))
                return;

            var targetKey = TypeKey.FromFormatterSymbol(named);
            if (seen == null)
            {
                seen = new HashSet<TypeKey>();
                if (!declared.IsDefaultOrEmpty)
                    seen.UnionWith(declared.Select(f => f.TargetTypeKey));
            }

            if (!seen.Add(targetKey))
                return;

            var formatter = formatterDefinition.Construct(named.TypeArguments[0]);
            builtIn ??= ImmutableArray.CreateBuilder<FormatterInfo>();
            builtIn.Add(new FormatterInfo
            {
                TargetTypeKey = targetKey,
                IsTargetValueType = false,
                FormatterTypeKey = TypeKey.FromFormatterSymbol(formatter),
                IsAbstract = formatter.IsAbstract,
                CtorKind = GetFormatterCtorKind(formatter, knownTypes.ExtendedActorSystem),
                IsTargetSupported = true,
                IsAccessible = IsFormatterTypeNameable(formatter, compilation, compilation.Assembly) && IsFormatterTypeNameable(named, compilation, compilation.Assembly),
                IsMessageDefault = true
            });
            return;
        }

        foreach (var argument in named.TypeArguments)
            CollectBuiltInStreamRefFormatters(argument, knownTypes, compilation, declared, ref seen, ref builtIn);
    }

    private static bool IsFormatterTarget(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: not TypeKind.Error, IsUnboundGenericType: false, SpecialType: not SpecialType.System_Object } named
        && !IsNullableValueType(named)
        && (!named.IsGenericType || IsFullyClosed(named));

    private static bool IsFormatterTypeNameable(ITypeSymbol type, Compilation compilation, ISymbol within)
    {
        if (type is IArrayTypeSymbol array)
            return IsFormatterTypeNameable(array.ElementType, compilation, within);

        if (type is not INamedTypeSymbol { IsFileLocal: false } named || !compilation.IsSymbolAccessibleWithin(named, within))
            return false;

        // Emission uses a global-qualified name. An extern-alias-only or ambiguous type cannot be
        // named that way, even when the original attribute was able to use it.
        var definition = named.OriginalDefinition;
        var metadataName = TypeKey.FromSymbol(definition, includeDisplayName: false).MetadataName;
        if (!SymbolEqualityComparer.Default.Equals(definition, compilation.GetTypeByMetadataName(metadataName)))
            return false;

        return (named.ContainingType == null || IsFormatterTypeNameable(named.ContainingType, compilation, within))
            && named.TypeArguments.All(argument => IsFormatterTypeNameable(argument, compilation, within));
    }

    private static FormatterCtorKind GetFormatterCtorKind(INamedTypeSymbol formatterType, INamedTypeSymbol? extendedActorSystemType,
        INamedTypeSymbol? serializerType = null)
    {
        var hasParameterlessCtor = false;
        var hasSystemCtor = false;
        foreach (var ctor in formatterType.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility != Accessibility.Public)
                continue;

            if (ctor.Parameters.Length == 0)
                hasParameterlessCtor = true;
            else if (ctor.Parameters.Length == 1 && serializerType != null &&
                     SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, serializerType))
                return FormatterCtorKind.Serializer;
            else if (ctor.Parameters.Length == 1 && extendedActorSystemType != null &&
                     SymbolEqualityComparer.Default.Equals(ctor.Parameters[0].Type, extendedActorSystemType))
                hasSystemCtor = true;
        }

        // Prefer the ExtendedActorSystem constructor when both are present: the generated
        // serializer always has the system in hand, and system context (transport addresses,
        // provider state) is why a formatter declares that constructor in the first place.
        if (hasSystemCtor)
            return FormatterCtorKind.System;

        return hasParameterlessCtor ? FormatterCtorKind.Parameterless : FormatterCtorKind.None;
    }

    private static ExtractedMessage ExtractMessage(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var symbol = (INamedTypeSymbol)context.TargetSymbol;
        var attribute = context.Attributes[0];
        var compilation = context.SemanticModel.Compilation;
        var knownTypes = GetKnownTypes(compilation);
        var manifest = string.Empty;
        var allowEmpty = false;
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "Manifest" && argument.Value.Value is string value)
                manifest = value;
            else if (argument.Key == "AllowEmpty" && argument.Value.Value is bool allowEmptyValue)
                allowEmpty = allowEmptyValue;
        }

        // A top-level C# union needs its own manifest, separate from its cases. Keyed on syntax
        // so a hand-written [AkkaSerializable] struct implementing IUnion keeps its own schema.
        if (context.TargetNode is not (ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax) && string.IsNullOrWhiteSpace(manifest))
        {
            var unionKey = TypeKey.FromSymbol(symbol);
            var unionLocations = ImmutableArray.CreateBuilder<LocationEntry>();
            AddLocationEntry(unionLocations, new LocationKey(unionKey, string.Empty), FirstLocationOrNull(symbol.Locations));
            var unionDiagnostic = new DiagnosticSpec(DiagnosticKey.SerializableOnCSharpUnion, new LocationKey(unionKey, string.Empty),
                ToDisplayName(GetFullyQualifiedTypeName(symbol)));
            return new ExtractedMessage(null, new LocationBag(unionLocations.ToImmutable()), ImmutableArray.Create(unionDiagnostic));
        }

        // A generic [AkkaSerializable] DEFINITION is never a message itself -- a source generator
        // cannot reify an open generic. Only its registered closed constructions serialize
        // ([AkkaSerializerIncludes<T>], AKKASG020/022). Extract it as a flagged placeholder
        // carrying its protocols (for the AKKASG022 check) but no fields: a T-typed field would map
        // as Unsupported and produce a misleading AKKASG003 against the definition.
        if (symbol.IsGenericType)
        {
            var definitionKey = BuildGenericDefinitionKey(symbol);
            var definitionInfo = new MessageInfo
            {
                SimpleName = symbol.Name,
                Key = definitionKey,
                Manifest = manifest,
                Fields = ImmutableArray<FieldInfo>.Empty,
                Protocols = GetProtocolNames(symbol),
                AllowEmpty = true,
                IsGenericDefinition = true,
                DefinitionFullName = GetFullyQualifiedTypeName(symbol),
                InvalidFields = ImmutableArray<InvalidFieldInfo>.Empty,
                ConstructionPlan = ConstructionPlan.Empty
            };

            var declarationLocations = ImmutableArray.CreateBuilder<LocationEntry>();
            AddLocationEntry(declarationLocations, new LocationKey(definitionKey, string.Empty), FirstLocationOrNull(symbol.Locations));
            var declarationDiagnostics = IsDeclaredAsUnion(symbol)
                ? ImmutableArray<DiagnosticSpec>.Empty
                : ExtractDeclarationDiagnostics(symbol, definitionKey, allowEmpty, knownTypes, compilation, declarationLocations);
            return new ExtractedMessage(definitionInfo, new LocationBag(declarationLocations.ToImmutable()), declarationDiagnostics);
        }

        var key = TypeKey.FromSymbol(symbol);

        // Field-level location capture is INLINED into ExtractMessageCore's own property walk (see
        // this file's own header comment for why a second full re-walk here would be wasteful); only
        // the type's own declaration entry is added here, once, up front.
        var locationEntries = ImmutableArray.CreateBuilder<LocationEntry>();
        AddLocationEntry(locationEntries, new LocationKey(key, string.Empty), FirstLocationOrNull(symbol.Locations));
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticSpec>();
        var info = ExtractMessageCore(symbol, key, manifest, allowEmpty, knownTypes, compilation,
            definitionFullName: string.Empty, locationEntries, diagnostics);
        diagnostics.AddRange(ValidateMessageShape(info.Key, new LocationKey(info.Key, string.Empty),
            info.Fields.Select(field => field.Index), info.AllowEmpty, info.InaccessibleReason, info.InvalidFields));
        return new ExtractedMessage(info, new LocationBag(locationEntries.ToImmutable()), diagnostics.ToImmutable());
    }

    private static ImmutableArray<DiagnosticSpec> ExtractDeclarationDiagnostics(
        INamedTypeSymbol symbol, TypeKey key, bool allowEmpty, KnownTypes knownTypes, Compilation compilation,
        ImmutableArray<LocationEntry>.Builder locations)
    {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticSpec>();
        var indices = new List<int>();
        var invalidFields = ImmutableArray.CreateBuilder<InvalidFieldInfo>();
        var inheritedMembers = new List<ISymbol>();
        foreach (var member in GetFieldCandidateMembers(symbol, knownTypes))
        {
            var attribute = GetFieldAttribute(member, knownTypes, out var annotated);
            if (attribute == null)
            {
                // Only members the type itself declares warn when unannotated (AKKASG046).
                if (!IsInheritedMember(member, symbol))
                    AddOmittedMemberDiagnostic(member, key, locations, diagnostics);
                AddHidesAnnotatedMemberDiagnostic(member, symbol, key, knownTypes, locations, diagnostics);
                continue;
            }
            if (attribute.ConstructorArguments.Length != 1)
                continue;

            var name = GetMemberName(member);
            AddLocationEntry(locations, new LocationKey(key, name), GetMemberReportLocation(member, symbol));
            AddRedeclaredAnnotatedDiagnostic(member, key, knownTypes, diagnostics);
            AddNonPublicFieldDiagnostic(member, symbol, key, diagnostics);
            var invalidReason = GetInvalidFieldReason(member, compilation);
            if (invalidReason.Length > 0)
                invalidFields.Add(new InvalidFieldInfo(name, invalidReason));
            else
            {
                indices.Add((int)attribute.ConstructorArguments[0].Value!);
                if (IsInheritedMember(annotated!, symbol))
                    inheritedMembers.Add(annotated!);
            }
        }

        AddInheritedMembersDiagnostic(inheritedMembers, key, diagnostics);
        diagnostics.AddRange(ValidateMessageShape(key, new LocationKey(key, string.Empty), indices, allowEmpty,
            DescribeInaccessibleDeclaration(symbol), invalidFields.ToImmutable()));
        return diagnostics.ToImmutable();
    }

    private static void AddNonPublicFieldDiagnostic(
        ISymbol member, INamedTypeSymbol symbol, TypeKey key, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        var reader = member is IPropertySymbol property ? property.GetMethod : member;
        // Private and protected members are already AKKASG028 errors.
        if (reader is null || reader.IsStatic || reader.DeclaredAccessibility is not (Accessibility.Internal or Accessibility.ProtectedOrInternal)
            || member is IFieldSymbol { AssociatedSymbol: not null })
            return;

        for (var type = symbol; type != null; type = type.ContainingType)
        {
            if (type.DeclaredAccessibility != Accessibility.Public)
                return;
        }

        diagnostics.Add(new DiagnosticSpec(DiagnosticKey.FieldNotPublic, new LocationKey(key, GetMemberName(member)),
            GetMemberName(member), ToDisplayName(key.DisplayName ?? string.Empty)));
    }

    /// <summary>
    /// AKKASG055: <paramref name="member"/> carries its own <c>[AkkaField]</c> and re-declares a
    /// member of a base type that is annotated too.
    /// </summary>
    private static void AddRedeclaredAnnotatedDiagnostic(
        ISymbol member, TypeKey key, KnownTypes knownTypes, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (FindFieldAttribute(member, knownTypes) == null || FindAnnotatedHiddenMember(member, knownTypes) is not { } hiddenMember)
            return;

        diagnostics.Add(new DiagnosticSpec(DiagnosticKey.RedeclaredAnnotatedMember,
            new LocationKey(key, GetMemberName(member)), GetMemberName(member), ToDisplayName(key.DisplayName),
            hiddenMember.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
    }

    /// <summary>
    /// AKKASG057: an unannotated <c>new</c> member hides an annotated base member of the same name, so
    /// the base member (and its data) silently drops out of the message.
    /// </summary>
    private static void AddHidesAnnotatedMemberDiagnostic(
        ISymbol member, INamedTypeSymbol type, TypeKey key, KnownTypes knownTypes,
        ImmutableArray<LocationEntry>.Builder locations, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (member.IsOverride || member is IPropertySymbol { IsIndexer: true }
            || FindAnnotatedHiddenMember(member, knownTypes) is not { } hiddenMember)
            return;

        var name = GetMemberName(member);
        AddLocationEntry(locations, new LocationKey(key, name), GetMemberReportLocation(member, type));
        diagnostics.Add(new DiagnosticSpec(DiagnosticKey.HidesAnnotatedMember, new LocationKey(key, name),
            name, ToDisplayName(key.DisplayName), hiddenMember.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)));
    }

    /// <summary>
    /// TEMPORARY (remove before the 1.6 release candidate): one AKKASG056 for the derived type,
    /// listing every inherited <c>[AkkaField]</c> member now serialized, grouped by declaring type.
    /// Reported at the type's declaration.
    /// </summary>
    private static void AddInheritedMembersDiagnostic(
        List<ISymbol> inheritedMembers, TypeKey key, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (inheritedMembers.Count == 0)
            return;

        var groups = new List<(string Type, List<string> Names)>();
        foreach (var member in inheritedMembers)
        {
            var declaringType = member.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            var group = groups.FindIndex(g => g.Type == declaringType);
            if (group < 0)
            {
                groups.Add((declaringType, new List<string> { member.Name }));
            }
            else
            {
                groups[group].Names.Add(member.Name);
            }
        }

        var summary = string.Join("; ", groups.Select(g => g.Type + ": " + string.Join(", ", g.Names)));
        diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InheritedFieldMembersSerialized,
            new LocationKey(key, string.Empty), ToDisplayName(key.DisplayName), summary));
    }

    private static void AddOmittedMemberDiagnostic(
        ISymbol member, TypeKey key, ImmutableArray<LocationEntry>.Builder locations,
        ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (member is IFieldSymbol field)
        {
            // A public instance field is stored state exactly like an auto-property.
            if (field.IsStatic || field.DeclaredAccessibility != Accessibility.Public)
                return;
            var fieldAt = new LocationKey(key, field.Name);
            AddLocationEntry(locations, fieldAt, FirstLocationOrNull(field.Locations));
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.PropertyNotSerialized, fieldAt, field.Name, ToDisplayName(key.DisplayName)));
            return;
        }

        var property = (IPropertySymbol)member;
        if (property.IsStatic || property.IsIndexer || property.IsAbstract || property.GetMethod?.IsExtern == true
            || property.DeclaredAccessibility != Accessibility.Public)
            return;
        var implementation = property.PartialImplementationPart ?? property;
        var hasStorage = implementation.DeclaringSyntaxReferences.Any(reference => reference.GetSyntax() switch
        {
            ParameterSyntax => true,
            PropertyDeclarationSyntax declaration => declaration.AccessorList?.Accessors.Any(accessor =>
                accessor.IsKind(SyntaxKind.GetAccessorDeclaration) && accessor.Body == null && accessor.ExpressionBody == null) == true,
            _ => false
        });
        if (!hasStorage)
            return;

        var at = new LocationKey(key, property.Name);
        AddLocationEntry(locations, at, FirstLocationOrNull(property.Locations));
        diagnostics.Add(new DiagnosticSpec(DiagnosticKey.PropertyNotSerialized, at, property.Name, ToDisplayName(key.DisplayName)));
    }

    /// <summary>
    /// The members that can carry <c>[AkkaField]</c>: every property and every explicitly declared
    /// field. A property's compiler-generated backing field is skipped unless it carries
    /// <c>[AkkaField]</c> itself (<c>[field: AkkaField]</c>), so AKKASG028 can report it. For a class
    /// the walk continues up the base chain (stopping at <c>object</c>), most-derived declaration
    /// first, so state kept in a base class -- including one from a referenced assembly -- is part
    /// of the derived message. A base member whose name a more-derived type re-declares (<c>new</c>
    /// or <c>override</c>) is hidden and not yielded; the re-declaring member stands in for it (see
    /// <see cref="GetFieldAttribute"/>). A struct has no base chain to walk.
    /// </summary>
    private static IEnumerable<ISymbol> GetFieldCandidateMembers(INamedTypeSymbol type, KnownTypes knownTypes)
    {
        HashSet<string>? hiddenNames = null;
        var current = type;
        while (current != null && current.SpecialType != SpecialType.System_Object)
        {
            var levelNames = current.BaseType != null && current.BaseType.SpecialType != SpecialType.System_Object
                ? new List<string>()
                : null;
            foreach (var member in current.GetMembers())
            {
                if (!IsCandidateMember(member, knownTypes))
                    continue;
                if (member is IPropertySymbol { IsIndexer: true })
                {
                    yield return member;
                    continue;
                }
                var name = GetMemberName(member);
                if (hiddenNames != null && hiddenNames.Contains(name))
                    continue;

                levelNames?.Add(name);
                yield return member;
            }

            if (type.TypeKind != TypeKind.Class || levelNames == null)
                yield break;

            hiddenNames ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in levelNames)
                hiddenNames.Add(name);
            current = current.BaseType;
        }
    }

    /// <summary>Whether <paramref name="member"/> is declared on a base type of <paramref name="type"/> rather than on <paramref name="type"/> itself.</summary>
    private static bool IsInheritedMember(ISymbol member, INamedTypeSymbol type)
        => !SymbolEqualityComparer.Default.Equals(member.ContainingType.OriginalDefinition, type.OriginalDefinition);

    /// <summary>
    /// The <c>[AkkaField]</c> applied to <paramref name="member"/>. An <c>override</c> property that
    /// carries none inherits the annotation of the virtual member it overrides (the getter is
    /// dispatched virtually, so the base annotation describes the same value).
    /// <paramref name="annotated"/> is the symbol that carries the attribute: <paramref name="member"/>
    /// itself, or the base member an override borrowed it from (so it counts as inherited for AKKASG056).
    /// </summary>
    private static AttributeData? GetFieldAttribute(ISymbol member, KnownTypes knownTypes, out ISymbol? annotated)
    {
        annotated = member;
        var attribute = FindFieldAttribute(member, knownTypes);
        if (attribute != null)
            return attribute;
        for (var overridden = (member as IPropertySymbol)?.OverriddenProperty; overridden != null; overridden = overridden.OverriddenProperty)
        {
            attribute = FindFieldAttribute(overridden, knownTypes);
            if (attribute != null)
            {
                annotated = overridden;
                return attribute;
            }
        }

        annotated = null;
        return null;
    }

    private static AttributeData? FindFieldAttribute(ISymbol member, KnownTypes knownTypes)
    {
        foreach (var attribute in member.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, knownTypes.FieldAttribute))
                return attribute;
        }

        return null;
    }

    /// <summary>
    /// A same-named member declared on a base type of <paramref name="member"/>'s own type that also
    /// carries <c>[AkkaField]</c>, or null. A member that re-declares an annotated base member
    /// (<c>new</c> or <c>override</c>) and annotates itself is ambiguous: two indices would claim
    /// one name.
    /// </summary>
    private static ISymbol? FindAnnotatedHiddenMember(ISymbol member, KnownTypes knownTypes)
    {
        for (var baseType = member.ContainingType.BaseType;
             baseType != null && baseType.SpecialType != SpecialType.System_Object;
             baseType = baseType.BaseType)
        {
            foreach (var candidate in baseType.GetMembers(GetMemberName(member)))
            {
                if (IsCandidateMember(candidate, knownTypes) && FindFieldAttribute(candidate, knownTypes) != null)
                    return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// The location a member diagnostic is reported at. A member declared in source reports at its own
    /// declaration (a base member in this compilation included); a member from a referenced assembly
    /// has no source location, so it reports at the derived type's declaration.
    /// </summary>
    private static Location? GetMemberReportLocation(ISymbol member, INamedTypeSymbol type)
    {
        var location = FirstLocationOrNull(GetMemberLocations(member));
        return location is { SourceTree: not null } ? location : FirstLocationOrNull(type.Locations);
    }

    private static bool IsCandidateMember(ISymbol member, KnownTypes knownTypes)
    {
        if (member is IPropertySymbol)
            return true;
        if (member is not IFieldSymbol field)
            return false;
        return field.AssociatedSymbol != null
            ? field.GetAttributes().Any(attr => SymbolEqualityComparer.Default.Equals(attr.AttributeClass, knownTypes.FieldAttribute))
            : !field.IsImplicitlyDeclared;
    }

    private static string GetMemberName(ISymbol member)
        => member is IFieldSymbol { AssociatedSymbol: { } associated } ? associated.Name : member.Name;

    private static ImmutableArray<Location> GetMemberLocations(ISymbol member)
        => member is IFieldSymbol { AssociatedSymbol: { } associated } ? associated.Locations : member.Locations;

    private static ITypeSymbol GetMemberType(ISymbol member)
        => member is IFieldSymbol field ? field.Type : ((IPropertySymbol)member).Type;

    private static readonly SymbolDisplayFormat AnnotatedTypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly SymbolDisplayFormat UnqualifiedGenericsFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGenericsOptions(SymbolDisplayGenericsOptions.None);

    /// <summary>
    /// A field's or collection element's type as written in source, keeping nullable annotations on NESTED type arguments
    /// (<c>List&lt;string?&gt;</c>) so a read local passed to the constructor matches its parameter
    /// (CS8620 otherwise). The top level carries no <c>?</c> (emission adds it where the field is
    /// nullable, and it must not be doubled), and neither does a dictionary KEY at any depth:
    /// <c>Dictionary&lt;string?, T&gt;</c> breaks TKey's notnull constraint (CS8714).
    /// </summary>
    private static string GetAnnotatedTypeName(ITypeSymbol type) => RenderAnnotated(type, annotate: false);

    private static string RenderAnnotated(ITypeSymbol type, bool annotate)
    {
        if (type is INamedTypeSymbol { IsTupleType: true } tuple)
            return "global::System.ValueTuple<"
                + string.Join(", ", (tuple.TupleUnderlyingType ?? tuple).TypeArguments.Select(argument => RenderAnnotated(argument, annotate: true))) + ">";

        var suffix = annotate && type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated ? "?" : string.Empty;
        switch (type)
        {
            case IArrayTypeSymbol { Rank: 1 } array:
                return RenderAnnotated(array.ElementType, annotate: true) + "[]" + suffix;
            case INamedTypeSymbol { IsGenericType: true, IsTupleType: false } named
                when named.ContainingType is null || !named.ContainingType.IsGenericType:
            {
                if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                    return RenderAnnotated(named.TypeArguments[0], annotate: true) + "?";

                // The first argument of a two-argument *Dictionary is the key.
                var hasKey = named.TypeArguments.Length == 2 && named.Name.EndsWith("Dictionary", StringComparison.Ordinal);
                var arguments = new string[named.TypeArguments.Length];
                for (var i = 0; i < arguments.Length; i++)
                    arguments[i] = RenderAnnotated(named.TypeArguments[i], annotate: !(hasKey && i == 0));

                return named.ToDisplayString(UnqualifiedGenericsFormat) + "<" + string.Join(", ", arguments) + ">" + suffix;
            }
            default:
                return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + suffix;
        }
    }

    /// <summary>
    /// <see cref="GetAnnotatedTypeName"/>, except for a union or an included closed generic: those are
    /// identified by (and share generated helpers under) their unannotated name, so
    /// <c>IEvt&lt;string?&gt;</c> and <c>IEvt&lt;string&gt;</c> stay one helper. Their nullable type
    /// arguments live on <see cref="TypeMapping.AnnotatedTypeName"/> instead, and the emitter bridges to the
    /// shared helper with a null-forgiving <c>!</c> (no duplicate helpers).
    /// </summary>
    private static string GetMappedTypeName(ITypeSymbol type, TypeMapping mapping)
        => mapping.Kind == FieldKind.Union || (mapping.Kind == FieldKind.Object && mapping.IsGenericConstruction)
            ? type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            : GetAnnotatedTypeName(type);

    // An option's own type is written out in full (Option<List<string?>>), with its top level kept.
    private static string GetOptionTypeName(ITypeSymbol optionType) => RenderAnnotated(optionType, annotate: true);

    private static NullableAnnotation GetMemberNullableAnnotation(ISymbol member)
        => member is IFieldSymbol field ? field.NullableAnnotation : ((IPropertySymbol)member).NullableAnnotation;

    private static string GetInvalidFieldReason(ISymbol member, Compilation? compilation)
    {
        if (member is IFieldSymbol field)
        {
            if (field.AssociatedSymbol != null)
                return "has [AkkaField] on its compiler-generated backing field; use [property: AkkaField]";
            if (field.IsStatic)
                return "is static; [AkkaField] requires an instance property or field";
            return IsMemberAccessibleFromGeneratedCode(field.DeclaredAccessibility, field, compilation)
                ? string.Empty
                : "is not accessible to the generated serializer";
        }

        var property = (IPropertySymbol)member;
        if (property.IsStatic)
            return "is static; [AkkaField] requires an instance property or field";
        return property.GetMethod == null || !IsMemberAccessibleFromGeneratedCode(property.GetMethod.DeclaredAccessibility, property.GetMethod, compilation)
            ? "has no accessible getter"
            : string.Empty;
    }

    /// <summary>
    /// The key for a generic <c>[AkkaSerializable]</c> DEFINITION placeholder (e.g. <c>Wrapper&lt;T&gt;</c>
    /// itself, as opposed to one of its registered closed constructions). This placeholder is never
    /// stored in any message dictionary (<see cref="ResolveSerializerMessages"/> excludes every
    /// <see cref="MessageInfo.IsGenericDefinition"/> entry), so its <see cref="TypeKey.MetadataName"/>/
    /// <see cref="TypeKey.TypeArguments"/> are never actually looked up against -- what DOES matter is
    /// that its <see cref="TypeKey.DisplayName"/> keeps rendering the same ARITY-LESS text
    /// <see cref="GetFullyQualifiedTypeName"/> has always produced for it (e.g. "Wrapper", never
    /// "Wrapper&lt;T&gt;"), since <see cref="MessageInfo.FullyQualifiedName"/> is compared against
    /// <see cref="MessageInfo.DefinitionFullName"/> (AKKASG022's registration-coverage check) and
    /// rendered directly into AKKASG037's message text -- both of which predate this key entirely.
    /// A plain <see cref="TypeKey.FromSymbol"/> would instead render the type-parameter list (e.g.
    /// "Wrapper&lt;T&gt;"), since <c>ToDisplayString</c> shows a generic type DEFINITION's own type
    /// parameters.
    /// </summary>
    private static TypeKey BuildGenericDefinitionKey(INamedTypeSymbol symbol)
    {
        var key = TypeKey.FromSymbol(symbol);
        return new TypeKey(key.MetadataName, key.TypeArguments, GetFullyQualifiedTypeName(symbol));
    }

    /// <summary>
    /// Test-only entry point: extracts a <see cref="MessageInfo"/> straight from a symbol and its
    /// <see cref="Compilation"/>, with no <see cref="GeneratorAttributeSyntaxContext"/> syntax hook
    /// to drive it. Mirrors <see cref="ExtractMessage"/>'s attribute-argument handling exactly (the
    /// [AkkaSerializable] Manifest/AllowEmpty named-argument read and the generic-definition
    /// placeholder branch) -- the only extraction logic this duplicates is the small read of those
    /// named arguments, which <see cref="ExtractMessage"/> can only obtain from
    /// <see cref="GeneratorAttributeSyntaxContext.Attributes"/>, something this overload has no
    /// syntax context to supply the equivalent of. Everything else delegates to the same, unmodified
    /// <see cref="ExtractMessageCore"/> routine the real pipeline uses.
    /// </summary>
    internal static MessageInfo? ParseMessageForTests(INamedTypeSymbol type, Compilation compilation)
    {
        var serializableAttributeType = compilation.GetTypeByMetadataName(SerializableAttributeFullName);
        var attribute = type.GetAttributes()
            .FirstOrDefault(attr => SymbolEqualityComparer.Default.Equals(attr.AttributeClass, serializableAttributeType));
        if (attribute == null)
            return null;

        var knownTypes = GetKnownTypes(compilation);
        var manifest = string.Empty;
        var allowEmpty = false;
        foreach (var argument in attribute.NamedArguments)
        {
            if (argument.Key == "Manifest" && argument.Value.Value is string value)
                manifest = value;
            else if (argument.Key == "AllowEmpty" && argument.Value.Value is bool allowEmptyValue)
                allowEmpty = allowEmptyValue;
        }

        if (type.IsGenericType)
        {
            return new MessageInfo
            {
                SimpleName = type.Name,
                Key = BuildGenericDefinitionKey(type),
                Manifest = manifest,
                Fields = ImmutableArray<FieldInfo>.Empty,
                Protocols = GetProtocolNames(type),
                AllowEmpty = true,
                IsGenericDefinition = true,
                DefinitionFullName = GetFullyQualifiedTypeName(type),
                InvalidFields = ImmutableArray<InvalidFieldInfo>.Empty,
                ConstructionPlan = ConstructionPlan.Empty
            };
        }

        return ExtractMessageCore(type, TypeKey.FromSymbol(type), manifest, allowEmpty, knownTypes, compilation, definitionFullName: string.Empty);
    }

    /// <summary>
    /// Builds the <see cref="MessageInfo"/> for a concrete serializable type: either an ordinary
    /// non-generic <c>[AkkaSerializable]</c> declaration or a registered closed generic
    /// construction. For a closed construction, <see cref="INamedTypeSymbol.GetMembers"/> returns
    /// SUBSTITUTED members -- a property declared as <c>T Payload</c> surfaces here with its
    /// concrete type argument -- so ordinary field inference applies with no type-parameter
    /// special-casing.
    /// </summary>
    private static MessageInfo ExtractMessageCore(
        INamedTypeSymbol symbol,
        TypeKey key,
        string manifest,
        bool allowEmpty,
        KnownTypes knownTypes,
        Compilation compilation,
        string definitionFullName,
        ImmutableArray<LocationEntry>.Builder? locationEntries = null,
        ImmutableArray<DiagnosticSpec>.Builder? declarationDiagnostics = null)
    {
        var formatters = ExtractFormatters(symbol, knownTypes.MessageFormatterAttribute,
            knownTypes.ExtendedActorSystem, compilation, isMessageDefault: true);
        if (IsFSharpUnion(symbol))
            return ExtractFSharpUnion(symbol, key, manifest, knownTypes, definitionFullName, formatters);

        if (IsDeclaredAsUnion(symbol))
        {
            var unionField = new FieldInfo
            {
                Index = 0,
                Name = string.Empty,
                TypeFullName = key.DisplayName ?? string.Empty,
                Mapping = new TypeMapping(FieldKind.Union, key) { IsValueType = true },
                IsNullable = false,
                UnionMembers = ExtractCSharpUnionCases(symbol, knownTypes)
            };
            return new MessageInfo
            {
                SimpleName = symbol.Name,
                Key = key,
                Manifest = manifest,
                Fields = ImmutableArray.Create(unionField),
                Protocols = GetProtocolNames(symbol),
                AllowEmpty = true,
                InvalidFields = ImmutableArray<InvalidFieldInfo>.Empty,
                ConstructionPlan = ConstructionPlan.Empty,
                DefinitionFullName = definitionFullName,
                IsSealed = true,
                IsValueType = true,
                ForeignAssemblyName = GetForeignAssemblyName(symbol, knownTypes),
                InaccessibleReason = DescribeInaccessibleDeclaration(symbol),
                Formatters = formatters,
                WitnessBaseTypes = GetWitnessBaseTypes(symbol, compilation)
            };
        }

        var fields = new List<FieldInfo>();
        var fieldSymbols = new List<ISymbol>();
        var invalidFields = ImmutableArray.CreateBuilder<InvalidFieldInfo>();
        var inheritedMembers = new List<ISymbol>();
        foreach (var member in GetFieldCandidateMembers(symbol, knownTypes))
        {
            var fieldAttribute = GetFieldAttribute(member, knownTypes, out var annotated);
            if (fieldAttribute == null)
            {
                // AKKASG046 covers only what the type itself declares; a base member is its own type's business.
                if (!IsInheritedMember(member, symbol) && locationEntries != null && declarationDiagnostics != null)
                    AddOmittedMemberDiagnostic(member, key, locationEntries, declarationDiagnostics);
                if (locationEntries != null && declarationDiagnostics != null)
                    AddHidesAnnotatedMemberDiagnostic(member, symbol, key, knownTypes, locationEntries, declarationDiagnostics);
                continue;
            }
            if (fieldAttribute.ConstructorArguments.Length != 1)
                continue;

            // S6 "locations": captured here, reusing the SAME [AkkaField] check above instead of a
            // second GetAttributes() walk over every property -- see this file's own header comment.
            // Every [AkkaField] property gets an entry, valid or structurally invalid alike (the
            // static/getter checks below can still reject it), so AKKASG028 always finds its site.
            // For a closed generic construction's SUBSTITUTED member, Locations still resolves back
            // to the GENERIC DEFINITION's own declared property -- the right site, since the
            // construction itself has no separate syntax. An inherited member from a referenced
            // assembly has no source site, so it reports at the derived type.
            if (locationEntries != null)
                AddLocationEntry(locationEntries, new LocationKey(key, GetMemberName(member)), GetMemberReportLocation(member, symbol));

            // Re-declaring (new/override) a member that is itself annotated is ambiguous: report it
            // and carry on with the most-derived declaration.
            if (declarationDiagnostics != null)
            {
                AddRedeclaredAnnotatedDiagnostic(member, key, knownTypes, declarationDiagnostics);
                AddNonPublicFieldDiagnostic(member, symbol, key, declarationDiagnostics);
            }

            // A static or getter-inaccessible [AkkaField] property can never be read by the
            // generated Write path (`message.Property`) -- record it as invalid (AKKASG028) instead
            // of emitting uncompilable code, and exclude it from both ordinary field extraction and
            // constructor selection below.
            var invalidReason = GetInvalidFieldReason(member, compilation);
            if (invalidReason.Length > 0)
            {
                invalidFields.Add(new InvalidFieldInfo(GetMemberName(member), invalidReason));
                continue;
            }

            if (declarationDiagnostics != null && IsInheritedMember(annotated!, symbol))
                inheritedMembers.Add(annotated!);

            var index = (int)fieldAttribute.ConstructorArguments[0].Value!;
            fields.Add(ExtractField(member, index, knownTypes));
            fieldSymbols.Add(member);
        }

        if (declarationDiagnostics != null)
            AddInheritedMembersDiagnostic(inheritedMembers, key, declarationDiagnostics);

        var constructionPlan = SelectConstructor(symbol, fields, fieldSymbols, compilation);
        formatters = AddBuiltInStreamRefFormatters(formatters, fieldSymbols, knownTypes, compilation);

        return new MessageInfo
        {
            SimpleName = symbol.Name,
            Key = key,
            Manifest = manifest,
            Fields = fields.OrderBy(f => f.Index).ToImmutableArray(),
            Protocols = GetProtocolNames(symbol),
            AllowEmpty = allowEmpty,
            InvalidFields = invalidFields.ToImmutable(),
            ConstructionPlan = constructionPlan,
            IsGenericDefinition = false,
            DefinitionFullName = definitionFullName,
            IsSealed = symbol.IsSealed || symbol.TypeKind == TypeKind.Struct,
            IsAbstract = symbol.IsAbstract,
            IsValueType = symbol.IsValueType,
            ForeignAssemblyName = GetForeignAssemblyName(symbol, knownTypes),
            BaseTypeNames = GetBaseTypeNames(symbol),
            InaccessibleReason = DescribeInaccessibleDeclaration(symbol),
            Formatters = formatters,
            WitnessBaseTypes = GetWitnessBaseTypes(symbol, compilation)
        };
    }

    private static ImmutableArray<string> GetWitnessBaseTypes(INamedTypeSymbol symbol, Compilation compilation)
        => GetLocalHierarchyTypes(symbol, compilation)
            .Select(type => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))
            .ToImmutableArray();

    private static IEnumerable<INamedTypeSymbol> GetLocalHierarchyTypes(INamedTypeSymbol symbol, Compilation compilation)
    {
        // Local interfaces and abstract bases describe the message hierarchy. Inherited framework
        // types such as IEquatable<T> and System.ValueType are outside that hierarchy.
        foreach (var implemented in symbol.AllInterfaces)
            if (IsLocal(implemented))
                yield return implemented;

        for (var baseType = symbol.BaseType; baseType != null; baseType = baseType.BaseType)
            if (baseType.IsAbstract && IsLocal(baseType))
                yield return baseType;

        // Roslyn can report an unresolved type as belonging to this assembly, but generated code can't name it.
        bool IsLocal(INamedTypeSymbol type)
            => type.TypeKind != TypeKind.Error
                && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, symbol.ContainingAssembly)
                && compilation.IsSymbolAccessibleWithin(type, compilation.Assembly);
    }

    private static FieldInfo ExtractField(ISymbol member, int index, KnownTypes knownTypes)
    {
        var memberType = GetMemberType(member);
        // Akka.Util.Option<T> is written exactly as an optional T (None is nil, Some(v) is what a
        // non-nullable T field writes), so everything below maps the INNER type; the field carries
        // the option type separately (FieldInfo.OptionTypeFullName). An option whose inner type
        // cannot be an optional value (Option<Option<T>>, Option<T?>, Option<object>) is not
        // unwrapped and falls through as an unsupported generic type (AKKASG003).
        var optionInner = TryGetOptionInnerType(memberType, knownTypes);
        var fieldType = optionInner ?? memberType;
        // An unconstrained `T? One` closed over a value type (Box<int>) is plain int, not Nullable<int>:
        // its annotation stays Annotated but only a reference type can honor it.
        var isNullable = optionInner != null
            || (GetMemberNullableAnnotation(member) == NullableAnnotation.Annotated && !memberType.IsValueType)
            || IsNullableValueType(memberType);
        // A property whose static type is `object` (nullable or not), after generic
        // substitution, is always the envelope-payload boundary: the type alone carries that
        // meaning, with no attribute involved.
        var isEnvelopePayload = fieldType.SpecialType == SpecialType.System_Object;
        // Precedence: an `object`-typed field is always the envelope boundary (matching its
        // documented precedence over formatter registrations). A C# 15 union field (TUnion or
        // Nullable<TUnion>) is a union whose cases are the union's own; a Union mapping with
        // IsValueType marks it (see FieldInfo.IsCSharpUnion). A field typed as an open or closed
        // hierarchy base (see IsInferredUnionBase) is a union whose members are resolved later,
        // once per compilation, from every [AkkaSerializable] type that derives from or
        // implements it: an empty UnionMembers on a Union mapping is that "resolve later" signal.
        var unionMembers = ImmutableArray<UnionMemberInfo>.Empty;
        TypeMapping mapping;
        if (isEnvelopePayload)
        {
            mapping = new TypeMapping(FieldKind.EnvelopePayload);
        }
        else if (TryGetCSharpUnionType(fieldType, knownTypes) is { } csharpUnionType)
        {
            unionMembers = ExtractCSharpUnionCases(csharpUnionType, knownTypes);
            mapping = WithFormatterTarget(new TypeMapping(FieldKind.Union, TypeKey.FromSymbol(csharpUnionType))
            {
                IsValueType = true
            }, csharpUnionType);
        }
        else
        {
            mapping = MapType(fieldType, knownTypes);
            if (fieldType is INamedTypeSymbol namedFieldType && IsInferredUnionBase(namedFieldType, mapping, knownTypes))
                mapping = new TypeMapping(FieldKind.Union, TypeKey.FromSymbol(namedFieldType))
                {
                    FormatterTarget = mapping.FormatterTarget
                };

            // A union or included generic is named by its unannotated identity (GetMappedTypeName); keep
            // the annotated text so the call sites can bridge to it.
            if (mapping.Kind == FieldKind.Union || (mapping.Kind == FieldKind.Object && mapping.IsGenericConstruction))
                mapping = mapping.WithAnnotatedTypeName(BridgeName(GetAnnotatedTypeName(fieldType), fieldType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        }

        // Any Option<T>, unwrapped or not: a formatter is the only way to write Option<int?> and the like.
        var optionFormatterTarget = memberType is INamedTypeSymbol { IsGenericType: true } optionNamed
            && SymbolEqualityComparer.Default.Equals(optionNamed.OriginalDefinition, knownTypes.OptionOfT)
            && IsFormatterTarget(optionNamed)
            ? TypeKey.FromFormatterSymbol(optionNamed, includeDisplayName: false)
            : default;

        return new FieldInfo
        {
            Index = index,
            Name = member.Name,
            TypeFullName = GetMappedTypeName(fieldType, mapping),
            Mapping = mapping,
            IsNullable = isNullable,
            UnionMembers = unionMembers,
            OptionTypeFullName = optionInner != null ? GetOptionTypeName(memberType) : string.Empty,
            RejectsNull = optionInner == null
                && memberType.IsReferenceType
                && memberType.TypeKind != TypeKind.TypeParameter
                // A closed generic's substituted member (Wrapper<string>.Payload) is declared as T, whose
                // nullability the closing cannot express, so it is exempt like the open definition.
                && GetMemberType(member.OriginalDefinition).TypeKind != TypeKind.TypeParameter
                && GetMemberNullableAnnotation(member) == NullableAnnotation.NotAnnotated,
            OptionFormatterTarget = optionFormatterTarget
        };
    }

    /// <summary>
    /// Finds why generated code cannot name <paramref name="symbol"/>: it, or a type that contains
    /// it, is declared private, protected, or private protected. The generated serializer is a
    /// separate class that neither nests nor derives from the message, so it needs the whole
    /// declaration chain to be public, internal, or protected internal. Returns an empty string when
    /// the type is nameable. Only a type declared in this compilation can fail here: a
    /// referenced-assembly type reaches ExtractMessageCore only after the AKKASG039 accessibility
    /// check passed.
    /// </summary>
    private static string DescribeInaccessibleDeclaration(INamedTypeSymbol symbol)
    {
        for (INamedTypeSymbol? type = symbol; type != null; type = type.ContainingType)
        {
            if (!IsAccessibleFromGeneratedCode(type.DeclaredAccessibility))
            {
                var accessibility = type.DeclaredAccessibility == Accessibility.ProtectedAndInternal
                    ? "private protected"
                    : type.DeclaredAccessibility.ToString().ToLowerInvariant();
                return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat) + " is " + accessibility;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Fully-qualified display names of every base class (direct and transitive, excluding
    /// <c>object</c>) of <paramref name="symbol"/> -- Decision 21's class-hierarchy counterpart of
    /// <see cref="GetProtocolNames"/>, since a union base can be an abstract or closed
    /// class, and <see cref="ITypeSymbol.AllInterfaces"/> never reports a class. Empty for a struct
    /// (structs have no base class of their own) or a class whose only base is <c>object</c>.
    /// </summary>
    private static ImmutableArray<string> GetBaseTypeNames(INamedTypeSymbol symbol)
    {
        if (symbol.BaseType == null || symbol.BaseType.SpecialType == SpecialType.System_Object)
            return ImmutableArray<string>.Empty;

        var builder = ImmutableArray.CreateBuilder<string>();
        for (var baseType = symbol.BaseType; baseType != null && baseType.SpecialType != SpecialType.System_Object; baseType = baseType.BaseType)
            builder.Add(baseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

        return builder.ToImmutable();
    }

    /// <summary>
    /// Whether a member with this accessibility, declared on the message type, can be referenced
    /// from the generated serializer partial class. The generated class is never nested inside the
    /// message type and never derives from it, so only Public/Internal/ProtectedOrInternal (the
    /// internal-or-protected union, satisfied by same-assembly access) are reachable -- Protected and
    /// PrivateProtected both require a subtype relationship the generated code does not have.
    /// </summary>
    private static bool IsAccessibleFromGeneratedCode(Accessibility accessibility)
    {
        return accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
    }

    /// <summary>
    /// <see cref="IsAccessibleFromGeneratedCode(Accessibility)"/>, additionally requiring that an
    /// internal (or protected internal) member declared in ANOTHER assembly -- an inherited base member
    /// -- is one that assembly shares with this compilation via <c>[InternalsVisibleTo]</c>.
    /// </summary>
    private static bool IsMemberAccessibleFromGeneratedCode(Accessibility accessibility, ISymbol member, Compilation? compilation)
    {
        if (!IsAccessibleFromGeneratedCode(accessibility))
            return false;
        if (accessibility == Accessibility.Public || compilation == null)
            return true;

        var owner = member.ContainingAssembly;
        return owner == null
            || SymbolEqualityComparer.Default.Equals(owner, compilation.Assembly)
            || owner.GivesAccessTo(compilation.Assembly);
    }

    /// <summary>
    /// Selects the constructor used to reconstruct <paramref name="symbol"/> on deserialize and
    /// plans how each valid [AkkaField] property is supplied: as a NAMED constructor argument (when
    /// it maps to a parameter of the chosen constructor) or as an object-initializer assignment
    /// (when it does not, provided it has an accessible 'set'/'init' accessor). See
    /// <see cref="ConstructionPlan"/>. <paramref name="fields"/>/<paramref name="fieldSymbols"/> are
    /// parallel: <c>fieldSymbols[i]</c> is the property backing <c>fields[i]</c>.
    /// </summary>
    private static ConstructionPlan SelectConstructor(
        INamedTypeSymbol symbol,
        IReadOnlyList<FieldInfo> fields,
        IReadOnlyList<ISymbol> fieldSymbols,
        Compilation compilation)
    {
        // A message with no fields that exposes a usable static Instance is never constructed: the
        // read path returns the shared instance, so a private constructor is fine.
        if (fields.Count == 0 && FindSharedInstanceName(symbol, compilation) is { Length: > 0 } sharedInstanceName)
        {
            return new ConstructionPlan(
                ImmutableArray<ConstructorArgumentPlan>.Empty,
                ImmutableArray<string>.Empty,
                ImmutableArray<string>.Empty,
                ImmutableArray<string>.Empty,
                sharedInstanceName);
        }

        var candidates = new List<(IMethodSymbol Ctor, ImmutableArray<ConstructorArgumentPlan> Arguments, ImmutableArray<string> UncoveredDefaulted, int DeclarationOrder)>();
        var declarationOrder = 0;
        foreach (var ctor in symbol.InstanceConstructors)
        {
            var order = declarationOrder++;
            if (!IsAccessibleFromGeneratedCode(ctor.DeclaredAccessibility))
                continue;

            var argumentsBuilder = ImmutableArray.CreateBuilder<ConstructorArgumentPlan>();
            var uncoveredDefaultedBuilder = ImmutableArray.CreateBuilder<string>();
            var eligible = true;
            foreach (var parameter in ctor.Parameters)
            {
                var matchIndex = MatchParameterToFieldIndex(parameter, fields, fieldSymbols, compilation);
                if (matchIndex >= 0)
                {
                    argumentsBuilder.Add(new ConstructorArgumentPlan(
                        parameter.Name,
                        fields[matchIndex].Name,
                        TryGetDefaultLiteral(parameter, fields[matchIndex], fieldSymbols[matchIndex])));
                    continue;
                }

                // A parameter without a default value MUST map to a field, or the constructor
                // cannot reconstruct the type at all -- not eligible. A defaulted, unmapped
                // parameter keeps the constructor eligible but is remembered for AKKASG027: its
                // value silently resets to the default on every deserialize.
                if (!parameter.HasExplicitDefaultValue)
                {
                    eligible = false;
                    break;
                }

                uncoveredDefaultedBuilder.Add(parameter.Name);
            }

            if (!eligible)
                continue;

            candidates.Add((ctor, argumentsBuilder.ToImmutable(), uncoveredDefaultedBuilder.ToImmutable(), order));
        }

        if (candidates.Count == 0)
        {
            return new ConstructionPlan(
                ImmutableArray<ConstructorArgumentPlan>.Empty,
                ImmutableArray<string>.Empty,
                ImmutableArray<string>.Empty,
                ImmutableArray.Create("no accessible constructor maps every non-default parameter to an [AkkaField] property or field by name with an assignable type"));
        }

        // Most field-mapped parameters wins (fewer leftover properties needing initializer
        // assignment); ties break on fewest total parameters, then declaration order, for a
        // deterministic choice across identical-shaped candidates.
        var chosen = candidates
            .OrderByDescending(candidate => candidate.Arguments.Length)
            .ThenBy(candidate => candidate.Ctor.Parameters.Length)
            .ThenBy(candidate => candidate.DeclarationOrder)
            .First();

        var mappedFieldNames = new HashSet<string>(chosen.Arguments.Select(argument => argument.FieldName), StringComparer.Ordinal);
        var initializerFieldNames = ImmutableArray.CreateBuilder<string>();
        var errors = ImmutableArray.CreateBuilder<string>();
        for (var i = 0; i < fields.Count; i++)
        {
            var field = fields[i];
            if (mappedFieldNames.Contains(field.Name))
                continue;

            if (fieldSymbols[i] is IFieldSymbol fieldMember)
            {
                // A mutable field is assigned in the object initializer; a readonly one can only be
                // supplied through a constructor parameter.
                if (fieldMember.IsReadOnly)
                {
                    errors.Add($"field '{field.Name}' is readonly and is not covered by the selected constructor");
                    continue;
                }
            }
            else
            {
                var property = (IPropertySymbol)fieldSymbols[i];
                var hasAccessibleSetter = property.SetMethod != null && IsMemberAccessibleFromGeneratedCode(property.SetMethod.DeclaredAccessibility, property.SetMethod, compilation);
                if (!hasAccessibleSetter)
                {
                    errors.Add($"property '{field.Name}' is not covered by the selected constructor and has no accessible 'set' or 'init' accessor");
                    continue;
                }
            }

            initializerFieldNames.Add(field.Name);
        }

        return new ConstructionPlan(chosen.Arguments, initializerFieldNames.ToImmutable(), chosen.UncoveredDefaulted, errors.ToImmutable());
    }

    /// <summary>
    /// Finds the shared-instance convention member: a static field or static property named
    /// <c>Instance</c>, declared on <paramref name="symbol"/> itself (a base type's member does not
    /// count), whose type is exactly <paramref name="symbol"/>, that the generated serializer can
    /// reach (<see cref="Compilation.IsSymbolAccessibleWithin(ISymbol, ISymbol, ITypeSymbol?)"/>
    /// against the compilation's assembly, so a referenced-assembly type needs a public member or
    /// <c>InternalsVisibleTo</c>) and, for a property, with an accessible getter. A shared instance
    /// must not be replaceable: a field must be <c>readonly</c> and a property must have no setter or
    /// init accessor the generated code can reach (a private setter is fine). A member annotated
    /// nullable (<c>Ping? Instance</c>) is rejected because the generated <c>return</c> would warn
    /// under <c>#nullable enable</c>, and an abstract <paramref name="symbol"/> never qualifies. Returns the member
    /// name, or an empty string when there is none. Works the same for source and metadata symbols.
    /// </summary>
    private static string FindSharedInstanceName(INamedTypeSymbol symbol, Compilation compilation)
    {
        // An abstract type is never the thing a read returns, so it never takes the shortcut.
        if (symbol.IsAbstract)
            return string.Empty;

        foreach (var member in symbol.GetMembers("Instance"))
        {
            if (!member.IsStatic || !compilation.IsSymbolAccessibleWithin(member, compilation.Assembly))
                continue;

            switch (member)
            {
                case IFieldSymbol field when !field.IsImplicitlyDeclared
                                             && field.IsReadOnly
                                             && field.NullableAnnotation != NullableAnnotation.Annotated
                                             && SymbolEqualityComparer.Default.Equals(field.Type, symbol):
                    return field.Name;
                case IPropertySymbol property when property.Parameters.Length == 0
                                                   && property.GetMethod != null
                                                   && (property.SetMethod is null
                                                       || !compilation.IsSymbolAccessibleWithin(property.SetMethod, compilation.Assembly))
                                                   && property.NullableAnnotation != NullableAnnotation.Annotated
                                                   && compilation.IsSymbolAccessibleWithin(property.GetMethod, compilation.Assembly)
                                                   && SymbolEqualityComparer.Default.Equals(property.Type, symbol):
                    return property.Name;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// The C# literal for a constructor parameter's explicit default, or null when the parameter has
    /// none or the default cannot be represented safely (the field then stays required). Only
    /// defaults whose parameter type is the member's own type qualify, so the literal is valid for
    /// the field's local. A <c>null</c> default is ignored: for a nullable field it is the missing-key
    /// behavior already, and for a non-nullable field it would read null into it, so that field stays required.
    /// </summary>
    private static string? TryGetDefaultLiteral(IParameterSymbol parameter, FieldInfo field, ISymbol member)
    {
        if (!parameter.HasExplicitDefaultValue || field.IsOption)
            return null;

        if (!SymbolEqualityComparer.Default.Equals(parameter.Type, GetMemberType(member)))
            return null;

        var literal = FormatDefaultLiteral(parameter.ExplicitDefaultValue, parameter.Type);
        if (literal is null || literal == "null" || (field.IsNullable && literal == "default"))
            return null;

        return literal;
    }

    private static string? FormatDefaultLiteral(object? value, ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            if (value is null)
                return "null";

            type = nullable.TypeArguments[0];
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            var enumType = (INamedTypeSymbol)type;
            var underlying = FormatDefaultLiteral(value, enumType.EnumUnderlyingType!);
            return underlying is null || value is null
                ? null
                : "(" + enumType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")(" + underlying + ")";
        }

        if (value is null)
        {
            if (type.IsReferenceType)
                return "null";

            return type.TypeKind == TypeKind.TypeParameter || type.IsValueType ? "default" : null;
        }

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        switch (value)
        {
            case bool b:
                return b ? "true" : "false";
            case string s:
                return SymbolDisplay.FormatLiteral(s, quote: true);
            case char c:
                return SymbolDisplay.FormatLiteral(c, quote: true);
            case sbyte or byte or short or ushort or int:
                return Convert.ToString(value, invariant);
            case uint u:
                return u.ToString(invariant) + "U";
            case long l:
                return l.ToString(invariant) + "L";
            case ulong ul:
                return ul.ToString(invariant) + "UL";
            case float f:
                if (float.IsNaN(f)) return "global::System.Single.NaN";
                if (float.IsPositiveInfinity(f)) return "global::System.Single.PositiveInfinity";
                if (float.IsNegativeInfinity(f)) return "global::System.Single.NegativeInfinity";
                return f.ToString("G9", invariant) + "F";
            case double d:
                if (double.IsNaN(d)) return "global::System.Double.NaN";
                if (double.IsPositiveInfinity(d)) return "global::System.Double.PositiveInfinity";
                if (double.IsNegativeInfinity(d)) return "global::System.Double.NegativeInfinity";
                return d.ToString("G17", invariant) + "D";
            case decimal m:
                return m.ToString(invariant) + "M";
            default:
                return null;
        }
    }

    /// <summary>
    /// Matches a constructor parameter to a field by name -- ordinal (case-sensitive) first, then a
    /// UNIQUE case-insensitive match; an ambiguous case-insensitive match (more than one field name
    /// differs only by case) counts as no match at all rather than guessing. A name match still
    /// requires the property's type to be implicitly convertible to the parameter's type. Returns
    /// the matched field's index into <paramref name="fields"/>, or -1 for no match.
    /// </summary>
    private static int MatchParameterToFieldIndex(
        IParameterSymbol parameter,
        IReadOnlyList<FieldInfo> fields,
        IReadOnlyList<ISymbol> fieldSymbols,
        Compilation compilation)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (string.Equals(fields[i].Name, parameter.Name, StringComparison.Ordinal))
                return compilation.HasImplicitConversion(GetMemberType(fieldSymbols[i]), parameter.Type) ? i : -1;
        }

        var matchIndex = -1;
        for (var i = 0; i < fields.Count; i++)
        {
            if (!string.Equals(fields[i].Name, parameter.Name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (matchIndex >= 0)
                return -1;

            matchIndex = i;
        }

        if (matchIndex < 0)
            return -1;

        return compilation.HasImplicitConversion(GetMemberType(fieldSymbols[matchIndex]), parameter.Type) ? matchIndex : -1;
    }

    /// <summary>
    /// Whether a field (or <c>ManifestPrefix</c> type argument) typed <paramref name="type"/> is a
    /// union over every <c>[AkkaSerializable]</c> type that derives from or implements it, with no
    /// attribute: an interface, an abstract class, or a C# 15 <c>closed</c> class or record (found by
    /// its modifier, or by <c>IsClosedTypeAttribute</c> on a referenced type). <paramref name="mapping"/>
    /// is the type's ordinary mapping: only a type the generator could not otherwise encode qualifies,
    /// so a known shape (a supported collection interface, <c>IActorRef</c>) or an
    /// <c>[AkkaSerializable]</c> type keeps its own encoding. A concrete class never qualifies, even one
    /// whose constructors are all private: it can always hand out instances of itself (a
    /// <c>static readonly</c> default, a factory), which no union of its subclasses could write.
    /// Written as a nested value instead, inferring a union for it would also change its wire format
    /// the moment someone added a subclass. Collection-like types (anything implementing
    /// <c>IEnumerable</c>) and framework types (the <c>System</c> namespace, and Akka.NET's own core
    /// assembly: <c>ActorPath</c>, <c>ICanTell</c>, ...) never qualify: no one means them as a closed
    /// set of their own messages, and they must keep their AKKASG003 error rather than turn into an
    /// empty union.
    /// </summary>
    private static bool IsInferredUnionBase(INamedTypeSymbol type, TypeMapping mapping, KnownTypes knownTypes)
    {
        if (mapping.Kind is not (FieldKind.Unsupported or FieldKind.MissingSerializableDefinition))
            return false;

        if (IsInSystemNamespace(type) || IsEnumerable(type) || IsAkkaCoreType(type, knownTypes) || IsFSharpUnion(type))
            return false;

        if (type.TypeKind == TypeKind.Interface)
            return true;

        if (type.TypeKind != TypeKind.Class || type.IsSealed || type.IsStatic)
            return false;

        return type.IsAbstract || HasClosedModifier(type, CancellationToken.None);
    }

    private static bool IsAkkaCoreType(INamedTypeSymbol type, KnownTypes knownTypes)
        => knownTypes.ActorRef != null && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, knownTypes.ActorRef.ContainingAssembly);

    private static bool IsInSystemNamespace(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace;
        while (ns is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
            ns = ns.ContainingNamespace;

        return ns is { IsGlobalNamespace: false } && string.Equals(ns.Name, "System", StringComparison.Ordinal);
    }

    private static bool IsEnumerable(INamedTypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_Collections_IEnumerable)
            return true;

        foreach (var implemented in type.AllInterfaces)
        {
            if (implemented.SpecialType == SpecialType.System_Collections_IEnumerable)
                return true;
        }

        return false;
    }

    private const string IUnionFullName = "System.Runtime.CompilerServices.IUnion";

    /// <summary>
    /// The C# 15 union struct behind <paramref name="type"/> (unwrapping <c>Nullable&lt;T&gt;</c>), or
    /// null. See <see cref="IsCSharpUnionStruct"/> for what counts.
    /// </summary>
    private static INamedTypeSymbol? TryGetCSharpUnionType(ITypeSymbol type, KnownTypes knownTypes)
    {
        if (TryGetNullableValueType(type, out var underlying))
            type = underlying;

        return type is INamedTypeSymbol named && IsCSharpUnionStruct(named, knownTypes) ? named : null;
    }

    /// <summary>
    /// Whether <paramref name="type"/> has the shape a C# 15 union lowers to: a struct implementing
    /// <c>System.Runtime.CompilerServices.IUnion</c>, with a public instance <c>object? Value</c>
    /// property (generated code reads it directly) and at least one public single-parameter
    /// constructor (the cases). The interface is the signal: Roslyn does not return the
    /// compiler-made <c>[Union]</c> attribute from a source symbol's <c>GetAttributes()</c>, so an
    /// attribute check would never match a union declared in source. Matched by full metadata name,
    /// so the net11.0 BCL type and a net10.0 consumer polyfill both count. A struct carrying
    /// <c>[AkkaSerializable]</c> has its own field schema and is never treated as a union. Union
    /// classes are not supported yet.
    /// </summary>
    private static bool IsCSharpUnionStruct(INamedTypeSymbol type, KnownTypes knownTypes)
    {
        if (type.TypeKind != TypeKind.Struct)
            return false;

        var implementsIUnion = false;
        foreach (var implemented in type.AllInterfaces)
        {
            if (string.Equals(implemented.MetadataName, "IUnion", StringComparison.Ordinal)
                && string.Equals(implemented.ToDisplayString(), IUnionFullName, StringComparison.Ordinal))
            {
                implementsIUnion = true;
                break;
            }
        }

        if (!implementsIUnion)
            return false;

        // An [AkkaSerializable] struct keeps its own schema, except a real union declaration.
        if (knownTypes.SerializableAttribute != null
            && type.GetAttributes().Any(attr => SymbolEqualityComparer.Default.Equals(attr.AttributeClass, knownTypes.SerializableAttribute))
            && !IsDeclaredAsUnion(type))
            return false;

        var hasPublicValue = type.GetMembers("Value").OfType<IPropertySymbol>().Any(property =>
            property.DeclaredAccessibility == Accessibility.Public && !property.IsStatic && property.GetMethod != null
            && property.Type.SpecialType == SpecialType.System_Object);
        if (!hasPublicValue)
            return false;

        return type.InstanceConstructors.Any(constructor => constructor.DeclaredAccessibility == Accessibility.Public && constructor.Parameters.Length == 1);
    }

    /// <summary>
    /// A C# union's cases: the parameter types of its public single-parameter instance constructors,
    /// in declaration order. Each case then goes through the same member rules as any other
    /// union member (AKKASG015-017, AKKASG025, AKKASG036).
    /// </summary>
    private static ImmutableArray<UnionMemberInfo> ExtractCSharpUnionCases(INamedTypeSymbol unionType, KnownTypes knownTypes)
    {
        var builder = ImmutableArray.CreateBuilder<UnionMemberInfo>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var constructor in unionType.InstanceConstructors)
        {
            if (constructor.DeclaredAccessibility != Accessibility.Public || constructor.Parameters.Length != 1)
                continue;

            // A nullable value-type case (union U(VS?, ...)) holds a boxed VS when set, so it is the
            // VS case on the wire; the VS value converts back to VS? when the union is rebuilt.
            var caseType = constructor.Parameters[0].Type;
            if (TryGetNullableValueType(caseType, out var underlyingCase))
                caseType = underlyingCase;

            if (!seen.Add(caseType))
                continue;

            if (caseType is not INamedTypeSymbol namedCase)
            {
                var displayName = caseType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                builder.Add(new UnionMemberInfo(new TypeKey(displayName, ImmutableArray<TypeKey>.Empty, displayName), caseType.IsValueType, isSupported: false, isSealed: true, isAbstract: false));
                continue;
            }

            builder.Add(new UnionMemberInfo(
                TypeKey.FromSymbol(namedCase),
                namedCase.IsValueType,
                isSupported: true,
                isSealed: namedCase.IsSealed || namedCase.IsValueType,
                isAbstract: namedCase.IsAbstract,
                foreignAssemblyName: GetForeignAssemblyName(namedCase, knownTypes)));
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Whether <paramref name="type"/> is declared in source with a type declaration other than a
    /// class, struct, record or interface, or carries the compiler-emitted UnionAttribute in metadata.
    /// </summary>
    private static bool IsDeclaredAsUnion(INamedTypeSymbol type)
    {
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax() is TypeDeclarationSyntax and not (ClassDeclarationSyntax or StructDeclarationSyntax or RecordDeclarationSyntax or InterfaceDeclarationSyntax))
                return true;
        }

        return type.GetAttributes().Any(attribute =>
            attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.UnionAttribute");
    }

    private static TypeMapping MapType(ITypeSymbol type, KnownTypes knownTypes)
    {
        if (TryGetNullableValueType(type, out var underlyingType))
            return MapType(underlyingType, knownTypes);

        return WithFormatterTarget(MapTypeCore(type, knownTypes), type);
    }

    private static TypeMapping WithFormatterTarget(TypeMapping mapping, ITypeSymbol type)
    {
        if (type is not INamedTypeSymbol named || !IsFormatterTarget(named))
            return mapping;

        var key = mapping.TypeFullName.Length == 0 && !named.IsGenericType
            ? TypeKey.FromSymbol(named)
            : mapping.Key;
        return mapping.WithFormatterTarget(key, TypeKey.FromFormatterSymbol(named, includeDisplayName: false, schemaKey: key));
    }

    private static TypeMapping MapTypeCore(ITypeSymbol type, KnownTypes knownTypes)
    {
        if (type is INamedTypeSymbol enumType && type.TypeKind == TypeKind.Enum)
        {
            // Enums encode as int32 on the wire ("writer.WriteInt32((int)value)" / "(E)reader.ReadInt32()"),
            // so an underlying type whose values are not all int32-representable (uint, long, ulong)
            // would silently truncate. Reject at compile time (AKKASG014) instead.
            var underlyingType = enumType.EnumUnderlyingType;
            if (underlyingType != null && !IsEnumUnderlyingTypeSupported(underlyingType.SpecialType))
            {
                return new TypeMapping(FieldKind.UnsupportedEnumUnderlyingType, TypeKey.FromSymbol(enumType))
                {
                    EnumUnderlyingTypeName = underlyingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                };
            }

            return new TypeMapping(FieldKind.Enum, TypeKey.FromSymbol(enumType));
        }

        if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
            return new TypeMapping(FieldKind.ByteArray);

        // OriginalDefinition covers both shapes: for a non-generic type it is the type itself; for a
        // closed generic construction (Wrapper<Foo>) the [AkkaSerializable] attribute lives on the
        // definition. The mapping key is TypeKey.FromSymbol, whose metadata name plus type arguments
        // are arity-aware and construction-aware, so a closed construction resolves to its registered
        // [AkkaSerializerIncludes<T>] message -- or, if unregistered, fails AKKASG023 instead of silently
        // dropping its type arguments.
        if (type is INamedTypeSymbol namedType && namedType.OriginalDefinition.GetAttributes().Any(attr => SymbolEqualityComparer.Default.Equals(attr.AttributeClass, knownTypes.SerializableAttribute)))
            return new TypeMapping(FieldKind.Object, TypeKey.FromSymbol(namedType))
            {
                IsValueType = namedType.IsValueType,
                ForeignAssemblyName = GetForeignAssemblyName(namedType, knownTypes),
                IsGenericConstruction = namedType.IsGenericType
            };

        var mapping = type.SpecialType switch
        {
            SpecialType.System_String => new TypeMapping(FieldKind.String),
            SpecialType.System_Int32 => new TypeMapping(FieldKind.Int32),
            SpecialType.System_Int64 => new TypeMapping(FieldKind.Int64),
            SpecialType.System_Boolean => new TypeMapping(FieldKind.Boolean),
            SpecialType.System_Double => new TypeMapping(FieldKind.Double),
            SpecialType.System_Single => new TypeMapping(FieldKind.Single),
            SpecialType.System_Int16 => new TypeMapping(FieldKind.Int16),
            SpecialType.System_SByte => new TypeMapping(FieldKind.SByte),
            SpecialType.System_Byte => new TypeMapping(FieldKind.Byte),
            SpecialType.System_UInt16 => new TypeMapping(FieldKind.UInt16),
            SpecialType.System_UInt32 => new TypeMapping(FieldKind.UInt32),
            SpecialType.System_UInt64 => new TypeMapping(FieldKind.UInt64),
            SpecialType.System_Char => new TypeMapping(FieldKind.Char),
            SpecialType.System_Decimal => new TypeMapping(FieldKind.Decimal),
            SpecialType.System_DateTime => new TypeMapping(FieldKind.DateTime),
            _ when SymbolEqualityComparer.Default.Equals(type, knownTypes.Guid) => new TypeMapping(FieldKind.Guid),
            _ when SymbolEqualityComparer.Default.Equals(type, knownTypes.DateTimeOffset) => new TypeMapping(FieldKind.DateTimeOffset),
            _ when SymbolEqualityComparer.Default.Equals(type, knownTypes.TimeSpan) => new TypeMapping(FieldKind.TimeSpan),
            _ when SymbolEqualityComparer.Default.Equals(type, knownTypes.ActorRef) => new TypeMapping(FieldKind.ActorRef),
            _ => new TypeMapping(FieldKind.Unsupported)
        };

        if (mapping.Kind != FieldKind.Unsupported)
            return mapping;

        if (type is INamedTypeSymbol named && TryMapBuiltInType(named, knownTypes) is { } builtIn)
            return builtIn;

        if (TryMapCollection(type, knownTypes) is { } collectionMapping)
            return collectionMapping;

        if (type is INamedTypeSymbol { IsGenericType: false, TypeKind: TypeKind.Class or TypeKind.Struct } missingNestedType)
            return new TypeMapping(FieldKind.MissingSerializableDefinition, TypeKey.FromSymbol(missingNestedType))
            {
                ForeignAssemblyName = GetForeignAssemblyName(missingNestedType, knownTypes)
            };

        // An interface, abstract class, or type parameter: a property typed this way becomes a
        // union (IsInferredUnionBase), so this flag only survives into AKKASG003 for a collection
        // element, key, or value, or an unsubstituted type parameter -- where the hint points
        // authors at the union rule and at object instead of leaving them to guess.
        var suggestsEnvelopeOrUnion = type.TypeKind == TypeKind.TypeParameter
            || (type is INamedTypeSymbol { IsAbstract: true } && type.TypeKind is TypeKind.Interface or TypeKind.Class);
        return suggestsEnvelopeOrUnion ? new TypeMapping(FieldKind.Unsupported) { SuggestsEnvelopeOrUnion = true } : mapping;
    }

    private static string GetForeignAssemblyName(ISymbol symbol, KnownTypes knownTypes)
    {
        var assembly = symbol.ContainingAssembly;
        return assembly != null && !SymbolEqualityComparer.Default.Equals(assembly, knownTypes.CompilationAssembly)
            ? assembly.Name
            : string.Empty;
    }

    /// <summary>
    /// Maps the thirteen natively-supported collection shapes to their collection <see cref="FieldKind"/>,
    /// recursively mapping element/key/value types so collections compose. Single-type-argument shapes
    /// (<c>T[]</c>, <c>List&lt;T&gt;</c>, <c>IReadOnlyList&lt;T&gt;</c>, <c>IReadOnlyCollection&lt;T&gt;</c>,
    /// <c>ImmutableArray&lt;T&gt;</c>, <c>ImmutableList&lt;T&gt;</c>, <c>ImmutableHashSet&lt;T&gt;</c>) and
    /// key/value shapes (<c>Dictionary&lt;TKey,TValue&gt;</c>, <c>IReadOnlyDictionary&lt;TKey,TValue&gt;</c>,
    /// <c>ImmutableDictionary&lt;TKey,TValue&gt;</c>) are matched by <see cref="TryMatchSingleArgumentKind"/>
    /// and <see cref="TryMatchKeyValueKind"/> against the field's OWN declared generic type definition (not
    /// an "is-assignable" relationship, so e.g. a field declared <c>IReadOnlyList&lt;T&gt;</c> never matches
    /// the <c>IReadOnlyCollection&lt;T&gt;</c> shape even though the former extends the latter).
    /// A collection keeps its structure even when an element/key/value is not natively representable
    /// (<see cref="FieldKind.Unsupported"/>, <see cref="FieldKind.MissingSerializableDefinition"/>, or an
    /// enum with an unsupported underlying type): whether a registered formatter can serve that position
    /// is only known later, once the serializer's formatters are in hand (<see cref="ResolveMessages"/>).
    /// Validation then reports whatever is still unusable -- AKKASG003 with the full field type, or
    /// AKKASG014 naming the enum -- see <see cref="FindUnusableLeaf"/>. An
    /// element/value typed <c>object</c> maps to <see cref="FieldKind.EnvelopePayload"/> instead (see
    /// <see cref="MapCollectionElement"/>); a dictionary KEY typed <c>object</c> maps to
    /// <see cref="FieldKind.Unsupported"/>.
    /// <c>byte[]</c> is never seen here (it is intercepted earlier as <see cref="FieldKind.ByteArray"/>).
    /// </summary>
    private static TypeMapping? TryMapCollection(ITypeSymbol type, KnownTypes knownTypes)
    {
        if (type is IArrayTypeSymbol { Rank: 1 } arrayType && arrayType.ElementType.SpecialType != SpecialType.System_Byte)
        {
            var element = MapCollectionElement(arrayType.ElementType, knownTypes);
            return new TypeMapping(FieldKind.Array) { TypeArguments = ImmutableArray.Create(element) };
        }

        if (type is not INamedTypeSymbol { IsGenericType: true } namedType)
            return null;

        var definition = namedType.OriginalDefinition;

        if (definition.ContainingAssembly?.Name == "FSharp.Core"
            && definition.ContainingNamespace.ToDisplayString() == "Microsoft.FSharp.Collections")
        {
            switch (definition.MetadataName)
            {
                case "FSharpList`1":
                    return MapSingleArgumentCollection(FieldKind.FSharpList, namedType, knownTypes);
                case "FSharpSet`1":
                    return MapSingleArgumentCollection(FieldKind.FSharpSet, namedType, knownTypes);
                case "FSharpMap`2":
                    return MapKeyValueCollection(FieldKind.FSharpMap, namedType, knownTypes);
            }
        }

        if (TryMatchSingleArgumentKind(definition, knownTypes, out var singleArgumentKind))
        {
            return MapSingleArgumentCollection(singleArgumentKind, namedType, knownTypes);
        }

        if (TryMatchKeyValueKind(definition, knownTypes, out var keyValueKind))
        {
            return MapKeyValueCollection(keyValueKind, namedType, knownTypes);
        }

        return null;
    }

    /// <summary>
    /// Matches <paramref name="definition"/> against every single-type-argument collection shape's OWN
    /// generic type definition symbol. Order is irrelevant: each shape's definition symbol is distinct
    /// (interface inheritance, e.g. <c>IReadOnlyList&lt;T&gt; : IReadOnlyCollection&lt;T&gt;</c>, does not
    /// make the two definitions equal), so at most one branch can ever match.
    /// </summary>
    private static bool TryMatchSingleArgumentKind(INamedTypeSymbol definition, KnownTypes knownTypes, out FieldKind kind)
    {
        if (knownTypes.ListOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ListOfT))
        {
            kind = FieldKind.List;
            return true;
        }

        if (knownTypes.ReadOnlyListOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ReadOnlyListOfT))
        {
            kind = FieldKind.ReadOnlyList;
            return true;
        }

        if (knownTypes.ReadOnlyCollectionOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ReadOnlyCollectionOfT))
        {
            kind = FieldKind.ReadOnlyCollection;
            return true;
        }

        if (knownTypes.ImmutableArrayOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ImmutableArrayOfT))
        {
            kind = FieldKind.ImmutableArray;
            return true;
        }

        if (knownTypes.ImmutableListOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ImmutableListOfT))
        {
            kind = FieldKind.ImmutableList;
            return true;
        }

        if (knownTypes.ImmutableHashSetOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ImmutableHashSetOfT))
        {
            kind = FieldKind.ImmutableHashSet;
            return true;
        }

        if (knownTypes.ImmutableListInterfaceOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ImmutableListInterfaceOfT))
        {
            kind = FieldKind.IImmutableList;
            return true;
        }

        if (knownTypes.ImmutableSetInterfaceOfT != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ImmutableSetInterfaceOfT))
        {
            kind = FieldKind.IImmutableSet;
            return true;
        }

        kind = default;
        return false;
    }

    /// <summary>Matches <paramref name="definition"/> against every key/value collection shape's OWN generic type definition symbol. See <see cref="TryMatchSingleArgumentKind"/> for why match order does not matter.</summary>
    private static bool TryMatchKeyValueKind(INamedTypeSymbol definition, KnownTypes knownTypes, out FieldKind kind)
    {
        if (knownTypes.DictionaryOfKeyValue != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.DictionaryOfKeyValue))
        {
            kind = FieldKind.Dictionary;
            return true;
        }

        if (knownTypes.ReadOnlyDictionaryOfKeyValue != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ReadOnlyDictionaryOfKeyValue))
        {
            kind = FieldKind.ReadOnlyDictionary;
            return true;
        }

        if (knownTypes.ImmutableDictionaryOfKeyValue != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ImmutableDictionaryOfKeyValue))
        {
            kind = FieldKind.ImmutableDictionary;
            return true;
        }

        if (knownTypes.ImmutableDictionaryInterfaceOfKeyValue != null && SymbolEqualityComparer.Default.Equals(definition, knownTypes.ImmutableDictionaryInterfaceOfKeyValue))
        {
            kind = FieldKind.IImmutableDictionary;
            return true;
        }

        kind = default;
        return false;
    }

    private static TypeMapping MapSingleArgumentCollection(FieldKind kind, INamedTypeSymbol namedType, KnownTypes knownTypes)
    {
        var element = MapCollectionElement(namedType.TypeArguments[0], knownTypes);
        return new TypeMapping(kind) { TypeArguments = ImmutableArray.Create(element) };
    }

    private static TypeMapping MapKeyValueCollection(FieldKind kind, INamedTypeSymbol namedType, KnownTypes knownTypes)
    {
        var key = MapCollectionElement(namedType.TypeArguments[0], knownTypes, isKeyPosition: true);
        var value = MapCollectionElement(namedType.TypeArguments[1], knownTypes);
        return new TypeMapping(kind) { TypeArguments = ImmutableArray.Create(key, value) };
    }

    /// <summary>
    /// Whether every value of an enum with this underlying type is exactly representable as an int32
    /// (the wire encoding for <see cref="FieldKind.Enum"/>). uint, long, and ulong are rejected: their
    /// out-of-int32-range values would silently truncate through the <c>(int)</c> cast.
    /// </summary>
    private static bool IsEnumUnderlyingTypeSupported(SpecialType underlyingType)
    {
        return underlyingType is SpecialType.System_SByte
            or SpecialType.System_Byte
            or SpecialType.System_Int16
            or SpecialType.System_UInt16
            or SpecialType.System_Int32;
    }

    /// <summary>
    /// Maps a single collection element/key/value type. <paramref name="isKeyPosition"/> is true only
    /// for a dictionary KEY (see <see cref="MapKeyValueCollection"/>); every other caller (an
    /// array/list element, a set member, or a dictionary value) leaves it false.
    /// </summary>
    private static TypeMapping MapCollectionElement(ITypeSymbol type, KnownTypes knownTypes, bool isKeyPosition = false)
    {
        var declaredTypeName = GetAnnotatedTypeName(type);
        var plainTypeName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (TryGetNullableValueType(type, out var underlyingType))
        {
            // A Nullable<TUnion> element: a C# 15 union struct that may be absent.
            // A default(TUnion) element reads back as null: the nullable wrapper is the nil marker, as
            // for a Nullable<TUnion> property.
            TypeMapping? underlyingFallback = null;
            if (!isKeyPosition && TryMapUnionElement(underlyingType, knownTypes, out underlyingFallback) is { } nullableUnion)
                return nullableUnion.AsCollectionElement(plainTypeName, isNullable: true, BridgeName(declaredTypeName, plainTypeName));

            var underlyingMapping = underlyingFallback ?? WithFormatterTarget(MapTypeCore(underlyingType, knownTypes), underlyingType);
            var isGenericStruct = underlyingMapping.Kind == FieldKind.Object && underlyingMapping.IsGenericConstruction;
            return underlyingMapping.AsCollectionElement(
                isGenericStruct ? plainTypeName : declaredTypeName, isNullable: true,
                isGenericStruct ? BridgeName(declaredTypeName, plainTypeName) : string.Empty);
        }

        var isNullable = type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.Annotated;

        // An element/value whose static type is `object` (or `object?`) is always the
        // envelope-payload boundary, mirroring the property-level rule in ExtractMessageCore -- the
        // type alone carries that meaning, with no attribute involved, at every position a supported
        // collection can hold it: an array/list element, a set member, or a dictionary value.
        //
        // A dictionary KEY typed `object` is rejected instead (AKKASG003: the key stays a plain
        // Unsupported mapping, which FindUnusableLeaf reports for the whole field):
        // Dictionary&lt;TKey,TValue&gt; throws on a null key at runtime, so a nullable `object?` key
        // would crash the first time an envelope legitimately decodes to null; and even a non-null
        // envelope payload has no stable identity across a round trip (ReadEnvelopePayload always
        // materializes a brand-new instance on read), so hash/equality-based key lookups could never
        // reliably rediscover a deserialized entry. Neither failure mode is worth the surface area.
        if (type.SpecialType == SpecialType.System_Object)
        {
            return isKeyPosition
                ? new TypeMapping(FieldKind.Unsupported)
                : new TypeMapping(FieldKind.EnvelopePayload).AsCollectionElement(declaredTypeName, isNullable);
        }

        // An interface, abstract class, or closed hierarchy base, or a C# 15 union struct, in an element or
        // dictionary VALUE position is a union exactly as it is at property position: each element is
        // written as the same {1: manifest, 2: payload} map. A dictionary KEY is never a union: it
        // stays Unsupported (AKKASG003), since a key needs stable equality and cannot be a dispatch
        // over runtime types.
        // The element is mapped once: the union check reuses the fallback mapping it needs anyway, so
        // a nested collection does not re-map its leaf at every level.
        TypeMapping? fallback = null;
        if (!isKeyPosition && TryMapUnionElement(type, knownTypes, out fallback) is { } union)
            return union.AsCollectionElement(plainTypeName, isNullable, BridgeName(declaredTypeName, plainTypeName));

        fallback ??= WithFormatterTarget(MapTypeCore(type, knownTypes), type);
        var isGenericConstruction = fallback.Kind == FieldKind.Object && fallback.IsGenericConstruction;
        return fallback.AsCollectionElement(
            isGenericConstruction ? plainTypeName : declaredTypeName, isNullable,
            isGenericConstruction ? BridgeName(declaredTypeName, plainTypeName) : string.Empty);
    }

    // The annotated name of a type whose generated helpers are shared by its unannotated name, or empty when
    // the two are the same text (see TypeMapping.AnnotatedTypeName).
    private static string BridgeName(string annotatedTypeName, string plainTypeName)
        => string.Equals(annotatedTypeName, plainTypeName, StringComparison.Ordinal) ? string.Empty : annotatedTypeName;

    /// <summary>
    /// The <see cref="FieldKind.Union"/> mapping for <paramref name="type"/> when it is a union at
    /// element position (<paramref name="fallback"/> receives the plain mapping when it was computed), using the same rules as property position (see ExtractMessageCore): a C# 15
    /// union struct carries its cases now; an inferred union carries only its static-type key, and its
    /// member set is resolved later (see <see cref="ResolveMessages"/>). Null when the type is not a union.
    /// </summary>
    private static TypeMapping? TryMapUnionElement(ITypeSymbol type, KnownTypes knownTypes, out TypeMapping? fallback)
    {
        fallback = null;
        if (TryGetCSharpUnionType(type, knownTypes) is { } csharpUnionType)
        {
            return WithFormatterTarget(new TypeMapping(FieldKind.Union, TypeKey.FromSymbol(csharpUnionType))
            {
                IsValueType = true,
                UnionMembers = ExtractCSharpUnionCases(csharpUnionType, knownTypes)
            }, csharpUnionType);
        }

        if (type is INamedTypeSymbol namedType)
        {
            fallback = WithFormatterTarget(MapTypeCore(namedType, knownTypes), namedType);
            if (IsInferredUnionBase(namedType, fallback, knownTypes))
                return new TypeMapping(FieldKind.Union, TypeKey.FromSymbol(namedType)) { FormatterTarget = fallback.FormatterTarget };
        }

        return null;
    }

    /// <summary>
    /// The inner <c>T</c> of an <c>Akka.Util.Option&lt;T&gt;</c>, or null when <paramref name="type"/>
    /// is not an option or its <c>T</c> cannot be written as an optional value: another option, a
    /// <c>Nullable&lt;T&gt;</c>, a nullable-annotated reference type, <c>object</c> (the envelope
    /// boundary, which has its own nil handling), an <c>ImmutableArray&lt;T&gt;</c>, or a C# union struct
    /// (the last two write nil for their default state, which would make Some(default) read as None).
    /// </summary>
    private static ITypeSymbol? TryGetOptionInnerType(ITypeSymbol type, KnownTypes knownTypes)
    {
        if (knownTypes.OptionOfT == null
            || type is not INamedTypeSymbol { IsGenericType: true } namedType
            || !SymbolEqualityComparer.Default.Equals(namedType.OriginalDefinition, knownTypes.OptionOfT))
            return null;

        var inner = namedType.TypeArguments[0];
        if (inner.NullableAnnotation == NullableAnnotation.Annotated
            || inner.SpecialType == SpecialType.System_Object
            || IsNullableValueType(inner)
            || (inner is INamedTypeSymbol { IsGenericType: true } innerNamed
                && SymbolEqualityComparer.Default.Equals(innerNamed.OriginalDefinition, knownTypes.OptionOfT)))
            return null;

        // Some(default(T)) must stay distinguishable from None. A struct collection (ImmutableArray<T>)
        // writes nil for its default state and a C# union struct writes nil for default(TUnion), so
        // Some(default) would read back as None; both are rejected instead (AKKASG003).
        if (inner is INamedTypeSymbol { IsValueType: true } innerStruct
            && ((knownTypes.ImmutableArrayOfT != null && SymbolEqualityComparer.Default.Equals(innerStruct.OriginalDefinition, knownTypes.ImmutableArrayOfT))
                || IsCSharpUnionStruct(innerStruct, knownTypes)))
            return null;

        return inner;
    }

    private static bool IsNullableValueType(ITypeSymbol type)
    {
        return TryGetNullableValueType(type, out _);
    }

    private static bool TryGetNullableValueType(ITypeSymbol type, out ITypeSymbol underlyingType)
    {
        if (type is INamedTypeSymbol namedType && namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            underlyingType = namedType.TypeArguments[0];
            return true;
        }

        underlyingType = type;
        return false;
    }

    /// <summary>
    /// The fully-qualified display names of every interface (direct and transitive) implemented by
    /// <paramref name="symbol"/>, in <see cref="ITypeSymbol.AllInterfaces"/> order. These are the
    /// cached, symbol-free stand-in for the former <c>ImmutableArray&lt;INamedTypeSymbol&gt;</c>
    /// protocol list: within one compilation a fully-qualified name identifies exactly one type, so
    /// ordinal comparison against <see cref="SerializerInfo.ProtocolTypeFullName"/> (produced by the
    /// same <see cref="SymbolDisplayFormat.FullyQualifiedFormat"/>) is equivalent to the former
    /// <see cref="SymbolEqualityComparer.Default"/> matching.
    /// </summary>
    private static ImmutableArray<string> GetProtocolNames(INamedTypeSymbol symbol)
    {
        var interfaces = symbol.AllInterfaces;
        if (interfaces.IsDefaultOrEmpty)
            return ImmutableArray<string>.Empty;

        var builder = ImmutableArray.CreateBuilder<string>(interfaces.Length);
        foreach (var implemented in interfaces)
            builder.Add(implemented.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));

        return builder.MoveToImmutable();
    }

    private static string GetFullyQualifiedTypeName(INamedTypeSymbol symbol)
    {
        // Fast path: a non-nested type -- by far the common case -- needs no containing-type walk
        // (or Stack allocation) at all; the general path below produces the identical string for
        // this shape too, just at needless extra cost.
        if (symbol.ContainingType == null)
        {
            var ns0 = GetNamespace(symbol);
            return ns0.Length == 0 ? "global::" + symbol.Name : "global::" + ns0 + "." + symbol.Name;
        }

        var parts = new Stack<string>();
        ISymbol? current = symbol;
        while (current is INamedTypeSymbol named)
        {
            parts.Push(named.Name);
            current = named.ContainingType;
        }

        var ns = GetNamespace(symbol);
        return string.IsNullOrEmpty(ns) ? "global::" + string.Join(".", parts) : "global::" + ns + "." + string.Join(".", parts);
    }

    private static string GetNamespace(INamedTypeSymbol symbol)
    {
        var ns = symbol.ContainingNamespace;
        if (ns == null || ns.IsGlobalNamespace)
            return string.Empty;

        // Fast path: a single-segment namespace -- by far the common case -- needs no Stack/Join.
        if (ns.ContainingNamespace == null || ns.ContainingNamespace.IsGlobalNamespace)
            return ns.Name;

        var parts = new Stack<string>();
        while (ns != null && !ns.IsGlobalNamespace)
        {
            parts.Push(ns.Name);
            ns = ns.ContainingNamespace;
        }

        return string.Join(".", parts);
    }

    /// <summary>
    /// Caches one <see cref="KnownTypes"/> per <see cref="Compilation"/> instance. Before S5, both
    /// attribute transforms (<see cref="ExtractClosedGenericRegistrations"/>, called from
    /// <see cref="ExtractSerializerCore"/>, and <see cref="ExtractMessage"/>) called
    /// <see cref="KnownTypes.From"/> independently -- once per ATTRIBUTED TYPE per compilation
    /// change, each paying for about fifteen <see cref="Compilation.GetTypeByMetadataName(string)"/>
    /// lookups -- even though every call within one compilation change produces an identical
    /// result. A <see cref="ConditionalWeakTable{TKey,TValue}"/> ties each cached
    /// <see cref="KnownTypes"/> to the exact <see cref="Compilation"/> instance that produced it,
    /// with no broader lifetime and no cross-compilation leakage: once a <see cref="Compilation"/>
    /// is collected, its entry goes with it, and a brand-new <see cref="Compilation"/> (the next
    /// edit) always misses and recomputes exactly once, on first use.
    /// </summary>
    private static readonly ConditionalWeakTable<Compilation, KnownTypes> KnownTypesCache = new();

    private static KnownTypes GetKnownTypes(Compilation compilation)
    {
        return KnownTypesCache.GetValue(compilation, static c => KnownTypes.From(c));
    }

    private sealed class KnownTypes
    {
        private KnownTypes(Compilation compilation)
        {
            CompilationAssembly = compilation.Assembly;
            ObjectAssembly = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
            FieldAttribute = compilation.GetTypeByMetadataName(FieldAttributeFullName);
            SerializableAttribute = compilation.GetTypeByMetadataName(SerializableAttributeFullName);
            SerializerAttribute = compilation.GetTypeByMetadataName(SerializerAttributeFullName);
            FormatterAttribute = compilation.GetTypeByMetadataName(FormatterAttributeFullName);
            MessageFormatterAttribute = compilation.GetTypeByMetadataName(MessageFormatterAttributeFullName);
            ExtendedActorSystem = compilation.GetTypeByMetadataName(ExtendedActorSystemFullName);
            SerializerDetails = compilation.GetTypeByMetadataName("Akka.Serialization.SerializerDetails");
            GenericSerializableAttribute = compilation.GetTypeByMetadataName(GenericSerializableAttributeFullName);
            Guid = compilation.GetTypeByMetadataName("System.Guid");
            DateTimeOffset = compilation.GetTypeByMetadataName("System.DateTimeOffset");
            TimeSpan = compilation.GetTypeByMetadataName("System.TimeSpan");
            ActorRef = compilation.GetTypeByMetadataName("Akka.Actor.IActorRef");
            OptionOfT = compilation.GetTypeByMetadataName("Akka.Util.Option`1");
            SourceRefOfT = compilation.GetTypeByMetadataName("Akka.Streams.ISourceRef`1");
            SinkRefOfT = compilation.GetTypeByMetadataName("Akka.Streams.ISinkRef`1");
            SourceRefFormatterOfT = compilation.GetTypeByMetadataName("Akka.Streams.Serialization.SourceRefFormatter`1");
            SinkRefFormatterOfT = compilation.GetTypeByMetadataName("Akka.Streams.Serialization.SinkRefFormatter`1");
            ListOfT = compilation.GetTypeByMetadataName("System.Collections.Generic.List`1");
            ReadOnlyListOfT = compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyList`1");
            ReadOnlyCollectionOfT = compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyCollection`1");
            DictionaryOfKeyValue = compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2");
            ReadOnlyDictionaryOfKeyValue = compilation.GetTypeByMetadataName("System.Collections.Generic.IReadOnlyDictionary`2");
            ImmutableArrayOfT = compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableArray`1");
            ImmutableListOfT = compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableList`1");
            ImmutableHashSetOfT = compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableHashSet`1");
            ImmutableDictionaryOfKeyValue = compilation.GetTypeByMetadataName("System.Collections.Immutable.ImmutableDictionary`2");
            ImmutableListInterfaceOfT = compilation.GetTypeByMetadataName("System.Collections.Immutable.IImmutableList`1");
            ImmutableSetInterfaceOfT = compilation.GetTypeByMetadataName("System.Collections.Immutable.IImmutableSet`1");
            ImmutableDictionaryInterfaceOfKeyValue = compilation.GetTypeByMetadataName("System.Collections.Immutable.IImmutableDictionary`2");
        }

        /// <summary>
        /// The assembly of the compilation this generator run is producing output for. Used only to
        /// tell apart a type declared locally from one declared in a referenced assembly (the
        /// AKKASG007/AKKASG015 cross-assembly hint) -- never carried into any extracted model, so it
        /// does not affect incremental caching.
        /// </summary>
        public IAssemblySymbol CompilationAssembly { get; }
        public IAssemblySymbol ObjectAssembly { get; }

        public INamedTypeSymbol? FieldAttribute { get; }
        public INamedTypeSymbol? SerializableAttribute { get; }

        /// <summary>The open <c>AkkaSerializerAttribute&lt;TProtocol&gt;</c> definition -- resolved once per compilation, used by the Decision 19 upstream-serializer-binding walk (<see cref="AkkaSerializerGenerator.ComputeUpstreamSerializerBindings"/>).</summary>
        public INamedTypeSymbol? SerializerAttribute { get; }

        /// <summary>The open <c>AkkaSerializerFormatterAttribute&lt;TTarget, TFormatter&gt;</c> definition -- resolved once per compilation, shared by <see cref="ExtractFormatters"/> and <see cref="BuildSerializerLocationBag"/>.</summary>
        public INamedTypeSymbol? FormatterAttribute { get; }
        public INamedTypeSymbol? MessageFormatterAttribute { get; }
        public INamedTypeSymbol? ExtendedActorSystem { get; }
        public INamedTypeSymbol? SerializerDetails { get; }

        /// <summary>The open <c>AkkaSerializerIncludesAttribute&lt;TMessage&gt;</c> definition -- resolved once per compilation, shared by <see cref="ExtractClosedGenericRegistrations"/> and <see cref="BuildSerializerLocationBag"/>.</summary>
        public INamedTypeSymbol? GenericSerializableAttribute { get; }

        public INamedTypeSymbol? Guid { get; }
        public INamedTypeSymbol? DateTimeOffset { get; }
        public INamedTypeSymbol? TimeSpan { get; }
        public INamedTypeSymbol? ActorRef { get; }

        /// <summary><c>Akka.Util.Option&lt;T&gt;</c>; null when the compilation does not reference Akka, which turns option-field support off.</summary>
        public INamedTypeSymbol? OptionOfT { get; }

        /// <summary>
        /// <c>Akka.Streams.ISourceRef&lt;T&gt;</c>, <c>ISinkRef&lt;T&gt;</c> and their built-in formatters. Each is null when the
        /// compilation does not reference Akka.Streams (or a version that ships the formatters), which turns the
        /// built-in stream ref default off.
        /// </summary>
        public INamedTypeSymbol? SourceRefOfT { get; }
        public INamedTypeSymbol? SinkRefOfT { get; }
        public INamedTypeSymbol? SourceRefFormatterOfT { get; }
        public INamedTypeSymbol? SinkRefFormatterOfT { get; }
        public INamedTypeSymbol? ListOfT { get; }
        public INamedTypeSymbol? ReadOnlyListOfT { get; }
        public INamedTypeSymbol? ReadOnlyCollectionOfT { get; }
        public INamedTypeSymbol? DictionaryOfKeyValue { get; }
        public INamedTypeSymbol? ReadOnlyDictionaryOfKeyValue { get; }

        /// <summary>
        /// <c>System.Collections.Immutable.ImmutableArray&lt;T&gt;</c> -- a VALUE type (struct), unlike
        /// every other recognized collection kind. <c>default(ImmutableArray&lt;T&gt;)</c> is a distinct
        /// "uninitialized" state (<c>IsDefault</c>) from <c>ImmutableArray&lt;T&gt;.Empty</c>; see the
        /// write/read handling gated on <see cref="FieldKind.ImmutableArray"/> throughout this file.
        /// </summary>
        public INamedTypeSymbol? ImmutableArrayOfT { get; }
        public INamedTypeSymbol? ImmutableListOfT { get; }
        public INamedTypeSymbol? ImmutableHashSetOfT { get; }
        public INamedTypeSymbol? ImmutableDictionaryOfKeyValue { get; }
        public INamedTypeSymbol? ImmutableListInterfaceOfT { get; }
        public INamedTypeSymbol? ImmutableSetInterfaceOfT { get; }
        public INamedTypeSymbol? ImmutableDictionaryInterfaceOfKeyValue { get; }

        public static KnownTypes From(Compilation compilation)
        {
            return new KnownTypes(compilation);
        }
    }
}
