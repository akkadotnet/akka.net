//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.Emission.cs" company="Akka.NET Project">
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
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Akka.Serialization.V2.Generators;

/// <summary>
/// The per-serializer view of the message table computed by <see cref="AkkaSerializerGenerator.ResolveSerializerMessages"/>:
/// every message with hand-written formatters swapped in (<see cref="ResolvedMessagesByType"/>),
/// which of those are top-level (dispatched directly by this serializer's Manifest/Serialize/
/// Deserialize switches), and which are reachable from a top-level message (and therefore need
/// generated Write/Read/SizeOf methods at all). Computed once per gate-passing serializer and shared
/// between validation (<see cref="AkkaSerializerGenerator.Validate"/>) and the cached
/// <see cref="AkkaSerializerGenerator.ResolvedSerializer"/> model (<see cref="AkkaSerializerGenerator.ResolveSerializer"/>)
/// so the two never see a different message table for the same input. Not itself a cached pipeline
/// model -- like <see cref="SerializerGate"/>, it lives at namespace scope instead of nested under
/// <see cref="AkkaSerializerGenerator"/>.
/// </summary>
internal readonly struct ResolvedSerializerMessages
{
    public ResolvedSerializerMessages(
        ImmutableArray<AkkaSerializerGenerator.MessageInfo> topLevelMessages,
        ImmutableArray<AkkaSerializerGenerator.MessageInfo> reachableMessages,
        ImmutableDictionary<AkkaSerializerGenerator.TypeKey, AkkaSerializerGenerator.MessageInfo> resolvedMessagesByType,
        ImmutableDictionary<AkkaSerializerGenerator.TypeKey, AkkaSerializerGenerator.AccessibilityFailure> accessibilityFailuresByType)
    {
        AccessibilityFailuresByType = accessibilityFailuresByType;
        TopLevelMessages = topLevelMessages;
        ReachableMessages = reachableMessages;
        ResolvedMessagesByType = resolvedMessagesByType;
    }

    public ImmutableArray<AkkaSerializerGenerator.MessageInfo> TopLevelMessages { get; }
    public ImmutableArray<AkkaSerializerGenerator.MessageInfo> ReachableMessages { get; }
    public ImmutableDictionary<AkkaSerializerGenerator.TypeKey, AkkaSerializerGenerator.MessageInfo> ResolvedMessagesByType { get; }
    public ImmutableDictionary<AkkaSerializerGenerator.TypeKey, AkkaSerializerGenerator.AccessibilityFailure> AccessibilityFailuresByType { get; }
}

public sealed partial class AkkaSerializerGenerator
{
    /// <summary>
    /// Every non-null message model, cast down from the raw collected array. Shared by
    /// <see cref="ReportCrossSerializerDiagnostics"/>, <see cref="ReportProtocolCoverage"/>, and the
    /// per-serializer <see cref="ResolveSerializer"/> step so the three never risk computing this
    /// projection differently.
    /// </summary>
    private static ImmutableArray<MessageInfo> ComputeDeclaredMessages(ImmutableArray<MessageInfo?> messages)
    {
        return messages
            .Where(message => message != null)
            .Cast<MessageInfo>()
            .ToImmutableArray();
    }

    /// <summary>
    /// Generic definitions are placeholders: never serialized, never top-level, never in the
    /// message dictionary (their arity-less key could even collide with a same-named non-generic
    /// type). They exist only for the AKKASG022/AKKASG037 checks.
    /// </summary>
    private static ImmutableArray<MessageInfo> ComputeGenericDefinitions(ImmutableArray<MessageInfo> declaredMessages)
    {
        return declaredMessages
            .Where(message => message.IsGenericDefinition)
            .ToImmutableArray();
    }

    /// <summary>
    /// The cross-serializer diagnostics that cannot be attached to any one serializer's
    /// <see cref="ResolvedSerializer"/> without either duplicating them (one copy per serializer) or
    /// picking an arbitrary "owner" serializer to carry them: AKKASG013 (duplicate serializer id),
    /// AKKASG031 (duplicate protocol binding), and AKKASG037 (Manifest ignored on a generic
    /// definition, which is not even serializer-scoped). Registered as its own
    /// <c>RegisterSourceOutput</c> over the collected serializers and messages, separate from
    /// <see cref="ResolveSerializer"/>'s per-serializer output, so each of these is reported EXACTLY
    /// ONCE regardless of how many serializers are declared -- the per-serializer output would
    /// otherwise need to single out one serializer as the "owner" to avoid reporting a duplicate-id
    /// pair once per serializer in the group. This mirrors the diagnostics-only shape
    /// <see cref="ReportProtocolCoverage"/> already used for AKKASG029. As of S6 this also combines
    /// the merged <see cref="LocationBag"/>: AKKASG013/AKKASG031 report at the FIRST serializer in
    /// their duplicate group (declaration order, i.e. array order) since no single serializer owns a
    /// group spanning several of them; AKKASG037 reports at the generic definition's OWN message
    /// location, since it is not serializer-scoped at all.
    /// </summary>
    private static void ReportCrossSerializerDiagnostics(
        SourceProductionContext context,
        ImmutableArray<SerializerInfo?> serializers,
        ImmutableArray<MessageInfo?> messages,
        LocationBag locations)
    {
        var duplicateSerializerIds = ComputeDuplicateSerializerIds(serializers);

        foreach (var duplicate in duplicateSerializerIds)
        {
            SerializerInfo owner = serializers.First(s => s != null && s.SerializerId == duplicate.Key)!;
            var spec = new DiagnosticSpec(DiagnosticKey.DuplicateSerializerId, new LocationKey(owner.Key, string.Empty),
                duplicate.Key.ToString(), duplicate.Value);
            context.ReportDiagnostic(DiagnosticRegistry.ToDiagnostic(spec, locations));
        }

        // Same computation as duplicateSerializerIds above, grouped on the protocol interface
        // instead of the numeric id: two [AkkaSerializer] classes bound to the same protocol is
        // silent last-wins at runtime registration today (AKKASG031).
        var duplicateProtocolBindings = ComputeDuplicateProtocolBindings(serializers);

        foreach (var duplicate in duplicateProtocolBindings)
        {
            SerializerInfo owner = serializers.First(s => s != null && string.Equals(s.ProtocolTypeFullName, duplicate.Key, StringComparison.Ordinal))!;
            var spec = new DiagnosticSpec(DiagnosticKey.DuplicateProtocolBinding, new LocationKey(owner.Key, string.Empty),
                ToDisplayName(duplicate.Key), duplicate.Value);
            context.ReportDiagnostic(DiagnosticRegistry.ToDiagnostic(spec, locations));
        }

        var declaredMessages = ComputeDeclaredMessages(messages);

        // Advisory only (AKKASG037): a Manifest on a generic [AkkaSerializable] DEFINITION is
        // silently ignored -- the definition is never serialized directly (see ExtractMessage),
        // and every registered closed construction carries its own per-construction Manifest from
        // [AkkaSerializerIncludes<T>]. Reported once per definition, independent of any serializer, at the
        // definition's own message-level location.
        foreach (var definition in declaredMessages.Where(message => message.IsGenericDefinition && !string.IsNullOrWhiteSpace(message.Manifest)))
        {
            var spec = new DiagnosticSpec(DiagnosticKey.ManifestIgnoredOnGenericDefinition, new LocationKey(definition.Key, string.Empty),
                ToDisplayName(definition.FullyQualifiedName), definition.Manifest);
            context.ReportDiagnostic(DiagnosticRegistry.ToDiagnostic(spec, locations));
        }

        // Decision 18's one-owner rule (AKKASG041): a message type belongs to only one serializer's
        // closed set in this compilation, whether it gets there by implementing a protocol or by an
        // explicit [AkkaSerializerIncludes<T>] adoption (a literal registration or a ManifestPrefix
        // expansion member). Reported at EVERY owning serializer's own attribute -- "a build error
        // at both registration sites" -- since no single one of them is the "correct" owner.
        var multiOwnedMessages = ComputeMultiOwnedMessages(serializers, declaredMessages);
        if (!multiOwnedMessages.IsEmpty)
        {
            var serializersByName = serializers
                .Where(s => s != null)
                .Cast<SerializerInfo>()
                .ToDictionary(s => s.ClassName, StringComparer.Ordinal);

            foreach (var pair in multiOwnedMessages)
            {
                foreach (var ownerName in pair.Value.Split(OwnerListSeparator, StringSplitOptions.None))
                {
                    if (!serializersByName.TryGetValue(ownerName, out var owner))
                        continue;

                    var at = new LocationKey(owner.Key, string.Empty);
                    var spec = new DiagnosticSpec(DiagnosticKey.AdoptedMessageOwnedByMultipleSerializers, at,
                        ToDisplayName(pair.Key.DisplayName ?? string.Empty), pair.Value);
                    context.ReportDiagnostic(DiagnosticRegistry.ToDiagnostic(spec, locations));
                }
            }
        }
    }

    private static readonly string[] OwnerListSeparator = { ", " };

    /// <summary>
    /// Decision 18's one-owner rule: for every message type, every serializer that owns it -- by
    /// implementing that serializer's protocol, or by an explicit <c>[AkkaSerializerIncludes&lt;T&gt;]</c>
    /// adoption (<see cref="SerializerInfo.ClosedGenericSchemas"/>, which already holds only VALID,
    /// registered targets: a literal registration, or a <c>ManifestPrefix</c> expansion member) --
    /// returns only the types with MORE than one owner, each mapped to its owners' class names
    /// (sorted ordinal, joined with <see cref="OwnerListSeparator"/>) for the AKKASG041 message text.
    /// This compilation only: the cross-assembly half of the one-owner check (two serializers in
    /// assemblies that cannot see each other) is a startup check, Decision 19, not part of this
    /// change.
    /// </summary>
    private static ImmutableDictionary<TypeKey, string> ComputeMultiOwnedMessages(
        ImmutableArray<SerializerInfo?> serializers, ImmutableArray<MessageInfo> declaredMessages)
    {
        var ownersByType = new Dictionary<TypeKey, List<string>>();

        void AddOwner(TypeKey key, string ownerName)
        {
            if (!ownersByType.TryGetValue(key, out var owners))
            {
                owners = new List<string>();
                ownersByType[key] = owners;
            }

            if (!owners.Contains(ownerName, StringComparer.Ordinal))
                owners.Add(ownerName);
        }

        foreach (var serializer in serializers)
        {
            if (serializer == null)
                continue;

            if (serializer.ProtocolTypeFullName.Length > 0)
            {
                foreach (var message in declaredMessages.Where(message => message.Protocols.Contains(serializer.ProtocolTypeFullName)))
                    AddOwner(message.Key, serializer.ClassName);
            }

            foreach (var schema in serializer.ClosedGenericSchemas)
                AddOwner(schema.Key, serializer.ClassName);
        }

        var result = ImmutableDictionary.CreateBuilder<TypeKey, string>();
        foreach (var pair in ownersByType)
        {
            if (pair.Value.Count <= 1)
                continue;

            pair.Value.Sort(StringComparer.Ordinal);
            result[pair.Key] = string.Join(", ", pair.Value);
        }

        return result.ToImmutable();
    }

    /// <summary>
    /// Resolves ONE serializer -- gate, message table, closed dispatch sets, union plan, and
    /// validation diagnostics -- into the cached, value-equatable <see cref="ResolvedSerializer"/>
    /// model. This is the per-serializer <c>Select</c> node of the pipeline
    /// (<see cref="TrackingNames.ResolvedSerializers"/> in <see cref="Initialize"/>): its input is
    /// this ONE serializer plus the FULL collected messages array (a message can only be judged
    /// top-level/reachable/duplicate against every other message), so an edit to any message still
    /// recomputes every serializer's resolve step -- but the resulting <see cref="ResolvedSerializer"/>
    /// for a serializer that does not own the edited message compares EQUAL to its previous run,
    /// which is what lets <see cref="EmitResolvedSerializer"/>'s <c>RegisterSourceOutput</c> skip
    /// re-emitting that serializer's file. <paramref name="duplicateSerializerIds"/>,
    /// <paramref name="duplicateProtocolBindings"/>, and <paramref name="genericDefinitions"/> are
    /// precomputed by the caller from the same collected arrays every other serializer's resolve
    /// step also sees, exactly as <see cref="ReportCrossSerializerDiagnostics"/> and
    /// <see cref="ReportProtocolCoverage"/> independently recompute them from the same source --
    /// see <see cref="EvaluateGate"/>'s doc comment. <paramref name="metadataSchemas"/> is the
    /// whole-compilation Decision 16 table (see <see cref="ComputeMetadataSchemas"/>): unlike
    /// <see cref="CompilationFacts"/>, this one DOES feed message resolution directly (a metadata
    /// schema must be visible to <see cref="ResolveSerializerMessages"/>'s own message table for a
    /// referenced-assembly nested field or union member to resolve at all), so this parameter -- and
    /// therefore the whole-compilation stage behind it -- IS combined into this stage's own inputs.
    /// See <see cref="TrackingNames.MetadataSchemas"/> for the run-reason consequence.
    /// </summary>
    private static ResolvedSerializer ResolveSerializer(
        SerializerInfo serializer,
        ImmutableArray<MessageInfo> declaredMessages,
        ImmutableDictionary<int, string> duplicateSerializerIds,
        ImmutableDictionary<string, string> duplicateProtocolBindings,
        ImmutableArray<MessageInfo> genericDefinitions,
        MetadataSchemaTable metadataSchemas,
        CompilationFacts facts)
    {
        var gate = EvaluateGate(serializer, duplicateSerializerIds, duplicateProtocolBindings, genericDefinitions);
        if (!gate.IsEmittable)
            return ResolvedSerializer.NotEmittable(serializer, gate.Diagnostics);

        var resolved = ResolveSerializerMessages(serializer, declaredMessages, metadataSchemas, facts);
        var validationDiagnostics = ImmutableArray.CreateBuilder<DiagnosticSpec>();
        ValidateResolved(serializer, resolved, facts, validationDiagnostics);

        var topLevelMessages = BuildClosedSet(resolved.TopLevelMessages);
        var usedFormatters = CollectUsedFormatters(resolved.ReachableMessages);

        // PlanUnionHelpers looks up against resolved.ResolvedMessagesByType -- the FULL,
        // whole-compilation table ResolveSerializerMessages builds from declaredMessages, exactly as
        // validation already does (see ValidateResolved). That full table must NOT become the
        // model's OWN stored ResolvedMessagesByType, though: it carries every OTHER serializer's
        // messages too, so a serializer that adopts none of them would still see this model change
        // shape whenever any of them do -- exactly the cross-serializer poisoning
        // ResolvedSerializer.Equals must avoid (see BuildResolvedMessageTable's doc comment).
        // ResolveClosedGenericSchemas is safe from that same poisoning by construction: it resolves
        // ONLY this serializer's own ClosedGenericSchemas against its own Formatters, never touching
        // declaredMessages at all.
        var unionPlan = PlanUnionHelpers(resolved.ReachableMessages, resolved.ResolvedMessagesByType);
        var resolvedClosedGenericSchemas = ResolveClosedGenericSchemas(serializer);
        var resolvedMessagesByType = BuildResolvedMessageTable(resolved.ReachableMessages);

        return ResolvedSerializer.Emittable(
            serializer,
            gate.Diagnostics,
            resolvedMessagesByType,
            topLevelMessages,
            resolved.ReachableMessages,
            resolvedClosedGenericSchemas,
            usedFormatters,
            unionPlan,
            validationDiagnostics.ToImmutable());
    }

    /// <summary>
    /// The message table actually STORED on <see cref="ResolvedSerializer.ResolvedMessagesByType"/>:
    /// only this serializer's own reachable messages, keyed by type -- deliberately narrower than the
    /// full, whole-compilation dictionary <see cref="ResolveSerializerMessages"/> builds (and
    /// validation still uses, unchanged) internally. A serializer's cached <see cref="ResolvedSerializer"/>
    /// must depend only on what actually shapes ITS OWN output; the full dictionary includes every
    /// other serializer's messages too, so storing it verbatim would make an untouched serializer's
    /// resolved model compare UNEQUAL whenever some unrelated serializer's message changed --
    /// defeating the per-serializer caching this stage exists for. Every top-level message is already
    /// a member of <paramref name="reachableMessages"/> (see <see cref="CollectReachableMessages"/>,
    /// which seeds its walk from the top-level set), so nothing is lost by keying only off it.
    /// </summary>
    private static ImmutableDictionary<TypeKey, MessageInfo> BuildResolvedMessageTable(ImmutableArray<MessageInfo> reachableMessages)
    {
        var builder = ImmutableDictionary.CreateBuilder<TypeKey, MessageInfo>();
        foreach (var message in reachableMessages)
            builder[message.Key] = message;

        return builder.ToImmutable();
    }

    /// <summary>
    /// Resolves this serializer's OWN closed-generic registrations -- <see cref="SerializerInfo.ClosedGenericSchemas"/>
    /// -- to their formatter-substituted form, keyed by <see cref="TypeKey"/>: the "one schema table"
    /// for this serializer's registrations. Deliberately self-scoped, exactly like
    /// <see cref="BuildResolvedMessageTable"/>'s narrowing: it depends only on THIS serializer's own
    /// <see cref="SerializerInfo.ClosedGenericSchemas"/> and <see cref="SerializerInfo.Formatters"/>,
    /// reusing the SAME per-key-independent <see cref="ResolveMessages"/> transform every other
    /// message goes through -- never the whole-compilation <c>declaredMessages</c> array -- so an
    /// edit to an unrelated message can never change this table.
    /// </summary>
    private static ImmutableDictionary<TypeKey, MessageInfo> ResolveClosedGenericSchemas(SerializerInfo serializer)
    {
        if (serializer.ClosedGenericSchemas.IsDefaultOrEmpty)
            return ImmutableDictionary<TypeKey, MessageInfo>.Empty;

        var schemasByKey = serializer.ClosedGenericSchemas.ToImmutableDictionary(message => message.Key);
        return ResolveMessages(schemasByKey, BuildFormatterLookup(serializer.Formatters), protocolTypeFullName: string.Empty, allMessagesForProtocolScan: ImmutableArray<MessageInfo>.Empty);
    }

    /// <summary>
    /// Emits a resolved serializer's generated source, PURELY over the resolved model -- no
    /// <see cref="Compilation"/>, no location, no other serializer's data. Registered directly on the
    /// <see cref="TrackingNames.ResolvedSerializers"/> values provider in <see cref="Initialize"/>,
    /// so the driver's own per-element caching (not any code here) is what makes an unrelated
    /// serializer's <c>AddSource</c> call Cached instead of re-running: this callback simply never
    /// executes for an element whose resolved model still compares equal to last time. As of S6 this
    /// callback no longer reports any diagnostic -- see <see cref="ReportResolvedSerializerDiagnostics"/>,
    /// a separate diagnostics-only output that also has the merged location bag -- so this stage's
    /// own caching is never affected by a location-only edit (it never combines the location bag at
    /// all). It still reads <see cref="ResolvedSerializer.GateDiagnostics"/>/
    /// <see cref="ResolvedSerializer.ValidationDiagnostics"/> to decide EMITTABILITY, exactly as
    /// before: a serializer whose own declaration failed the gate, or whose message table has an
    /// Error-severity validation diagnostic, still gets no generated file.
    /// </summary>
    private static void EmitResolvedSerializer(SourceProductionContext context, ResolvedSerializer resolved)
    {
        if (!resolved.IsEmittable)
            return;

        // Emission is suppressed by an ERROR-severity diagnostic only -- a Warning (e.g. AKKASG025,
        // AKKASG027) still lets the serializer generate normally, exactly as the old
        // isValid-returning Validate* chain already behaved (see ValidateResolved).
        if (resolved.ValidationDiagnostics.Any(diagnostic => DiagnosticRegistry.Resolve(diagnostic.Key).DefaultSeverity == DiagnosticSeverity.Error))
            return;

        context.AddSource(resolved.Serializer.ClassName + ".AkkaSerialization.g.cs", Generate(resolved));
    }

    /// <summary>
    /// Reports a resolved serializer's own diagnostics (gate, then validation -- the same order the
    /// pre-S6 <see cref="EmitResolvedSerializer"/> used to report them in): a diagnostics-only output
    /// registered on <see cref="TrackingNames.ResolvedSerializers"/> combined with the merged
    /// <see cref="LocationBag"/>, so it can resolve each <see cref="DiagnosticSpec.At"/> into a real
    /// <see cref="Location"/> without making code emission itself depend on the (whitespace-sensitive)
    /// location bag. <see cref="ResolvedSerializer.GateDiagnostics"/> are reported unconditionally
    /// (they fire whether or not the gate itself passes -- mirrors <see cref="EvaluateGate"/>'s own
    /// contract); <see cref="ResolvedSerializer.ValidationDiagnostics"/> only when the serializer
    /// cleared the gate (a serializer with no message table has nothing to validate).
    /// </summary>
    private static void ReportResolvedSerializerDiagnostics(SourceProductionContext context, ResolvedSerializer resolved, LocationBag locations, ImmutableArray<MessageInfo?> declarations)
    {
        foreach (var gateDiagnostic in resolved.GateDiagnostics)
            context.ReportDiagnostic(DiagnosticRegistry.ToDiagnostic(gateDiagnostic, locations));

        if (!resolved.IsEmittable)
            return;

        foreach (var diagnostic in resolved.ValidationDiagnostics)
        {
            if (!IsLocallyReportedShapeDiagnostic(diagnostic, resolved, declarations))
                context.ReportDiagnostic(DiagnosticRegistry.ToDiagnostic(diagnostic, locations));
        }
    }

