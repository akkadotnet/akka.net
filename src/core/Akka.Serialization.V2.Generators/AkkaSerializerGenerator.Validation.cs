//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.Validation.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Akka.Serialization.V2.Generators;

/// <summary>
/// The result of <see cref="AkkaSerializerGenerator.EvaluateGate"/>: whether a serializer's own
/// declaration is usable as a codegen target at all (<see cref="IsEmittable"/>), plus every
/// diagnostic that check produced, as <see cref="AkkaSerializerGenerator.DiagnosticSpec"/> values
/// rather than live <see cref="Diagnostic"/>s. <see cref="Diagnostics"/> is empty whenever the gate
/// fails for a reason that carries no diagnostic of its own here (a duplicate serializer id or
/// protocol binding -- those are reported once, in bulk, by the caller, before the gate ever runs
/// per-serializer). Not a cached pipeline model: it is built and consumed entirely within one
/// <c>RegisterSourceOutput</c> callback and never crosses an incremental boundary, so -- like
/// <c>Local</c>/<c>ValueExpr</c>/<c>TypeName</c> in CodeWriter.cs -- it lives at namespace scope
/// instead of nested under <see cref="AkkaSerializerGenerator"/>.
/// </summary>
internal readonly struct SerializerGate
{
    public SerializerGate(bool isEmittable, ImmutableArray<AkkaSerializerGenerator.DiagnosticSpec> diagnostics)
    {
        IsEmittable = isEmittable;
        Diagnostics = diagnostics;
    }

    public bool IsEmittable { get; }
    public ImmutableArray<AkkaSerializerGenerator.DiagnosticSpec> Diagnostics { get; }
}

public sealed partial class AkkaSerializerGenerator
{
    /// <summary>
    /// Diagnostics-only output for AKKASG029 (see the comment in <see cref="Initialize"/>). To
    /// preserve the old terminal stage's semantics, a serializer only reaches the coverage scan
    /// when it is emittable -- consuming <see cref="ResolvedSerializer.IsEmittable"/> directly
    /// instead of re-evaluating <see cref="EvaluateGate"/> from the raw collected arrays, now that
    /// the gate has already been decided once, per serializer, by <see cref="ResolveSerializer"/>.
    /// <see cref="ResolvedSerializer.GateDiagnostics"/> are NOT reported here (they are reported
    /// once, by <see cref="ReportResolvedSerializerDiagnostics"/>); reporting them again here would
    /// duplicate every pre-coverage diagnostic. As of S5 this combines the cached
    /// <see cref="CompilationFacts"/> instead of the live <see cref="Compilation"/> -- see
    /// <see cref="ValidateProtocolCoverage"/>. As of S6 this also combines the merged
    /// <see cref="LocationBag"/>, so each AKKASG029 diagnostic resolves to a real
    /// <see cref="Location"/> -- see <see cref="ValidateProtocolCoverage"/>'s own doc comment for
    /// why it reports at the serializer's own attribute rather than the unmarked implementor.
    /// </summary>
    private static void ReportProtocolCoverage(SourceProductionContext context, ResolvedSerializer resolved, CompilationFacts facts, LocationBag locations)
    {
        if (!resolved.IsEmittable)
            return;

        var protocolCoverageDiagnostics = ValidateProtocolCoverage(resolved.Serializer, facts);
        foreach (var diagnostic in protocolCoverageDiagnostics)
            context.ReportDiagnostic(DiagnosticRegistry.ToDiagnostic(diagnostic, locations));
    }

    private static ImmutableDictionary<int, string> ComputeDuplicateSerializerIds(ImmutableArray<SerializerInfo?> serializers)
    {
        return serializers
            .Where(s => s != null)
            .Cast<SerializerInfo>()
            .Where(s => s.SerializerId > 0)
            .GroupBy(s => s.SerializerId)
            .Where(group => group.Count() > 1)
            .ToImmutableDictionary(group => group.Key, group => string.Join(", ", group.Select(s => s.ClassName)));
    }

