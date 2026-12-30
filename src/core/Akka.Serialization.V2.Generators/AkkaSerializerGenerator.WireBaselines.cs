//-----------------------------------------------------------------------
// <copyright file="AkkaSerializerGenerator.WireBaselines.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Akka.Serialization.V2.Generators;

public sealed partial class AkkaSerializerGenerator
{
    private const string ShippedWireBaselineSuffix = ".WireFormat.Shipped.txt";
    private const string UnshippedWireBaselineSuffix = ".WireFormat.Unshipped.txt";
    private const string InspectionRequest = "Akka.WireFormat.Inspect";
    private const string MigrationRequest = "migrate:";
    private const string WireBaselineSeparator = " = ";
    private const string WireNameSeparator = ": ";

    private static readonly Regex RecordNames = new(@"(?<=\b(?:Type|Enum|Formatter))<(?>[^<>]+|(?<open><)|(?<-open>>))*(?(open)(?!))>");
    private static readonly Regex ExpandedShape = new(@"\bMap\b(?!<)|\bRef<");

    private sealed record WireBaselineFile(string Serializer, bool IsShipped, string Path, SourceText? Text)
    {
        public Location LineLocation(TextSpan span) =>
            Location.Create(Path, span, Text?.Lines.GetLinePositionSpan(span) ?? default);
    }

    private sealed record BaselineEntry(string Value, Location Location);

    // Scope groups the rows whose names must stay distinct: the fields of one message, the cases of
    // one union, the members of one enum, or the serializer's messages. NewKey is the compact key of
    // a row projected in the expanded rc.2 format.
    private sealed record WireEntry(string Key, string Name, string Shape, LocationKey Source, string Scope = "",
        string? RequiredBy = null, string? NewKey = null)
    {
        public string Value => Name.Length == 0 ? Shape : Name + WireNameSeparator + Shape;
        public string BaselineLine => Key + WireBaselineSeparator + Value;
    }

    private static bool IsWireBaseline(string path) =>
        Path.GetFileName(path) == InspectionRequest ||
        path.EndsWith(ShippedWireBaselineSuffix, StringComparison.Ordinal)
        || path.EndsWith(UnshippedWireBaselineSuffix, StringComparison.Ordinal);

    private static WireBaselineFile ReadWireBaseline(AdditionalText file, CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(file.Path);
        if (fileName == InspectionRequest)
            return new WireBaselineFile(string.Empty, false, file.Path, file.GetText(cancellationToken));

        var isShipped = fileName.EndsWith(ShippedWireBaselineSuffix, StringComparison.Ordinal);
        var suffix = isShipped ? ShippedWireBaselineSuffix : UnshippedWireBaselineSuffix;
        return new WireBaselineFile(fileName.Substring(0, fileName.Length - suffix.Length),
            isShipped, file.Path, file.GetText(cancellationToken));
    }