    /// <summary>
    /// Resolves one serializer's message table -- formatter substitution, top-level selection,
    /// reachability -- into the shape both validation (<see cref="ValidateResolved"/>/<see cref="Validate"/>)
    /// and code generation (<see cref="Generate"/>) need. Extracted so the two never risk seeing a
    /// different table for the same input: <see cref="ResolveSerializer"/> computes it once per
    /// gate-passing serializer and passes the SAME <see cref="ResolvedSerializerMessages"/> to both.
    /// <paramref name="metadataSchemas"/>' <see cref="MetadataSchemaTable.SchemasByType"/> (Decision
    /// 16) is merged in beside <paramref name="declaredMessages"/> and
    /// <see cref="SerializerInfo.ClosedGenericSchemas"/>, so a referenced-assembly nested field or
    /// union member resolves through the exact same lookup every local message already uses -- no
    /// other change is needed anywhere reachability, union planning, or emission reads
    /// <c>allMessagesByType</c>/<c>resolvedMessagesByType</c> from. <see cref="MergeWithMetadataSchemas"/>
    /// keeps local declarations taking priority over a metadata schema, per Decision 16.
    /// </summary>
    private static ResolvedSerializerMessages ResolveSerializerMessages(SerializerInfo serializer, ImmutableArray<MessageInfo> declaredMessages, MetadataSchemaTable metadataSchemas, CompilationFacts facts)
    {
        // Decision 18 lets a registration adopt a NON-generic, ordinarily-declared type (for
        // example [AkkaSerializerIncludes<AuditStamp>(Manifest = "audit-v1")]), which already has its own
        // entry in declaredMessages from the normal ExtractMessage path -- unlike a closed generic
        // construction, which never does (only its open definition is source-declared). Excluding
        // that key from the declaredMessages half of the concat below is what keeps `allMessages`
        // (and, one join, allMessagesByType) free of duplicate keys: ToImmutableDictionary throws on
        // one, and topLevelMessages would otherwise double-list the same dispatch arm. The
        // registration's OWN schema and manifest -- which can override the type's own -- wins,
        // exactly as it already does for an explicit override of one ManifestPrefix expansion member.
        // No HashSet is built at all when this serializer has no closed-generic schemas (the common
        // case the benchmark corpus exercises): there is nothing a plain declaration could collide
        // with, so the concat below is exactly what it was before Decision 18.
        HashSet<TypeKey>? closedGenericSchemaKeys = null;
        if (!serializer.ClosedGenericSchemas.IsDefaultOrEmpty)
        {
            closedGenericSchemaKeys = new HashSet<TypeKey>();
            foreach (var schema in serializer.ClosedGenericSchemas)
                closedGenericSchemaKeys.Add(schema.Key);
        }

        var allMessages = declaredMessages
            .Where(message => !message.IsGenericDefinition && (closedGenericSchemaKeys == null || !closedGenericSchemaKeys.Contains(message.Key)))
            .Concat(serializer.ClosedGenericSchemas)
            .ToImmutableArray();

        // Decision 19/21: every [AkkaSerializable] implementor of ANY closed-set key (a serializer's
        // protocol interface, or any other union base) declared in a referenced assembly is added to
        // the SAME candidate pool as a local declaration. This is what widens top-level dispatch
        // (Decision 19) and the implicit protocol/union-base field rule (Decision 18/21) across
        // assemblies, with no other change needed anywhere the pool is scanned. Not scoped to this
        // serializer's own protocol key: the pool is compilation-wide, exactly as declaredMessages
        // already is, and the filters below (topLevelMessages, GetClosedSetMembers) do the scoping.
        // Each referenced-assembly implementor's full schema was already extracted by
        // ComputeMetadataSchemas (seeded from CompilationFacts' walk); a key with no schema entry
        // (an inaccessible or otherwise unreadable type -- AKKASG039 already reports it) is skipped
        // here rather than crashing the concat below.
        var referencedAssemblyImplementors = CollectReferencedAssemblyImplementorSchemas(facts, metadataSchemas);
        if (!referencedAssemblyImplementors.IsEmpty)
        {
            var existingKeys = new HashSet<TypeKey>(allMessages.Select(message => message.Key));
            allMessages = allMessages.AddRange(referencedAssemblyImplementors.Where(message => existingKeys.Add(message.Key)));
        }

        var allMessagesByType = metadataSchemas.SchemasByType.IsEmpty
            ? allMessages.ToImmutableDictionary(message => message.Key)
            : MergeWithMetadataSchemas(allMessages, metadataSchemas.SchemasByType);

        var formattersByTarget = BuildFormatterLookup(serializer.Formatters);
        var accessibilityFailures = metadataSchemas.AccessibilityFailuresByType;
        if (!accessibilityFailures.IsEmpty && !metadataSchemas.SchemasByType.IsEmpty)
        {
            (allMessagesByType, accessibilityFailures) = PropagateNestedFailures(allMessagesByType, metadataSchemas, formattersByTarget);
            allMessages = allMessages.Where(message => allMessagesByType.ContainsKey(message.Key)).ToImmutableArray();
        }

        ImmutableDictionary<TypeKey, MessageInfo>.Builder? withEmbeddedSchemas = null;
        foreach (var message in allMessagesByType.Values)
        {
            foreach (var schema in EnumerateEmbeddedSchemas(message))
            {
                withEmbeddedSchemas ??= allMessagesByType.ToBuilder();
                if (!withEmbeddedSchemas.ContainsKey(schema.Key))
                    withEmbeddedSchemas.Add(schema.Key, schema);
            }
        }
        allMessagesByType = withEmbeddedSchemas?.ToImmutable() ?? allMessagesByType;

        // Case schemas participate in ordinary field validation, resolution and emission.
        // Only their owning union is a top-level dispatch candidate.
        allMessagesByType = allMessagesByType.AddRange(allMessagesByType.Values
            .SelectMany(message => message.FSharpCases)
            .Select(unionCase => new KeyValuePair<TypeKey, MessageInfo>(unionCase.Key, unionCase)));

        var resolvedMessagesByType = ResolveMessages(allMessagesByType, formattersByTarget, serializer.ProtocolTypeFullName, allMessages);

        // Decision 18's adoption rule: a registration on the serializer -- hand-written or
        // ManifestPrefix-expanded -- makes its construction a top-level message unconditionally,
        // whether or not it implements the protocol (this is what retires AKKASG034: the
        // "registration has no effect" case it used to guard can no longer occur). A
        // ManifestPrefix-only BASE registration (no literal Manifest) has no matching entry in
        // `allMessages` at all -- Decision 18 does not register that literal construction -- so it
        // is naturally excluded here without any extra check. No HashSet is built when this
        // serializer has no registrations at all.
        HashSet<TypeKey>? adoptedTargets = null;
        if (!serializer.ClosedGenericRegistrations.IsDefaultOrEmpty)
        {
            adoptedTargets = new HashSet<TypeKey>();
            foreach (var registration in serializer.ClosedGenericRegistrations)
                adoptedTargets.Add(registration.Target);
        }

        var topLevelMessages = allMessages
            .Where(message => (serializer.ProtocolTypeFullName.Length > 0 && message.Protocols.Contains(serializer.ProtocolTypeFullName)) || (adoptedTargets != null && adoptedTargets.Contains(message.Key)))
            .Select(message => resolvedMessagesByType[message.Key])
            .ToImmutableArray();
        var reachableMessages = CollectReachableMessages(topLevelMessages, resolvedMessagesByType);

        return new ResolvedSerializerMessages(topLevelMessages, reachableMessages, resolvedMessagesByType, accessibilityFailures);
    }

    /// <summary>
    /// Every referenced-assembly implementor's schema (Decision 19/21) that
    /// <see cref="ComputeCompilationFacts"/> found, across every closed-set key at once, resolved
    /// against <paramref name="metadataSchemas"/>. Sorted deterministically because
    /// <see cref="CompilationFacts.ReferencedAssemblyImplementorsByProtocol"/> already sorts each of
    /// its own key's arrays by <see cref="TypeKey.MetadataName"/>, and this walks the dictionary's
    /// keys in that same sorted order too, so the result does not depend on the dictionary's own
    /// (unordered) enumeration order across two otherwise-identical compilations.
    /// </summary>
    private static ImmutableArray<MessageInfo> CollectReferencedAssemblyImplementorSchemas(CompilationFacts facts, MetadataSchemaTable metadataSchemas)
    {
        if (facts.ReferencedAssemblyImplementorsByProtocol.IsEmpty)
            return ImmutableArray<MessageInfo>.Empty;

        var seen = new HashSet<TypeKey>();
        var builder = ImmutableArray.CreateBuilder<MessageInfo>();
        foreach (var closedSetKey in facts.ReferencedAssemblyImplementorsByProtocol.Keys.OrderBy(key => key.MetadataName, StringComparer.Ordinal))
        {
            foreach (var implementorKey in facts.ReferencedAssemblyImplementorsByProtocol[closedSetKey])
            {
                if (!seen.Add(implementorKey))
                    continue;

                if (metadataSchemas.SchemasByType.TryGetValue(implementorKey, out var schema))
                    builder.Add(schema);
            }
        }

        return builder.ToImmutable();
    }

    /// <summary>
    /// Overlays <paramref name="allMessages"/> (this compilation's own declared messages, plus this
    /// serializer's own closed-generic schemas) on top of <paramref name="metadataSchemasByType"/>
    /// (Decision 16's referenced-assembly schemas): a metadata schema fills a gap the local
    /// compilation leaves open, but never overrides a local declaration -- "local declarations keep
    /// priority" is Decision 16's own rule. A key collision between the two is not expected in
    /// practice (a well-formed compilation cannot itself be ambiguous about which type a property
    /// names), but this ordering is what the rule requires if one ever occurs.
    /// </summary>
    private static ImmutableDictionary<TypeKey, MessageInfo> MergeWithMetadataSchemas(
        ImmutableArray<MessageInfo> allMessages, ImmutableDictionary<TypeKey, MessageInfo> metadataSchemasByType)
    {
        var builder = metadataSchemasByType.ToBuilder();
        foreach (var message in allMessages)
            builder[message.Key] = message;

        return builder.ToImmutable();
    }

    private static Dictionary<TypeKey, FormatterInfo> BuildFormatterLookup(ImmutableArray<FormatterInfo> formatters)
    {
        var formattersByTarget = new Dictionary<TypeKey, FormatterInfo>();
        foreach (var formatter in formatters)
            formattersByTarget[formatter.TargetTypeKey] = formatter;
        return formattersByTarget;
    }

    /// <summary>
    /// Resolves formatter overrides (unchanged); reclassifies a field whose static type is EXACTLY
    /// <paramref name="protocolTypeFullName"/> from <see cref="FieldKind.Unsupported"/> to a union
    /// over the protocol set (Decision 18: "a field whose static type is the serializer's own
    /// protocol interface is a union over the protocol set"); and, as of Decision 21, resolves a
    /// DISCOVERED-mode union field (one whose <see cref="FieldInfo.UnionMembers"/> is still empty
    /// after extraction -- an interface, abstract class, or closed hierarchy, see
    /// <c>IsInferredUnionBase</c>) to a union over every visible implementor of ITS OWN static type
    /// (<see cref="TypeMapping.Key"/> on a <see cref="FieldKind.Union"/> mapping). Both rules pull
    /// their candidate set from <paramref name="allMessagesForProtocolScan"/>, which -- Decision 19
    /// -- already includes every referenced-assembly implementor <see cref="ComputeCompilationFacts"/>
    /// found for any closed-set key (see <see cref="ResolveSerializerMessages"/>'s own injection), so
    /// no further cross-assembly plumbing is needed here. A formatter registered for the field's
    /// type takes precedence over union discovery (matching the documented precedence of an
    /// explicit formatter registration).
    /// </summary>
    private static ImmutableDictionary<TypeKey, MessageInfo> ResolveMessages(
        ImmutableDictionary<TypeKey, MessageInfo> allMessagesByType,
        Dictionary<TypeKey, FormatterInfo> formattersByTarget,
        string protocolTypeFullName,
        ImmutableArray<MessageInfo> allMessagesForProtocolScan)
    {
        // Built lazily, per distinct closed-set key, on the FIRST field that actually needs it: the
        // overwhelming common case has no field typed as a closed-set key at all, so most
        // compilations never scan for one, let alone allocate one. One cache serves both the
        // protocol-interface rule (Decision 18) and the discovered-union rule (Decision 21) --
        // they are the SAME closed-set-membership scan, just keyed by a different string.
        var closedSetMembersByKey = new Dictionary<string, ImmutableArray<UnionMemberInfo>>(StringComparer.Ordinal);
        ImmutableArray<UnionMemberInfo> GetClosedSetMembers(string keyFullName)
        {
            if (closedSetMembersByKey.TryGetValue(keyFullName, out var cached))
                return cached;

            var membersBuilder = ImmutableArray.CreateBuilder<UnionMemberInfo>();
            foreach (var member in allMessagesForProtocolScan)
            {
                if (!member.Protocols.Contains(keyFullName) && !member.BaseTypeNames.Contains(keyFullName))
                    continue;

                membersBuilder.Add(new UnionMemberInfo(
                    member.Key, member.IsValueType, isSupported: true, member.IsSealed, member.IsAbstract, member.ForeignAssemblyName));
            }

            var result = membersBuilder.ToImmutable();
            closedSetMembersByKey[keyFullName] = result;
            return result;
        }

        // Cheap, allocation-free test: does ANY field on this message need a formatter swap or a
        // closed-set reclassification? Lets the loop below skip allocating a FieldInfo builder --
        // and, if NO message in the whole table needs either, skip allocating the dictionary
        // builder too -- for the overwhelming common case, matching the old early-exit's zero-cost
        // behavior for a serializer with formatters but no closed-set-typed field anywhere.
        bool NeedsResolution(MessageInfo message)
        {
            foreach (var field in message.Fields)
            {
                if (message.IsTopLevelUnion)
                    continue;
                if (field.Mapping.Kind == FieldKind.Unsupported &&
                    protocolTypeFullName.Length > 0 &&
                    string.Equals(field.TypeFullName, protocolTypeFullName, StringComparison.Ordinal))
                    return true;

                if (field.Mapping.Kind == FieldKind.Union && field.UnionMembers.IsEmpty)
                    return true;

                if (FindFormatter(field.Mapping, message.Formatters, formattersByTarget) != null)
                    return true;

                if (CollectionNeedsResolution(field.Mapping, message.Formatters, formattersByTarget))
                    return true;
            }

            return false;
        }

        ImmutableDictionary<TypeKey, MessageInfo>.Builder? builder = null;
        foreach (var pair in allMessagesByType)
        {
            var message = pair.Value;
            if (!NeedsResolution(message))
                continue;

            if (builder == null)
            {
                builder = allMessagesByType.ToBuilder();
            }

            var resolvedFields = ImmutableArray.CreateBuilder<FieldInfo>(message.Fields.Length);
            foreach (var field in message.Fields)
            {
                if (FindFormatter(field.Mapping, message.Formatters, formattersByTarget) is { } formatter)
                {
                    resolvedFields.Add(field.WithFormatter(new TypeMapping(FieldKind.Formatted, formatter.TargetTypeKey), formatter));
                }
                else if (field.Mapping.Kind == FieldKind.Unsupported &&
                    protocolTypeFullName.Length > 0 &&
                    string.Equals(field.TypeFullName, protocolTypeFullName, StringComparison.Ordinal))
                {
                    resolvedFields.Add(field.WithUnion(GetClosedSetMembers(protocolTypeFullName)));
                }
                else if (field.Mapping.Kind == FieldKind.Union && field.UnionMembers.IsEmpty)
                {
                    // An inferred union (an interface, abstract class, or closed hierarchy): the
                    // field's own static-type key IS the closed-set key -- captured at extraction time
                    // regardless of assembly, on TypeMapping.Key. A default key (no named static type)
                    // leaves the field as-is: there is nothing to resolve it against, and it stays an
                    // empty union rather than crashing on an empty lookup. The serializer's own
                    // protocol interface resolves to the same protocol set Decision 18 always used, and
                    // is not marked discovered: AKKASG029 already covers its unmarked implementors.
                    var closedSetKey = field.Mapping.Key.DisplayName ?? string.Empty;
                    var isProtocol = protocolTypeFullName.Length > 0 && string.Equals(closedSetKey, protocolTypeFullName, StringComparison.Ordinal);
                    resolvedFields.Add(closedSetKey.Length == 0 ? field : field.WithUnion(GetClosedSetMembers(closedSetKey), isDiscovered: !isProtocol));
                }
                else if (CollectionNeedsResolution(field.Mapping, message.Formatters, formattersByTarget))
                {
                    // A formatter serves a collection's element, dictionary key, and dictionary value
                    // exactly as it serves a field: the position changes where the formatter is called,
                    // never what it writes, so the wire form is the array/map the collection already
                    // is, with each element exactly what the formatter writes at field position. A
                    // union element or dictionary value resolves to its member set the same way an
                    // inferred-union field does, and a formatter registered for its type wins first.
                    resolvedFields.Add(field.WithMapping(ResolveCollectionPositions(field.Mapping, message.Formatters, formattersByTarget, protocolTypeFullName, GetClosedSetMembers)));
                }
                else
                {
                    resolvedFields.Add(field);
                }
            }

            builder[pair.Key] = message.WithFields(resolvedFields.ToImmutable());
        }

        return builder?.ToImmutable() ?? allMessagesByType;
    }

    private static FormatterInfo? FindFormatter(TypeMapping mapping,
        ImmutableArray<FormatterInfo> messageFormatters,
        Dictionary<TypeKey, FormatterInfo>? serializerFormatters = null)
    {
        if (mapping.Kind == FieldKind.EnvelopePayload || mapping.FormatterTarget.MetadataName == null)
            return null;

        if (serializerFormatters != null && serializerFormatters.TryGetValue(mapping.FormatterTarget, out var registered))
            return registered;

        if (messageFormatters.IsDefaultOrEmpty)
            return null;

        foreach (var formatter in messageFormatters)
        {
            if (formatter.TargetTypeKey.Equals(mapping.FormatterTarget))
                return formatter;
        }

        return null;
    }