    private static ImmutableDictionary<string, string> ComputeDuplicateProtocolBindings(ImmutableArray<SerializerInfo?> serializers)
    {
        return serializers
            .Where(s => s != null)
            .Cast<SerializerInfo>()
            .Where(s => !string.IsNullOrEmpty(s.ProtocolTypeFullName))
            .GroupBy(s => s.ProtocolTypeFullName, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .ToImmutableDictionary(group => group.Key, group => string.Join(", ", group.Select(s => s.ClassName)), StringComparer.Ordinal);
    }

    /// <summary>
    /// The per-serializer gate every codegen target must clear before its message table is even
    /// looked at: is the declaration itself usable (name, id, uniqueness, shape, protocol type,
    /// formatters, closed-generic registrations, generic-definition coverage)? Called exactly once
    /// per serializer, by <see cref="ResolveSerializer"/>, whose <see cref="ResolvedSerializer"/>
    /// result then feeds BOTH <see cref="EmitResolvedSerializer"/> (which reports
    /// <see cref="ResolvedSerializer.GateDiagnostics"/>) and <see cref="ReportProtocolCoverage"/>
    /// (which only reads <see cref="ResolvedSerializer.IsEmittable"/>) -- so the two outputs can
    /// never disagree about which serializers are gated out, without either recomputing the gate
    /// independently. Mirrors the old single-output stage's check order exactly: each step below
    /// short-circuits the ones after it, but a single step (formatters, closed-generic
    /// registrations, generic definitions) can itself append more than one diagnostic before
    /// failing. <paramref name="duplicateSerializerIds"/> and <paramref name="duplicateProtocolBindings"/>
    /// are precomputed by the caller (every caller computes its own copy from the same input array)
    /// so a serializer that is part of either duplicate group is gated out WITHOUT a diagnostic here
    /// -- that diagnostic is reported once, in bulk, by <see cref="ReportCrossSerializerDiagnostics"/>.
    /// </summary>
    internal static SerializerGate EvaluateGate(
        SerializerInfo serializer,
        ImmutableDictionary<int, string> duplicateSerializerIds,
        ImmutableDictionary<string, string> duplicateProtocolBindings,
        ImmutableArray<MessageInfo> genericDefinitions)
    {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticSpec>();

        // Report serializer-level diagnostics at the [AkkaSerializer<TProtocol>] attribute.
        var serializerAt = new LocationKey(serializer.Key, string.Empty);

        if (string.IsNullOrWhiteSpace(serializer.Name))
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidSerializerName, serializerAt, serializer.ClassName));
            return new SerializerGate(false, diagnostics.ToImmutable());
        }

        if (serializer.SerializerId <= 0)
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidSerializerId, serializerAt, serializer.ClassName, serializer.SerializerId.ToString()));
            return new SerializerGate(false, diagnostics.ToImmutable());
        }

        if (duplicateSerializerIds.ContainsKey(serializer.SerializerId))
            return new SerializerGate(false, ImmutableArray<DiagnosticSpec>.Empty);

        if (duplicateProtocolBindings.ContainsKey(serializer.ProtocolTypeFullName))
            return new SerializerGate(false, ImmutableArray<DiagnosticSpec>.Empty);

        if (!ValidateSerializerShape(serializer, diagnostics))
            return new SerializerGate(false, diagnostics.ToImmutable());

        if (!ValidateProtocolType(serializer, diagnostics))
            return new SerializerGate(false, diagnostics.ToImmutable());

        if (!ValidateObjectTargets(serializer, diagnostics))
            return new SerializerGate(false, diagnostics.ToImmutable());

        if (!ValidateFormatters(serializer.Formatters, serializer.ClassName, new LocationKey(serializer.Key, string.Empty), isSerializer: true, diagnostics))
            return new SerializerGate(false, diagnostics.ToImmutable());

        if (!ValidateClosedGenericRegistrations(serializer, diagnostics))
            return new SerializerGate(false, diagnostics.ToImmutable());

        if (!ValidateGenericDefinitions(serializer, genericDefinitions, diagnostics))
            return new SerializerGate(false, diagnostics.ToImmutable());

        return new SerializerGate(true, diagnostics.ToImmutable());
    }

    /// <summary>
    /// Runs every model-only validation check for one serializer against its message table -- the
    /// SECOND half of the per-serializer pipeline, after <see cref="EvaluateGate"/> has already
    /// passed (there is no reason to validate a message table for a serializer whose own declaration
    /// is broken). Mirrors the call sequence the old single-output emission stage ran inline: resolve
    /// formatters, pick out this serializer's top-level messages, walk to everything reachable from
    /// them, validate the result, then check closed-generic registrations against it. Takes only
    /// symbol-free models -- no <see cref="SourceProductionContext"/>, <see cref="Compilation"/>, or
    /// driver of any kind -- so a test can call it directly on hand-built models (see
    /// GeneratorValidatorSpec.cs) with no generator run at all.
    /// </summary>
    internal static ImmutableArray<DiagnosticSpec> Validate(SerializerInfo serializer, ImmutableArray<MessageInfo> messages, MetadataSchemaTable? metadataSchemas = null, CompilationFacts? facts = null)
    {
        var schemas = metadataSchemas ?? MetadataSchemaTable.Empty;
        var effectiveFacts = facts ?? CompilationFacts.Empty;
        var resolved = ResolveSerializerMessages(serializer, messages, schemas, effectiveFacts);
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticSpec>();
        ValidateResolved(serializer, resolved, effectiveFacts, diagnostics);
        return diagnostics.ToImmutable();
    }

    /// <summary>
    /// Test-only entry point for <see cref="ResolveSerializer"/>, with no duplicate-id/duplicate-
    /// protocol-binding group and no generic-definition list to hand-build: a scenario driving this
    /// directly (see GeneratorResolveSpec.cs) has exactly the one serializer under test in scope, so
    /// those three cross-serializer inputs are trivially empty/derived from <paramref name="messages"/>
    /// itself -- mirroring how <see cref="Validate"/> is <see cref="ResolveSerializer"/>'s
    /// single-serializer counterpart for validation alone.
    /// </summary>
    internal static ResolvedSerializer ResolveSerializerForTests(SerializerInfo serializer, ImmutableArray<MessageInfo> messages, CompilationFacts? facts = null)
    {
        return ResolveSerializer(
            serializer,
            messages,
            ImmutableDictionary<int, string>.Empty,
            ImmutableDictionary<string, string>.Empty,
            ComputeGenericDefinitions(messages),
            MetadataSchemaTable.Empty,
            facts ?? CompilationFacts.Empty);
    }

    /// <summary>
    /// Shared by <see cref="Validate"/> and <see cref="ResolveSerializer"/> so both run the exact same
    /// validation over the exact same <see cref="ResolvedSerializerMessages"/> -- <see cref="ResolveSerializer"/>
    /// calls this with a table it also reuses for code generation; <see cref="Validate"/> computes one
    /// just for the call. There is no closed-generic protocol-coverage scan here anymore: Decision 18
    /// (openspec/changes/messagepack-sourcegen-validation/design.md) retires AKKASG034, since every
    /// registered or expanded construction is now unconditionally a top-level message (see the
    /// adoption rule in <see cref="ResolveSerializerMessages"/>), whether or not it implements the
    /// protocol -- the "registration has no effect" condition AKKASG034 used to guard can no longer
    /// occur.
    /// </summary>
    private static void ValidateResolved(SerializerInfo serializer, ResolvedSerializerMessages resolved, CompilationFacts facts, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        ValidateMessages(serializer, resolved.TopLevelMessages, resolved.ReachableMessages, resolved.ResolvedMessagesByType, resolved.AccessibilityFailuresByType, facts.UnionHierarchies, diagnostics);
    }

    /// <summary>
    /// Fires AKKASG032 for each way the [AkkaSerializer] class declaration itself is unusable as
    /// a codegen target, including an invalid explicit factory declaration.
    /// </summary>
    private static bool ValidateSerializerShape(SerializerInfo serializer, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        var isValid = true;
        var at = new LocationKey(serializer.Key, string.Empty);

        if (!serializer.IsPartial)
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidSerializerShape, at, serializer.ClassName,
                "must be declared 'partial': the generator emits a second declaration of this class"));
            isValid = false;
        }

        if (!serializer.DerivesFromAkkaSerializerBase)
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidSerializerShape, at, serializer.ClassName,
                "must derive from Akka.Serialization.V2.AkkaSerializer: the generated members (Identifier, Manifest, Serialize, Deserialize, SizeHint) are declared as overrides of that base"));
            isValid = false;
        }

        if (serializer.IsGeneric)
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidSerializerShape, at, serializer.ClassName,
                "cannot be a generic type: the generator emits one concrete, closed partial class per [AkkaSerializer] declaration"));
            isValid = false;
        }

        if (serializer.DetailsDeclaration == SerializerDetailsDeclaration.Invalid)
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidSerializerShape,
                new LocationKey(serializer.Key, CreateSerializerDetailsMethodName), serializer.ClassName,
                "must omit CreateSerializerDetails or declare it as 'public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);'"));
            isValid = false;
        }

        return isValid;
    }

    /// <summary>
    /// Fires AKKASG033 when <c>TProtocol</c> in <c>[AkkaSerializer&lt;TProtocol&gt;]</c> is not an
    /// interface. Top-level dispatch matches a message via <c>message.Protocols</c>, which is
    /// populated from <c>INamedTypeSymbol.AllInterfaces</c> (see <see cref="ExtractMessageCore"/>)
    /// -- a class or struct can never appear there, so a non-interface protocol type silently
    /// produces a serializer whose Manifest/Serialize/Deserialize switches have no cases at all.
    /// An empty <see cref="SerializerInfo.ProtocolTypeFullName"/> means the attribute's type
    /// argument was not a named type at all (the extraction stored no name for it) and is exempt,
    /// exactly as the former null-symbol check was.
    /// </summary>
    private static bool ValidateProtocolType(SerializerInfo serializer, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (serializer.ProtocolTypeFullName.Length == 0 || serializer.ProtocolTypeIsInterface)
            return true;

        diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ProtocolTypeMustBeInterface, new LocationKey(serializer.Key, string.Empty),
            serializer.ClassName, ToDisplayName(serializer.ProtocolTypeFullName)));
        return false;
    }

    /// <summary>
    /// Fires AKKASG029 when a named type declared IN THIS COMPILATION implements the serializer's
    /// protocol interface but is not [AkkaSerializable]. Exempt: interfaces and abstract classes
    /// (never concrete runtime message types -- their concrete subtypes are checked individually),
    /// and [AkkaSerializable]-marked open generic definitions (governed entirely by AKKASG022's
    /// registration machinery). An unmarked OPEN GENERIC definition that implements the protocol is
    /// still an error here: with no [AkkaSerializable] on the definition, none of its closed
    /// constructions could ever be registered with [AkkaSerializerIncludes&lt;T&gt;] in the first place.
    /// The generated serializer rejects an unmarked message at runtime, even if it derives
    /// from a registered message.
    /// As of S5, the whole-compilation scan that used to run HERE, per serializer, now runs exactly
    /// once per compilation change for every serializer's protocol at once, inside
    /// <see cref="ComputeCompilationFacts"/> (see <see cref="ComputeLocalImplementorFacts"/>).
    /// This method is now a pure, symbol-free, Compilation-free function of the resolved serializer
    /// plus that precomputed <see cref="CompilationFacts"/> -- it only formats the diagnostic for
    /// each already-identified implementor. Diagnostic id and trigger conditions are unchanged
    /// from before the split. Reports at the SERIALIZER's own attribute
    /// (<c>LocationKey(serializer.Key, "")</c>), never at the unmarked implementor: that implementor
    /// is, by definition, not an attributed type this generator's model knows anything about, and
    /// <see cref="CompilationFacts"/> deliberately carries no location of its own (it must stay
    /// whitespace-insensitive to every candidate type's own declaration -- see that type's doc
    /// comment) so there is no local site on the implementor to point at in the first place.
    /// </summary>
    internal static ImmutableArray<DiagnosticSpec> ValidateProtocolCoverage(SerializerInfo serializer, CompilationFacts facts)
    {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticSpec>();

        if (serializer.ProtocolTypeFullName.Length == 0)
            return diagnostics.ToImmutable();

        var at = new LocationKey(serializer.Key, string.Empty);

        if (facts.LocalUnmarkedImplementorsByProtocol.TryGetValue(serializer.ProtocolTypeKey, out var localImplementors))
        {
            foreach (var implementor in localImplementors)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ProtocolMessageNotSerializable, at,
                    ToDisplayName(implementor.DisplayName ?? string.Empty), ToDisplayName(serializer.ProtocolTypeFullName), serializer.ClassName));
            }
        }

        // Decision 19: AKKASG029 widens to the combined, cross-assembly set. An unmarked implementor
        // declared in a referenced assembly is reported the same way a local one is -- there is no
        // local property or declaration for either shape to attach the diagnostic to, so both report
        // at the serializer's own attribute.
        if (facts.ReferencedAssemblyUnmarkedImplementorsByProtocol.TryGetValue(serializer.ProtocolTypeKey, out var referencedImplementors))
        {
            foreach (var implementor in referencedImplementors)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ProtocolMessageNotSerializable, at,
                    ToDisplayName(implementor.DisplayName ?? string.Empty), ToDisplayName(serializer.ProtocolTypeFullName), serializer.ClassName));
            }
        }

        return diagnostics.ToImmutable();
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> implements the protocol identified by <paramref name="protocolKey"/>.
    /// Builds a comparison-only <see cref="TypeKey"/> (<c>includeDisplayName: false</c>) per
    /// candidate interface and compares it against <paramref name="protocolKey"/> by METADATA identity
    /// -- replacing the former per-interface <c>ToDisplayString</c> call and ordinal string compare.
    /// Equality never reads either side's <see cref="TypeKey.DisplayName"/>, so this scan never
    /// formats a display string for an interface it does not need one for.
    /// <see cref="CouldMatchByMetadataName"/> filters out every interface that cannot possibly match
    /// -- for example a record's compiler-synthesized <c>IEquatable&lt;T&gt;</c>, or any OTHER
    /// serializer's protocol -- with a single, allocation-free string compare, before paying for a
    /// full <see cref="TypeKey.FromSymbol"/> (which recurses into type arguments for a generic
    /// interface). As of S5 this runs once per candidate type per PROTOCOL KEY, inside
    /// <see cref="ComputeLocalImplementorFacts"/> -- once for the whole compilation,
    /// not once per serializer as before -- and its result is never itself cached across candidates
    /// (only the caller's aggregated <see cref="CompilationFacts"/> output is), so skipping the
    /// expensive path for the overwhelming majority of interfaces that were never going to match is
    /// still the whole saving.
    /// </summary>
    private static bool ImplementsProtocol(INamedTypeSymbol candidate, TypeKey protocolKey)
    {
        foreach (var implemented in candidate.AllInterfaces)
        {
            if (!CouldMatchByMetadataName(protocolKey.MetadataName, implemented.MetadataName))
                continue;

            if (TypeKey.FromSymbol(implemented, includeDisplayName: false).Equals(protocolKey))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Cheap, allocation-free pre-filter for <see cref="ImplementsProtocol"/>: whether
    /// <paramref name="candidateMetadataName"/> (an interface's own simple metadata name, arity
    /// suffix included) could possibly be the FINAL segment of <paramref name="protocolMetadataName"/>
    /// (the protocol's full metadata name, as <see cref="TypeKey.MetadataName"/> always builds it --
    /// a namespace/containing-type prefix, then the type's own simple metadata name last). A
    /// necessary, not sufficient, condition: a "yes" still falls through to the authoritative full
    /// <see cref="TypeKey"/> comparison (two different namespaces can share a simple type name), but
    /// a "no" can never be a false negative, since a genuine match's OWN simple metadata name is
    /// always exactly this trailing segment.
    /// </summary>
    private static bool CouldMatchByMetadataName(string protocolMetadataName, string candidateMetadataName)
    {
        if (protocolMetadataName.Length < candidateMetadataName.Length)
            return false;

        if (!protocolMetadataName.EndsWith(candidateMetadataName, StringComparison.Ordinal))
            return false;

        var boundaryIndex = protocolMetadataName.Length - candidateMetadataName.Length - 1;
        return boundaryIndex < 0 || protocolMetadataName[boundaryIndex] is '.' or '+';
    }

    /// <summary>
    /// Every named type declared in <paramref name="compilation"/>'s OWN source (never a referenced
    /// assembly: <see cref="Compilation.Assembly"/> is the assembly being compiled), recursively
    /// including nested types. Used by <see cref="ComputeLocalImplementorFacts"/>,
    /// transiently, inside the S5 compilation-facts stage -- never stored in a cached provider
    /// itself (its CALLER's output is what gets cached; see <see cref="CompilationFacts"/>).
    /// </summary>
    private static IEnumerable<INamedTypeSymbol> GetSourceDeclaredTypes(Compilation compilation)
    {
        return GetSourceDeclaredTypes(compilation.Assembly.GlobalNamespace);
    }

    private static IEnumerable<INamedTypeSymbol> GetSourceDeclaredTypes(INamespaceSymbol ns)
    {
        foreach (var type in ns.GetTypeMembers())
        {
            foreach (var nested in GetSourceDeclaredTypesIncludingSelf(type))
                yield return nested;
        }

        foreach (var nestedNamespace in ns.GetNamespaceMembers())
        {
            foreach (var type in GetSourceDeclaredTypes(nestedNamespace))
                yield return type;
        }
    }

    private static IEnumerable<INamedTypeSymbol> GetSourceDeclaredTypesIncludingSelf(INamedTypeSymbol type)
    {
        yield return type;
        foreach (var nested in type.GetTypeMembers())
        {
            foreach (var descendant in GetSourceDeclaredTypesIncludingSelf(nested))
                yield return descendant;
        }
    }

    /// <summary>
    /// Fires AKKASG060 at every include or formatter attribute that targets <c>System.Object</c>.
    /// Such a target is never a valid message type: adopting it makes the generated serializer bind
    /// object itself, so runtime lookup claims every message no more specific binding claims.
    /// Runs ahead of the individual formatter and registration validators so the include in an
    /// object include-plus-formatter pair is diagnosed in the same pass as its backing formatter.
    /// </summary>
    private static bool ValidateObjectTargets(SerializerInfo serializer, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        var isValid = true;

        if (!serializer.Formatters.IsDefaultOrEmpty)
        {
            foreach (var formatter in serializer.Formatters)
            {
                if (!IsSystemObject(formatter.TargetTypeKey))
                    continue;

                var at = new LocationKey(serializer.Key, FormatterLocationMember(formatter.TargetTypeFullName));
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ObjectSerializationTargetNotSupported, at,
                    "[AkkaSerializerFormatter<object, TFormatter>]", serializer.ClassName));
                isValid = false;
            }
        }

        if (!serializer.ClosedGenericRegistrations.IsDefaultOrEmpty)
        {
            foreach (var registration in serializer.ClosedGenericRegistrations)
            {
                if (!IsSystemObject(registration.Target))
                    continue;

                var at = new LocationKey(serializer.Key, ClosedGenericLocationMember(registration.TargetDisplayName));
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ObjectSerializationTargetNotSupported, at,
                    "[AkkaSerializerIncludes<object>]", serializer.ClassName));
                isValid = false;
            }
        }

        return isValid;
    }

    // Formatter targets carry an "assembly|" prefix on the metadata name; include targets do not.
    private static bool IsSystemObject(TypeKey target) =>
        target.MetadataName is "System.Object" || target.MetadataName?.EndsWith("|System.Object", StringComparison.Ordinal) == true;

    private static bool ValidateFormatters(
        ImmutableArray<FormatterInfo> formatters,
        string ownerName,
        LocationKey ownerLocation,
        bool isSerializer,
        ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (formatters.IsDefaultOrEmpty)
            return true;

        var scope = isSerializer ? $"serializer '{ownerName}'" : $"message '{ownerName}'";
        LocationKey RegistrationLocation(string target) => isSerializer
            ? new LocationKey(ownerLocation.Owner, FormatterLocationMember(target))
            : ownerLocation;

        var isValid = true;
        foreach (var formatter in formatters)
        {
            var at = RegistrationLocation(formatter.TargetTypeFullName);
            if (!formatter.IsTargetSupported)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.FormatterTargetNotSupported, at, ToDisplayName(formatter.TargetTypeFullName), scope));
                isValid = false;
                continue;
            }

            if (formatter.IsAbstract)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidFormatterType, at, ToDisplayName(formatter.FormatterTypeFullName), scope, ToDisplayName(formatter.TargetTypeFullName)));
                isValid = false;
                continue;
            }

            if (formatter.CtorKind == FormatterCtorKind.None)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.FormatterConstructorNotUsable, at, ToDisplayName(formatter.FormatterTypeFullName), scope));
                isValid = false;
            }
        }

        foreach (var duplicate in formatters
                     .Where(formatter => formatter.IsTargetSupported)
                     .GroupBy(formatter => formatter.TargetTypeKey)
                     .Where(group => group.Count() > 1))
        {
            var target = duplicate.Key.DisplayName;
            var at = RegistrationLocation(target);
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.DuplicateFormatterRegistration, at, scope, ToDisplayName(target)));
            isValid = false;
        }

        return isValid;
    }

    private static FormatterInfo? FindInaccessibleFormatter(TypeMapping mapping)
    {
        if (mapping.Formatter is { IsAccessible: false } formatter)
            return formatter;

        foreach (var argument in mapping.TypeArguments)
        {
            if (FindInaccessibleFormatter(argument) is { } inaccessible)
                return inaccessible;
        }

        return null;
    }

    /// <summary>
    /// Fires AKKASG020 when a registration's target has no matching entry in
    /// <see cref="SerializerInfo.ClosedGenericSchemas"/> -- the light spec (see
    /// <see cref="ClosedGenericRegistrationInfo"/>) carries only the target's own key, so a target
    /// this serializer never managed to extract a schema for (not a type, non-generic, unbound, or
    /// its definition lacks <c>[AkkaSerializable]</c>) is exactly the registration with no matching
    /// key in <see cref="SerializerInfo.ClosedGenericSchemas"/>. A <c>ManifestPrefix</c>-only BASE
    /// entry (<see cref="ClosedGenericRegistrationInfo.ManifestPrefix"/> set, <see cref="ClosedGenericRegistrationInfo.Manifest"/>
    /// empty, no <see cref="ClosedGenericRegistrationInfo.ExpansionError"/>) is EXEMPT: Decision 18
    /// says <c>ManifestPrefix</c> alone does not register the literal construction, so it legitimately
    /// has no schema. Also fires AKKASG040 for an <see cref="ClosedGenericRegistrationInfo.ExpansionError"/>
    /// entry, and AKKASG042 (info) once per successfully-expanding <c>ManifestPrefix</c> registration.
    /// </summary>
    private static bool ValidateClosedGenericRegistrations(SerializerInfo serializer, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (serializer.ClosedGenericRegistrations.IsDefaultOrEmpty)
            return true;

        var schemaKeys = new HashSet<TypeKey>();
        foreach (var schema in serializer.ClosedGenericSchemas)
            schemaKeys.Add(schema.Key);

        var isValid = true;

        // AKKASG053: a Manifest on a registration of a non-generic type, which declares its own.
        foreach (var registration in serializer.ClosedGenericRegistrations.Where(r => r.MisplacedManifest.Length > 0))
        {
            var at = new LocationKey(serializer.Key, ClosedGenericLocationMember(registration.TargetDisplayName));
            var ownManifest = registration.Manifest.Length > 0
                ? $" (which currently declares \"{registration.Manifest}\")"
                : " (which declares none yet)";
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ManifestOnNonGenericInclude, at,
                ToDisplayName(registration.TargetDisplayName), serializer.ClassName, registration.MisplacedManifest, ownManifest));
            isValid = false;
        }

        // AKKASG040: a ManifestPrefix registration that could not expand at all.
        foreach (var registration in serializer.ClosedGenericRegistrations.Where(r => r.ExpansionError.Length > 0))
        {
            var at = new LocationKey(serializer.Key, ClosedGenericLocationMember(registration.TargetDisplayName));
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ClosedSetExpansionRequiresClosedSet, at,
                ToDisplayName(registration.TargetDisplayName), registration.ManifestPrefix, serializer.ClassName, registration.ExpansionError));
            isValid = false;
        }

        // AKKASG042 (info): the construction count for every ManifestPrefix registration that DID
        // expand -- grouped by ExpansionGroup, which every member an expansion produced shares.
        var baseRegistrationsByTargetName = serializer.ClosedGenericRegistrations
            .Where(r => r.ExpansionGroup.Length == 0 && r.ManifestPrefix.Length > 0)
            .ToDictionary(r => r.TargetDisplayName, StringComparer.Ordinal);
        foreach (var expansion in serializer.ClosedGenericRegistrations
                     .Where(r => r.ExpansionGroup.Length > 0)
                     .GroupBy(r => r.ExpansionGroup, StringComparer.Ordinal))
        {
            var prefix = baseRegistrationsByTargetName.TryGetValue(expansion.Key, out var baseRegistration) ? baseRegistration.ManifestPrefix : string.Empty;
            var at = new LocationKey(serializer.Key, ClosedGenericLocationMember(expansion.Key));
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ClosedSetExpansionCount, at,
                ToDisplayName(expansion.Key), prefix, serializer.ClassName, expansion.Count().ToString()));
        }

        bool IsManifestPrefixOnlyBase(ClosedGenericRegistrationInfo r) =>
            r.ExpansionGroup.Length == 0 && r.ExpansionError.Length == 0 && r.ManifestPrefix.Length > 0 && r.Manifest.Length == 0;

        bool IsValidRegistration(ClosedGenericRegistrationInfo r) =>
            r.ExpansionError.Length == 0 && (schemaKeys.Contains(r.Target) || IsManifestPrefixOnlyBase(r));

        foreach (var registration in serializer.ClosedGenericRegistrations.Where(r => r.ExpansionError.Length == 0 && !IsValidRegistration(r)))
        {
            // Reports at THIS registration's own [AkkaSerializerIncludes<T>] attribute application --
            // Decision 16: "the registration attribute for a closed generic".
            var at = new LocationKey(serializer.Key, ClosedGenericLocationMember(registration.TargetDisplayName));
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidClosedGenericRegistration, at, ToDisplayName(registration.TargetDisplayName), serializer.ClassName));
            isValid = false;
        }

        foreach (var duplicate in serializer.ClosedGenericRegistrations
                     .Where(IsValidRegistration)
                     .GroupBy(registration => registration.Target)
                     .Where(group => group.Count() > 1))
        {
            var targetDisplayName = duplicate.Key.DisplayName ?? string.Empty;
            var at = new LocationKey(serializer.Key, ClosedGenericLocationMember(targetDisplayName));
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.DuplicateClosedGenericRegistration, at, serializer.ClassName, ToDisplayName(targetDisplayName)));
            isValid = false;
        }

        return isValid;
    }

    /// <summary>
    /// Fires AKKASG022 when a generic <c>[AkkaSerializable]</c> definition implements this
    /// serializer's protocol interface but no closed construction of it is registered: without a
    /// registration the type would silently never serialize, which is exactly the confusing
    /// broken-codegen failure mode this diagnostic replaces.
    /// </summary>
    private static bool ValidateGenericDefinitions(SerializerInfo serializer, ImmutableArray<MessageInfo> genericDefinitions, ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        if (genericDefinitions.IsDefaultOrEmpty || serializer.ProtocolTypeFullName.Length == 0)
            return true;

        var isValid = true;
        foreach (var definition in genericDefinitions)
        {
            if (!definition.Protocols.Contains(serializer.ProtocolTypeFullName))
                continue;

            var hasRegistration = serializer.ClosedGenericSchemas.Any(schema =>
                string.Equals(schema.DefinitionFullName, definition.FullyQualifiedName, StringComparison.Ordinal));
            if (hasRegistration)
                continue;

            // Reports at the SERIALIZER's own attribute: the fix ("register each closed construction
            // with [AkkaSerializerIncludes<T>] ... on the serializer class") is an edit to the serializer,
            // not to the generic definition itself.
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.GenericSerializableRequiresRegistration, new LocationKey(serializer.Key, string.Empty),
                ToDisplayName(definition.FullyQualifiedName), ToDisplayName(serializer.ProtocolTypeFullName), serializer.ClassName));
            isValid = false;
        }

        return isValid;
    }

    private static ImmutableArray<MessageInfo> CollectReachableMessages(
        ImmutableArray<MessageInfo> topLevelMessages,
        ImmutableDictionary<TypeKey, MessageInfo> allMessagesByType)
    {
        var messages = ImmutableArray.CreateBuilder<MessageInfo>();
        var visited = new HashSet<TypeKey>();
        var pending = new Queue<MessageInfo>(topLevelMessages);

        while (pending.Count > 0)
        {
            var message = pending.Dequeue();
            if (!visited.Add(message.Key))
                continue;

            messages.Add(message);
            var referencedObjectTypes = new HashSet<TypeKey>();
            foreach (var field in message.Fields)
            {
                foreach (var objectMapping in EnumerateObjectMappings(field.Mapping))
                    referencedObjectTypes.Add(objectMapping.Key);

                // Union members are reachable exactly like nested Object fields: each member needs
                // its Write/Read/SizeOf methods generated for the union dispatch to call into.
                foreach (var site in field.EnumerateUnionSites())
                {
                    foreach (var unionMember in site.Members)
                    {
                        if (unionMember.IsSupported)
                            referencedObjectTypes.Add(unionMember.Key);
                    }
                }
            }

            foreach (var typeKey in referencedObjectTypes)
            {
                if (allMessagesByType.TryGetValue(typeKey, out var nestedMessage))
                    pending.Enqueue(nestedMessage);
            }
        }

        return messages.ToImmutable();
    }

    /// <summary>
    /// The kind that decides which diagnostic a field gets. A non-collection field is its own
    /// <see cref="TypeMapping.Kind"/>. A collection field is usable only if every element, key, and
    /// value is, so one that still holds an unusable leaf after formatter resolution (see
    /// <see cref="ResolveMessages"/>) reports exactly what it did when extraction collapsed such a
    /// collection up front: <see cref="FieldKind.UnsupportedEnumUnderlyingType"/> (AKKASG014, naming
    /// the enum) when the first unusable leaf is an unsupported enum, otherwise
    /// <see cref="FieldKind.Unsupported"/> (AKKASG003, naming the full field type). "First" is
    /// depth-first with a dictionary key before its value -- the order the old collapse resolved
    /// ties in. <paramref name="deciding"/> is the leaf (or, for a non-collection field, the field's
    /// own mapping) the diagnostic's details come from.
    /// </summary>
    private static FieldKind GetDiagnosticKind(FieldInfo field, out TypeMapping deciding)
    {
        deciding = field.Mapping;
        if (field.Mapping.TypeArguments.IsEmpty || !FindUnusableLeaf(field.Mapping, out var leaf))
            return field.Mapping.Kind;

        deciding = leaf;
        return leaf.Kind == FieldKind.UnsupportedEnumUnderlyingType
            ? FieldKind.UnsupportedEnumUnderlyingType
            : FieldKind.Unsupported;
    }

    /// <summary>
    /// Depth-first search (key before value) for the first collection element/key/value mapping that no
    /// generated code path can serve: <see cref="FieldKind.Unsupported"/>,
    /// <see cref="FieldKind.MissingSerializableDefinition"/>, or
    /// <see cref="FieldKind.UnsupportedEnumUnderlyingType"/>. A leaf a formatter resolved is already
    /// <see cref="FieldKind.Formatted"/> by the time validation runs, so it is never found here.
    /// </summary>
    private static bool FindUnusableLeaf(TypeMapping mapping, out TypeMapping leaf)
    {
        foreach (var argument in mapping.TypeArguments)
        {
            if (argument.Kind is FieldKind.Unsupported or FieldKind.MissingSerializableDefinition or FieldKind.UnsupportedEnumUnderlyingType)
            {
                leaf = argument;
                return true;
            }

            if (FindUnusableLeaf(argument, out leaf))
                return true;
        }

        leaf = default;
        return false;
    }

    // Walks a mapping and its collection element/key/value mappings, yielding every Object mapping
    // found. A nested [AkkaSerializable] type used only inside a collection (a List<Reading>
    // element, say) is found this way too. Yields the full mapping, not just its name, so a caller
    // can read its flags; a caller that only needs names can project TypeFullName itself.
    private static IEnumerable<TypeMapping> EnumerateObjectMappings(TypeMapping mapping)
    {
        if (mapping.Kind == FieldKind.Object)
            yield return mapping;

        foreach (var argument in mapping.TypeArguments)
        {
            foreach (var nested in EnumerateObjectMappings(argument))
                yield return nested;
        }
    }

    private static ImmutableArray<DiagnosticSpec> ValidateMessageShape(
        TypeKey key, LocationKey at, IEnumerable<int> indices, bool allowEmpty,
        string inaccessibleReason, ImmutableArray<InvalidFieldInfo> invalidFields)
    {
        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticSpec>();
        var fieldIndices = indices.ToArray();
        var name = ToDisplayName(key.DisplayName);
        if (inaccessibleReason.Length > 0)
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.MessageTypeNotAccessible, at, name, inaccessibleReason));
        if (fieldIndices.Length == 0 && !allowEmpty)
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.MissingFields, at, name));
        foreach (var duplicate in fieldIndices.GroupBy(index => index).Where(group => group.Count() > 1))
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.DuplicateFieldIndex, at, name, duplicate.Key.ToString()));
        foreach (var field in invalidFields)
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.FieldPropertyNotAccessible,
                new LocationKey(key, field.PropertyName), field.PropertyName, name, field.Reason));
        return diagnostics.ToImmutable();
    }

    private static bool IsLocallyReportedShapeDiagnostic(
        DiagnosticSpec diagnostic, ResolvedSerializer resolved, ImmutableArray<MessageInfo?> declarations)
    {
        if (diagnostic.Key is not (DiagnosticKey.MissingFields or DiagnosticKey.DuplicateFieldIndex
            or DiagnosticKey.MessageTypeNotAccessible or DiagnosticKey.FieldPropertyNotAccessible))
            return false;

        foreach (var message in resolved.ReachableMessages)
        {
            var at = diagnostic.Key == DiagnosticKey.FieldPropertyNotAccessible
                ? new LocationKey(message.Key, diagnostic.At?.Member ?? string.Empty)
                : MessageTypeLocationKey(resolved.Serializer, message);
            if (diagnostic.At != at)
                continue;
            return declarations.Any(declaration => declaration != null &&
                (declaration.Key.Equals(message.Key) || declaration.IsGenericDefinition &&
                    string.Equals(declaration.Key.MetadataName, message.Key.MetadataName, StringComparison.Ordinal)));
        }
        return false;
    }

    private static bool ValidateMessages(
        SerializerInfo serializer,
        ImmutableArray<MessageInfo> topLevelMessages,
        ImmutableArray<MessageInfo> reachableMessages,
        ImmutableDictionary<TypeKey, MessageInfo> messagesByType,
        ImmutableDictionary<TypeKey, AccessibilityFailure> accessibilityFailuresByType,
        UnionHierarchyFacts unionHierarchies,
        ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        var isValid = true;
        foreach (var message in topLevelMessages.Where(message => string.IsNullOrWhiteSpace(message.Manifest)))
        {
            // A closed-generic SCHEMA can be top-level too (its construction implements the
            // protocol directly) -- MessageTypeLocationKey redirects to its own registration
            // attribute in that case, since the construction itself has no separate syntax.
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.MissingManifest, MessageTypeLocationKey(serializer, message), ToDisplayName(message.FullyQualifiedName)));
            isValid = false;
        }

        foreach (var duplicate in topLevelMessages
                     .Where(m => !string.IsNullOrWhiteSpace(m.Manifest))
                     .GroupBy(m => m.Manifest, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
        {
            var typeNames = string.Join(", ", duplicate.Select(m => ToDisplayName(m.FullyQualifiedName)));

            // Spans multiple messages -- no single message owns this diagnostic, so it reports at the
            // serializer's own attribute instead.
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.DuplicateManifest, new LocationKey(serializer.Key, string.Empty), serializer.ClassName, duplicate.Key, typeNames));
            isValid = false;
        }

        foreach (var message in reachableMessages)
        {
            // Type-level diagnostics on a closed-generic SCHEMA (MissingFields, NoMatchingConstructor,
            // ConstructorParameterNotCovered, DuplicateFieldIndex below) redirect to that
            // construction's own registration attribute -- see MessageTypeLocationKey's doc comment.
            var messageAt = MessageTypeLocationKey(serializer, message);
            var formatterAt = message.ForeignAssemblyName.Length == 0
                ? messageAt
                : new LocationKey(serializer.Key, string.Empty);
            if (!ValidateFormatters(message.Formatters, ToDisplayName(message.FullyQualifiedName), formatterAt, isSerializer: false, diagnostics))
                isValid = false;

            foreach (var field in message.Fields)
            {
                var inaccessible = field.Formatter is { IsAccessible: false } formatter
                    ? formatter
                    : FindInaccessibleFormatter(field.Mapping);
                if (inaccessible == null)
                    continue;

                var at = message.ForeignAssemblyName.Length == 0 && !message.IsTopLevelUnion
                    ? new LocationKey(message.Key, field.Name)
                    : formatterAt;
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.FormatterTypeNotAccessible, at,
                    ToDisplayName(inaccessible.FormatterTypeFullName), ToDisplayName(inaccessible.TargetTypeFullName),
                    ToDisplayName(message.FullyQualifiedName), serializer.ClassName));
                isValid = false;
            }

            var shapeDiagnostics = ValidateMessageShape(message.Key, messageAt,
                message.Fields.Select(field => field.Index), message.AllowEmpty,
                message.InaccessibleReason, message.InvalidFields);
            diagnostics.AddRange(shapeDiagnostics);
            if (!shapeDiagnostics.IsEmpty)
                isValid = false;

            // Read-side reconstruction: either no constructor could be selected, or the selected
            // constructor leaves [AkkaField] properties uncovered with no accessible setter to fall
            // back on -- both make deserialize impossible to generate. Not any one field's fault, so
            // reports at the message type itself.
            foreach (var error in message.ConstructionPlan.Errors)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.NoMatchingConstructor, messageAt, ToDisplayName(message.FullyQualifiedName), error));
                isValid = false;
            }

            // Advisory only: the selected constructor still works (its defaulted parameter is simply
            // never supplied), but the parameter's value silently reverts to its default on every
            // deserialize because no [AkkaField] property feeds it. The parameter need not even
            // correspond to an [AkkaField] property, so this reports at the message type itself too.
            foreach (var parameterName in message.ConstructionPlan.UncoveredDefaultedParameters)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.ConstructorParameterNotCovered, messageAt, parameterName, ToDisplayName(message.FullyQualifiedName)));
            }

            foreach (var field in message.Fields.Where(field => GetDiagnosticKind(field, out _) == FieldKind.Unsupported))
            {
                var at = new LocationKey(message.Key, field.Name);
                diagnostics.Add(field.Mapping.SuggestsEnvelopeOrUnion
                    ? new DiagnosticSpec(DiagnosticKey.UnsupportedFieldTypePolymorphic, at, field.Name, ToDisplayName(message.FullyQualifiedName), ToDisplayName(field.DeclaredTypeFullName))
                    : new DiagnosticSpec(DiagnosticKey.UnsupportedFieldType, at, field.Name, ToDisplayName(message.FullyQualifiedName), ToDisplayName(field.DeclaredTypeFullName)));
                isValid = false;
            }

            foreach (var field in message.Fields.Where(field => field.Mapping.Kind == FieldKind.MissingSerializableDefinition))
            {
                ReportMissingNestedSchema(message, field.Name, field.TypeFullName, field.Mapping, serializer.ClassName, accessibilityFailuresByType, diagnostics);
                isValid = false;
            }

            foreach (var field in message.Fields.Where(field => GetDiagnosticKind(field, out _) == FieldKind.UnsupportedEnumUnderlyingType))
            {
                // For a collection field the enum is the unusable element/key/value, not the field.
                GetDiagnosticKind(field, out var enumMapping);
                var at = new LocationKey(message.Key, field.Name);
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnsupportedEnumUnderlyingType, at, field.Name, ToDisplayName(message.FullyQualifiedName), ToDisplayName(enumMapping.TypeFullName), ToDisplayName(enumMapping.EnumUnderlyingTypeName)));
                isValid = false;
            }

            foreach (var field in message.Fields)
            {
                foreach (var site in field.EnumerateUnionSites())
                {
                    if (!ValidateUnionField(message, field.Name, site, messagesByType, accessibilityFailuresByType, unionHierarchies, serializer.ClassName, diagnostics))
                        isValid = false;
                }
            }

            // A nested value has an exact wire contract. A known subclass is an error
            // (AKKASG052); otherwise warn that subclass values will be rejected (AKKASG059).
            foreach (var field in message.Fields)
            {
                HashSet<TypeKey>? seenTypes = null;
                foreach (var nested in EnumerateNestedValueMappings(field.Mapping))
                {
                    if (!(seenTypes ??= new HashSet<TypeKey>()).Add(nested.Key))
                        continue;

                    var typeName = ToDisplayName(nested.TypeFullName);
                    var at = message.ForeignAssemblyName.Length == 0 && !message.IsTopLevelUnion
                        ? new LocationKey(message.Key, field.Name)
                        : formatterAt;
                    if (!unionHierarchies.SubclassesByNestedValueKey.TryGetValue(nested.Key, out var subclasses))
                    {
                        if (message.ForeignAssemblyName.Length == 0
                            && messagesByType.TryGetValue(nested.Key, out var nestedMessage)
                            && nestedMessage is { ForeignAssemblyName.Length: 0, IsSealed: false, IsAbstract: false, IsValueType: false, IsFormatterBacked: false })
                        {
                            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.NestedValueNotSealed, at,
                                field.Name, ToDisplayName(message.FullyQualifiedName), typeName));
                        }

                        continue;
                    }

                    var subclassNames = string.Join(", ", subclasses.Select(subclass => "'" + ToDisplayName(subclass.DisplayName ?? string.Empty) + "'"));
                    var fix = field.Mapping.Kind == FieldKind.Object
                        ? $"Seal '{typeName}', or make it abstract and remove its [AkkaSerializable] so the property becomes a union of its [AkkaSerializable] subclasses"
                        : AppearsOutsideDictionaryKey(field.Mapping, nested.Key, isKey: false)
                            ? $"Seal '{typeName}', or make it abstract and remove its [AkkaSerializable] so a collection element or dictionary value becomes a union of its [AkkaSerializable] subclasses (a dictionary key cannot be a union)"
                            : $"Seal '{typeName}'";
                    diagnostics.Add(new DiagnosticSpec(DiagnosticKey.NestedValueHasSubclasses, at,
                        field.Name, ToDisplayName(message.FullyQualifiedName), typeName, subclassNames, fix));
                    isValid = false;
                }
            }

            // An Object mapping that resolves to no known message would generate a call to a
            // nonexistent Write/Read/SizeOf method. ReportMissingNestedSchema tells apart three ways
            // that happens: a genuine unregistered closed generic construction (AKKASG023), a
            // referenced-assembly type this compilation cannot see or read a member of even though it
            // carries [AkkaSerializable] (AKKASG039), or a non-generic type with no [AkkaSerializable]
            // anywhere this generator can see (AKKASG007, cross-assembly wording when the type's
            // declaring assembly says so).
            foreach (var field in message.Fields)
            {
                // A collection that already failed on an unusable element/key/value is reported once,
                // for the whole field (AKKASG003/AKKASG014 above), exactly as when extraction used to
                // collapse it -- its other, healthy-looking leaves must not add a second diagnostic.
                if (!field.Mapping.TypeArguments.IsEmpty && FindUnusableLeaf(field.Mapping, out _))
                    continue;

                var seenTypeKeys = new HashSet<TypeKey>();
                foreach (var objectMapping in EnumerateObjectMappings(field.Mapping))
                {
                    if (!seenTypeKeys.Add(objectMapping.Key) || messagesByType.ContainsKey(objectMapping.Key))
                        continue;

                    ReportMissingNestedSchema(message, field.Name, objectMapping.TypeFullName, objectMapping, serializer.ClassName, accessibilityFailuresByType, diagnostics);
                    isValid = false;
                }
            }
        }

        foreach (var collision in reachableMessages
                     .GroupBy(GetMessageMethodName, StringComparer.Ordinal)
                     .Where(group => group.Select(m => m.Key).Distinct().Count() > 1))
        {
            var typeNames = string.Join(", ", collision.Select(m => ToDisplayName(m.FullyQualifiedName)));

            // Spans multiple messages -- no single message owns this diagnostic, so it reports at the
            // serializer's own attribute instead.
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.DuplicateGeneratedName, new LocationKey(serializer.Key, string.Empty), serializer.ClassName, collision.Key, typeNames));
            isValid = false;
        }

        return isValid;
    }

    // Decision table for a nested type this generator cannot serialize today: a closed generic
    // construction reports AKKASG023 (register it with [AkkaSerializerIncludes<T>]); a type declared in a
    // referenced assembly that this compilation cannot see (or cannot read a member of) reports the
    // new AKKASG039; a type declared in a referenced assembly with no schema this generator can read
    // at all reports the AKKASG007 cross-assembly wording; anything else reports the plain AKKASG007
    // message. Reports at the LOCAL referencing property -- per Decision 16, this is true even for
    // both cross-assembly variants: the foreign type's own assembly gets no diagnostic at all, since
    // no generator work runs there.
    private static void ReportMissingNestedSchema(
        MessageInfo message,
        string fieldName,
        string typeFullName,
        TypeMapping mapping,
        string serializerClassName,
        ImmutableDictionary<TypeKey, AccessibilityFailure> accessibilityFailuresByType,
        ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        var at = new LocationKey(message.Key, fieldName);

        if (mapping.IsGenericConstruction)
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnregisteredClosedGenericField, at, fieldName, ToDisplayName(message.FullyQualifiedName), ToDisplayName(typeFullName), serializerClassName));
            return;
        }

        if (mapping.ForeignAssemblyName.Length > 0 && accessibilityFailuresByType.TryGetValue(mapping.Key, out var failure))
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.NestedFieldNotAccessibleCrossAssembly, at, fieldName, ToDisplayName(message.FullyQualifiedName), ToDisplayName(typeFullName), mapping.ForeignAssemblyName, failure.Description, serializerClassName));
            return;
        }

        diagnostics.Add(mapping.ForeignAssemblyName.Length > 0
            ? new DiagnosticSpec(DiagnosticKey.MissingNestedSerializableDefinitionCrossAssembly, at, fieldName, ToDisplayName(message.FullyQualifiedName), ToDisplayName(typeFullName), mapping.ForeignAssemblyName, serializerClassName)
            : new DiagnosticSpec(DiagnosticKey.MissingNestedSerializableDefinition, at, fieldName, ToDisplayName(message.FullyQualifiedName), ToDisplayName(typeFullName)));
    }

    // AKKASG034 is retired (Decision 18): a registration's construction is now unconditionally a
    // top-level message (see the adoption rule in ResolveSerializerMessages), whether or not it
    // implements the protocol or is reachable from any [AkkaField] property, so the "the
    // registration has no effect" condition this coverage scan used to guard can no longer occur.

    // Reports AKKASG015 for a union member with no known message, or AKKASG039 when the member IS
    // [AkkaSerializable] but this compilation cannot see it or one of its members. A same-assembly
    // member with no known message gets the plain AKKASG015 message.
    private static void ReportUnionMemberNotSerializable(
        MessageInfo message,
        string fieldName,
        UnionMemberInfo member,
        string serializerClassName,
        ImmutableDictionary<TypeKey, AccessibilityFailure> accessibilityFailuresByType,
        ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        // Both cross-assembly variants report at the LOCAL referencing field too -- per Decision 16,
        // the foreign member type's own assembly gets no diagnostic at all.
        var at = new LocationKey(message.Key, fieldName);

        if (member.ForeignAssemblyName.Length > 0 && accessibilityFailuresByType.TryGetValue(member.Key, out var failure))
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnionMemberNotAccessibleCrossAssembly, at, ToDisplayName(member.TypeFullName), fieldName, ToDisplayName(message.FullyQualifiedName), member.ForeignAssemblyName, failure.Description, serializerClassName));
            return;
        }

        diagnostics.Add(member.ForeignAssemblyName.Length > 0
            ? new DiagnosticSpec(DiagnosticKey.UnionMemberNotSerializableCrossAssembly, at, ToDisplayName(member.TypeFullName), fieldName, ToDisplayName(message.FullyQualifiedName), member.ForeignAssemblyName, serializerClassName)
            : new DiagnosticSpec(DiagnosticKey.UnionMemberNotSerializable, at, ToDisplayName(member.TypeFullName), fieldName, ToDisplayName(message.FullyQualifiedName)));
    }

    /// <summary>
    /// Whether <paramref name="key"/> is written anywhere in <paramref name="mapping"/> other than as a
    /// dictionary key. Only then can a collection element or dictionary value become a union; a type
    /// that appears solely as a key has no union fix.
    /// </summary>
    private static bool AppearsOutsideDictionaryKey(TypeMapping mapping, TypeKey key, bool isKey)
    {
        if (!isKey && mapping.Kind == FieldKind.Object && mapping.Key.Equals(key))
            return true;

        var isDictionary = IsMapLikeKind(mapping.Kind);
        for (var i = 0; i < mapping.TypeArguments.Length; i++)
        {
            if (AppearsOutsideDictionaryKey(mapping.TypeArguments[i], key, isDictionary && i == 0))
                return true;
        }

        return false;
    }

    private static bool ValidateUnionField(
        MessageInfo message,
        string fieldName,
        UnionSite site,
        ImmutableDictionary<TypeKey, MessageInfo> messagesByType,
        ImmutableDictionary<TypeKey, AccessibilityFailure> accessibilityFailuresByType,
        UnionHierarchyFacts unionHierarchies,
        string serializerClassName,
        ImmutableArray<DiagnosticSpec>.Builder diagnostics)
    {
        var isValid = true;

        // Every union diagnostic below reports at the FIELD carrying the union -- not at any one
        // member's own declaration, which may not even be in this compilation.
        var at = new LocationKey(message.Key, fieldName);
        var unionKey = site.Key;
        var unionDisplayName = ToDisplayName(unionKey.DisplayName ?? site.TypeFullName);

        // AKKASG048: a discovered set only sees [AkkaSerializable] types, so a derived type that
        // forgot the attribute silently drops out of dispatch and fails on its first write.
        var hasUnmarkedImplementor = false;
        if (site.IsDiscovered && unionHierarchies.UnmarkedImplementorsByKey.TryGetValue(unionKey, out var unmarkedImplementors))
        {
            foreach (var implementor in unmarkedImplementors)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnionImplementorNotSerializable, at,
                    ToDisplayName(implementor.DisplayName ?? string.Empty), unionDisplayName, fieldName, ToDisplayName(message.FullyQualifiedName)));
                hasUnmarkedImplementor = true;
            }

            if (hasUnmarkedImplementor)
                isValid = false;
        }

        // AKKASG019, empty set: a discovered set can resolve to nothing -- an interface or abstract
        // class nothing [AkkaSerializable] implements. Generating a dispatch helper with no arms only
        // produces dead code that throws on every call. When the set is empty BECAUSE its
        // implementors are unmarked, AKKASG048 above already names the fix.
        if (site.Members.IsEmpty)
        {
            if (!hasUnmarkedImplementor)
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidUnionMemberSet, at, fieldName, ToDisplayName(message.FullyQualifiedName),
                    $"no [AkkaSerializable] type derives from or implements '{unionDisplayName}', so the union has no members; mark its implementations [AkkaSerializable] with a Manifest, or type the property as object for an envelope payload"));
            }

            return false;
        }

        // Grouped by TypeKey (not display text) so two distinct types that happen to render the
        // same display string are never mistaken for a duplicate declaration of one type.
        foreach (var duplicate in site.Members
                     .GroupBy(member => member.Key)
                     .Where(group => group.Count() > 1))
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.InvalidUnionMemberSet, at, fieldName, ToDisplayName(message.FullyQualifiedName), $"member type '{ToDisplayName(duplicate.Key.DisplayName ?? string.Empty)}' is declared more than once"));
            isValid = false;
        }

        var manifests = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var member in site.Members)
        {
            if (!member.IsSupported || !messagesByType.TryGetValue(member.Key, out var memberMessage))
            {
                ReportUnionMemberNotSerializable(message, fieldName, member, serializerClassName, accessibilityFailuresByType, diagnostics);
                isValid = false;
                continue;
            }

            // Advisory tier for member types whose exact-runtime-type dispatch is compromised:
            //  - abstract member (AKKASG036, Warning): dispatch can NEVER select it -- an abstract
            //    type is never a runtime type, so its branch is dead code;
            //  - merely unsealed member (AKKASG025, Warning): works, but an undeclared subtype of
            //    it fails at write time -- worth surfacing, not worth failing.
            // An abstract member fires AKKASG036 ONLY: it is definitionally unsealed, and stacking
            // the weaker AKKASG025 on top of it would be noise.
            if (member.IsAbstract)
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnionMemberAbstract, at, ToDisplayName(member.TypeFullName), fieldName, ToDisplayName(message.FullyQualifiedName)));
            else if (!member.IsSealed)
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnionMemberNotSealed, at, ToDisplayName(member.TypeFullName), fieldName, ToDisplayName(message.FullyQualifiedName)));

            if (string.IsNullOrWhiteSpace(memberMessage.Manifest))
            {
                diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnionMemberMissingManifest, at, ToDisplayName(member.TypeFullName), fieldName, ToDisplayName(message.FullyQualifiedName)));
                isValid = false;
                continue;
            }

            if (!manifests.TryGetValue(memberMessage.Manifest, out var typesWithManifest))
            {
                typesWithManifest = new List<string>();
                manifests[memberMessage.Manifest] = typesWithManifest;
            }

            typesWithManifest.Add(member.TypeFullName);
        }

        foreach (var collision in manifests.Where(pair => pair.Value.Distinct(StringComparer.Ordinal).Count() > 1))
        {
            diagnostics.Add(new DiagnosticSpec(DiagnosticKey.UnionMemberManifestCollision, at, fieldName, ToDisplayName(message.FullyQualifiedName), collision.Key, string.Join(", ", collision.Value.Select(ToDisplayName))));
            isValid = false;
        }

        return isValid;
    }

    /// <summary>
    /// Strips a leading <c>global::</c> prefix from a fully-qualified type name string for display
    /// in a <see cref="Diagnostic"/> message ONLY. Every internal use of a fully-qualified name --
    /// dictionary keys, equality/grouping comparisons, and text appended into emitted source --
    /// keeps the raw <c>global::</c>-qualified form produced by <see cref="GetFullyQualifiedTypeName"/>
    /// and <see cref="SymbolDisplayFormat.FullyQualifiedFormat"/>; this helper must be applied only
    /// to the arguments carried by a <see cref="DiagnosticSpec"/> at each call site above.
    /// </summary>
    private static string ToDisplayName(string fullyQualifiedName)
    {
        return fullyQualifiedName.StartsWith("global::", StringComparison.Ordinal)
            ? fullyQualifiedName.Substring("global::".Length)
            : fullyQualifiedName;
    }
}