    private static void ReportWireBaselineDiagnostics(SourceProductionContext context,
        ImmutableArray<WireBaselineFile> files, ImmutableArray<ResolvedSerializer> serializers, LocationBag locations, Compilation compilation)
    {
        if (files.IsEmpty)
            return;

        // Only the tool supplies an in-memory request. Use one projection for both inspection
        // and diagnostics so an inspection can never change the compatibility decision.
        var request = files.FirstOrDefault(file => Path.GetFileName(file.Path) == InspectionRequest)?.Text?.ToString();
        var migrate = request?.StartsWith(MigrationRequest, StringComparison.Ordinal) == true;
        var filter = migrate ? request!.Substring(MigrationRequest.Length) : request;
        var tracked = files.Where(file => Path.GetFileName(file.Path) != InspectionRequest)
            .ToLookup(file => file.Serializer, StringComparer.Ordinal);
        var unmatched = new HashSet<string>(tracked.Select(group => group.Key), StringComparer.Ordinal);
        foreach (var serializer in serializers)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var name = serializer.Serializer.Key.MetadataName;
            var enrolled = unmatched.Remove(name);
            if (!enrolled && filter is null)
                continue;

            // The regular generator diagnostics explain why there is no effective wire contract yet.
            if (!CanEmitSerializer(serializer))
                continue;

            var id = serializer.Serializer.SerializerId.ToString(CultureInfo.InvariantCulture);
            var inspect = filter == "*" || filter == id || (filter == "tracked" && enrolled);
            if (!enrolled && !inspect)
                continue;

            if (ProjectWireContract(context, serializer, locations, compilation) is not { } contract)
                continue;

            var properties = inspect
                ? ImmutableDictionary<string, string?>.Empty.Add("serializer", name).Add("id", id)
                    .Add("schema", string.Concat(contract.Select(row => row.BaselineLine + "\n")))
                : null;
            if (enrolled && ReadWireBaselinePair(context, name, tracked[name].ToArray()) is { } pair)
            {
                var (shipped, unshipped) = pair;
                var current = contract.ToDictionary(row => row.Key, StringComparer.Ordinal);
                if ((ExpandedRow(shipped, current) ?? ExpandedRow(unshipped, current)) is { } expanded)
                {
                    if (!migrate)
                        context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, expanded,
                            $"Serializer '{name}' has wire baselines in the format of 1.6.0-rc.2, which repeats each nested type and enum " +
                            "at every use. Run 'dotnet akka-wire migrate' to rewrite both files. Migrating keeps every shipped entry"));
                    else if (MigrateWireBaselines(context, name, serializer, shipped, unshipped, contract, locations, compilation) is { } migrated)
                        properties = properties?.Add("shipped", migrated.Shipped).Add("unshipped", migrated.Unshipped).Add("covered", migrated.Shipped);
                }
                else if (HoldsNamedRecords(context, name, shipped, unshipped, current)
                         && CompareWireBaselines(context, name, shipped, unshipped, current, locations) is var comparison && properties is not null)
                {
                    // For the tool: the rows that Shipped covers, the rows still pending, and Shipped with new names.
                    properties = properties.Add("covered", Lines(contract.Where(row => comparison.Released.Contains(row.Key))))
                        .Add("unshipped", Lines(contract.Where(row => !comparison.Released.Contains(row.Key))));
                    if (comparison.Renames.Count > 0)
                        properties = properties.Add("shipped", string.Concat(shipped.OrderBy(entry => entry.Value.Location.SourceSpan.Start)
                            .Select(entry => RenameKey(entry.Key, comparison.Renames) + WireBaselineSeparator
                                + RenameValue(entry.Value.Value, comparison.Renames, entry.Key.StartsWith("case ", StringComparison.Ordinal)) + "\n")));
                }
            }

            if (properties is not null)
                context.ReportDiagnostic(Diagnostic.Create(WireContractSnapshot, Location.None, properties));
        }

        foreach (var name in unmatched.OrderBy(name => name, StringComparer.Ordinal))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, tracked[name].First().LineLocation(default),
                $"No generated serializer is named '{name}'. Start both file names with the serializer's full type name, or delete the files if the serializer is gone"));
        }

        static string Lines(IEnumerable<WireEntry> rows) => string.Concat(rows.Select(row => row.BaselineLine + "\n"));
    }

    private static (Dictionary<string, BaselineEntry> Shipped, Dictionary<string, BaselineEntry> Unshipped)?
        ReadWireBaselinePair(SourceProductionContext context, string name, WireBaselineFile[] pair)
    {
        if (pair.Length != 2 || pair[0].IsShipped == pair[1].IsShipped)
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, pair[0].LineLocation(default),
                $"Serializer '{name}' needs exactly one '{name}{ShippedWireBaselineSuffix}' and one '{name}{UnshippedWireBaselineSuffix}'. Both may be empty"));
            return null;
        }

        var shippedFile = pair[0].IsShipped ? pair[0] : pair[1];
        var unshippedFile = pair[0].IsShipped ? pair[1] : pair[0];
        var shipped = ParseWireBaseline(context, shippedFile);
        var unshipped = ParseWireBaseline(context, unshippedFile);
        if (shipped is null || unshipped is null)
            return null;

        var duplicates = unshipped.Keys.Where(shipped.ContainsKey).ToArray();
        foreach (var key in duplicates)
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, unshipped[key].Location,
                $"'{key}' already appears in the shipped wire baseline"));
        if (duplicates.Length > 0)
            return null;

        if (shipped.Count != 0 && !shipped.ContainsKey("serializer-id"))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, shippedFile.LineLocation(default),
                "A shipped wire baseline with entries must include serializer-id. Move that line from the unshipped file too"));
            return null;
        }

        return (shipped, unshipped);
    }

    private static Dictionary<string, BaselineEntry>? ParseWireBaseline(SourceProductionContext context, WireBaselineFile file)
    {
        if (file.Text is null)
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, file.LineLocation(default),
                $"Could not read wire baseline '{file.Path}'"));
            return null;
        }

        var entries = new Dictionary<string, BaselineEntry>(StringComparer.Ordinal);
        var valid = true;
        foreach (var line in file.Text.Lines)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var text = line.ToString().Trim();
            if (text.Length == 0 || text[0] == '#')
                continue;

            var location = file.LineLocation(line.Span);
            var separator = text.IndexOf(WireBaselineSeparator, StringComparison.Ordinal);
            if (separator <= 0 || separator + WireBaselineSeparator.Length == text.Length)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, location,
                    "Expected a wire baseline entry in the form 'key = value'"));
                valid = false;
                continue;
            }

            var key = text.Substring(0, separator);
            if (entries.ContainsKey(key))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, location,
                    $"Duplicate wire baseline key '{key}'"));
                valid = false;
                continue;
            }

            entries.Add(key, new BaselineEntry(text.Substring(separator + WireBaselineSeparator.Length), location));
        }

        return valid ? entries : null;
    }

    // 1.6.0-rc.2 wrote a nested type out at each use: a field key below another field, an enum member
    // keyed by the field that uses it, or a union case whose payload follows in place. It also wrote an
    // enum field as Int32, which shows only when the enum has no members to list. Returns the first such row.
    private static Location? ExpandedRow(Dictionary<string, BaselineEntry> entries, Dictionary<string, WireEntry> current)
    {
        BaselineEntry? first = null;
        foreach (var entry in entries)
        {
            var parts = entry.Key.Split(' ');
            var value = entry.Value.Value;
            var expanded = parts[0] switch
            {
                "field" => parts.Length != 3 || !parts[2].All(char.IsDigit) || IsExpandedShape(SplitWireValue(value).Type)
                    || current.TryGetValue(entry.Key, out var row) && row.Value != value && WithoutEnumNames(row.Value) == value
                    && RecordReferences(row.Shape).All(name => !current.Keys.Any(key => key.StartsWith("enum " + name + " ", StringComparison.Ordinal))),
                "enum" => parts.Length != 3 || parts[1].IndexOf('{') >= 0,
                "case" => SplitWireValue(value).Type is var payload && !payload.StartsWith("Type<", StringComparison.Ordinal)
                    && !payload.StartsWith("Formatter<", StringComparison.Ordinal),
                _ => false
            };
            if (expanded && (first is null || entry.Value.Location.SourceSpan.Start < first.Location.SourceSpan.Start))
                first = entry.Value;
        }

        return first?.Location;
    }

    // Each record that a shipped row names must be shipped too, or a change to it would go unchecked.
    // An enum has no line of its own, so an enum that shipped with no members passes while Unshipped
    // holds every member it has gained.
    private static bool HoldsNamedRecords(SourceProductionContext context, string serializer, Dictionary<string, BaselineEntry> shipped,
        Dictionary<string, BaselineEntry> unshipped, Dictionary<string, WireEntry> current)
    {
        var held = new HashSet<string>(shipped.Keys.Where(key => key.StartsWith("message ", StringComparison.Ordinal) || IsRecordRow(key))
            .Select(RecordId), StringComparer.Ordinal);
        var complete = true;
        foreach (var entry in shipped.OrderBy(entry => entry.Value.Location.SourceSpan.Start))
        {
            foreach (var record in RecordIds(entry.Value.Value))
            {
                if (!held.Add(record) || record.StartsWith("enum ", StringComparison.Ordinal) && current.Keys
                        .Where(key => key.StartsWith(record + " ", StringComparison.Ordinal)).All(unshipped.ContainsKey))
                    continue;
                complete = false;
                context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, entry.Value.Location,
                    $"Serializer '{serializer}' ships '{entry.Key}', which names {record.Substring(0, 5)}'{RecordOf(record)}', but " +
                    $"{serializer}{ShippedWireBaselineSuffix} does not hold its lines. Restore them, or changes to it go unchecked"));
            }
        }

        return complete;
    }

    private static bool IsExpandedShape(string type) =>
        (type.IndexOf("Map", StringComparison.Ordinal) >= 0 || type.IndexOf("Ref<", StringComparison.Ordinal) >= 0)
        && ExpandedShape.IsMatch(WithoutTupleNames(RecordNames.Replace(type, "<>")));

    // Check the old files exactly as 1.6.0-rc.2 did, then ship each compact row that a shipped row became.
    private static (string Shipped, string Unshipped)? MigrateWireBaselines(SourceProductionContext context, string name,
        ResolvedSerializer serializer, Dictionary<string, BaselineEntry> shipped, Dictionary<string, BaselineEntry> unshipped,
        ImmutableArray<WireEntry> contract, LocationBag locations, Compilation compilation)
    {
        if (ProjectWireContract(context, serializer, locations, compilation, legacy: true) is not { } expanded
            || !CompareWireBaselines(context, name, shipped, unshipped, expanded.ToDictionary(row => row.Key, StringComparer.Ordinal), locations, compact: false).Compatible)
            return null;

        var released = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in expanded)
        {
            if (shipped.ContainsKey(row.Key))
                released.Add(row.NewKey ?? row.Key);
        }

        // A shipped row that names a record ships the record too, so none of its fields can become required.
        var heads = contract.Where(row => row.Key.StartsWith("message ", StringComparison.Ordinal) || row.Key.StartsWith("type ", StringComparison.Ordinal))
            .ToDictionary(row => RecordOf(row.Key), row => row.Key, StringComparer.Ordinal);
        foreach (var row in contract)
        {
            if (!released.Contains(row.Key))
                continue;
            foreach (var record in RecordReferences(row.Shape))
            {
                if (heads.TryGetValue(record, out var head))
                    released.Add(head);
            }
        }

        var newShipped = new StringBuilder();
        var newUnshipped = new StringBuilder();
        foreach (var row in contract)
            (released.Contains(row.Key) ? newShipped : newUnshipped).Append(row.BaselineLine).Append('\n');
        return (newShipped.ToString(), newUnshipped.ToString());
    }

    // Released holds the current keys that Shipped covers. Renames maps the old name of each renamed
    // nested type or enum to its new one.
    private sealed record WireComparison(bool Compatible, HashSet<string> Released, Dictionary<string, string> Renames);

    // Compact rows also name the records of nested types and enums, so a removed record is reported once
    // instead of at each of its rows. No name of a nested type or enum goes on the wire, so a rename is
    // compatible: its rows are compared under the new name, and only an info asks to refresh Shipped.
    private static WireComparison CompareWireBaselines(SourceProductionContext context, string serializer,
        Dictionary<string, BaselineEntry> shipped, Dictionary<string, BaselineEntry> unshipped,
        Dictionary<string, WireEntry> current, LocationBag locations, bool compact = true)
    {
        var compatible = true;
        void Break(Location location, string message)
        {
            compatible = false;
            context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, location, serializer, message));
        }

        var usage = new WireUsage(current, compact);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var promoted = new Dictionary<string, string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        if (compact)
            FindChangedRecords(shipped, current, renames, promoted, removed);
        foreach (var rename in renames.OrderBy(rename => rename.Key, StringComparer.Ordinal))
        {
            var head = current.TryGetValue("type " + rename.Value, out var type) ? type
                : current.Values.First(row => row.Key.StartsWith("enum " + rename.Value + " ", StringComparison.Ordinal));
            context.ReportDiagnostic(Diagnostic.Create(ShippedWireNameOutOfDate, WireSourceLocation(head.Source, locations),
                ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                $"renamed shipped {RecordKind(head.Key)}'{rename.Key}' to '{rename.Value}'{usage.Of(head.Key)}. No name of a nested type " +
                $"or enum goes on the wire, so the bytes are the same. Run 'dotnet akka-wire update' to write the new name in {serializer}{ShippedWireBaselineSuffix}"));
        }

        foreach (var record in removed.OrderBy(record => record, StringComparer.Ordinal))
        {
            var first = shipped.Where(entry => RecordId(entry.Key) == record).Min(entry => entry.Value.Location.SourceSpan.Start);
            Break(shipped.Values.First(entry => entry.Location.SourceSpan.Start == first).Location,
                $"removed shipped {record.Substring(0, 5)}'{RecordOf(record)}' and every entry under it. Restore the contract");
        }

        // A nested type that joined the protocol keeps its rows under its manifest. Its head row says that
        // the type shipped, so its fields stay protected, while the new manifest row is pending.
        var keys = promoted.Count == 0 ? renames : renames.Concat(promoted).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var shippedRecords = new HashSet<string>(StringComparer.Ordinal);
        var released = new HashSet<string>(StringComparer.Ordinal);
        var renamedEnumMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in shipped)
        {
            if (removed.Contains(RecordId(entry.Key)))
                continue;
            if (entry.Key.StartsWith("type ", StringComparison.Ordinal) && promoted.TryGetValue(RecordOf(entry.Key), out var manifest))
            {
                shippedRecords.Add("message " + manifest);
                continue;
            }

            var key = RenameKey(entry.Key, keys);
            var isCase = entry.Key.StartsWith("case ", StringComparison.Ordinal);
            var value = RenameValue(RenameValue(entry.Value.Value, renames, isCase), promoted, isCase: false);
            released.Add(key);
            shippedRecords.Add(key);
            if (!current.TryGetValue(key, out var wire))
            {
                // An enum member's name is part of its key, so a rename looks like a removal and an addition.
                var renamed = current.Values.FirstOrDefault(other => other.Value == value && !shipped.ContainsKey(other.Key)
                    && other.Scope.StartsWith("enum ", StringComparison.Ordinal)
                    && other.Scope == key.Substring(0, key.LastIndexOf(' ')));
                if (renamed is not null)
                    renamedEnumMembers.Add(renamed.Key);

                Break(entry.Value.Location, $"removed shipped entry '{key}'{usage.Of(key)}. " + (renamed is null ? "Restore the contract"
                    : AcceptIf("you only renamed the enum member", renamed, serializer)));
            }
            else if (wire.Value != value)
                Break(WireSourceLocation(wire.Source, locations), DescribeShippedChange(serializer, value, wire, current, usage.Of(key)));
        }

        foreach (var entry in unshipped)
        {
            if (compact && !current.ContainsKey(entry.Key))
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, entry.Value.Location,
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"no longer has '{entry.Key}'. Run 'dotnet akka-wire update', or remove its line from {serializer}{UnshippedWireBaselineSuffix}"));
        }

        foreach (var wire in current.Values)
        {
            if (released.Contains(wire.Key) || renamedEnumMembers.Contains(wire.Key))
                continue;

            if (wire.RequiredBy is { } record && shippedRecords.Contains(record))
                Break(WireSourceLocation(wire.Source, locations),
                    $"added required '{wire.Key}' to shipped '{record}'{usage.Of(wire.Key)}. Make the field nullable or supply a constructor default");
            else if (!compact)
                continue;
            else if (!unshipped.TryGetValue(wire.Key, out var entry))
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, WireSourceLocation(wire.Source, locations),
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"has an unrecorded wire entry. Run 'dotnet akka-wire update', or put this line in {serializer}{UnshippedWireBaselineSuffix}: {wire.BaselineLine}"));
            else if (wire.Value != entry.Value)
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, entry.Location,
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"changed an unshipped wire entry. Run 'dotnet akka-wire update', or replace this line with: {wire.BaselineLine}"));
        }

        return new WireComparison(compatible, released, renames);
    }

    // A shipped nested type or enum that is gone is renamed, promoted to a top-level message, or removed.
    // A new top-level message with the type's CLR name is the type joining the protocol. Otherwise the
    // rows that named the old record decide: when shipped key K named A and current key K names B, a
    // new record, and no row pairs A or B with anything else, then B is A renamed. Each key is first
    // renamed by the pairs already found, so a move to another namespace pairs outward from the
    // messages, whose manifests stay. Shapes play no part, so types with the same fields cannot be
    // confused. Records are "type Name" and "enum Name".
    private static void FindChangedRecords(Dictionary<string, BaselineEntry> shipped, Dictionary<string, WireEntry> current,
        Dictionary<string, string> renames, Dictionary<string, string> promoted, HashSet<string> removed)
    {
        var present = new HashSet<string>(current.Keys.Where(IsRecordRow).Select(RecordId), StringComparer.Ordinal);
        var known = new HashSet<string>(shipped.Keys.Where(IsRecordRow).Select(RecordId), StringComparer.Ordinal);
        var gone = new SortedSet<string>(known.Where(record => !present.Contains(record)), StringComparer.Ordinal);
        if (gone.Count == 0)
            return;

        var added = new HashSet<string>(present.Where(record => !known.Contains(record)), StringComparer.Ordinal);
        foreach (var row in current.Values)
        {
            if (row.Key.StartsWith("message ", StringComparison.Ordinal) && gone.Remove("type " + row.Name))
                promoted.Add(row.Name, RecordOf(row.Key));
        }

        for (var paired = true; paired && gone.Count > 0;)
        {
            paired = false;
            var keys = renames.Concat(promoted).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var evidence = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var entry in shipped)
            {
                if (!current.TryGetValue(RenameKey(entry.Key, keys), out var row))
                    continue;
                var named = RecordIds(entry.Value.Value).ToArray();
                var names = RecordIds(row.Value).ToArray();
                if (named.Length != names.Length)
                    continue;
                for (var i = 0; i < named.Length; i++)
                {
                    if (!gone.Contains(named[i]) || !added.Contains(names[i]) || RecordKind(named[i]) != RecordKind(names[i]))
                        continue;
                    if (!evidence.TryGetValue(named[i], out var targets))
                        evidence.Add(named[i], targets = new HashSet<string>(StringComparer.Ordinal));
                    targets.Add(names[i]);
                }
            }

            foreach (var pair in evidence)
            {
                if (pair.Value.Count != 1 || evidence.Count(other => other.Value.Contains(pair.Value.First())) != 1)
                    continue;
                var target = pair.Value.First();
                renames.Add(RecordOf(pair.Key), RecordOf(target));
                gone.Remove(pair.Key);
                added.Remove(target);
                paired = true;
            }
        }

        // A record that no surviving row names, or that rows pair with two records, is removed.
        removed.UnionWith(gone);
    }

    private static bool IsRecordRow(string key) =>
        key.StartsWith("type ", StringComparison.Ordinal) || key.StartsWith("enum ", StringComparison.Ordinal);

    private static string RecordKind(string key) => key.StartsWith("enum ", StringComparison.Ordinal) ? "enum " : "type ";

    // "type Name" for a nested type or top-level message, "enum Name" for an enum.
    private static string RecordId(string key) => RecordKind(key) + RecordOf(key);

    // The record a compact key belongs to: a manifest, nested type or enum name. None contains a space or a brace.
    private static string RecordOf(string key)
    {
        var start = key.IndexOf(' ') + 1;
        var end = key.IndexOfAny([' ', '{'], start);
        return end < 0 ? key.Substring(start) : key.Substring(start, end - start);
    }

    private static string RenameKey(string key, Dictionary<string, string> renames)
    {
        if (renames.Count == 0 || !renames.TryGetValue(RecordOf(key), out var name))
            return key;
        var start = key.IndexOf(' ') + 1;
        return key.Substring(0, start) + name + key.Substring(start + RecordOf(key).Length);
    }

    // A record's name appears inside Type<> or Enum<>, in a generic argument, and as a union case's CLR name.
    private static string RenameValue(string value, Dictionary<string, string> renames, bool isCase)
    {
        foreach (var rename in renames)
        {
            for (var start = value.IndexOf(rename.Key, StringComparison.Ordinal); start >= 0;
                 start = value.IndexOf(rename.Key, start + 1, StringComparison.Ordinal))
            {
                var end = start + rename.Key.Length;
                var opens = start == 0 ? isCase : value[start - 1] is '<' or ',';
                if (opens && (end == value.Length || value[end] is '>' or ',' or ':'))
                    value = value.Substring(0, start) + rename.Value + value.Substring(end);
            }
        }

        return value;
    }

    private static IEnumerable<string> RecordReferences(string shape) => RecordIds(shape).Select(record => record.Substring(5));

    // The records a value names, in order, as "type Name" for Type<Name> and "enum Name" for Enum<Name>.
    private static IEnumerable<string> RecordIds(string value)
    {
        foreach (Match match in RecordNames.Matches(value))
        {
            if (value[match.Index - 1] != 'r') // Formatter<...> names a formatter, not a record.
                yield return (value[match.Index - 1] == 'm' ? "enum " : "type ") + match.Value.Substring(1, match.Length - 2);
        }
    }

    // Counts the top-level messages that reach a nested type or enum, for diagnostics only.
    private sealed class WireUsage(Dictionary<string, WireEntry> current, bool compact)
    {
        private Dictionary<string, HashSet<string>>? _users;

        public string Of(string key)
        {
            var record = RecordOf(key);
            if (!compact || !key.StartsWith("enum ", StringComparison.Ordinal) && !current.ContainsKey("type " + record))
                return "";

            if (_users is null)
            {
                _users = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var row in current.Values)
                {
                    foreach (var used in RecordReferences(row.Shape))
                    {
                        if (!_users.TryGetValue(used, out var users))
                            _users.Add(used, users = new HashSet<string>(StringComparer.Ordinal));
                        users.Add(RecordOf(row.Key));
                    }
                }
            }

            var seen = new HashSet<string>(StringComparer.Ordinal) { record };
            var pending = new Queue<string>(seen);
            var messages = 0;
            while (pending.Count > 0)
            {
                if (!_users.TryGetValue(pending.Dequeue(), out var users))
                    continue;
                foreach (var user in users.Where(seen.Add))
                {
                    pending.Enqueue(user);
                    if (current.ContainsKey("message " + user))
                        messages++;
                }
            }

            return $" (used by {messages} message{(messages == 1 ? "" : "s")})";
        }
    }

    private static string DescribeShippedChange(string serializer, string shipped, WireEntry wire, Dictionary<string, WireEntry> current, string usage)
    {
        var change = $"changed shipped entry '{wire.Key}'{usage} from '{shipped}' to '{wire.Value}'. ";
        const string restore = "Restore the contract";
        if (wire.Name.Length == 0)
            return change + restore;

        var (name, type, rest) = SplitWireValue(shipped);
        var (_, newType, newRest) = SplitWireValue(wire.Value);
        var conditions = new List<string>();
        if (name != wire.Name)
        {
            var moved = current.Values.FirstOrDefault(other => other.Scope == wire.Scope && other.Name == name);
            if (moved is not null)
                return change + $"'{name}' is now '{moved.Key}', so existing data would be read into the wrong place. " + restore;
            conditions.Add("you only renamed it");
        }

        // Turning on nullable annotations: the bytes are the same, but null is no longer accepted.
        // Without annotations, a nested message or System.Tuple marks its possible nil with '?'.
        if (newRest.StartsWith(" reject-null", StringComparison.Ordinal)
            && !rest.StartsWith(" reject-null", StringComparison.Ordinal) && !rest.StartsWith(" nullable", StringComparison.Ordinal))
        {
            conditions.Add("no existing data has null here");
            type = type.TrimEnd('?');
            rest = " reject-null" + rest;
        }

        // Every released writer sends the field, so existing data never needs the default.
        if (rest.EndsWith(" required", StringComparison.Ordinal)
            && newRest.StartsWith(rest.Substring(0, rest.Length - "required".Length) + "default(", StringComparison.Ordinal))
        {
            conditions.Add("you only added a default");
            rest = newRest;
        }

        if (type != newType)
        {
            // An enum is written as its number.
            string numbers = WithoutEnumNames(type), newNumbers = WithoutEnumNames(newType);
            string plain = WithoutFormatterNames(numbers), newPlain = WithoutFormatterNames(newNumbers);
            if (WithoutTupleNames(plain) != WithoutTupleNames(newPlain))
                return change + restore;
            if (WithoutTupleNames(WithoutFormatterNames(type)) != WithoutTupleNames(WithoutFormatterNames(newType)))
                conditions.Add("each number still means the same value");
            if (WithoutTupleNames(numbers) != WithoutTupleNames(newNumbers))
                conditions.Add("the new formatter reads and writes the same bytes");
            if (plain != newPlain)
            {
                if (SortedParts(plain).SequenceEqual(SortedParts(newPlain)))
                    return change + "Tuple elements traded places, so existing data would be read into the wrong place. " + restore;
                conditions.Add("you only renamed tuple elements");
            }
        }

        return change + (rest == newRest ? AcceptIf(string.Join(" and ", conditions), wire, serializer) : restore);

        static string WithoutFormatterNames(string text) =>
            Regex.Replace(text, "Formatter<(?>[^<>]+|(?<open><)|(?<-open>>))*(?(open)(?!))>", "Formatter");
        static IEnumerable<string> SortedParts(string text) =>
            text.Split('(', ')', ',').OrderBy(part => part, StringComparer.Ordinal);
    }

    // An enum is written as its number.
    private static string WithoutEnumNames(string text) =>
        Regex.Replace(text, @"\bEnum<(?>[^<>]+|(?<open><)|(?<-open>>))*(?(open)(?!))>", "Int32");

    private static string WithoutTupleNames(string text) => Regex.Replace(text, @"(?<=>)\([^()]*\)", "");

    // Splits "Name: Type qualifiers". A type token has no spaces.
    private static (string Name, string Type, string Qualifiers) SplitWireValue(string value)
    {
        var separator = value.IndexOf(WireNameSeparator, StringComparison.Ordinal);
        var name = separator < 0 ? "" : value.Substring(0, separator);
        var shape = separator < 0 ? value : value.Substring(separator + WireNameSeparator.Length);
        var end = shape.IndexOf(' ');
        return end < 0 ? (name, shape, "") : (name, shape.Substring(0, end), shape.Substring(end));
    }

    private static string AcceptIf(string condition, WireEntry wire, string serializer) =>
        $"If {condition}, write '{wire.BaselineLine}' in its place in {serializer}{ShippedWireBaselineSuffix}. Otherwise restore the contract";

    private static Location WireSourceLocation(LocationKey source, LocationBag locations) =>
        locations.TryGetLocation(source, out var location) ? location.ToLocation() : Location.None;
}