    /// <summary>
    /// Whether any element, dictionary key, or dictionary value anywhere inside this collection mapping
    /// (including nested collections) has a registered formatter, or is a union whose member set is
    /// still to be resolved. Cheap and allocation-free: it lets <see cref="ResolveMessages"/> skip every
    /// collection field in the common case with neither.
    /// </summary>
    private static bool CollectionNeedsResolution(TypeMapping collection,
        ImmutableArray<FormatterInfo> messageFormatters, Dictionary<TypeKey, FormatterInfo> serializerFormatters)
    {
        foreach (var child in collection.TypeArguments)
        {
            if (FindFormatter(child, messageFormatters, serializerFormatters) != null)
                return true;

            if (child.Kind == FieldKind.Union && child.UnionMembers.IsEmpty)
                return true;

            if (CollectionNeedsResolution(child, messageFormatters, serializerFormatters))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Rebuilds a collection mapping with every element, key, and value that has a registered formatter
    /// swapped for a <see cref="FieldKind.Formatted"/> mapping carrying that formatter, recursing into
    /// nested collections. The replacement keeps the position's declared type name and nullability (the
    /// read temporaries and the nil handling depend on them) and takes its value-type-ness from the
    /// formatter's target, mirroring <see cref="FormatterInfo.IsTargetValueType"/> at field position.
    /// A <see cref="FieldKind.Union"/> element with no members yet takes its closed set from
    /// <paramref name="getClosedSetMembers"/>, marked discovered unless it is the serializer's own
    /// protocol interface -- the same rule an inferred-union field follows.
    /// </summary>
    private static TypeMapping ResolveCollectionPositions(
        TypeMapping collection,
        ImmutableArray<FormatterInfo> messageFormatters,
        Dictionary<TypeKey, FormatterInfo> serializerFormatters,
        string protocolTypeFullName,
        Func<string, ImmutableArray<UnionMemberInfo>> getClosedSetMembers)
    {
        var resolved = ImmutableArray.CreateBuilder<TypeMapping>(collection.TypeArguments.Length);
        foreach (var child in collection.TypeArguments)
        {
            if (FindFormatter(child, messageFormatters, serializerFormatters) is { } formatter)
            {
                resolved.Add(new TypeMapping(
                    FieldKind.Formatted,
                    formatter.TargetTypeKey,
                    isValueType: formatter.IsTargetValueType,
                    declaredTypeName: child.DeclaredTypeName,
                    isNullable: child.IsNullable,
                    formatter: formatter));
            }
            else if (child.Kind == FieldKind.Union && child.UnionMembers.IsEmpty)
            {
                var closedSetKey = child.Key.DisplayName ?? string.Empty;
                var isProtocol = protocolTypeFullName.Length > 0 && string.Equals(closedSetKey, protocolTypeFullName, StringComparison.Ordinal);
                resolved.Add(closedSetKey.Length == 0 ? child : child.WithUnion(getClosedSetMembers(closedSetKey), isDiscovered: !isProtocol));
            }
            else if (!child.TypeArguments.IsEmpty)
            {
                resolved.Add(ResolveCollectionPositions(child, messageFormatters, serializerFormatters, protocolTypeFullName, getClosedSetMembers));
            }
            else
            {
                resolved.Add(child);
            }
        }

        return collection.WithTypeArguments(resolved.ToImmutable());
    }

    /// <summary>
    /// Renders one serializer's generated source PURELY from its <see cref="ResolvedSerializer"/> --
    /// no <see cref="Compilation"/>, no other serializer's data, and (since <see cref="ResolvedSerializer.UsedFormatters"/>
    /// and <see cref="ResolvedSerializer.UnionPlan"/> are already resolved) no re-derivation of
    /// anything <see cref="ResolveSerializer"/> already computed once.
    /// </summary>
    private static string Generate(ResolvedSerializer resolved)
    {
        var serializer = resolved.Serializer;
        var usedFormatters = resolved.UsedFormatters;

        var sb = new StringBuilder();
        var w = new CodeWriter(sb);
        w.Line("// <auto-generated />");
        w.Line("#nullable enable");
        // A formatter field is keyed by TypeKey, which ignores nullable annotations, so one
        // IAkkaMessagePackFormatter<ISourceRef<string>> serves both ISourceRef<string> and
        // ISourceRef<string?> fields. The generic target is invariant, hence the nullability-only warnings.
        if (usedFormatters.Any(static f => !f.TargetTypeKey.TypeArguments.IsEmpty))
            w.Line("#pragma warning disable CS8619, CS8620");
        w.Line("using System;");
        w.Line("using System.Buffers;");
        w.BlankLine();

        if (!string.IsNullOrEmpty(serializer.Namespace))
        {
            // The namespace is a dotted name chain, not a single identifier, so it takes the
            // deliberate raw path rather than CodeWriter.Identifier (which escapes one identifier).
            w.Raw("namespace ").Raw(serializer.Namespace).Line(";");
            w.BlankLine();
        }

        var replicatedData = resolved.TopLevelMessages.Members
            .SelectMany(member => resolved.ResolvedMessagesByType[member.Key].ReplicatedDataWitnessTypes)
            .Distinct(StringComparer.Ordinal).ToArray();
        w.Raw(GetAccessibilityKeyword(serializer.DeclaredAccessibility)).Raw(" sealed partial class ").Identifier(serializer.ClassName);
        if (replicatedData.Length > 0)
            w.Raw(" : ").Raw(ReplicatedDataTypeWitness);
        w.NewLine();
        using (w.Block())
        {
            GenerateFormatterFields(w, usedFormatters);
            w.Raw("public ").Identifier(serializer.ClassName).Line("(global::Akka.Actor.ExtendedActorSystem system) : base(system)");
            using (w.Block())
            {
                foreach (var formatter in usedFormatters)
                {
                    w.Identifier(GetFormatterFieldName(formatter)).Raw(" = new ").Type(TypeName.Global(formatter.FormatterTypeFullName)).Raw("(");
                    if (formatter.CtorKind == FormatterCtorKind.System)
                        w.Raw("system");
                    else if (formatter.CtorKind == FormatterCtorKind.Serializer)
                        w.Raw("this");
                    w.Line(");");
                }
            }

            w.BlankLine();
            w.Raw("public override int Identifier => ").Number(serializer.SerializerId).Line(";");
            w.BlankLine();
            GenerateRegistration(w, serializer);
            GenerateManifest(w, resolved.TopLevelMessages, serializer.CompilationAssemblyName);
            GenerateTypeDispatch(w, resolved, replicatedData);
            GenerateSerialize(w, usedFormatters.IsEmpty && !resolved.ReachableMessages
                .Any(message => message.Fields.Any(field => ContainsEnvelopePayload(field.Mapping))), resolved.TopLevelMessages);
            // Inline writing is only on when the read hook is emitted too: a serializer without the hook would
            // write inline and then read through the slower skip-and-slice fallback.
            var emitsInlineHooks = serializer.CanGenerateUtf8Deserialize && Utf8Candidates(resolved.TopLevelMessages).Length > 0;
            GenerateSerializeDirect(w, resolved.TopLevelMessages, serializer.CompilationAssemblyName, emitsInlineHooks);
            GenerateDeserialize(w, resolved.TopLevelMessages);
            if (serializer.CanGenerateUtf8Deserialize)
            {
                GenerateUtf8Deserialize(w, resolved.TopLevelMessages, inlineRead: false);
                GenerateUtf8Deserialize(w, resolved.TopLevelMessages, inlineRead: true);
            }
            GenerateSizeHint(w, resolved.TopLevelMessages);
            GenerateCountingBufferWriter(w);
            GenerateFieldlessHelpers(w, resolved.TopLevelMessages);

            // The union plan was already resolved to (signature -> helper name) once, in
            // ResolveSerializer; this dictionary is just that view, rebuilt here for the per-field
            // Write/Read/SizeOf call sites below (GenerateSizeField et al.) that look a helper up by
            // BuildUnionSignature(field) rather than iterating the plan.
            var unionHelpers = resolved.UnionPlan.Helpers.ToImmutableDictionary(helper => helper.Signature, helper => helper.HelperName, StringComparer.Ordinal);
            foreach (var message in resolved.ReachableMessages)
            {
                GenerateSizeMessage(w, message, unionHelpers);
                GenerateWriteMessage(w, message, unionHelpers);
                if (serializer.OrdinalStringCollectionWriters.Contains(message.Key))
                    GenerateWriteMessage(w, message, unionHelpers, ordinalStringCollections: true);
                GenerateReadMessage(w, message, unionHelpers);
            }

            GenerateUnionHelpers(w, resolved.UnionPlan);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Reduces an ordered <see cref="MessageInfo"/> array to a <see cref="ClosedSet"/> of (type name,
    /// manifest, method name) triples -- everything <see cref="GenerateManifest"/>,
    /// <see cref="GenerateSerializeDirect"/>, <see cref="GenerateDeserialize"/>, and
    /// <see cref="GenerateSizeHint"/> need for top-level dispatch, and nothing more (in particular,
    /// no <see cref="FieldInfo"/>, so the top-level set stays cheap to hold in the cached
    /// <see cref="ResolvedSerializer"/> model). Preserves <paramref name="messages"/>'s exact order --
    /// the same order the dispatch switches have always emitted in.
    /// </summary>
    private static ClosedSet BuildClosedSet(ImmutableArray<MessageInfo> messages)
    {
        var builder = ImmutableArray.CreateBuilder<ClosedSetMember>(messages.Length);
        foreach (var message in messages)
        {
            // Fieldless: a concrete message with no [AkkaField] fields and a buildable read. Its wire
            // form is always the single byte 0x80, which the dispatch methods short-circuit. A message
            // backed by a formatter also has no fields, but the formatter owns its bytes (which may be
            // anything, including 0x80), so it keeps the ordinary Write/Read path. Excluding it here also
            // excludes it from the shared-Instance rule and from the helper-emission condition, which both
            // read IsFieldless.
            var isFieldless = !message.IsFormatterBacked
                && message.Fields.IsEmpty
                && !message.IsGenericDefinition
                && !message.IsAbstract
                && message.ConstructionPlan.Errors.IsDefaultOrEmpty;
            builder.Add(new ClosedSetMember(
                message.Key,
                message.Manifest,
                GetMessageMethodName(message),
                isFieldless,
                message.IsSealed,
                isFieldless ? message.ConstructionPlan.SharedInstanceName : string.Empty));
        }

        return new ClosedSet(builder.ToImmutable());
    }

    private static ImmutableArray<FormatterInfo> CollectUsedFormatters(ImmutableArray<MessageInfo> reachableMessages)
    {
        var seen = new HashSet<(TypeKey Target, TypeKey Formatter)>();
        var used = ImmutableArray.CreateBuilder<FormatterInfo>();
        foreach (var message in reachableMessages)
        {
            if (message.BackingFormatter is { } backingFormatter && seen.Add((backingFormatter.TargetTypeKey, backingFormatter.FormatterTypeKey)))
                used.Add(backingFormatter);

            foreach (var field in message.Fields)
            {
                if (field.Mapping.Kind == FieldKind.Formatted && field.Formatter is { } formatter && seen.Add((formatter.TargetTypeKey, formatter.FormatterTypeKey)))
                    used.Add(formatter);

                if (!field.Mapping.TypeArguments.IsEmpty)
                    CollectCollectionFormatters(field.Mapping, seen, used);
            }
        }

        if (used.Count == 0)
            return ImmutableArray<FormatterInfo>.Empty;

        return used.ToImmutable().Sort(static (a, b) =>
        {
            var target = string.CompareOrdinal(a.TargetTypeFullName, b.TargetTypeFullName);
            return target != 0 ? target : string.CompareOrdinal(a.FormatterTypeFullName, b.FormatterTypeFullName);
        });
    }

    private static void CollectCollectionFormatters(TypeMapping collection, HashSet<(TypeKey Target, TypeKey Formatter)> seen, ImmutableArray<FormatterInfo>.Builder used)
    {
        foreach (var child in collection.TypeArguments)
        {
            if (child.Kind == FieldKind.Formatted && child.Formatter is { } formatter && seen.Add((formatter.TargetTypeKey, formatter.FormatterTypeKey)))
                used.Add(formatter);
            else if (!child.TypeArguments.IsEmpty)
                CollectCollectionFormatters(child, seen, used);
        }
    }

    private static void GenerateFormatterFields(CodeWriter w, ImmutableArray<FormatterInfo> usedFormatters)
    {
        if (usedFormatters.Length == 0)
            return;

        foreach (var formatter in usedFormatters)
            w.Raw("private readonly ").Type(TypeName.Global(formatter.FormatterTypeFullName)).Raw(" ").Identifier(GetFormatterFieldName(formatter)).Line(";");

        w.BlankLine();
    }

    /// <summary>
    /// Decision 18's adoption rule needs a concrete binding for every registered/expanded closed
    /// generic construction, not only the protocol interface: a construction the generator cannot
    /// see does not have to implement the protocol at all (the customer's <c>Envelope&lt;T&gt;</c> in
    /// Core.dll cannot implement a protocol interface declared in a downstream assembly), so the
    /// runtime binding lookup -- which matches a concrete type exactly -- would never route such a
    /// value to this serializer without its own <c>typeof()</c> entry here. Every entry in
    /// <see cref="SerializerInfo.ClosedGenericSchemas"/> is, by construction, a VALID and registered
    /// construction (an invalid one has no schema and never reaches emission at all, since gate
    /// validation already failed it) -- sorted by fully-qualified name (ordinal) for deterministic
    /// output, independent of declaration or expansion order.
    /// </summary>
    private static void GenerateRegistration(CodeWriter w, SerializerInfo serializer)
    {
        var partialModifier = serializer.DetailsDeclaration == SerializerDetailsDeclaration.Partial ? "partial " : string.Empty;
        w.Line($"public static {partialModifier}global::Akka.Serialization.SerializerDetails {CreateSerializerDetailsMethodName}(global::Akka.Actor.ExtendedActorSystem system)");
        using (w.Block())
        {
            w.Raw("return global::Akka.Serialization.SerializerDetails.Create(").StringLiteral(serializer.Name).Line(",");
            using (w.Indented())
            {
                w.Raw("new ").Identifier(serializer.ClassName).Line("(system),");
                w.Line("global::System.Collections.Immutable.ImmutableHashSet.Create<global::System.Type>(");
                using (w.Indented())
                {
                    w.Raw("typeof(");
                    // An empty ProtocolTypeFullName (the [AkkaSerializer<T>] type argument was not a
                    // named type) is exempt from AKKASG033 and still reaches emission; it emits an
                    // empty typeof() exactly as the pre-CodeWriter emitter did -- broken generated
                    // code the USER build reports, never a generator crash.
                    if (serializer.ProtocolTypeFullName.Length > 0)
                        w.Type(TypeName.Global(serializer.ProtocolTypeFullName));
                    w.Raw(")");

                    foreach (var schema in serializer.ClosedGenericSchemas
                                 .OrderBy(schema => schema.FullyQualifiedName, StringComparer.Ordinal))
                    {
                        w.Line(",");
                        w.Raw("typeof(").Type(TypeName.Global(schema.FullyQualifiedName)).Raw(")");
                    }

                    // Only the ImmutableHashSet.Create<Type>(...) and SerializerDetails.Create(...)
                    // calls remain open here -- every typeof(...) above (the protocol's and each
                    // registered construction's) already closed its own parenthesis inline.
                    w.Line(")); ");
                }
            }
        }

        w.BlankLine();
    }

    /// <summary>
    /// Decision 19's Rule 4 (the runtime exception text improvement, "making the compiler complain:
    /// the pit of success" in design.md): the interpolated exception message text every
    /// "unsupported generated serializer type" throw site shares, naming both the failing value's
    /// own runtime assembly -- knowable only at run time, via <c>obj.GetType().Assembly</c> -- and
    /// the assembly this serializer was generated in, a build-time fact (<see cref="SerializerInfo.CompilationAssemblyName"/>).
    /// A misplaced serializer (Decision 19's placement rules) is the shape this is written for: the
    /// value's type lives in an assembly this serializer's own compilation could never see.
    /// </summary>
    private static string BuildUnsupportedTypeExceptionMessage(string generatingAssemblyName)
    {
        var generatingAssemblyText = generatingAssemblyName.Length > 0
            ? generatingAssemblyName.Replace("\\", "\\\\").Replace("\"", "\\\"")
            : "(unknown)";
        return "$\"Unsupported generated serializer type '{obj.GetType()}' from assembly '{obj.GetType().Assembly.GetName().Name}'. " +
            "This serializer was generated in assembly '" + generatingAssemblyText + "', which does not recognize this type.\"";
    }

    private static void GenerateManifest(CodeWriter w, ClosedSet messages, string generatingAssemblyName)
    {
        w.Line("public override string Manifest(object obj)");
        using (w.Block())
        {
            w.Line("return obj switch");
            using (w.ExpressionBlock())
            {
                foreach (var message in messages.Members)
                    w.Type(TypeName.Global(message.TypeFullName)).Raw(" => ").StringLiteral(message.Manifest).Line(",");
                w.Raw("_ => throw new global::System.ArgumentException(").Raw(BuildUnsupportedTypeExceptionMessage(generatingAssemblyName)).Line(", nameof(obj))");
            }
        }

        w.BlankLine();
    }

    private const string ReplicatedDataTypeWitness = "global::Akka.DistributedData.Serialization.IReplicatedDataTypeWitness";
    private const string ReplicatedDataTypeVisitor = "global::Akka.DistributedData.Serialization.IReplicatedDataTypeVisitor";

    private static void GenerateTypeDispatch(CodeWriter w, ResolvedSerializer resolved, string[] replicatedData)
    {
        var types = resolved.TopLevelMessages.Members.ToDictionary(
            member => member.TypeFullName,
            member => member.Manifest.StartsWith("\0", StringComparison.Ordinal)
                ? "\0m" + member.Manifest
                : member.Manifest,
            StringComparer.Ordinal);

        var protocol = resolved.Serializer.ProtocolTypeFullName;
        if (protocol.Length > 0 && !types.ContainsKey(protocol))
            types.Add(protocol, "\0p");

        var topLevelNames = new HashSet<string>(types.Keys, StringComparer.Ordinal);
        var baseTypes = resolved.TopLevelMessages.Members
            .SelectMany(member => resolved.ResolvedMessagesByType[member.Key].WitnessBaseTypes);
        var unionBases = resolved.ReachableMessages.SelectMany(message => message.Fields)
            .SelectMany(field => field.EnumerateUnionSites())
            .Where(site => site.Members.Length > 0 && site.Members.All(member => topLevelNames.Contains(member.Key.DisplayName)))
            .Select(site => site.TypeFullName);
        foreach (var baseType in baseTypes.Concat(unionBases).Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal))
        {
            if (types.ContainsKey(baseType))
                continue;

            // Witness-only manifests occupy a reserved namespace. Embed the opaque token only.
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(baseType));
            types.Add(baseType, "\0u" + Convert.ToBase64String(digest, 0, 12));
        }

        w.Line("public override bool TryGetTypeManifest(global::System.Type type, out string manifest)");
        using (w.Block())
        {
            foreach (var pair in types)
            {
                w.Raw("if (type == typeof(").Type(TypeName.Global(pair.Key)).Line("))");
                using (w.Block())
                {
                    w.Raw("manifest = ").StringLiteral(pair.Value).Line(";");
                    w.Line("return true;");
                }
            }

            w.Line("manifest = string.Empty;");
            w.Line("return false;");
        }

        w.BlankLine();
        w.Line("public override bool TryVisitType<TResult>(string manifest, global::Akka.Serialization.V2.ITypeVisitor<TResult> visitor, out TResult result)");
        using (w.Block())
        {
            w.Line("switch (manifest)");
            using (w.Block())
            {
                foreach (var pair in types)
                {
                    w.Raw("case ").StringLiteral(pair.Value).Line(":");
                    using (w.Indented())
                    {
                        w.Raw("result = visitor.Visit<").Type(TypeName.Global(pair.Key)).Line(">();");
                        w.Line("return true;");
                    }
                }
            }

            w.Line("result = default!;");
            w.Line("return false;");
        }

        w.BlankLine();
        w.Line("public override bool TryMatchTypeManifest(global::Akka.Serialization.V2.ITypeVisitor<bool> matcher, out string manifest)");
        using (w.Block())
        {
            foreach (var pair in types)
            {
                w.Raw("if (matcher.Visit<").Type(TypeName.Global(pair.Key)).Line(">())");
                using (w.Block())
                {
                    w.Raw("manifest = ").StringLiteral(pair.Value).Line(";");
                    w.Line("return true;");
                }
            }

            w.Line("manifest = string.Empty;");
            w.Line("return false;");
        }

        w.BlankLine();
        if (replicatedData.Length > 0)
            GenerateReplicatedDataTypeDispatch(w, replicatedData, types);
    }

    private static void GenerateReplicatedDataTypeDispatch(CodeWriter w, string[] types,
        Dictionary<string, string> typeManifests)
    {
        w.Raw("bool ").Raw(ReplicatedDataTypeWitness).Raw(".TryVisitReplicatedDataType<TResult>(string manifest, ")
            .Raw(ReplicatedDataTypeVisitor).Line("<TResult> visitor, out TResult result)");
        using (w.Block())
        {
            w.Line("switch (manifest)");
            using (w.Block())
            {
                foreach (var type in types)
                {
                    w.Raw("case ").StringLiteral(typeManifests[type]).Line(":");
                    using (w.Indented())
                    {
                        w.Raw("result = visitor.Visit<").Type(TypeName.Global(type)).Line(">();");
                        w.Line("return true;");
                    }
                }
            }

            w.Line("result = default!;");
            w.Line("return false;");
        }

        w.BlankLine();
        w.Raw("bool ").Raw(ReplicatedDataTypeWitness).Raw(".MatchesReplicatedDataType(")
            .Raw(ReplicatedDataTypeVisitor).Line("<bool> matcher)");
        using (w.Block())
        {
            foreach (var type in types)
            {
                w.Raw("if (matcher.Visit<").Type(TypeName.Global(type)).Line(">())");
                using (w.Indented())
                    w.Line("return true;");
            }
            w.Line("return false;");
        }
        w.BlankLine();
    }

    private static bool ContainsEnvelopePayload(TypeMapping mapping)
        => mapping.Kind == FieldKind.EnvelopePayload || mapping.TypeArguments.Any(ContainsEnvelopePayload);

    // The most fieldless types the write fast path tests for before the ordinary dispatch.
    private const int MaxFieldlessWriteChecks = 8;

    private static void GenerateSerialize(CodeWriter w, bool useWriterCounts, ClosedSet messages)
    {
        w.Line("public override int Serialize(object obj, IBufferWriter<byte> writer)");
        using (w.Block())
        {
            // A fieldless message is the single byte 0x80 (an empty map). Test for it before any
            // writer-type check or MessagePackWriter construction. An unsealed type matches by exact
            // type so a subclass still reaches its own entry in the dispatch switch below.
            //
            // Why a short pre-check and not an arm of the SerializeMessagePack switch: that switch runs
            // after the writer is built, so a fieldless arm there would still pay for the writer, which
            // is most of what this path saves. Building the writer inside each arm instead puts one
            // MessagePackWriter temporary per arm into this method's prolog, zeroed on every call (the
            // same frame growth the read dispatch avoids). A C# type switch is a linear run of type tests
            // either way, so the test itself costs the same as a chain. Every other message pays one
            // type test per entry here, so the chain stops at MaxFieldlessWriteChecks types; any
            // fieldless type beyond that is still correct, as it takes the ordinary Write arm (which
            // emits the same 0x80) in the switch below.
            var fieldless = messages.Members.Where(member => member.IsFieldless).Take(MaxFieldlessWriteChecks).ToArray();
            if (fieldless.Length > 0)
            {
                w.Raw("if (");
                for (var i = 0; i < fieldless.Length; i++)
                {
                    if (i > 0)
                        w.Raw(" || ");
                    if (fieldless[i].IsSealed)
                    {
                        w.Raw("obj is ").Type(TypeName.Global(fieldless[i].TypeFullName));
                    }
                    else
                    {
                        w.Raw("obj.GetType() == typeof(").Type(TypeName.Global(fieldless[i].TypeFullName)).Raw(")");
                    }
                }

                w.Line(")");
                using (w.Block())
                {
                    w.Line("return AkkaGeneratedWriteEmptyMap(writer);");
                }

                w.BlankLine();
            }

            // Formatter and envelope callbacks can commit via another alias after Flush;
            // preserve the original per-wrapper accounting for those serializers.
            if (useWriterCounts)
            {
                // These sealed writers already count successful advances. Read the starting count
                // after MessagePack acquires its initial buffer, preserving writer-failure ordering.
                w.Line("if (writer is global::Akka.Serialization.PooledPayloadWriter pooledWriter)");
                using (w.Block())
                {
                    w.Line("var pooledMessagePackWriter = new global::MessagePack.MessagePackWriter(pooledWriter);");
                    w.Line("var initialCount = pooledWriter.WrittenCount;");
                    w.Line("SerializeMessagePack(obj, ref pooledMessagePackWriter);");
                    w.Line("pooledMessagePackWriter.Flush();");
                    w.Line("return checked(pooledWriter.WrittenCount - initialCount);");
                }

                w.BlankLine();
                w.Line("if (writer is global::System.Buffers.ArrayBufferWriter<byte> arrayWriter)");
                using (w.Block())
                {
                    w.Line("var arrayMessagePackWriter = new global::MessagePack.MessagePackWriter(arrayWriter);");
                    w.Line("var initialCount = arrayWriter.WrittenCount;");
                    w.Line("SerializeMessagePack(obj, ref arrayMessagePackWriter);");
                    w.Line("arrayMessagePackWriter.Flush();");
                    w.Line("return checked(arrayWriter.WrittenCount - initialCount);");
                }

                w.BlankLine();
            }

            w.Line("var countingWriter = new AkkaGeneratedCountingBufferWriter(writer);");
            w.Line("var messagePackWriter = new global::MessagePack.MessagePackWriter(countingWriter);");
            w.Line("SerializeMessagePack(obj, ref messagePackWriter);");
            w.Line("messagePackWriter.Flush();");
            w.Line("return checked((int)countingWriter.BytesWritten);");
        }

        w.BlankLine();
    }

    private static void GenerateSerializeDirect(CodeWriter w, ClosedSet messages, string generatingAssemblyName, bool writesInlinePayload)
    {
        if (writesInlinePayload)
        {
            w.Line("protected override bool WritesInlinePayload => true;");
            w.BlankLine();
        }

        w.Line("protected override void SerializeMessagePack(object obj, ref global::MessagePack.MessagePackWriter writer)");
        using (w.Block())
        {
            w.Line("switch (obj)");
            using (var sw = w.Switch())
            {
                foreach (var message in messages.Members)
                {
                    using (sw.CaseTypePattern(TypeName.Global(message.TypeFullName), "message"))
                    {
                        w.Raw("Write").Identifier(message.MethodName).Line("(ref writer, message);");
                        w.Line("break;");
                    }
                }

                using (sw.Default())
                    w.Raw("throw new global::System.ArgumentException(").Raw(BuildUnsupportedTypeExceptionMessage(generatingAssemblyName)).Line(", nameof(obj));");
            }
        }

        w.BlankLine();
    }

    private static void GenerateDeserialize(CodeWriter w, ClosedSet messages)
    {
        w.Line("public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)");
        using (w.Block())
        {
            if (messages.Members.Any(member => member.IsFieldless))
            {
                GenerateSelectorDeserialize(w, messages);
            }
            else
            {
                w.Line("var reader = new global::MessagePack.MessagePackReader(bytes);");
                w.Line("return manifest switch");
                using (w.ExpressionBlock())
                {
                    foreach (var message in messages.Members)
                        w.StringLiteral(message.Manifest).Raw(" => Read").Identifier(message.MethodName).Line("(ref reader),");
                    w.Line("_ => throw new global::System.Runtime.Serialization.SerializationException($\"Unknown generated serializer manifest [{manifest}] for serializer [{GetType()}].\")");
                }
            }
        }

        w.BlankLine();
    }

    // The string overload of a serializer with fieldless messages. The manifest is dispatched once, to an
    // arm number; a fieldless arm first returns for a payload of exactly [0x80]. The reader is then built at
    // ONE place, as in a serializer with no fieldless messages, and a small switch on the arm number calls the
    // read method.
    //
    // Why not build the reader inside each arm: the JIT keeps a MessagePackReader temporary per construction
    // site, and every one of them is zeroed in the method prolog on every call. The frame then grows with the
    // number of messages (measured: 616 -> 1464 bytes of frame with six messages, against 616 unchanged here),
    // and each message pays for it, not just the fieldless ones.
    //
    // The two-stage dispatch (manifest to arm number, then arm number to read) costs a non-fieldless message
    // a second jump table. Interleaved runs of a one-field message through this shape and through the old
    // single switch differed by less than the run-to-run noise, so it stays this simple.
    private static void GenerateSelectorDeserialize(CodeWriter w, ClosedSet messages)
    {
        w.Line("int arm;");
        w.Line("switch (manifest)");
        using (var sw = w.Switch())
        {
            for (var i = 0; i < messages.Members.Length; i++)
            {
                using (sw.CaseStringLiteral(messages.Members[i].Manifest))
                {
                    GenerateFieldlessReturn(w, messages.Members[i]);
                    w.Raw("arm = ").Number(i).Line(";");
                    w.Line("break;");
                }
            }

            using (sw.Default())
                w.Line("throw new global::System.Runtime.Serialization.SerializationException($\"Unknown generated serializer manifest [{manifest}] for serializer [{GetType()}].\");");
        }

        GenerateSelectorReads(w, messages);
    }

    // Builds the reader once and calls the read method for the arm number set by the dispatch above.
    private static void GenerateSelectorReads(CodeWriter w, ClosedSet messages)
    {
        w.Line("var reader = new global::MessagePack.MessagePackReader(bytes);");
        w.Line("switch (arm)");
        using (var sw = w.Switch())
        {
            for (var i = 0; i < messages.Members.Length; i++)
            {
                using (sw.CaseNumber(i))
                    w.Raw("return Read").Identifier(messages.Members[i].MethodName).Line("(ref reader);");
            }

            using (sw.Default())
                w.Line("throw new global::System.InvalidOperationException();");
        }
    }

    // A fieldless arm returns its value without a reader when the payload is exactly [0x80].
    private static void GenerateFieldlessReturn(CodeWriter w, ClosedSetMember message)
    {
        if (!message.IsFieldless)
            return;

        w.Line("if (AkkaGeneratedIsEmptyMapPayload(in bytes))");
        using (w.Indented())
        {
            w.Raw("return ");
            WriteFieldlessValue(w, message);
            w.Line(";");
        }
    }

    // The two helpers behind the fieldless fast path, emitted only for a serializer that has a fieldless
    // message. They are NoInlining on purpose: the Span locals they need (GetSpan, FirstSpan) are
    // byref-like, and a JIT that inlined them would put those locals back in the frame of Serialize and
    // Deserialize, which the JIT zero-initializes on every call, fieldless message or not. Out of line,
    // the hot methods hold only a call. The names carry the generator's "AkkaGenerated" prefix, which no
    // message method (Write/Read/SizeOf plus a hash) can collide with.
    private static void GenerateFieldlessHelpers(CodeWriter w, ClosedSet messages)
    {
        if (!messages.Members.Any(member => member.IsFieldless))
            return;

        w.Line("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
        w.Line("private static int AkkaGeneratedWriteEmptyMap(IBufferWriter<byte> writer)");
        using (w.Block())
        {
            w.Line("var span = writer.GetSpan(1);");
            w.Line("span[0] = 0x80;");
            w.Line("writer.Advance(1);");
            w.Line("return 1;");
        }

        w.BlankLine();
        w.Line("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
        w.Line("private static bool AkkaGeneratedIsEmptyMapPayload(in ReadOnlySequence<byte> bytes)");
        using (w.Block())
        {
            w.Line("if (!bytes.IsSingleSegment)");
            using (w.Indented())
                w.Line("return false;");
            w.Line("var span = bytes.FirstSpan;");
            w.Line("return span.Length == 1 && span[0] == 0x80;");
        }

        w.BlankLine();
    }

    // The value a fieldless message reads back as: its shared Instance member when it has one,
    // otherwise a new instance (the same construction GenerateReadMessageConstruction emits).
    private static void WriteFieldlessValue(CodeWriter w, ClosedSetMember message)
    {
        if (message.SharedInstanceName.Length > 0)
        {
            w.Type(TypeName.Global(message.TypeFullName)).Raw(".").Identifier(message.SharedInstanceName);
            return;
        }

        w.Raw("new ").Type(TypeName.Global(message.TypeFullName)).Raw("()");
    }

    // Every match below lives in one method, and a JIT-compiled method with hundreds of them gets slower per
    // call than decoding the manifest. Larger closed sets keep string dispatch.
    private const int MaxUtf8Candidates = 128;

    // The messages whose manifests are matched as UTF-8 bytes; empty when the closed set keeps string dispatch.
    private static Utf8Candidate[] Utf8Candidates(ClosedSet messages)
    {
        // A malformed UTF-16 literal can replacement-encode to another, valid manifest.
        // Preserve string decoding for every alias in such a group, not just the invalid literal.
        var candidates = messages.Members
            .GroupBy(message => Convert.ToBase64String(Encoding.UTF8.GetBytes(message.Manifest)), StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => new Utf8Candidate(group.Single(), SafeUtf8Manifest(group.Single().Manifest)))
            .Where(candidate => candidate.Bytes.Length != 0)
            .ToArray();
        return candidates.Length is 0 or > MaxUtf8Candidates ? Array.Empty<Utf8Candidate>() : candidates;
    }

    // inlineRead emits the DeserializeMessagePack hook instead: the same manifest match, but the payload is
    // parsed straight from the caller's reader (an envelope's inline payload), so there is no reader to build,
    // no fieldless byte shortcut and no arm selector. Whatever does not match falls back to the base hook.
    private static void GenerateUtf8Deserialize(CodeWriter w, ClosedSet messages, bool inlineRead)
    {
        var candidates = Utf8Candidates(messages);
        if (candidates.Length == 0)
            return;

        var hasFieldless = !inlineRead && candidates.Any(candidate => candidate.Message.IsFieldless);
        w.Line(inlineRead
            ? "protected override object DeserializeMessagePack(ref global::MessagePack.MessagePackReader reader, ReadOnlySequence<byte> manifest)"
            : "public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)");
        using (w.Block())
        {
            w.Line("if (manifest.IsSingleSegment)");
            using (w.Block())
            {
                w.Line("var manifestBytes = manifest.FirstSpan;");
                if (hasFieldless)
                {
                    // See GenerateSelectorDeserialize: the match only picks an arm (or returns for a fieldless
                    // payload of [0x80]); the reader is built once afterwards.
                    w.Line("int arm;");
                }
                else if (!inlineRead)
                {
                    // One reader for every match. A reader per match gives the JIT a separate large struct to zero
                    // in the prologue for each one it inlines, on every call.
                    w.Line("var reader = new global::MessagePack.MessagePackReader(bytes);");
                }

                w.Line("switch (manifestBytes.Length)");
                using (var lengths = w.Switch())
                {
                    foreach (var group in candidates.GroupBy(candidate => candidate.Bytes.Length).OrderBy(group => group.Key))
                    {
                        using (lengths.CaseNumber(group.Key))
                        {
                            GenerateUtf8Match(w, group.ToArray(), hasFieldless ? messages : null);
                            w.Line("break;");
                        }
                    }
                }

                if (hasFieldless)
                {
                    w.Line("goto AkkaNoMatch;");
                    w.Line("AkkaMatched:");
                    w.Line("var reader = new global::MessagePack.MessagePackReader(bytes);");
                    w.Line("switch (arm)");
                    using (var arms = w.Switch())
                    {
                        foreach (var candidate in candidates)
                        {
                            using (arms.CaseNumber(messages.Members.IndexOf(candidate.Message)))
                                w.Raw("return Read").Identifier(candidate.Message.MethodName).Line("(ref reader);");
                        }
                    }
                }
            }

            // Retain UTF-8 replacement fallback, unknown-manifest errors and segmented-input behavior.
            if (hasFieldless)
                w.Line("AkkaNoMatch:");
            w.Line(inlineRead
                ? "return base.DeserializeMessagePack(ref reader, manifest);"
                : "return base.Deserialize(bytes, manifest);");
        }
        w.BlankLine();
    }

    // Candidates all have the same length. Two or more are first split on the byte position that has
    // the most distinct values, so one lookup compares at most one whole manifest. Distinct byte
    // strings of equal length differ somewhere, so every split makes the groups smaller.
    // A non-null selectorMessages is the serializer's message set when it has fieldless messages: a match
    // then sets the arm number and jumps to the one place that builds the reader.
    private static void GenerateUtf8Match(CodeWriter w, Utf8Candidate[] candidates, ClosedSet? selectorMessages = null)
    {
        if (candidates.Length == 1)
        {
            // The compiler embeds a UTF-8 literal in the assembly as static data, so it costs neither a heap
            // allocation nor a stack copy per call. It needs C# 11, as does the generic [AkkaSerializer<T>].
            w.Raw("if (global::System.MemoryExtensions.SequenceEqual<byte>(manifestBytes, ")
                .StringLiteral(candidates[0].Message.Manifest).Line("u8))");
            if (selectorMessages is not null)
            {
                using (w.Block())
                {
                    GenerateFieldlessReturn(w, candidates[0].Message);
                    w.Raw("arm = ").Number(selectorMessages.Members.IndexOf(candidates[0].Message)).Line(";");
                    w.Line("goto AkkaMatched;");
                }
            }
            else
            {
                using (w.Indented())
                    w.Raw("return Read").Identifier(candidates[0].Message.MethodName).Line("(ref reader);");
            }

            return;
        }

        var position = Enumerable.Range(0, candidates[0].Bytes.Length)
            .OrderByDescending(index => candidates.Select(candidate => candidate.Bytes[index]).Distinct().Count())
            .First();
        w.Raw("switch (manifestBytes[").Number(position).Line("])");
        using (var values = w.Switch())
        {
            foreach (var group in candidates.GroupBy(candidate => candidate.Bytes[position]).OrderBy(group => group.Key))
            {
                using (values.CaseNumber(group.Key))
                {
                    GenerateUtf8Match(w, group.ToArray(), selectorMessages);
                    w.Line("break;");
                }
            }
        }
    }

    private readonly struct Utf8Candidate
    {
        public Utf8Candidate(ClosedSetMember message, byte[] bytes)
        {
            Message = message;
            Bytes = bytes;
        }

        public ClosedSetMember Message { get; }

        public byte[] Bytes { get; }
    }

    // Empty means the manifest keeps string dispatch.
    private static byte[] SafeUtf8Manifest(string manifest)
    {
        try
        {
            var bytes = new UTF8Encoding(false, true).GetBytes(manifest);
            return bytes.Length <= 128 ? bytes : Array.Empty<byte>();
        }
        catch (EncoderFallbackException)
        {
            // Invalid UTF-16 literals cannot safely be mapped back from replacement-decoded UTF-8.
            return Array.Empty<byte>();
        }
    }

    private static void GenerateSizeHint(CodeWriter w, ClosedSet messages)
    {
        w.Line("public override int SizeHint(object obj)");
        using (w.Block())
        {
            w.Line("return obj switch");
            using (w.ExpressionBlock())
            {
                foreach (var message in messages.Members)
                    w.Type(TypeName.Global(message.TypeFullName)).Raw(" message => SizeOf").Identifier(message.MethodName).Line("(message),");
                w.Line("_ => global::Akka.Serialization.SerializerV2.UnknownSize");
            }
        }

        w.BlankLine();
    }

    private static void GenerateCountingBufferWriter(CodeWriter w)
    {
        w.Line("private sealed class AkkaGeneratedCountingBufferWriter : global::System.Buffers.IBufferWriter<byte>");
        using (w.Block())
        {
            w.Line("private readonly global::System.Buffers.IBufferWriter<byte> _inner;");
            w.BlankLine();
            w.Line("public AkkaGeneratedCountingBufferWriter(global::System.Buffers.IBufferWriter<byte> inner)");
            using (w.Block())
                w.Line("_inner = inner;");
            w.BlankLine();
            w.Raw("public long BytesWritten");
            using (w.InlineBraces())
                w.Raw("get; private set;");
            w.NewLine();
            w.BlankLine();
            w.Line("public void Advance(int count)");
            using (w.Block())
            {
                w.Line("_inner.Advance(count);");
                w.Line("BytesWritten += count;");
            }

            w.BlankLine();
            w.Line("public global::System.Memory<byte> GetMemory(int sizeHint = 0)");
            using (w.Block())
                w.Line("return _inner.GetMemory(sizeHint);");
            w.BlankLine();
            w.Line("public global::System.Span<byte> GetSpan(int sizeHint = 0)");
            using (w.Block())
                w.Line("return _inner.GetSpan(sizeHint);");
        }

        w.BlankLine();
    }

    private static void GenerateSizeMessage(CodeWriter w, MessageInfo message, ImmutableDictionary<string, string> unionHelpers)
    {
        w.Raw("private int SizeOf").Identifier(GetMessageMethodName(message))
            .Raw("(").Type(TypeName.Global(message.FullyQualifiedName)).Line(" message)");
        using (w.Block())
        {
            if (message.BackingFormatter is { } sizeFormatter)
            {
                w.Raw("return ").Identifier(GetFormatterFieldName(sizeFormatter)).Line(".SizeOf(message);");
                return;
            }
            if (message.IsTopLevelUnion)
            {
                w.Raw("return SizeOf").Identifier(unionHelpers[BuildUnionSignature(message.Fields[0])]).Line("(message);");
                return;
            }
            w.Line("checked");
            using (w.Block())
            {
                // The map header, every field-index key and every fixed-width field are known at generation
                // time, so they fold into one constant instead of a helper call apiece.
                var fixedSize = MapHeaderSize(message.Fields.Length);
                foreach (var field in message.Fields)
                    fixedSize += IntSize(field.Index) + (FixedValueSize(field) ?? 0);
                w.Raw("var size = ").Number(fixedSize).Line(";");
                var alloc = new NameAlloc();
                foreach (var field in message.Fields)
                    GenerateSizeField(w, unionHelpers, message, field, alloc);
                w.Line("return size;");
            }
        }

        w.BlankLine();
    }

    // Mirrors MessagePackSizes.SizeOfMapHeader.
    private static int MapHeaderSize(int count) => count <= 15 ? 1 : count <= ushort.MaxValue ? 3 : 5;

    // Mirrors MessagePackSizes.SizeOfInt32 (MessagePack's own int encoding), including the negative field indexes AkkaField allows.
    private static int IntSize(int value) => value >= 0
        ? (value <= 127 ? 1 : value <= byte.MaxValue ? 2 : value <= ushort.MaxValue ? 3 : 5)
        : (value >= -32 ? 1 : value >= sbyte.MinValue ? 2 : value >= short.MinValue ? 3 : 5);

    /// <summary>
    /// The encoded size of a field whose size never depends on its value (never null, no variable-width
    /// encoding), or null when it has to be computed at runtime. Mirrors MessagePackSizes.
    /// </summary>
    private static int? FixedValueSize(FieldInfo field)
    {
        if (field.IsOption || field.IsNullable || IsNullableValueField(field))
            return null;

        return field.Mapping.Kind switch
        {
            FieldKind.Boolean => 1,
            FieldKind.Double => 9,
            FieldKind.Single => 5,
            FieldKind.Guid => 18, // bin8 header + 16 bytes
            _ => null
        };
    }

    private static void GenerateSizeField(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, MessageInfo message, FieldInfo field, NameAlloc alloc)
    {
        var value = ValueExpr.GeneratorOwned("message").Member(field.Name);
        EmitRejectNull(w, message, field, value);
        var localName = Local.ForField(field.Name).WithSuffix("Size");
        // The key size and any fixed-width value are already part of the constant the method starts from.
        if (FixedValueSize(field) is not null)
            return;
        if (field.IsOption)
        {
            GenerateSizeOptionField(w, unionHelpers, field, value, localName, alloc);
            return;
        }

        if (IsFixedShape(field.Mapping.Kind))
        {
            var mapping = field.Mapping.AsCollectionElement(field.TypeFullName, field.IsNullable);
            EmitSizeFixedShape(w, unionHelpers, mapping, value, Local.GeneratorOwned("size"), alloc);
            return;
        }

        if (IsCollectionKind(field.Mapping.Kind))
        {
            var fieldSize = alloc.Next("size");

            // Only reachable for a Nullable<T>-wrapped VALUE-typed collection field (today: only
            // ImmutableArray<T>? -- every other collection kind is a reference type, so its
            // "nullable" comes from reference-nullability, not Nullable<T>, and IsNullableValueField
            // is always false for it). EmitSizeCollectionBody itself accesses members like .IsDefault
            // and .Length on `value` directly, which do not exist on the Nullable<T> WRAPPER -- so the
            // Nullable<T> layer must be peeled off (mirroring GenerateWriteField's identical
            // "if (value is null) ... else ...value.Value..." unwrap) before EmitSizeCollectionBody
            // ever sees the value.
            if (IsNullableValueField(field))
            {
                var unwrappedSize = alloc.Next("size");
                w.Raw("int ").Local(fieldSize).Line(";");
                w.Raw("if (").Value(value).Line(" is null)");
                using (w.Block())
                    w.Local(fieldSize).Line(" = SizeOfNil();");
                w.Line("else");
                using (w.Block())
                {
                    EmitSizeCollectionBody(w, unionHelpers, field.Mapping, value.Member("Value"), unwrappedSize, alloc);
                    w.Local(fieldSize).Raw(" = ").Local(unwrappedSize).Line(";");
                }
            }
            else
            {
                EmitSizeCollectionBody(w, unionHelpers, field.Mapping, value, fieldSize, alloc);
            }

            w.Raw("size += ").Local(fieldSize).Line(";");
            return;
        }

        if (TryEmitInlineSizeStatement(w, field, value))
            return;

        w.Raw("var ").Local(localName).Raw(" = ");
        GenerateSizeExpression(w, unionHelpers, field, value);
        w.Line(";");
        w.Raw("if (").Local(localName).Line(" < 0)");
        using (w.Indented())
            w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
        w.Raw("size += ").Local(localName).Line(";");
    }

    /// <summary>
    /// An <c>Akka.Util.Option&lt;T&gt;</c> field sizes as nil for None, else exactly as a non-nullable
    /// field of the inner type does for <c>.Value</c>.
    /// </summary>
    private static void GenerateSizeOptionField(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, FieldInfo field, ValueExpr value, Local localName, NameAlloc alloc)
    {
        var inner = field.AsOptionInner();
        var innerValue = value.Member("Value");
        if (IsFixedShape(inner.Mapping.Kind))
        {
            w.Raw("if (!").Value(value.Member("HasValue")).Line(")");
            using (w.Indented())
                w.Line("size += SizeOfNil();");
            w.Line("else");
            using (w.Block())
                EmitSizeFixedShape(w, unionHelpers, inner.Mapping, innerValue, Local.GeneratorOwned("size"), alloc);
            return;
        }

        if (IsCollectionKind(inner.Mapping.Kind))
        {
            var fieldSize = alloc.Next("size");
            w.Raw("int ").Local(fieldSize).Line(";");
            w.Raw("if (!").Value(value.Member("HasValue")).Line(")");
            using (w.Block())
                w.Local(fieldSize).Line(" = SizeOfNil();");
            w.Line("else");
            using (w.Block())
            {
                var innerSize = alloc.Next("size");
                EmitSizeCollectionBody(w, unionHelpers, inner.Mapping, innerValue, innerSize, alloc);
                w.Local(fieldSize).Raw(" = ").Local(innerSize).Line(";");
            }

            w.Raw("size += ").Local(fieldSize).Line(";");
            return;
        }

        if (inner.Mapping.Kind is not (FieldKind.Formatted or FieldKind.Object or FieldKind.EnvelopePayload or FieldKind.Union))
        {
            w.Raw("size += !").Value(value.Member("HasValue")).Raw(" ? SizeOfNil() : ");
            EmitScalarSizeExpression(w, inner.Mapping, innerValue);
            w.Line(";");
            return;
        }

        w.Raw("var ").Local(localName).Raw(" = !").Value(value.Member("HasValue")).Raw(" ? SizeOfNil() : ");
        GenerateSizeExpression(w, unionHelpers, inner, innerValue);
        w.Line(";");
        w.Raw("if (").Local(localName).Line(" < 0)");
        using (w.Indented())
            w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
        w.Raw("size += ").Local(localName).Line(";");
    }

    private static bool TryEmitInlineSizeStatement(CodeWriter w, FieldInfo field, ValueExpr value)
    {
        // Object, EnvelopePayload, and Union always route through the general
        // GenerateSizeExpression path below (they call a generated SizeOfXxx/SizeOfEnvelopePayload/
        // SizeOfUnion method, not a scalar MessagePackSizes helper) -- including when the field is a
        // nullable [AkkaSerializable] struct, which would otherwise match IsNullableValueField below
        // and get an inline scalar expression that EmitScalarSizeExpression cannot produce for
        // FieldKind.Object. Union sizes can also be UnknownSize and need the < 0 guard.
        if (field.Mapping.Kind is FieldKind.Formatted or FieldKind.Object or FieldKind.EnvelopePayload or FieldKind.Union)
            return false;

        if (IsNullableValueField(field))
        {
            w.Raw("size += ").Value(value).Raw(" is null ? SizeOfNil() : ");
            EmitScalarSizeExpression(w, field.Mapping, value.Member("Value"));
            w.Line(";");
            return true;
        }

        w.Raw("size += ");
        EmitScalarSizeExpression(w, field.Mapping, value);
        w.Line(";");
        return true;
    }

    private static void GenerateSizeExpression(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, FieldInfo field, ValueExpr value)
    {
        switch (field.Mapping.Kind)
        {
            case FieldKind.EnvelopePayload:
                w.Raw("SizeOfEnvelopePayload(").Value(value).Raw(")");
                break;
            case FieldKind.Union when field.IsCSharpUnion && field.IsNullable:
                w.Value(value).Raw(" is null ? SizeOfNil() : SizeOf").Identifier(unionHelpers[BuildUnionSignature(field)]).Raw("(").Value(Bridged(field.Mapping, value.Member("Value"))).Raw(")");
                break;
            case FieldKind.Union when (field.IsNullable || !field.RejectsNull) && !field.IsCSharpUnion:
                w.Value(value).Raw(" is null ? SizeOfNil() : SizeOf").Identifier(unionHelpers[BuildUnionSignature(field)]).Raw("(").Value(Bridged(field.Mapping, value)).Raw(")");
                break;
            case FieldKind.Union:
                w.Raw("SizeOf").Identifier(unionHelpers[BuildUnionSignature(field)]).Raw("(").Value(Bridged(field.Mapping, value)).Raw(")");
                break;
            case FieldKind.Object when IsNullableValueField(field):
                w.Value(value).Raw(" is null ? SizeOfNil() : SizeOf").Identifier(GetObjectMethodName(field.Mapping)).Raw("(").Value(Bridged(field.Mapping, value.Member("Value"))).Raw(")");
                break;
            case FieldKind.Object when (field.IsNullable || !field.RejectsNull) && IsReferenceLike(field):
                w.Value(value).Raw(" is null ? SizeOfNil() : SizeOf").Identifier(GetObjectMethodName(field.Mapping)).Raw("(").Value(Bridged(field.Mapping, value)).Raw(")");
                break;
            case FieldKind.Object:
                w.Raw("SizeOf").Identifier(GetObjectMethodName(field.Mapping)).Raw("(").Value(Bridged(field.Mapping, value)).Raw(")");
                break;
            case FieldKind.Formatted when IsNullableValueField(field):
                w.Value(value).Raw(" is null ? SizeOfNil() : ").Identifier(GetFormatterFieldName(field.Formatter!)).Raw(".SizeOf(").Value(value).Raw(".Value)");
                break;
            case FieldKind.Formatted when field.IsNullable:
                w.Value(value).Raw(" is null ? SizeOfNil() : ").Identifier(GetFormatterFieldName(field.Formatter!)).Raw(".SizeOf(").Value(value).Raw(")");
                break;
            case FieldKind.Formatted:
                w.Identifier(GetFormatterFieldName(field.Formatter!)).Raw(".SizeOf(").Value(value).Raw(")");
                break;
            default:
                EmitScalarSizeExpression(w, field.Mapping, value);
                break;
        }
    }

    private static void EmitScalarSizeExpression(CodeWriter w, TypeMapping mapping, ValueExpr value)
    {
        switch (mapping.Kind)
        {
            case FieldKind.String:
                w.Raw("SizeOfString(").Value(value).Raw(")");
                break;
            case FieldKind.ByteArray:
                w.Raw("SizeOfBytes(").Value(value).Raw(")");
                break;
            case FieldKind.Int32:
                w.Raw("SizeOfInt32(").Value(value).Raw(")");
                break;
            case FieldKind.Int64:
                w.Raw("SizeOfInt64(").Value(value).Raw(")");
                break;
            case FieldKind.Boolean:
                w.Raw("SizeOfBoolean(").Value(value).Raw(")");
                break;
            case FieldKind.Double:
                w.Raw("SizeOfDouble(").Value(value).Raw(")");
                break;
            case FieldKind.Single:
                w.Raw("SizeOfSingle(").Value(value).Raw(")");
                break;
            case FieldKind.Int16:
            case FieldKind.SByte:
            case FieldKind.Byte:
            case FieldKind.UInt16:
            case FieldKind.Char:
                // Every one of these widens to int without loss and encodes exactly as that int does
                // (a non-negative value uses the unsigned MessagePack codes either way).
                w.Raw("SizeOfInt32((int)").Value(value).Raw(")");
                break;
            case FieldKind.UInt32:
                w.Raw("SizeOfInt64((long)").Value(value).Raw(")");
                break;
            case FieldKind.UInt64:
                w.Raw("SizeOfUInt64(").Value(value).Raw(")");
                break;
            case FieldKind.TimeSpan:
                w.Raw("SizeOfInt64(").Value(value).Raw(".Ticks)");
                break;
            case FieldKind.Decimal:
                w.Raw("SizeOfDecimal(").Value(value).Raw(")");
                break;
            case FieldKind.Guid:
                w.Raw("SizeOfGuid(").Value(value).Raw(")");
                break;
            case FieldKind.DateTime:
                w.Raw("SizeOfDateTime(").Value(value).Raw(")");
                break;
            case FieldKind.DateTimeOffset:
                w.Raw("SizeOfDateTimeOffset(").Value(value).Raw(")");
                break;
            case FieldKind.ActorRef:
                w.Raw("SizeOfActorRef(").Value(value).Raw(")");
                break;
            case FieldKind.Enum:
                w.Raw("SizeOfEnum((int)").Value(value).Raw(")");
                break;
            default:
                w.Raw("global::Akka.Serialization.SerializerV2.UnknownSize");
                break;
        }
    }

    // The scoped sharding statistics format uses this partial overload to preserve ordinal shard ID order.
    private const string OrdinalStringCollectionWriter = "WriteWithOrdinalStringCollections";

    private static void GenerateWriteMessage(CodeWriter w, MessageInfo message, ImmutableDictionary<string, string> unionHelpers,
        bool ordinalStringCollections = false)
    {
        if (ordinalStringCollections)
            w.Raw("private partial void ").Identifier(OrdinalStringCollectionWriter);
        else
            w.Raw("private void Write").Identifier(GetMessageMethodName(message));
        w.Raw("(ref global::MessagePack.MessagePackWriter writer, ").Type(TypeName.Global(message.FullyQualifiedName)).Line(" message)");
        using (w.Block())
        {
            if (message.BackingFormatter is { } writeFormatter)
            {
                w.Identifier(GetFormatterFieldName(writeFormatter)).Line(".Write(ref writer, message);");
                return;
            }
            if (message.IsTopLevelUnion)
            {
                if (message.FSharpCases.IsEmpty)
                {
                    w.Line("if (message.Value is null)");
                    using (w.Indented())
                        w.Line("throw new global::System.Runtime.Serialization.SerializationException(\"Cannot serialize a default union as a top-level message.\");");
                }
                w.Raw("Write").Identifier(unionHelpers[BuildUnionSignature(message.Fields[0])]).Line("(ref writer, message);");
                return;
            }
            w.Raw("writer.WriteMapHeader(").Number(message.Fields.Length).Line(");");
            var alloc = new NameAlloc();
            foreach (var field in message.Fields)
                GenerateWriteField(w, unionHelpers, message, field, alloc, ordinalStringCollections);
        }

        w.BlankLine();
    }

    private static void GenerateReadMessage(CodeWriter w, MessageInfo message, ImmutableDictionary<string, string> unionHelpers)
    {
        w.Raw("private ").Type(TypeName.Global(message.FSharpCase?.UnionType ?? message.FullyQualifiedName)).Raw(" Read").Identifier(GetMessageMethodName(message))
            .Line("(ref global::MessagePack.MessagePackReader reader)");
        using (w.Block())
        {
            if (message.BackingFormatter is { } readFormatter)
            {
                w.Raw("return ").Identifier(GetFormatterFieldName(readFormatter)).Line(".Read(ref reader);");
                return;
            }
            if (message.IsTopLevelUnion)
            {
                w.Raw("return Read").Identifier(unionHelpers[BuildUnionSignature(message.Fields[0])]).Line("(ref reader);");
                return;
            }
            // Generator-owned locals are prefixed "__" so they cannot collide with a per-field local
            // (Local.ForField(field.Name)/GetHasLocal below), no matter what the [AkkaField] property
            // is named -- including adversarial names like "FieldCount" or "EntryIndex" that would
            // otherwise camel-case straight into these identifiers (CS0128/CS0136).
            w.Line("var __fieldCount = reader.ReadMapHeader();");
            var alloc = new NameAlloc();
            foreach (var field in message.Fields)
            {
                // A union or included generic with annotated arguments keeps its annotations on the local, so the
                // constructor argument is checked against the real parameter type; the helper result is bridged instead.
                w.Type(TypeName.Global(field.Mapping.NeedsNullabilityBridge && !field.IsOption ? field.Mapping.AnnotatedTypeName : field.DeclaredTypeFullName));
                if (IsReferenceLike(field))
                    w.Raw("?");
                w.Raw(" ").Local(Local.ForField(field.Name)).Raw(" = ").Raw(DefaultValue(field)).Line(";");
                if (TracksPresence(message, field))
                    w.Raw("var ").Local(GetHasLocal(field)).Line(" = false;");
            }

            w.Line("for (var __entryIndex = 0; __entryIndex < __fieldCount; __entryIndex++)");
            using (w.Block())
            {
                w.Line("var __fieldId = reader.ReadInt32();");
                w.Line("switch (__fieldId)");
                using (var sw = w.Switch())
                {
                    foreach (var field in message.Fields)
                    {
                        using (sw.CaseNumber(field.Index))
                        {
                            GenerateReadField(w, unionHelpers, field, alloc);
                            if (TracksPresence(message, field))
                                w.Local(GetHasLocal(field)).Line(" = true;");
                            w.Line("break;");
                        }
                    }

                    using (sw.Default())
                    {
                        w.Line("reader.Skip();");
                        w.Line("break;");
                    }
                }
            }

            w.BlankLine();

            foreach (var field in message.Fields.Where(field => TracksPresence(message, field)))
            {
                var constructorDefault = message.ConstructionPlan.GetConstructorDefault(field.Name);
                if (constructorDefault != null)
                {
                    // A missing key takes the constructor parameter's C# default. A present key keeps
                    // whatever was read, and a present nil reads as null (it does not take the default).
                    w.Raw("if (!").Local(GetHasLocal(field)).Line(")");
                    using (w.Block())
                        w.Local(Local.ForField(field.Name)).Raw(" = ").ConstantLiteral(constructorDefault).Line(";");
                    continue;
                }

                w.Raw("if (!").Local(GetHasLocal(field));
                // Only a missing key is an error: a key that holds nil reads as null, and so does a
                // formatter result of null.
                w.Line(")");
                EmitMissingRequiredFieldThrow(w, message, field);
            }

            GenerateReadMessageConstruction(w, message);
        }

        w.BlankLine();
    }

    private static void EmitMissingRequiredFieldThrow(CodeWriter w, MessageInfo message, FieldInfo field)
    {
        using (w.Indented())
        {
            w.Raw("throw new global::System.Runtime.Serialization.SerializationException(\"Missing required field [")
                .LiteralText(field.Name).Raw("] with index [").Number(field.Index).Raw("] while deserializing [")
                .LiteralText(message.FullyQualifiedName).Line("].\");");
        }
    }

    /// <summary>
    /// Emits the final <c>return new T(...)</c> of a read method from <see cref="MessageInfo.ConstructionPlan"/>:
    /// NAMED arguments (escaped where the parameter name is a C# keyword, e.g. <c>@event:</c>, via
    /// the writer's <see cref="CodeWriter.Identifier"/> path) for every constructor-mapped
    /// [AkkaField] property, followed by an object initializer for whatever is left over. The plan
    /// stores field NAMES rather than <see cref="FieldInfo"/> references so it stays correct across
    /// <see cref="MessageInfo.WithFields"/> (formatter resolution can replace a field's mapping
    /// without touching its name).
    /// </summary>
    private static void GenerateReadMessageConstruction(CodeWriter w, MessageInfo message)
    {
        var fieldsByName = message.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        var plan = message.ConstructionPlan;

        if (plan.SharedInstanceName.Length > 0)
        {
            w.Raw("return ").Type(TypeName.Global(message.FullyQualifiedName)).Raw(".").Identifier(plan.SharedInstanceName).Line(";");
            return;
        }

        if (message.FSharpCase is { } unionCase)
        {
            w.Raw("return ").Type(TypeName.Global(unionCase.UnionType)).Raw(".").Identifier(unionCase.Factory);
            if (unionCase.IsProperty)
            {
                w.Line(";");
                return;
            }
            w.Raw("(");
        }
        else
        {
            w.Raw("return new ").Type(TypeName.Global(message.FullyQualifiedName)).Raw("(");
        }

        var firstArgument = true;
        foreach (var argument in plan.Arguments)
        {
            if (!firstArgument)
                w.Raw(", ");
            firstArgument = false;
            w.Identifier(argument.ParameterName).Raw(": ").Value(GetFieldValueExpression(fieldsByName[argument.FieldName]));
        }

        w.Raw(")");

        if (plan.InitializerFieldNames.Length > 0)
        {
            using (w.InlineBraces())
            {
                var firstInitializer = true;
                foreach (var name in plan.InitializerFieldNames)
                {
                    if (!firstInitializer)
                        w.Raw(", ");
                    firstInitializer = false;
                    var field = fieldsByName[name];
                    w.Identifier(field.Name).Raw(" = ").Value(GetFieldValueExpression(field));
                }
            }
        }

        w.Line(";");
    }

    // ---------------------------------------------------------------------------------------------
    // Union emission (interface, abstract, closed-hierarchy, and C# union fields).
    //
    // A union value encodes as a 2-entry int-keyed map: { 1: <member manifest string>, 2: <the
    // member's ordinary inline field map> }. The manifest is the discriminator -- the same
    // serializer-owned manifest the member would carry as a top-level message -- so a value reads
    // identically whether it arrived through union dispatch or ordinary manifest dispatch. Contrast
    // with an object-typed envelope field's { 1: serializerId, 2: manifest, 4: inline payload } (or
    // 3: opaque bytes for a non-generated payload serializer): the union omits the serializer id (every
    // member is owned by this serializer).
    //
    // Write dispatch matches the runtime type EXACTLY (value.GetType() == typeof(Member)) rather
    // than pattern matching, so an undeclared subtype of a declared member fails serialization
    // instead of silently truncating to its base -- the same default System.Text.Json applies to
    // [JsonDerivedType] sets (UnknownDerivedTypeHandling.FailSerialization). The size path returns
    // UnknownSize for an undeclared type instead of throwing; the write path throws.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The dedup identity of a union dispatch helper: the field's static type plus the ordered
    /// member set. Two fields (in the same or different messages) with the same static type and
    /// member set -- the common case, since the set follows from the static type -- share one
    /// generated Write/Read/SizeOf helper trio instead of emitting duplicates per field.
    /// </summary>
    private static string BuildUnionSignature(FieldInfo field)
    {
        return BuildUnionSignature(field.UnionTypeFullName, field.UnionMembers);
    }

    /// <summary>The signature of a union collection element or dictionary value: the same text a property of that union gets, so the two share one helper.</summary>
    private static string BuildUnionSignature(TypeMapping element)
    {
        return BuildUnionSignature(element.UnionTypeFullName, element.UnionMembers);
    }

    private static string BuildUnionSignature(string unionTypeFullName, ImmutableArray<UnionMemberInfo> members)
    {
        return unionTypeFullName + "|" + string.Join("|", members.Select(member => member.TypeFullName));
    }

    /// <summary>
    /// Plans one helper per distinct union signature across all reachable messages, as a
    /// <see cref="UnionPlan"/> whose <see cref="UnionPlan.Helpers"/> are ALREADY ordered by helper
    /// name (the order <see cref="GenerateUnionHelpers"/> used to derive itself, via
    /// <c>unionHelpers.Values.OrderBy(...)</c>, every time it ran) and whose member lists are
    /// ALREADY resolved to <see cref="ClosedSet"/>s against <paramref name="messagesByType"/> --
    /// baking both derivations in here, once, at resolve time keeps <see cref="ResolvedSerializer"/>
    /// a pure function of its inputs and keeps <see cref="Generate"/> from having to re-touch
    /// <paramref name="messagesByType"/> at all. Helpers are named after the union's folded static
    /// type ("Union_IOrderEvent"); when several distinct member sets share a static type
    /// (field-level overrides), later ones -- ordered by signature for determinism -- get a numeric
    /// suffix.
    /// </summary>
    private static UnionPlan PlanUnionHelpers(ImmutableArray<MessageInfo> reachableMessages, ImmutableDictionary<TypeKey, MessageInfo> messagesByType)
    {
        var representatives = new Dictionary<string, UnionSite>(StringComparer.Ordinal);
        foreach (var message in reachableMessages)
        {
            foreach (var field in message.Fields)
            {
                foreach (var site in field.EnumerateUnionSites())
                {
                    var signature = BuildUnionSignature(site.TypeFullName, site.Members);
                    if (!representatives.ContainsKey(signature))
                        representatives[signature] = site;
                }
            }
        }

        var helpers = ImmutableArray.CreateBuilder<UnionHelperPlan>();
        foreach (var group in representatives.GroupBy(pair => FoldTypeName(pair.Value.TypeFullName), StringComparer.Ordinal))
        {
            var ordered = group.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var helperName = i == 0 ? "Union_" + group.Key : "Union_" + group.Key + "_" + (i + 1);
                var site = ordered[i].Value;
                helpers.Add(new UnionHelperPlan(ordered[i].Key, helperName, site.TypeFullName, BuildUnionMembers(site.Members, messagesByType), site.IsCSharpUnion));
            }
        }

        // GenerateUnionHelpers used to derive this ordering itself, on every (re)generation, from
        // the dictionary's Values; baking it in here means Generate() can iterate Helpers as-is.
        var orderedHelpers = helpers.ToImmutable().Sort((a, b) => string.CompareOrdinal(a.HelperName, b.HelperName));
        return new UnionPlan(orderedHelpers);
    }

    /// <summary>
    /// The declared members of one union, filtered to the supported/known ones (mirrors the
    /// old inline filter in <see cref="GenerateUnionHelpers"/>: <c>member.IsSupported &amp;&amp;
    /// messagesByType.ContainsKey(...)</c>) and reduced to the (type name, manifest, method name)
    /// triple every union write/read/size helper actually needs -- exactly a <see cref="ClosedSet"/>.
    /// </summary>
    private static ClosedSet BuildUnionMembers(ImmutableArray<UnionMemberInfo> members, ImmutableDictionary<TypeKey, MessageInfo> messagesByType)
    {
        var builder = ImmutableArray.CreateBuilder<ClosedSetMember>();
        foreach (var member in members)
        {
            if (!member.IsSupported || !messagesByType.TryGetValue(member.Key, out var memberMessage))
                continue;

            builder.Add(new ClosedSetMember(member.Key, memberMessage.Manifest, GetMessageMethodName(memberMessage),
                fSharpTag: memberMessage.FSharpCase?.Tag, isFSharpUnion: !memberMessage.FSharpCases.IsEmpty));
        }

        return new ClosedSet(builder.ToImmutable());
    }

    private static void GenerateUnionHelpers(CodeWriter w, UnionPlan unionPlan)
    {
        // Already ordered by helper name -- see PlanUnionHelpers.
        foreach (var helper in unionPlan.Helpers)
        {
            GenerateUnionWrite(w, helper);
            GenerateUnionRead(w, helper);
            GenerateUnionSize(w, helper);
        }
    }

    private static void GenerateUnionDiscriminator(CodeWriter w, string value, bool isFSharp)
    {
        if (isFSharp)
            w.Raw("var tag = ").Raw(value).Line(".Tag;");
        else
            w.Raw("var runtimeType = ").Raw(value).Line(".GetType();");
    }

    private static void GenerateUnionCaseTest(CodeWriter w, ClosedSetMember member, string value)
    {
        if (member.FSharpTag is { } tag)
            w.Raw("if (tag == ").Number(tag).Line(")");
        else if (member.IsFSharpUnion)
            w.Raw("if (").Raw(value).Raw(" is ").Type(TypeName.Global(member.TypeFullName)).Line(")");
        else
            w.Raw("if (runtimeType == typeof(").Type(TypeName.Global(member.TypeFullName)).Line("))");
    }

    // A C# 15 union field (UnionHelperPlan.IsCSharpUnion) is a struct: the helpers dispatch on the
    // case held in its public Value property (never on the struct's own type, and never by casting
    // the struct), build the union back with its case constructor on read, and map
    // default(TUnion), whose Value is null, to MessagePack nil. The wire shape of a held case is
    // identical to the same type's in a class-hierarchy union.
    private static void GenerateUnionWrite(CodeWriter w, UnionHelperPlan helper)
    {
        w.Raw("private void Write").Identifier(helper.HelperName)
            .Raw("(ref global::MessagePack.MessagePackWriter writer, ").Type(TypeName.Global(helper.FieldTypeFullName)).Line(" value)");
        using (w.Block())
        {
            var dispatchValue = "value";
            if (helper.IsCSharpUnion)
            {
                dispatchValue = "unionValue";
                w.Line("var unionValue = value.Value;");
                w.Line("if (unionValue is null)");
                using (w.Block())
                {
                    w.Line("writer.WriteNil();");
                    w.Line("return;");
                }

                w.BlankLine();
            }

            GenerateUnionDiscriminator(w, dispatchValue, helper.UsesFSharpTags);
            foreach (var member in helper.Members.Members)
            {
                GenerateUnionCaseTest(w, member, dispatchValue);
                using (w.Block())
                {
                    w.Line("writer.WriteMapHeader(2);");
                    w.Line("writer.Write(1);");
                    w.Raw("writer.Write(").StringLiteral(member.Manifest).Line(");");
                    w.Line("writer.Write(2);");
                    w.Raw("Write").Identifier(member.MethodName).Raw("(ref writer, (").Type(TypeName.Global(member.TypeFullName)).Raw(")").Raw(dispatchValue).Line(");");
                    w.Line("return;");
                }

                w.BlankLine();
            }

            w.Raw(helper.UsesFSharpTags
                    ? "throw new global::System.Runtime.Serialization.SerializationException($\"Tag [{tag}] is not a declared F# union case for union ["
                    : "throw new global::System.Runtime.Serialization.SerializationException($\"Type [{runtimeType}] is not a declared union member for union [")
                .LiteralText(helper.FieldTypeFullName).Line("].\");");
        }

        w.BlankLine();
    }

    private static void GenerateUnionRead(CodeWriter w, UnionHelperPlan helper)
    {
        w.Raw("private ").Type(TypeName.Global(helper.FieldTypeFullName)).Raw(" Read").Identifier(helper.HelperName)
            .Line("(ref global::MessagePack.MessagePackReader reader)");
        using (w.Block())
        {
            if (helper.IsCSharpUnion)
            {
                w.Line("if (reader.TryReadNil())");
                using (w.Indented())
                    w.Line("return default;");
                w.BlankLine();
            }

            w.Line("var fieldCount = reader.ReadMapHeader();");
            w.Line("string? manifest = null;");
            w.Type(TypeName.Global(helper.FieldTypeFullName));
            if (!helper.IsValueType)
                w.Raw("?");
            w.Line(" result = default;");
            w.Line("var hasPayload = false;");
            w.Line("for (var entryIndex = 0; entryIndex < fieldCount; entryIndex++)");
            using (w.Block())
            {
                w.Line("var fieldId = reader.ReadInt32();");
                w.Line("switch (fieldId)");
                using (var sw = w.Switch())
                {
                    using (sw.CaseNumber(1))
                    {
                        w.Line("manifest = reader.ReadString();");
                        w.Line("break;");
                    }

                    using (sw.CaseNumber(2))
                    {
                        w.Line("switch (manifest)");
                        using (var manifestSwitch = w.Switch())
                        {
                            foreach (var member in helper.Members.Members)
                            {
                                using (manifestSwitch.CaseStringLiteral(member.Manifest))
                                {
                                    if (helper.IsCSharpUnion)
                                        w.Raw("result = new ").Type(TypeName.Global(helper.FieldTypeFullName)).Raw("(Read").Identifier(member.MethodName).Line("(ref reader));");
                                    else
                                        w.Raw("result = Read").Identifier(member.MethodName).Line("(ref reader);");
                                    w.Line("break;");
                                }
                            }

                            using (manifestSwitch.CaseNull())
                            {
                                w.Raw("throw new global::System.Runtime.Serialization.SerializationException(\"Union manifest must precede the payload for union [")
                                    .LiteralText(helper.FieldTypeFullName).Line("].\");");
                            }

                            using (manifestSwitch.Default())
                            {
                                w.Raw("throw new global::System.Runtime.Serialization.SerializationException($\"Unknown union manifest [{manifest}] for union [")
                                    .LiteralText(helper.FieldTypeFullName).Line("].\");");
                            }
                        }

                        w.BlankLine();
                        w.Line("hasPayload = true;");
                        w.Line("break;");
                    }

                    using (sw.Default())
                    {
                        w.Line("reader.Skip();");
                        w.Line("break;");
                    }
                }
            }

            w.BlankLine();
            w.Line(helper.IsValueType ? "if (!hasPayload)" : "if (!hasPayload || result is null)");
            using (w.Indented())
            {
                w.Raw("throw new global::System.Runtime.Serialization.SerializationException(\"Missing union payload for union [")
                    .LiteralText(helper.FieldTypeFullName).Line("].\");");
            }

            w.Line("return result;");
        }

        w.BlankLine();
    }

    private static void GenerateUnionSize(CodeWriter w, UnionHelperPlan helper)
    {
        w.Raw("private int SizeOf").Identifier(helper.HelperName)
            .Raw("(").Type(TypeName.Global(helper.FieldTypeFullName)).Line(" value)");
        using (w.Block())
        {
            var dispatchValue = "value";
            if (helper.IsCSharpUnion)
            {
                dispatchValue = "unionValue";
                w.Line("var unionValue = value.Value;");
                w.Line("if (unionValue is null)");
                using (w.Indented())
                    w.Line("return SizeOfNil();");
                w.BlankLine();
            }

            if (helper.UsesFSharpTags || helper.Members.Members.Any(member => !member.IsFSharpUnion))
                GenerateUnionDiscriminator(w, dispatchValue, helper.UsesFSharpTags);
            foreach (var member in helper.Members.Members)
            {
                GenerateUnionCaseTest(w, member, dispatchValue);
                using (w.Block())
                {
                    w.Raw("var payloadSize = SizeOf").Identifier(member.MethodName).Raw("((").Type(TypeName.Global(member.TypeFullName)).Raw(")").Raw(dispatchValue).Line(");");
                    w.Line("if (payloadSize < 0)");
                    using (w.Indented())
                        w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
                    w.Raw("return checked(SizeOfMapHeader(2) + SizeOfInt32(1) + SizeOfString(").StringLiteral(member.Manifest)
                        .Line(") + SizeOfInt32(2) + payloadSize);");
                }

                w.BlankLine();
            }

            w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
        }

        w.BlankLine();
    }

    /// <summary>
    /// A reference member declared non-nullable (nullable context enabled) must not hold null. The check
    /// is emitted only for those members, so nullable, oblivious and unknown-nullability members pay
    /// nothing. A member backed by a hand-written formatter owns its own representation.
    /// </summary>
    private static void EmitRejectNull(CodeWriter w, MessageInfo message, FieldInfo field, ValueExpr value)
    {
        if (!field.RejectsNull || field.Mapping.Kind is FieldKind.Formatted or FieldKind.FSharpOption or FieldKind.FSharpUnit
            || field.Formatter is not null)
            return;

        w.Raw("if (").Value(value).Line(" is null)");
        using (w.Indented())
        {
            var fullName = field.Mapping.NeedsNullabilityBridge ? field.Mapping.AnnotatedTypeName : field.TypeFullName;
            var memberType = fullName.StartsWith("global::", StringComparison.Ordinal) ? fullName.Substring(8) : fullName;
            w.Raw("throw new global::System.Runtime.Serialization.SerializationException(\"Field [")
                .LiteralText(field.Name).Raw("] on [").LiteralText(message.FullyQualifiedName)
                .Raw("] is null but is not declared nullable. Declare it ").LiteralText(memberType)
                .Line("? if null is a valid value (for example, if older data can contain null here).\");");
        }
    }

    private static void GenerateWriteField(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, MessageInfo message, FieldInfo field,
        NameAlloc alloc, bool ordinalStringCollections)
    {
        var value = ValueExpr.GeneratorOwned("message").Member(field.Name);
        EmitRejectNull(w, message, field, value);

        w.Raw("writer.Write(").Number(field.Index).Line(");");
        if (field.IsOption)
        {
            // None writes nil; Some(v) writes v exactly as a non-nullable field of the inner type.
            w.Raw("if (!").Value(value.Member("HasValue")).Line(")");
            using (w.Indented())
                w.Line("writer.WriteNil();");
            w.Line("else");
            using (w.Block())
                GenerateWriteFieldValue(w, unionHelpers, field.AsOptionInner(), value.Member("Value"), alloc, ordinalStringCollections);
            return;
        }

        if (IsNullableValueField(field) && !IsFixedShape(field.Mapping.Kind))
        {
            w.Raw("if (").Value(value).Line(" is null)");
            using (w.Indented())
                w.Line("writer.WriteNil();");
            w.Line("else");
            using (w.Indented())
                GenerateWriteFieldValue(w, unionHelpers, field, value.Member("Value"), alloc, ordinalStringCollections);
            return;
        }

        GenerateWriteFieldValue(w, unionHelpers, field, value, alloc, ordinalStringCollections);
    }

    private static void GenerateWriteFieldValue(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, FieldInfo field, ValueExpr value,
        NameAlloc alloc, bool ordinalStringCollections)
    {
        if (IsFixedShape(field.Mapping.Kind))
        {
            EmitWriteFixedShape(w, unionHelpers, field.Mapping.AsCollectionElement(field.TypeFullName, field.IsNullable), value, alloc);
            return;
        }

        if (IsCollectionKind(field.Mapping.Kind))
        {
            EmitWriteCollectionBody(w, unionHelpers, field.Mapping, value, alloc, ordinalStringCollections);
            return;
        }

        switch (field.Mapping.Kind)
        {
            case FieldKind.String:
            case FieldKind.ByteArray:
            case FieldKind.Int32:
            case FieldKind.Int64:
            case FieldKind.Boolean:
            case FieldKind.Double:
            case FieldKind.Single:
            case FieldKind.Int16:
            case FieldKind.SByte:
            case FieldKind.Byte:
            case FieldKind.UInt16:
            case FieldKind.UInt32:
            case FieldKind.UInt64:
                w.Raw("writer.Write(").Value(value).Line(");");
                break;
            case FieldKind.Char:
                w.Raw("writer.Write((ushort)").Value(value).Line(");");
                break;
            case FieldKind.TimeSpan:
                w.Raw("writer.Write(").Value(value).Line(".Ticks);");
                break;
            case FieldKind.Decimal:
                w.Raw("WriteDecimal(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.Guid:
                w.Raw("WriteGuid(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.DateTime:
                w.Raw("WriteDateTime(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.DateTimeOffset:
                w.Raw("WriteDateTimeOffset(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.ActorRef:
                w.Raw("WriteActorRef(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.EnvelopePayload:
                w.Raw("WriteEnvelopePayload(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.Enum:
                w.Raw("writer.Write((int)").Value(value).Line(");");
                break;
            case FieldKind.Object:
                // Mirrors FieldKind.Formatted below: when the nested type is a value type, a
                // nullable field was already unwrapped to its non-nullable .Value by the caller
                // (GenerateWriteField's IsNullableValueField branch), so no further null-check is
                // possible (or needed) here -- only a genuinely nullable REFERENCE nested type
                // needs the runtime "is null" guard.
                if ((field.IsNullable || !field.RejectsNull) && IsReferenceLike(field))
                {
                    w.Raw("if (").Value(value).Line(" is null)");
                    using (w.Indented())
                        w.Line("writer.WriteNil();");
                    w.Line("else");
                    using (w.Indented())
                        w.Raw("Write").Identifier(GetObjectMethodName(field.Mapping)).Raw("(ref writer, ").Value(Bridged(field.Mapping, value)).Line(");");
                }
                else
                {
                    w.Raw("Write").Identifier(GetObjectMethodName(field.Mapping)).Raw("(ref writer, ").Value(Bridged(field.Mapping, value)).Line(");");
                }
                break;
            case FieldKind.Formatted:
                if (field.IsNullable && IsReferenceLike(field))
                {
                    w.Raw("if (").Value(value).Line(" is null)");
                    using (w.Indented())
                        w.Line("writer.WriteNil();");
                    w.Line("else");
                    using (w.Indented())
                        w.Identifier(GetFormatterFieldName(field.Formatter!)).Raw(".Write(ref writer, ").Value(value).Line(");");
                }
                else
                {
                    w.Identifier(GetFormatterFieldName(field.Formatter!)).Raw(".Write(ref writer, ").Value(value).Line(");");
                }
                break;
            case FieldKind.Union:
                // A class-hierarchy union field is reference-like (its static type is an interface or abstract
                // base), so only the nullable-reference guard is needed here. A C# union is a struct:
                // its helper writes nil for default(TUnion) itself, and GenerateWriteField already
                // unwrapped a Nullable<TUnion>.
                if ((field.IsNullable || !field.RejectsNull) && !field.IsCSharpUnion)
                {
                    w.Raw("if (").Value(value).Line(" is null)");
                    using (w.Indented())
                        w.Line("writer.WriteNil();");
                    w.Line("else");
                    using (w.Indented())
                        w.Raw("Write").Identifier(unionHelpers[BuildUnionSignature(field)]).Raw("(ref writer, ").Value(Bridged(field.Mapping, value)).Line(");");
                }
                else
                {
                    w.Raw("Write").Identifier(unionHelpers[BuildUnionSignature(field)]).Raw("(ref writer, ").Value(Bridged(field.Mapping, value)).Line(");");
                }
                break;
        }
    }

    private static void GenerateReadField(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, FieldInfo field, NameAlloc alloc)
    {
        var target = Local.ForField(field.Name);

        if (field.IsOption)
        {
            // nil is None; otherwise read the inner value exactly as a non-nullable field of the
            // inner type is read, then wrap it.
            var inner = field.AsOptionInner();
            var innerLocal = alloc.Next("option");
            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(target).Line(" = default;");
            w.Line("else");
            using (w.Block())
            {
                // Reference-like inner values are read into a nullable local (the read helpers
                // return nullable references) and handed to Create with the null-forgiving
                // operator: the wire carried a value. A null from a hand-written formatter would
                // make Option<T>.Create return None.
                var innerIsReference = IsReferenceLike(inner);
                w.Type(TypeName.Global(inner.TypeFullName)).Raw(innerIsReference ? "? " : " ").Local(innerLocal).Line(" = default!;");
                GenerateReadFieldValue(w, unionHelpers, inner, innerLocal, alloc);
                w.Local(target).Raw(" = ").Type(TypeName.Global(field.OptionTypeFullName)).Raw(".Create(").Local(innerLocal).Raw(innerIsReference || inner.Mapping.NeedsNullabilityBridge ? "!" : "").Line(");");
            }

            return;
        }

        // Collection fields own their MessagePack nil handling end-to-end (EmitReadCollectionBody
        // does its own TryReadNil), so they are read directly regardless of the field's nullability:
        // a nil-on-the-wire assigns null, and a required collection accepts that null like any other
        // required reference-like field; only a missing key fails the post-loop guard.
        if (IsCollectionKind(field.Mapping.Kind))
        {
            GenerateReadFieldValue(w, unionHelpers, field, target, alloc);
            return;
        }

        if (IsNullableValueField(field) && !IsFixedShape(field.Mapping.Kind))
        {
            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(target).Line(" = null;");
            w.Line("else");
            using (w.Indented())
                GenerateReadFieldValue(w, unionHelpers, field, target, alloc);
            return;
        }

        var isNullableReferenceLikeSlot = field.Mapping.Kind == FieldKind.EnvelopePayload
            || (field.Mapping.Kind == FieldKind.Union && IsReferenceLike(field))
            || (field.Mapping.Kind == FieldKind.Object && IsReferenceLike(field))
            || (field.Mapping.Kind == FieldKind.Formatted && IsReferenceLike(field));

        // A required slot accepts nil too, because stored bytes cannot be repaired. Strings, byte arrays,
        // collections and object payloads write nil for a null, and a null IActorRef is stored as "" and
        // reads back as null. A null nested message or union throws on the sender, so a nil there comes from
        // another writer or from a field that used to be nullable.
        // A required FORMATTED slot is the exception: the generator owns nil only for nullable fields, so
        // there the nil may be the formatter's own encoding of a real value.
        if (isNullableReferenceLikeSlot && (field.IsNullable || field.Mapping.Kind != FieldKind.Formatted))
        {
            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(target).Line(" = null;");
            w.Line("else");
            using (w.Indented())
                GenerateReadFieldValue(w, unionHelpers, field, target, alloc);
            return;
        }

        GenerateReadFieldValue(w, unionHelpers, field, target, alloc);
    }

    private static void GenerateReadFieldValue(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, FieldInfo field, Local target, NameAlloc alloc)
    {
        if (IsFixedShape(field.Mapping.Kind))
        {
            EmitReadFixedShape(w, unionHelpers, field.Mapping.AsCollectionElement(field.TypeFullName, field.IsNullable), target, alloc);
            return;
        }

        if (IsCollectionKind(field.Mapping.Kind))
        {
            EmitReadCollectionBody(w, unionHelpers, field.Mapping, target, alloc);
            return;
        }

        switch (field.Mapping.Kind)
        {
            case FieldKind.String:
                w.Local(target).Line(" = reader.ReadString();");
                break;
            case FieldKind.ByteArray:
                w.Raw("var ").Local(target.WithSuffix("Bytes")).Line(" = reader.ReadBytes();");
                w.Local(target).Raw(" = ").Local(target.WithSuffix("Bytes")).Line("?.ToArray();");
                break;
            case FieldKind.Int32:
                w.Local(target).Line(" = reader.ReadInt32();");
                break;
            case FieldKind.Int64:
                w.Local(target).Line(" = reader.ReadInt64();");
                break;
            case FieldKind.Boolean:
                w.Local(target).Line(" = reader.ReadBoolean();");
                break;
            case FieldKind.Double:
                w.Local(target).Line(" = reader.ReadDouble();");
                break;
            case FieldKind.Single:
                w.Local(target).Line(" = ReadSingle(ref reader);");
                break;
            case FieldKind.Int16:
                w.Local(target).Line(" = ReadInt16(ref reader);");
                break;
            case FieldKind.SByte:
                w.Local(target).Line(" = ReadSByte(ref reader);");
                break;
            case FieldKind.Byte:
                w.Local(target).Line(" = ReadByte(ref reader);");
                break;
            case FieldKind.UInt16:
                w.Local(target).Line(" = ReadUInt16(ref reader);");
                break;
            case FieldKind.UInt32:
                w.Local(target).Line(" = ReadUInt32(ref reader);");
                break;
            case FieldKind.UInt64:
                w.Local(target).Line(" = ReadUInt64(ref reader);");
                break;
            case FieldKind.Char:
                w.Local(target).Line(" = ReadChar(ref reader);");
                break;
            case FieldKind.TimeSpan:
                w.Local(target).Line(" = ReadTimeSpan(ref reader);");
                break;
            case FieldKind.Decimal:
                w.Local(target).Line(" = ReadDecimal(ref reader);");
                break;
            case FieldKind.Guid:
                w.Local(target).Line(" = ReadGuid(ref reader);");
                break;
            case FieldKind.DateTime:
                w.Local(target).Line(" = ReadDateTime(ref reader);");
                break;
            case FieldKind.DateTimeOffset:
                w.Local(target).Line(" = ReadDateTimeOffset(ref reader);");
                break;
            case FieldKind.ActorRef:
                w.Local(target).Line(" = ReadActorRef(ref reader);");
                break;
            case FieldKind.EnvelopePayload:
                w.Local(target).Raw(" = ReadEnvelopePayload<").Type(TypeName.Global(field.TypeFullName)).Line(">(ref reader);");
                break;
            case FieldKind.Enum:
                w.Local(target).Raw(" = (").Type(TypeName.Global(field.Mapping.TypeFullName)).Line(")reader.ReadInt32();");
                break;
            case FieldKind.Object:
                w.Local(target).Raw(" = Read").Identifier(GetObjectMethodName(field.Mapping)).Raw("(ref reader)").Raw(field.Mapping.NeedsNullabilityBridge ? "!" : "").Line(";");
                break;
            case FieldKind.Formatted:
                w.Local(target).Raw(" = ").Identifier(GetFormatterFieldName(field.Formatter!)).Line(".Read(ref reader);");
                break;
            case FieldKind.Union:
                w.Local(target).Raw(" = Read").Identifier(unionHelpers[BuildUnionSignature(field)]).Raw("(ref reader)").Raw(field.Mapping.NeedsNullabilityBridge ? "!" : "").Line(";");
                break;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Native collection emission: T[], List<T>, IReadOnlyList<T>, IReadOnlyCollection<T>,
    // Dictionary<TKey,TValue>, IReadOnlyDictionary<TKey,TValue>, ImmutableArray<T>, ImmutableList<T>,
    // ImmutableHashSet<T>, ImmutableDictionary<TKey,TValue>.
    //
    // Collections encode as MessagePack array/map framing wrapped around per-element encodings that
    // reuse the same scalar/object primitives as ordinary fields, and compose recursively so nested
    // collections (List<List<int>>, Dictionary<string, List<Reading>>, ImmutableDictionary<string,
    // List<int>>) work with no special cases. Every collection kind shares this SAME wire framing --
    // an ImmutableList<int> field is byte-identical on the wire to the same data in a List<int> field
    // (see CollectionFieldSpec.cs); only the in-memory construction on read differs per kind:
    //   - T[]                                -> T[] (indexer-set, pre-sized)
    //   - List<T>, IReadOnlyList<T>,
    //     IReadOnlyCollection<T>             -> List<T> (Add, pre-sized capacity)
    //   - Dictionary<K,V>,
    //     IReadOnlyDictionary<K,V>           -> Dictionary<K,V> (indexer-set, pre-sized capacity)
    //   - ImmutableArray<T>                  -> ImmutableArray.CreateBuilder<T>(capacity), then
    //                                            Builder.MoveToImmutable() (zero-copy handoff; the
    //                                            builder is pre-sized to the wire's element count, so
    //                                            Count always equals Capacity when the loop finishes)
    //   - ImmutableList<T>, ImmutableHashSet<T>,
    //     ImmutableDictionary<K,V>           -> the type's own Builder (no capacity parameter -- these
    //                                            are tree/trie-backed, not array-backed), then
    //                                            Builder.ToImmutable()
    // A duplicate key written into a Dictionary/IReadOnlyDictionary/ImmutableDictionary on read is
    // last-write-wins (indexer-set), matching Dictionary<K,V>'s own semantics. A duplicate element
    // written into an ImmutableHashSet on read is silently deduplicated (Builder.Add returns false
    // for an already-present value; the return is ignored), matching a normal set's Add semantics.
    // Set/map ITERATION ORDER on write is whatever GetEnumerator() yields for that runtime type --
    // NOT guaranteed stable for ImmutableHashSet<T>/ImmutableDictionary<K,V> across instances built
    // from the same logical content in a different order, so tests must not byte-compare a written
    // multi-element set/dictionary; only its round-tripped VALUES are guaranteed (see
    // CollectionFieldSpec.cs's ImmutableHashSet/ImmutableDictionary tests, which sort before
    // comparing).
    //
    // ImmutableArray<T> is the one VALUE-typed (struct) collection kind (IsStructCollectionKind), so
    // it cannot use "value is null" (CS0037: not convertible from a non-nullable value type) -- its
    // null-ish state is default(ImmutableArray<T>).IsDefault, which is DISTINCT from
    // ImmutableArray<T>.Empty (Length 0, IsDefault false). This generator maps that distinction onto
    // the SAME nil-vs-empty wire framing every other collection kind already uses:
    //   - write: value.IsDefault  -> MessagePack nil   (mirrors "value is null" for every other kind)
    //   - write: value.Empty (or any non-default, zero-length array) -> array header 0
    //   - read:  nil  -> default(ImmutableArray<T>)    (mirrors "target = null" for every other kind)
    //   - read:  array header 0 (non-nil) -> a Builder(0).MoveToImmutable(), which is
    //            ImmutableArray<T>.Empty (Length 0, IsDefault FALSE) -- distinct from the nil case
    // This makes default(ImmutableArray<T>) round-trip losslessly as itself, exactly as null already
    // round-trips for every reference collection kind, while a genuinely empty array stays
    // distinguishable from both on the wire and after deserialization. Accessing .Length or
    // enumerating a default ImmutableArray<T> throws NullReferenceException at runtime (verified
    // against the in-box System.Collections.Immutable on net10.0), so EVERY code path touching an
    // ImmutableArray<T> value (write, size) MUST check .IsDefault first -- never assume "not null"
    // is enough, the way it is for a reference collection.
    // null encodes as MessagePack nil; empty encodes as a zero-length array/map header. The two are
    // distinct on the wire and round-trip as distinct values. This framing is permanent wire format --
    // see the encoding matrix in the PR body for the full table.
    // ---------------------------------------------------------------------------------------------

    // ImmutableArray<T> has no public Count (it is an explicit ICollection<T>/IReadOnlyCollection<T>
    // implementation, inaccessible on the struct type directly) -- only Length, exactly like T[].
    private static string CollectionCountMember(FieldKind kind) => kind is FieldKind.Array or FieldKind.ImmutableArray or FieldKind.FSharpList ? "Length" : "Count";

    /// <summary>
    /// The element's type as a type ARGUMENT or array element: <see cref="TypeMapping.DeclaredTypeName"/>
    /// carries no top-level <c>?</c>, so a nullable-annotated reference element (<c>string?</c>) gets
    /// it back here, keeping <c>new List&lt;string?&gt;</c> assignable to a <c>List&lt;string?&gt;</c>
    /// local without a nullability mismatch (CS8619/CS8620). A dictionary KEY never gets it (CS8714).
    /// </summary>
    private static string ElementTypeText(TypeMapping mapping, bool isKey = false)
    {
        var name = mapping.NeedsNullabilityBridge ? mapping.AnnotatedTypeName : mapping.DeclaredTypeName;
        return !isKey && mapping.IsNullable && ElementIsReference(mapping) ? name + "?" : name;
    }

    /// <summary>
    /// Whether a value of this element mapping is stored as a reference in its strongly-typed collection
    /// slot. Reference elements are declared as nullable read temporaries and stored with the
    /// null-forgiving operator (a runtime no-op) so the generated code stays warning-clean under
    /// <c>#nullable enable</c> while still round-tripping a genuine null element.
    /// <see cref="FieldKind.ImmutableArray"/> is deliberately excluded even though it is a collection
    /// kind: it is a VALUE type element (see <see cref="IsStructCollectionKind"/>), so wrapping its read
    /// temporary in <c>Nullable&lt;ImmutableArray&lt;T&gt;&gt;</c> and null-forgiving it back would not
    /// even compile against a <c>List&lt;ImmutableArray&lt;T&gt;&gt;.Add(ImmutableArray&lt;T&gt;)</c> slot.
    /// </summary>
    private static bool ElementIsReference(TypeMapping mapping)
    {
        if (IsStructCollectionKind(mapping.Kind))
            return false;

        if (IsCollectionKind(mapping.Kind))
            return true;

        if (IsFixedShape(mapping.Kind))
            return !mapping.IsValueType;

        return mapping.Kind switch
        {
            FieldKind.String or FieldKind.ByteArray or FieldKind.ActorRef or FieldKind.EnvelopePayload => true,
            FieldKind.Object => !mapping.IsValueType,
            FieldKind.Formatted => !mapping.IsValueType,
            FieldKind.Union => !mapping.IsValueType,
            _ => false
        };
    }

    /// <summary>
    /// A union or included generic whose type arguments carry nullable annotations shares its helper under the
    /// unannotated name, so a value of the annotated type is bridged to the helper's parameter with a
    /// null-forgiving <c>!</c> (a runtime no-op), which also silences the CS8620 an annotated argument raises.
    /// </summary>
    private static ValueExpr Bridged(TypeMapping mapping, ValueExpr value)
        => mapping.NeedsNullabilityBridge ? value.NullForgiven() : value;

    private static ValueExpr ElementStore(TypeMapping mapping, ValueExpr valueExpr)
        => ElementIsReference(mapping) || mapping.NeedsNullabilityBridge ? valueExpr.NullForgiven() : valueExpr;

    private static bool IsScalarValueKind(FieldKind kind)
        => kind is FieldKind.Int32 or FieldKind.Int64 or FieldKind.Boolean or FieldKind.Double
            or FieldKind.Decimal or FieldKind.Guid or FieldKind.DateTime or FieldKind.DateTimeOffset or FieldKind.Enum
            or FieldKind.Int16 or FieldKind.SByte or FieldKind.Byte or FieldKind.UInt16 or FieldKind.UInt32 or FieldKind.UInt64
            or FieldKind.Single or FieldKind.Char or FieldKind.TimeSpan;

    // ----- WRITE -----

    private static void EmitWriteCollectionBody(CodeWriter w, ImmutableDictionary<string, string> unionHelpers,
        TypeMapping mapping, ValueExpr value, NameAlloc alloc, bool ordinalStringCollections = false)
    {
        w.Raw("if (").Value(value).Line(IsStructCollectionKind(mapping.Kind) ? ".IsDefault)" : " is null)");
        using (w.Block())
            w.Line("writer.WriteNil();");
        w.Line("else");
        using (w.Block())
        {
            var isMap = IsMapLikeKind(mapping.Kind);
            if (ordinalStringCollections && (isMap || mapping.Kind is FieldKind.ImmutableHashSet or FieldKind.IImmutableSet)
                && mapping.TypeArguments[0].Kind == FieldKind.String)
            {
                EmitWriteOrdinalStringCollection(w, unionHelpers, mapping, value, alloc, isMap);
            }
            else if (isMap)
            {
                w.Raw("writer.WriteMapHeader(").Value(value).Line(".Count);");
                EmitMapEntries(w, mapping, value, alloc, kvp =>
                {
                    EmitWriteElement(w, unionHelpers, mapping.TypeArguments[0], ((ValueExpr)kvp).Member("Key"), alloc);
                    EmitWriteElement(w, unionHelpers, mapping.TypeArguments[1], ((ValueExpr)kvp).Member("Value"), alloc);
                });
            }
            else
            {
                w.Raw("writer.WriteArrayHeader(").Value(value.Member(CollectionCountMember(mapping.Kind))).Line(");");
                EmitCollectionElements(w, mapping, value, alloc,
                    item => EmitWriteElement(w, unionHelpers, mapping.TypeArguments[0], item, alloc));
            }
        }
    }

    private static void EmitWriteOrdinalStringCollection(CodeWriter w, ImmutableDictionary<string, string> unionHelpers,
        TypeMapping mapping, ValueExpr value, NameAlloc alloc, bool isMap)
    {
        w.Raw(isMap ? "writer.WriteMapHeader(" : "writer.WriteArrayHeader(").Value(value.Member("Count")).Line(");");
        var item = alloc.Next("item");
        w.Raw("foreach (var ").Local(item).Raw(" in global::System.Linq.Enumerable.OrderBy(").Value(value)
            .Raw(isMap ? ", static entry => entry.Key" : ", static entry => entry").Line(", global::System.StringComparer.Ordinal))");
        using (w.Block())
        {
            if (isMap)
            {
                EmitWriteElement(w, unionHelpers, mapping.TypeArguments[0], ((ValueExpr)item).Member("Key"), alloc);
                EmitWriteElement(w, unionHelpers, mapping.TypeArguments[1], ((ValueExpr)item).Member("Value"), alloc);
            }
            else
            {
                EmitWriteElement(w, unionHelpers, mapping.TypeArguments[0], item, alloc);
            }
        }
    }

    /// <summary>
    /// The concrete default type an <c>IImmutable*</c> interface kind materializes on read, used as the
    /// write-side type-test fast path (interface enumeration boxes the struct enumerator; the concrete
    /// type's own struct enumerator does not). Null for every other kind.
    /// </summary>
    private static string? ImmutableInterfaceConcreteType(FieldKind kind) => kind switch
    {
        FieldKind.IImmutableSet => "global::System.Collections.Immutable.ImmutableHashSet<",
        FieldKind.IImmutableList => "global::System.Collections.Immutable.ImmutableList<",
        FieldKind.IImmutableDictionary => "global::System.Collections.Immutable.ImmutableDictionary<",
        _ => null
    };

    /// <summary>
    /// Emits the traversal of a map-like collection's entries. For <see cref="FieldKind.IImmutableDictionary"/>
    /// whose values are not themselves collections, the runtime ImmutableDictionary default is tested for
    /// first so the common case enumerates without boxing; otherwise a single interface foreach is emitted.
    /// </summary>
    private static void EmitMapEntries(CodeWriter w, TypeMapping mapping, ValueExpr value, NameAlloc alloc, Action<Local> emitEntry)
    {
        var concrete = ImmutableInterfaceConcreteType(mapping.Kind);
        if (concrete == null || IsCollectionKind(mapping.TypeArguments[0].Kind) || IsCollectionKind(mapping.TypeArguments[1].Kind))
        {
            EmitCollectionForeach(w, value, alloc, emitEntry, "kvp");
            return;
        }

        var typed = alloc.Next("concrete");
        w.Raw("if (").Value(value).Raw(" is ").Raw(concrete)
            .Type(TypeName.Global(ElementTypeText(mapping.TypeArguments[0], isKey: true))).Raw(", ")
            .Type(TypeName.Global(ElementTypeText(mapping.TypeArguments[1]))).Raw("> ").Local(typed).Line(")");
        using (w.Block())
            EmitCollectionForeach(w, typed, alloc, emitEntry, "kvp");
        w.Line("else");
        using (w.Block())
            EmitCollectionForeach(w, value, alloc, emitEntry, "kvp");
    }

    /// <summary>
    /// Emits a list-like traversal, specializing IReadOnlyList's common runtime representations
    /// without boxing their enumerators. Other implementations retain interface enumeration.
    /// </summary>
    private static void EmitCollectionElements(CodeWriter w, TypeMapping mapping, ValueExpr value,
        NameAlloc alloc, Action<Local> emitElement)
    {
        // IImmutableSet/IImmutableList: type-test the concrete default (what the reader materializes and
        // what virtually every writer assigns) so its struct enumerator is used; any other implementation
        // keeps interface enumeration. Elements that are themselves collections skip the split, for the
        // same duplication reason as below.
        var immutableConcrete = ImmutableInterfaceConcreteType(mapping.Kind);
        if (immutableConcrete != null && !IsCollectionKind(mapping.TypeArguments[0].Kind))
        {
            var typed = alloc.Next("concrete");
            w.Raw("if (").Value(value).Raw(" is ").Raw(immutableConcrete)
                .Type(TypeName.Global(ElementTypeText(mapping.TypeArguments[0]))).Raw("> ").Local(typed).Line(")");
            using (w.Block())
                EmitCollectionForeach(w, typed, alloc, emitElement);
            w.Line("else");
            using (w.Block())
                EmitCollectionForeach(w, value, alloc, emitElement);
            return;
        }

        // Native collection element bodies are emitted inline. Specializing their outer traversal
        // would multiply nested branches by three at every level; specialize only leaf traversals.
        if (mapping.Kind != FieldKind.ReadOnlyList || IsCollectionKind(mapping.TypeArguments[0].Kind))
        {
            EmitCollectionForeach(w, value, alloc, emitElement);
            return;
        }

        var collection = alloc.Next("collection");
        var list = alloc.Next("list");
        var array = alloc.Next("array");
        var elementType = TypeName.Global(ElementTypeText(mapping.TypeArguments[0]));

        // Evaluate the traversal source once, where the original foreach evaluated it. The header's
        // Count read stays before this capture, including for properties with observable getters.
        w.Raw("var ").Local(collection).Raw(" = ").Value(value).Line(";");
        w.Raw("if (").Local(collection).Raw(" is global::System.Collections.Generic.List<").Type(elementType)
            .Raw("> ").Local(list).Raw(" && ").Local(list)
            .Raw(".GetType() == typeof(global::System.Collections.Generic.List<").Type(elementType).Line(">))");
        using (w.Block())
            EmitCollectionForeach(w, list, alloc, emitElement);
        w.Raw("else if (").Local(collection).Raw(" is ").Type(elementType).Raw("[] ").Local(array).Line(")");
        using (w.Block())
            EmitCollectionForeach(w, array, alloc, emitElement);
        w.Line("else");
        using (w.Block())
            EmitCollectionForeach(w, collection, alloc, emitElement);
    }

    private static void EmitCollectionForeach(CodeWriter w, ValueExpr collection, NameAlloc alloc,
        Action<Local> emitElement, string loopVariablePrefix = "item")
    {
        var item = alloc.Next(loopVariablePrefix);
        w.Raw("foreach (var ").Local(item).Raw(" in ").Value(collection).Line(")");
        using (w.Block())
            emitElement(item);
    }

    private static void EmitWriteElement(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, TypeMapping mapping, ValueExpr value, NameAlloc alloc)
    {
        if (IsFixedShape(mapping.Kind))
        {
            EmitWriteFixedShape(w, unionHelpers, mapping, value, alloc);
            return;
        }

        if (IsCollectionKind(mapping.Kind))
        {
            // A nullable ImmutableArray<T>? element is a Nullable<ImmutableArray<T>>: peel the wrapper
            // off before the body touches .IsDefault/.Length (null and default both write nil).
            if (IsStructCollectionKind(mapping.Kind) && mapping.IsNullable)
            {
                w.Raw("if (").Value(value).Line(" is null)");
                using (w.Block())
                    w.Line("writer.WriteNil();");
                w.Line("else");
                using (w.Block())
                    EmitWriteCollectionBody(w, unionHelpers, mapping, value.Member("Value"), alloc);
                return;
            }

            EmitWriteCollectionBody(w, unionHelpers, mapping, value, alloc);
            return;
        }

        if (mapping.Kind == FieldKind.Object)
        {
            if (mapping.IsValueType && !mapping.IsNullable)
            {
                w.Raw("Write").Identifier(GetObjectMethodName(mapping)).Raw("(ref writer, ").Value(Bridged(mapping, value)).Line(");");
                return;
            }

            var writeValue = mapping.IsValueType ? value.Member("Value") : value;
            w.Raw("if (").Value(value).Line(" is null)");
            using (w.Indented())
                w.Line("writer.WriteNil();");
            w.Line("else");
            using (w.Indented())
                w.Raw("Write").Identifier(GetObjectMethodName(mapping)).Raw("(ref writer, ").Value(Bridged(mapping, writeValue)).Line(");");
            return;
        }

        // A union element or dictionary value: exactly what a union-typed property writes, through
        // the same per-union helper. A hierarchy union is a reference, so a null element writes nil
        // (as a null Object element does); a C# union struct's helper writes nil for default(TUnion)
        // itself, and only a Nullable<TUnion> element needs its own guard and unwrap.
        if (mapping.Kind == FieldKind.Union)
        {
            var helperName = unionHelpers[BuildUnionSignature(mapping)];
            if (mapping.IsCSharpUnion && !mapping.IsNullable)
            {
                w.Raw("Write").Identifier(helperName).Raw("(ref writer, ").Value(Bridged(mapping, value)).Line(");");
                return;
            }

            var unionValue = mapping.IsCSharpUnion ? value.Member("Value") : value;
            w.Raw("if (").Value(value).Line(" is null)");
            using (w.Indented())
                w.Line("writer.WriteNil();");
            w.Line("else");
            using (w.Indented())
                w.Raw("Write").Identifier(helperName).Raw("(ref writer, ").Value(Bridged(mapping, unionValue)).Line(");");
            return;
        }

        // Mirrors the field-level FieldKind.EnvelopePayload case in GenerateWriteFieldValue: no
        // explicit null check is needed here (unlike FieldKind.Object above) because
        // WriteEnvelopePayload(ref MessagePackWriter, object?) already writes nil for a null payload
        // itself -- true regardless of whether this element's declared type is nullable.
        if (mapping.Kind == FieldKind.EnvelopePayload)
        {
            w.Raw("WriteEnvelopePayload(ref writer, ").Value(value).Line(");");
            return;
        }

        // A formatter-handled element, dictionary key, or dictionary value: exactly what the formatter
        // writes at field position, with no wrapper. Nil handling mirrors FieldKind.Object above: a
        // non-nullable value-type target goes straight to the formatter; anything that can be null (a
        // reference target, which a collection may hold a null of whatever its annotation says, or a
        // Nullable<T> value target) writes nil for null, which the formatter itself is never asked to
        // represent (see the IAkkaMessagePackFormatter Write remarks).
        if (mapping.Kind == FieldKind.Formatted)
        {
            if (mapping.IsValueType && !mapping.IsNullable)
            {
                w.Identifier(GetFormatterFieldName(mapping.Formatter!)).Raw(".Write(ref writer, ").Value(value).Line(");");
                return;
            }

            var formatted = mapping.IsValueType ? value.Member("Value") : value;
            w.Raw("if (").Value(value).Line(" is null)");
            using (w.Indented())
                w.Line("writer.WriteNil();");
            w.Line("else");
            using (w.Indented())
                w.Identifier(GetFormatterFieldName(mapping.Formatter!)).Raw(".Write(ref writer, ").Value(formatted).Line(");");
            return;
        }

        if (mapping.IsNullable && IsScalarValueKind(mapping.Kind))
        {
            w.Raw("if (").Value(value).Line(" is null)");
            using (w.Indented())
                w.Line("writer.WriteNil();");
            w.Line("else");
            using (w.Indented())
                EmitScalarWrite(w, mapping, value.Member("Value"));
            return;
        }

        EmitScalarWrite(w, mapping, value);
    }

    private static void EmitScalarWrite(CodeWriter w, TypeMapping mapping, ValueExpr value)
    {
        switch (mapping.Kind)
        {
            case FieldKind.String:
            case FieldKind.ByteArray:
            case FieldKind.Int32:
            case FieldKind.Int64:
            case FieldKind.Boolean:
            case FieldKind.Double:
            case FieldKind.Single:
            case FieldKind.Int16:
            case FieldKind.SByte:
            case FieldKind.Byte:
            case FieldKind.UInt16:
            case FieldKind.UInt32:
            case FieldKind.UInt64:
                w.Raw("writer.Write(").Value(value).Line(");");
                break;
            case FieldKind.Char:
                w.Raw("writer.Write((ushort)").Value(value).Line(");");
                break;
            case FieldKind.TimeSpan:
                w.Raw("writer.Write(").Value(value).Line(".Ticks);");
                break;
            case FieldKind.Decimal:
                w.Raw("WriteDecimal(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.Guid:
                w.Raw("WriteGuid(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.DateTime:
                w.Raw("WriteDateTime(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.DateTimeOffset:
                w.Raw("WriteDateTimeOffset(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.ActorRef:
                w.Raw("WriteActorRef(ref writer, ").Value(value).Line(");");
                break;
            case FieldKind.Enum:
                w.Raw("writer.Write((int)").Value(value).Line(");");
                break;
        }
    }

    // ----- READ -----

    private static void EmitReadCollectionBody(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, TypeMapping mapping, Local target, NameAlloc alloc)
    {
        w.Line("if (reader.TryReadNil())");
        using (w.Block())
            w.Local(target).Raw(" = ").Raw(NilCollectionValue(mapping.Kind)).Line(";");
        w.Line("else");
        using (w.Block())
        {
            var length = alloc.Next("len");
            var collection = alloc.Next("col");
            var index = alloc.Next("i");

            if (IsMapLikeKind(mapping.Kind))
            {
                var key = mapping.TypeArguments[0];
                var val = mapping.TypeArguments[1];
                var keyVar = alloc.Next("key");
                var valVar = alloc.Next("val");
                w.Raw("var ").Local(length).Line(" = reader.ReadMapHeader();");
                EmitMapLikeAllocation(w, mapping.Kind, ElementTypeText(key, isKey: true), ElementTypeText(val), collection, length);
                w.Raw("for (var ").Local(index).Raw(" = 0; ").Local(index).Raw(" < ").Local(length).Raw("; ").Local(index).Line("++)");
                using (w.Block())
                {
                    EmitReadElement(w, unionHelpers, key, keyVar, alloc);
                    EmitReadElement(w, unionHelpers, val, valVar, alloc);
                    // F# MapModule.OfSeq applies F# comparison and resolves duplicate keys in order.
                    // Both dictionary builders use last-write-wins indexer assignment.
                    if (mapping.Kind == FieldKind.FSharpMap)
                        w.Local(collection).Raw("[").Local(index).Raw("] = global::System.Tuple.Create(")
                            .Value(ElementStore(key, keyVar)).Raw(", ").Value(ElementStore(val, valVar)).Line(");");
                    else
                        w.Local(collection).Raw("[").Value(ElementStore(key, keyVar)).Raw("] = ").Value(ElementStore(val, valVar)).Line(";");
                }
            }
            else
            {
                var element = mapping.TypeArguments[0];
                var itemVar = alloc.Next("item");
                w.Raw("var ").Local(length).Line(" = reader.ReadArrayHeader();");
                EmitListLikeAllocation(w, mapping.Kind, ElementTypeText(element), collection, length);
                w.Raw("for (var ").Local(index).Raw(" = 0; ").Local(index).Raw(" < ").Local(length).Raw("; ").Local(index).Line("++)");
                using (w.Block())
                {
                    EmitReadElement(w, unionHelpers, element, itemVar, alloc);
                    if (mapping.Kind == FieldKind.Array)
                        w.Local(collection).Raw("[").Local(index).Raw("] = ").Value(ElementStore(element, itemVar)).Line(";");
                    else
                        // Add() on every non-array kind: List<T>'s own Add, ImmutableArray<T>.Builder.Add
                        // (array-backed, pre-sized -- see EmitListLikeAllocation), ImmutableList<T>.Builder.Add,
                        // or ImmutableHashSet<T>.Builder.Add (silently ignores an already-present duplicate,
                        // matching a normal set's Add semantics -- its bool return is intentionally discarded).
                        w.Local(collection).Raw(".Add(").Value(ElementStore(element, itemVar)).Line(");");
                }
            }

            w.Local(target).Raw(" = ");
            EmitFinalizeCollectionExpression(w, mapping.Kind, collection);
            w.Line(";");
        }
    }

    /// <summary>
    /// The value assigned to the read target when the wire holds MessagePack nil. Every reference
    /// collection kind mirrors ordinary reference-field nil handling ("target = null"). The one
    /// VALUE-typed kind, <see cref="FieldKind.ImmutableArray"/>, cannot be assigned "null" (its local
    /// is declared as the plain non-nullable struct type -- see <see cref="IsReferenceLike"/> /
    /// <see cref="ElementIsReference"/>), so nil instead decodes to "default", i.e.
    /// <c>default(ImmutableArray&lt;T&gt;)</c>, whose <c>IsDefault</c> is true -- the read-side mirror
    /// of the write-side <c>value.IsDefault</c> check in <see cref="EmitWriteCollectionBody"/>.
    /// </summary>
    private static string NilCollectionValue(FieldKind kind) => IsStructCollectionKind(kind) ? "default" : "null";

    /// <summary>
    /// Emits the "var col = ...;" allocation that a list-like collection read builds into before the
    /// element loop. <see cref="FieldKind.Array"/> allocates the exact target array (jagged-aware, via
    /// <see cref="EmitArrayAllocationExpression"/>); <see cref="FieldKind.ImmutableArray"/> allocates its
    /// array-backed <c>Builder</c> pre-sized to <paramref name="lengthVar"/> so the loop's <c>Add</c>
    /// calls never resize and the final <c>MoveToImmutable()</c> (see
    /// <see cref="EmitFinalizeCollectionExpression"/>) is a zero-copy handoff instead of a defensive copy;
    /// every other list-like kind (<see cref="FieldKind.List"/>, <see cref="FieldKind.ReadOnlyList"/>,
    /// <see cref="FieldKind.ReadOnlyCollection"/>) materializes a pre-sized <c>List&lt;T&gt;</c>, and
    /// <see cref="FieldKind.ImmutableList"/>/<see cref="FieldKind.ImmutableHashSet"/> allocate their own
    /// tree/trie-backed <c>Builder</c> (no capacity parameter exists for either -- there is nothing
    /// array-like to pre-size).
    /// </summary>
    private static void EmitListLikeAllocation(CodeWriter w, FieldKind kind, string elementTypeName, Local collectionVar, Local lengthVar)
    {
        switch (kind)
        {
            case FieldKind.Array:
                w.Raw("var ").Local(collectionVar).Raw(" = ");
                EmitArrayAllocationExpression(w, elementTypeName, lengthVar);
                w.Line(";");
                break;
            case FieldKind.ImmutableArray:
                w.Raw("var ").Local(collectionVar).Raw(" = global::System.Collections.Immutable.ImmutableArray.CreateBuilder<").Type(TypeName.Global(elementTypeName)).Raw(">(").Local(lengthVar).Line(");");
                break;
            case FieldKind.ImmutableList:
            case FieldKind.IImmutableList:
                w.Raw("var ").Local(collectionVar).Raw(" = global::System.Collections.Immutable.ImmutableList.CreateBuilder<").Type(TypeName.Global(elementTypeName)).Line(">();");
                break;
            case FieldKind.ImmutableHashSet:
            case FieldKind.IImmutableSet:
                w.Raw("var ").Local(collectionVar).Raw(" = global::System.Collections.Immutable.ImmutableHashSet.CreateBuilder<").Type(TypeName.Global(elementTypeName)).Line(">();");
                break;
            default:
                w.Raw("var ").Local(collectionVar).Raw(" = new global::System.Collections.Generic.List<").Type(TypeName.Global(elementTypeName)).Raw(">(").Local(lengthVar).Line(");");
                break;
        }
    }

    /// <summary>
    /// Emits the "var col = ...;" allocation that a map-like collection read builds into before the
    /// entry loop. <see cref="FieldKind.ImmutableDictionary"/> allocates its own trie-backed
    /// <c>Builder</c> (no capacity parameter -- there is nothing array-like to pre-size); every other
    /// map-like kind (<see cref="FieldKind.Dictionary"/>, <see cref="FieldKind.ReadOnlyDictionary"/>)
    /// materializes a pre-sized <c>Dictionary&lt;TKey,TValue&gt;</c>.
    /// </summary>
    private static void EmitMapLikeAllocation(CodeWriter w, FieldKind kind, string keyTypeName, string valueTypeName, Local collectionVar, Local lengthVar)
    {
        if (kind == FieldKind.FSharpMap)
        {
            w.Raw("var ").Local(collectionVar).Raw(" = new global::System.Tuple<")
                .Type(TypeName.Global(keyTypeName)).Raw(", ").Type(TypeName.Global(valueTypeName))
                .Raw(">[").Local(lengthVar).Line("];");
            return;
        }

        if (kind is FieldKind.ImmutableDictionary or FieldKind.IImmutableDictionary)
        {
            w.Raw("var ").Local(collectionVar).Raw(" = global::System.Collections.Immutable.ImmutableDictionary.CreateBuilder<")
                .Type(TypeName.Global(keyTypeName)).Raw(", ").Type(TypeName.Global(valueTypeName)).Line(">();");
            return;
        }

        w.Raw("var ").Local(collectionVar).Raw(" = new global::System.Collections.Generic.Dictionary<")
            .Type(TypeName.Global(keyTypeName)).Raw(", ").Type(TypeName.Global(valueTypeName)).Raw(">(").Local(lengthVar).Line(");");
    }

    /// <summary>
    /// Emits the expression assigned to the read target once the element/entry loop finishes. Every
    /// kind that allocated its FINAL storage directly (<see cref="FieldKind.Array"/>, <see cref="FieldKind.List"/>
    /// and the read-only interfaces backed by it, <see cref="FieldKind.Dictionary"/> and
    /// <see cref="FieldKind.ReadOnlyDictionary"/>) assigns the collection variable as-is. Every kind
    /// that allocated a <c>Builder</c> instead (see <see cref="EmitListLikeAllocation"/> /
    /// <see cref="EmitMapLikeAllocation"/>) finalizes it here: <see cref="FieldKind.ImmutableArray"/>'s
    /// array-backed builder via <c>MoveToImmutable()</c> (zero-copy -- valid because the builder was
    /// pre-sized to exactly the element count the loop adds), every other <c>Immutable*</c> kind via
    /// <c>ToImmutable()</c>.
    /// </summary>
    private static void EmitFinalizeCollectionExpression(CodeWriter w, FieldKind kind, Local collectionVar)
    {
        switch (kind)
        {
            case FieldKind.ImmutableArray:
                w.Local(collectionVar).Raw(".MoveToImmutable()");
                break;
            case FieldKind.ImmutableList:
            case FieldKind.ImmutableHashSet:
            case FieldKind.ImmutableDictionary:
            case FieldKind.IImmutableList:
            case FieldKind.IImmutableSet:
            case FieldKind.IImmutableDictionary:
                w.Local(collectionVar).Raw(".ToImmutable()");
                break;
            case FieldKind.FSharpList:
                w.Raw("global::Microsoft.FSharp.Collections.ListModule.OfSeq(").Local(collectionVar).Raw(")");
                break;
            case FieldKind.FSharpSet:
                w.Raw("global::Microsoft.FSharp.Collections.SetModule.OfSeq(").Local(collectionVar).Raw(")");
                break;
            case FieldKind.FSharpMap:
                w.Raw("global::Microsoft.FSharp.Collections.MapModule.OfSeq(").Local(collectionVar).Raw(")");
                break;
            default:
                w.Local(collectionVar);
                break;
        }
    }

    /// <summary>
    /// Emits the C# allocation expression for a single-dimension array of
    /// <paramref name="elementTypeName"/>. For a jagged array the length belongs in the FIRST bracket
    /// pair with the element's own bracket pairs appended after it: element <c>int[]</c> allocates as
    /// <c>new int[len][]</c> (not the invalid <c>new int[][len]</c>), element <c>int[][]</c> as
    /// <c>new int[len][][]</c>. Bracket pairs only ever appear as an array suffix in the
    /// fully-qualified display name (generics use angle brackets), so peeling trailing <c>[]</c> pairs
    /// off the element type name recovers the correct structure.
    /// </summary>
    private static void EmitArrayAllocationExpression(CodeWriter w, string elementTypeName, Local lengthVar)
    {
        var core = elementTypeName;
        var suffix = string.Empty;
        while (core.EndsWith("[]", StringComparison.Ordinal))
        {
            core = core.Substring(0, core.Length - 2);
            suffix += "[]";
        }

        // A nullable-annotated array element ("string?[]?") ends in '?' and so peels no pairs above: the
        // allocation is then "new string?[]?[len]", which C# accepts (the '?' on an array type is
        // annotation only) and which allocates the same string?[][] as the unannotated form.
        w.Raw("new ").Type(TypeName.Global(core)).Raw("[").Local(lengthVar).Raw("]").Raw(suffix);
    }

    private static void EmitReadElement(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, TypeMapping mapping, Local resultVar, NameAlloc alloc)
    {
        // The read temporary's declared type: reference elements get the nullable form and are
        // stored with the null-forgiving operator (see ElementIsReference/ElementStore).
        w.Type(TypeName.Global(mapping.DeclaredTypeName));
        if (ElementIsReference(mapping))
            w.Raw("?");
        w.Raw(" ").Local(resultVar).Line(";");

        if (IsFixedShape(mapping.Kind))
        {
            EmitReadFixedShape(w, unionHelpers, mapping, resultVar, alloc);
            return;
        }

        if (IsCollectionKind(mapping.Kind))
        {
            EmitReadCollectionBody(w, unionHelpers, mapping, resultVar, alloc);
            return;
        }

        if (mapping.Kind == FieldKind.Object)
        {
            var bridge = mapping.EmbeddedSchema != null && mapping.NeedsNullabilityBridge ? "!" : "";
            if (mapping.IsValueType && !mapping.IsNullable)
            {
                w.Local(resultVar).Raw(" = Read").Identifier(GetObjectMethodName(mapping)).Raw("(ref reader)").Raw(bridge).Line(";");
                return;
            }

            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(resultVar).Line(" = null;");
            w.Line("else");
            using (w.Indented())
                w.Local(resultVar).Raw(" = Read").Identifier(GetObjectMethodName(mapping)).Raw("(ref reader)").Raw(bridge).Line(";");
            return;
        }

        if (mapping.Kind == FieldKind.Union)
        {
            var helperName = unionHelpers[BuildUnionSignature(mapping)];
            if (mapping.IsCSharpUnion && !mapping.IsNullable)
            {
                w.Local(resultVar).Raw(" = Read").Identifier(helperName).Line("(ref reader);");
                return;
            }

            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(resultVar).Line(" = null;");
            w.Line("else");
            using (w.Indented())
                w.Local(resultVar).Raw(" = Read").Identifier(helperName).Line("(ref reader);");
            return;
        }

        if (mapping.Kind == FieldKind.EnvelopePayload)
        {
            // Nil is checked first, like for every other reference element: ReadEnvelopePayload<TPayload>
            // rejects a null payload even for TPayload == object, because "null is TPayload" is never true.
            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(resultVar).Line(" = null;");
            w.Line("else");
            using (w.Indented())
                w.Local(resultVar).Raw(" = ReadEnvelopePayload<").Type(TypeName.Global(mapping.DeclaredTypeName)).Line(">(ref reader);");
            return;
        }

        // Mirrors the Formatted case in EmitWriteElement: a non-nullable value-type target reads
        // straight through the formatter; anything that can be null checks for nil first.
        if (mapping.Kind == FieldKind.Formatted)
        {
            if (mapping.IsValueType && !mapping.IsNullable)
            {
                w.Local(resultVar).Raw(" = ").Identifier(GetFormatterFieldName(mapping.Formatter!)).Line(".Read(ref reader);");
                return;
            }

            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(resultVar).Line(" = null;");
            w.Line("else");
            using (w.Indented())
                w.Local(resultVar).Raw(" = ").Identifier(GetFormatterFieldName(mapping.Formatter!)).Line(".Read(ref reader);");
            return;
        }

        if (mapping.IsNullable && IsScalarValueKind(mapping.Kind))
        {
            w.Line("if (reader.TryReadNil())");
            using (w.Indented())
                w.Local(resultVar).Line(" = null;");
            w.Line("else");
            using (w.Indented())
            {
                w.Local(resultVar).Raw(" = ");
                EmitScalarReadExpression(w, mapping);
                w.Line(";");
            }

            return;
        }

        w.Local(resultVar).Raw(" = ");
        EmitScalarReadExpression(w, mapping);
        w.Line(";");
    }

    private static void EmitScalarReadExpression(CodeWriter w, TypeMapping mapping)
    {
        switch (mapping.Kind)
        {
            case FieldKind.String:
                w.Raw("reader.ReadString()");
                break;
            case FieldKind.ByteArray:
                w.Raw("reader.ReadBytes()?.ToArray()");
                break;
            case FieldKind.Int32:
                w.Raw("reader.ReadInt32()");
                break;
            case FieldKind.Int64:
                w.Raw("reader.ReadInt64()");
                break;
            case FieldKind.Boolean:
                w.Raw("reader.ReadBoolean()");
                break;
            case FieldKind.Double:
                w.Raw("reader.ReadDouble()");
                break;
            case FieldKind.Single:
                w.Raw("ReadSingle(ref reader)");
                break;
            case FieldKind.Int16:
                w.Raw("ReadInt16(ref reader)");
                break;
            case FieldKind.SByte:
                w.Raw("ReadSByte(ref reader)");
                break;
            case FieldKind.Byte:
                w.Raw("ReadByte(ref reader)");
                break;
            case FieldKind.UInt16:
                w.Raw("ReadUInt16(ref reader)");
                break;
            case FieldKind.UInt32:
                w.Raw("ReadUInt32(ref reader)");
                break;
            case FieldKind.UInt64:
                w.Raw("ReadUInt64(ref reader)");
                break;
            case FieldKind.Char:
                w.Raw("ReadChar(ref reader)");
                break;
            case FieldKind.TimeSpan:
                w.Raw("ReadTimeSpan(ref reader)");
                break;
            case FieldKind.Decimal:
                w.Raw("ReadDecimal(ref reader)");
                break;
            case FieldKind.Guid:
                w.Raw("ReadGuid(ref reader)");
                break;
            case FieldKind.DateTime:
                w.Raw("ReadDateTime(ref reader)");
                break;
            case FieldKind.DateTimeOffset:
                w.Raw("ReadDateTimeOffset(ref reader)");
                break;
            case FieldKind.ActorRef:
                w.Raw("ReadActorRef(ref reader)");
                break;
            case FieldKind.Enum:
                w.Raw("(").Type(TypeName.Global(mapping.TypeFullName)).Raw(")reader.ReadInt32()");
                break;
            default:
                w.Raw("default");
                break;
        }
    }

    // ----- SIZE -----

    private static void EmitSizeCollectionBody(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, TypeMapping mapping, ValueExpr value, Local sizeVar, NameAlloc alloc)
    {
        w.Raw("int ").Local(sizeVar).Line(";");
        w.Raw("if (").Value(value).Line(IsStructCollectionKind(mapping.Kind) ? ".IsDefault)" : " is null)");
        using (w.Block())
            w.Local(sizeVar).Line(" = SizeOfNil();");
        w.Line("else");
        using (w.Block())
        {
            if (IsMapLikeKind(mapping.Kind))
            {
                w.Local(sizeVar).Raw(" = SizeOfMapHeader(").Value(value).Line(".Count);");
                EmitMapEntries(w, mapping, value, alloc, kvp =>
                {
                    EmitSizeElement(w, unionHelpers, mapping.TypeArguments[0], ((ValueExpr)kvp).Member("Key"), sizeVar, alloc);
                    EmitSizeElement(w, unionHelpers, mapping.TypeArguments[1], ((ValueExpr)kvp).Member("Value"), sizeVar, alloc);
                });
            }
            else
            {
                w.Local(sizeVar).Raw(" = SizeOfArrayHeader(").Value(value.Member(CollectionCountMember(mapping.Kind))).Line(");");
                EmitCollectionElements(w, mapping, value, alloc,
                    item => EmitSizeElement(w, unionHelpers, mapping.TypeArguments[0], item, sizeVar, alloc));
            }
        }
    }

    private static void EmitSizeElement(CodeWriter w, ImmutableDictionary<string, string> unionHelpers, TypeMapping mapping, ValueExpr value, Local sizeVar, NameAlloc alloc)
    {
        if (IsFixedShape(mapping.Kind))
        {
            EmitSizeFixedShape(w, unionHelpers, mapping, value, sizeVar, alloc);
            return;
        }

        if (IsCollectionKind(mapping.Kind))
        {
            var innerSize = alloc.Next("size");
            if (IsStructCollectionKind(mapping.Kind) && mapping.IsNullable)
            {
                // Nullable<ImmutableArray<T>> element: unwrap before the body (see EmitWriteElement).
                var unwrappedSize = alloc.Next("size");
                w.Raw("int ").Local(innerSize).Line(";");
                w.Raw("if (").Value(value).Line(" is null)");
                using (w.Block())
                    w.Local(innerSize).Line(" = SizeOfNil();");
                w.Line("else");
                using (w.Block())
                {
                    EmitSizeCollectionBody(w, unionHelpers, mapping, value.Member("Value"), unwrappedSize, alloc);
                    w.Local(innerSize).Raw(" = ").Local(unwrappedSize).Line(";");
                }
            }
            else
            {
                EmitSizeCollectionBody(w, unionHelpers, mapping, value, innerSize, alloc);
            }

            w.Local(sizeVar).Raw(" += ").Local(innerSize).Line(";");
            return;
        }

        if (mapping.Kind == FieldKind.Object)
        {
            var elementSize = alloc.Next("size");
            w.Raw("var ").Local(elementSize).Raw(" = ");
            if (mapping.IsValueType && !mapping.IsNullable)
            {
                w.Raw("SizeOf").Identifier(GetObjectMethodName(mapping)).Raw("(").Value(Bridged(mapping, value)).Raw(")");
            }
            else
            {
                var sizedValue = mapping.IsValueType ? value.Member("Value") : value;
                w.Value(value).Raw(" is null ? SizeOfNil() : SizeOf").Identifier(GetObjectMethodName(mapping)).Raw("(").Value(Bridged(mapping, sizedValue)).Raw(")");
            }

            w.Line(";");
            w.Raw("if (").Local(elementSize).Line(" < 0)");
            using (w.Indented())
                w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
            w.Local(sizeVar).Raw(" += ").Local(elementSize).Line(";");
            return;
        }

        // A union element: the same helper a union property sizes with, which can report UnknownSize.
        if (mapping.Kind == FieldKind.Union)
        {
            var elementSize = alloc.Next("size");
            var helperName = unionHelpers[BuildUnionSignature(mapping)];
            w.Raw("var ").Local(elementSize).Raw(" = ");
            if (mapping.IsCSharpUnion && !mapping.IsNullable)
            {
                w.Raw("SizeOf").Identifier(helperName).Raw("(").Value(Bridged(mapping, value)).Raw(")");
            }
            else
            {
                var sizedValue = mapping.IsCSharpUnion ? value.Member("Value") : value;
                w.Value(value).Raw(" is null ? SizeOfNil() : SizeOf").Identifier(helperName).Raw("(").Value(Bridged(mapping, sizedValue)).Raw(")");
            }

            w.Line(";");
            w.Raw("if (").Local(elementSize).Line(" < 0)");
            using (w.Indented())
                w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
            w.Local(sizeVar).Raw(" += ").Local(elementSize).Line(";");
            return;
        }

        // Mirrors the field-level FieldKind.EnvelopePayload case in GenerateSizeExpression: no
        // separate null branch is needed here (unlike FieldKind.Object above) because
        // SizeOfEnvelopePayload(object?) already returns SizeOfNil() for a null payload itself, so a
        // single call covers both a genuinely null element and a real payload -- whose own SizeHint
        // may still be UnknownSize, hence the same "< 0" propagation guard as every other kind here.
        if (mapping.Kind == FieldKind.EnvelopePayload)
        {
            var elementSize = alloc.Next("size");
            w.Raw("var ").Local(elementSize).Raw(" = SizeOfEnvelopePayload(").Value(value).Raw(")");
            w.Line(";");
            w.Raw("if (").Local(elementSize).Line(" < 0)");
            using (w.Indented())
                w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
            w.Local(sizeVar).Raw(" += ").Local(elementSize).Line(";");
            return;
        }

        // Mirrors the Formatted case in EmitWriteElement. A formatter may report UnknownSize, so the
        // same "< 0" propagation guard as every other sized-by-callee kind applies.
        if (mapping.Kind == FieldKind.Formatted)
        {
            var elementSize = alloc.Next("size");
            var formatterField = GetFormatterFieldName(mapping.Formatter!);
            w.Raw("var ").Local(elementSize).Raw(" = ");
            if (mapping.IsValueType && !mapping.IsNullable)
            {
                w.Identifier(formatterField).Raw(".SizeOf(").Value(value).Raw(")");
            }
            else
            {
                var sizedValue = mapping.IsValueType ? value.Member("Value") : value;
                w.Value(value).Raw(" is null ? SizeOfNil() : ").Identifier(formatterField).Raw(".SizeOf(").Value(sizedValue).Raw(")");
            }

            w.Line(";");
            w.Raw("if (").Local(elementSize).Line(" < 0)");
            using (w.Indented())
                w.Line("return global::Akka.Serialization.SerializerV2.UnknownSize;");
            w.Local(sizeVar).Raw(" += ").Local(elementSize).Line(";");
            return;
        }

        if (mapping.IsNullable && IsScalarValueKind(mapping.Kind))
        {
            w.Local(sizeVar).Raw(" += ").Value(value).Raw(" is null ? SizeOfNil() : ");
            EmitScalarSizeExpression(w, mapping, value.Member("Value"));
            w.Line(";");
            return;
        }

        w.Local(sizeVar).Raw(" += ");
        EmitScalarSizeExpression(w, mapping, value);
        w.Line(";");
    }

    private static bool IsCollectionKind(FieldKind kind)
        => kind is FieldKind.Array or FieldKind.List or FieldKind.ReadOnlyList or FieldKind.Dictionary
            or FieldKind.ReadOnlyCollection or FieldKind.ReadOnlyDictionary
            or FieldKind.ImmutableArray or FieldKind.ImmutableList or FieldKind.ImmutableHashSet or FieldKind.ImmutableDictionary
            or FieldKind.IImmutableList or FieldKind.IImmutableSet or FieldKind.IImmutableDictionary
            or FieldKind.FSharpList or FieldKind.FSharpSet or FieldKind.FSharpMap;

    /// <summary>Whether a collection kind encodes as a MessagePack MAP (key/value pairs) rather than an ARRAY.</summary>
    private static bool IsMapLikeKind(FieldKind kind)
        => kind is FieldKind.Dictionary or FieldKind.ReadOnlyDictionary or FieldKind.ImmutableDictionary
            or FieldKind.IImmutableDictionary or FieldKind.FSharpMap;

    /// <summary>
    /// Whether a collection kind is a VALUE type (struct) rather than a reference type. Only
    /// <see cref="FieldKind.ImmutableArray"/> qualifies today: every other collection kind (arrays,
    /// <c>List&lt;T&gt;</c>, the read-only interfaces, <c>ImmutableList/HashSet/Dictionary</c>) is a
    /// reference type, so a null-ish value is a genuine CLR <c>null</c> and "<c>value is null</c>"
    /// compiles. <c>ImmutableArray&lt;T&gt;</c> cannot be compared to <c>null</c> at all (CS0037) --
    /// its null-ish state is <c>default(ImmutableArray&lt;T&gt;).IsDefault</c>, a distinct state from
    /// <c>ImmutableArray&lt;T&gt;.Empty</c> (which is NOT default). See the design note above
    /// <see cref="EmitWriteCollectionBody"/> for the write/read/size handling this drives.
    /// </summary>
    private static bool IsStructCollectionKind(FieldKind kind)
        => kind == FieldKind.ImmutableArray;

    private static string DefaultValue(FieldInfo field)
    {
        // default(Option<T>) is None.
        if (field.IsOption)
            return "default";

        if (field.IsNullable)
            return "null";

        return field.Mapping.Kind switch
        {
            FieldKind.String => "null",
            FieldKind.ByteArray => "null",
            FieldKind.Int32 => "0",
            FieldKind.Int64 => "0L",
            FieldKind.Boolean => "false",
            FieldKind.Double => "0.0",
            FieldKind.Decimal => "0m",
            FieldKind.ActorRef => "global::Akka.Actor.ActorRefs.NoSender",
            FieldKind.EnvelopePayload => "null",
            FieldKind.Union => IsReferenceLike(field) ? "null" : "default",
            // A required (non-nullable) [AkkaSerializable] struct nested field gets a non-nullable
            // local (see GenerateReadMessage's local declaration/IsReferenceLike): "null" would not
            // compile for it, so fall back to "default" the same way every other non-reference-like
            // kind does below.
            FieldKind.Object => IsReferenceLike(field) ? "null" : "default",
            _ => "default"
        };
    }

    private static bool IsRequired(FieldInfo field)
    {
        return !field.IsNullable;
    }

    /// <summary>
    /// Whether the read loop records that this field's key was seen: required fields (to throw when
    /// missing) and fields with a C# default (to apply it when missing). Fields with neither pay nothing.
    /// </summary>
    private static bool TracksPresence(MessageInfo message, FieldInfo field)
    {
        return IsRequired(field) || message.ConstructionPlan.GetConstructorDefault(field.Name) != null;
    }

    private static bool IsReferenceLike(FieldInfo field)
    {
        // Akka.Util.Option<T> is a struct whatever T is; the emitters handle the inner T themselves.
        if (field.IsOption)
            return false;

        // ImmutableArray<T> is a collection kind but a VALUE type (struct): a required field is
        // handled like any other non-nullable struct kind (Guid, DateTime, ...) below -- only the
        // "has this field index been seen" guard applies, never a "target is null" check (which
        // would not compile for a struct). See IsStructCollectionKind and the design note above
        // EmitWriteCollectionBody for the full default/IsDefault-vs-null story.
        if (IsStructCollectionKind(field.Mapping.Kind))
            return false;

        if (IsCollectionKind(field.Mapping.Kind))
            return true;

        if (IsFixedShape(field.Mapping.Kind))
            return !field.Mapping.IsValueType;

        if (field.Mapping.Kind == FieldKind.Formatted)
            return field.Formatter is { IsTargetValueType: false };

        // Mirrors the Formatted case above: an [AkkaSerializable] nested type used as a required
        // field can be a value type (a readonly record struct), in which case it behaves like a
        // scalar (non-nullable local/constructor argument, no null-check) rather than a reference.
        if (field.Mapping.Kind == FieldKind.Object)
            return !field.Mapping.IsValueType;

        // A class-hierarchy union field is reference-like (its static type is an interface or class);
        // a C# 15 union is a struct, so it behaves like any other non-nullable struct kind.
        if (field.Mapping.Kind == FieldKind.Union)
            return !field.IsCSharpUnion;

        return field.Mapping.Kind is FieldKind.String or FieldKind.ByteArray or FieldKind.ActorRef or FieldKind.EnvelopePayload;
    }

    private static bool IsNullableValueField(FieldInfo field)
    {
        return field.IsNullable && !IsReferenceLike(field);
    }

    /// <summary>
    /// "__has" prefix (not the field's own camelCase local, which lacks it): guarantees no collision
    /// with an unrelated property's OWN value local under the pigeon-hole pairing this field name
    /// with another property's name, for example fields "Foo" and "HasFoo" -- "Foo"'s has-guard is
    /// "__hasFoo", distinct from "HasFoo"'s value local "hasFoo".
    /// </summary>
    private static Local GetHasLocal(FieldInfo field)
    {
        return Local.Reserved("__has" + field.Name);
    }

    private static ValueExpr GetFieldValueExpression(FieldInfo field)
    {
        ValueExpr name = Local.ForField(field.Name);
        return IsRequired(field) && IsReferenceLike(field) ? name.NullForgiven() : name;
    }

    private static string GetObjectMethodName(TypeMapping mapping)
    {
        return GetGeneratedMethodName(mapping.Key);
    }

    private static string FoldTypeName(string typeFullName)
    {
        var sb = new StringBuilder(typeFullName.Length);
        var segment = new StringBuilder();

        void FlushSegment()
        {
            if (segment.Length == 0)
                return;

            sb.Append(char.ToUpperInvariant(segment[0]));
            if (segment.Length > 1)
                sb.Append(segment.ToString(1, segment.Length - 1));
            segment.Clear();
        }

        var source = typeFullName.Replace("global::", string.Empty);
        foreach (var ch in source)
        {
            switch (ch)
            {
                case '.':
                case '+':
                    // Keep only the last identifier of a dotted/nested chain: the segment
                    // accumulated so far was a namespace or containing type.
                    segment.Clear();
                    break;
                case '<':
                case '>':
                case ',':
                case ' ':
                    FlushSegment();
                    break;
                case '[':
                    FlushSegment();
                    break;
                case ']':
                    sb.Append("Array");
                    break;
                case '?':
                    FlushSegment();
                    sb.Append("Nullable");
                    break;
                default:
                    segment.Append(ch);
                    break;
            }
        }

        FlushSegment();
        return sb.ToString();
    }

    private static string GetFormatterFieldName(FormatterInfo formatter)
    {
        if (!formatter.IsMessageDefault && formatter.TargetTypeKey.TypeArguments.IsEmpty)
            return "_akkaFormatter_" + SanitizeNonGenericFormatterTypeName(formatter.TargetTypeFullName);

        return "_akkaScopedFormatter_" + GetTypeIdentitySuffix(formatter.TargetTypeKey) +
            "_" + GetTypeIdentitySuffix(formatter.FormatterTypeKey);
    }

    private static string SanitizeNonGenericFormatterTypeName(string typeFullName)
    {
        return typeFullName
            .Replace("global::", string.Empty)
            .Replace("@", string.Empty)
            .Replace("_", "__")
            .Replace(".", "_")
            .Replace("+", "_");
    }

    private static string GetMessageMethodName(MessageInfo message)
    {
        return GetGeneratedMethodName(message.Key);
    }

    private static string GetGeneratedMethodName(TypeKey key)
    {
        return FoldTypeName(key.DisplayName) + "_" + GetTypeIdentitySuffix(key);
    }

    private static string GetTypeIdentitySuffix(TypeKey key)
    {
        var identity = new StringBuilder();
        AppendIdentity(key, identity);
        using var sha256 = SHA256.Create();
        var hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(identity.ToString()));
        var suffix = new StringBuilder(16);
        for (var i = 0; i < 8; i++)
            suffix.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        return suffix.ToString();
    }

    private static void AppendIdentity(TypeKey key, StringBuilder builder)
    {
        builder.Append(key.MetadataName.Length.ToString(CultureInfo.InvariantCulture))
            .Append(':').Append(key.MetadataName)
            .Append('[').Append(key.TypeArguments.Length.ToString(CultureInfo.InvariantCulture)).Append(']');
        foreach (var argument in key.TypeArguments)
            AppendIdentity(argument, builder);
    }

    private static string GetAccessibilityKeyword(Accessibility accessibility)
    {
        return accessibility == Accessibility.Internal ? "internal" : "public";
    }

    // Text-shaping helpers (keyword escaping, camel-casing, string-literal escaping) live on
    // CodeWriter: every emission site reaches them through the writer's typed appends
    // (Identifier/StringLiteral/LiteralText) or the Local/ValueExpr factories, so they cannot be
    // skipped at an emission site.

    // ---------------------------------------------------------------------------------------------
    // Cached pipeline models.
    //
    // Every type below flows through cached incremental nodes (the ForAttributeWithMetadataName
    // transforms and their Collect()ed results), so each one must be (a) SYMBOL-FREE -- an ISymbol
    // never compares equal across compilations, so retaining one silently defeats caching for the
    // whole downstream pipeline -- and (b) VALUE-EQUATABLE, because the incremental engine decides
    // "unchanged" via EqualityComparer<T>.Default. ImmutableArray<T> fields get explicit sequence
    // comparison in each Equals: the struct's own Equals compares the underlying array REFERENCE.
    // ---------------------------------------------------------------------------------------------
}
