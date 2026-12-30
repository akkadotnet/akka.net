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
    private const string WireBaselineSeparator = " = ";
    private const string WireNameSeparator = ": ";
    private const string EmptyEnum = "Empty";

    // Consume the entire balanced token, including any generic arguments. Formatter names are
    // opaque, so a type name inside one is never a reference to another baseline record.
    private static readonly Regex RecordNames = new(@"\b(?<kind>Type|Enum|Formatter)<(?<name>(?>[^<>]+|(?<open><)|(?<-open>>))*(?(open)(?!)))>");

    private sealed record WireBaselineFile(string Serializer, bool IsShipped, string Path, SourceText? Text)
    {
        public Location LineLocation(TextSpan span) =>
            Location.Create(Path, span, Text?.Lines.GetLinePositionSpan(span) ?? default);
    }

    private sealed record BaselineEntry(string Value, Location Location);

    // Scope groups the rows whose names must stay distinct: the fields of one message, the cases of
    // one union, the members of one enum, or the serializer's messages.
    private sealed record WireEntry(string Key, string Name, string Shape, LocationKey Source, string Scope = "", string? RequiredBy = null)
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
        var filter = files.FirstOrDefault(file => Path.GetFileName(file.Path) == InspectionRequest)?.Text?.ToString();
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
                if (HoldsNamedRecords(context, name, shipped)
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

    // Each record that a shipped row names must be shipped too, or a change to it would go unchecked.
    // An enum that has no members still has a line.
    private static bool HoldsNamedRecords(SourceProductionContext context, string serializer, Dictionary<string, BaselineEntry> shipped)
    {
        var held = new HashSet<string>(shipped.Keys.Where(key => key.StartsWith("message ", StringComparison.Ordinal) || IsRecordRow(key))
            .Select(RecordId), StringComparer.Ordinal);
        var complete = true;
        foreach (var entry in shipped.OrderBy(entry => entry.Value.Location.SourceSpan.Start))
        {
            foreach (var record in RecordIds(entry.Value.Value))
            {
                if (!held.Add(record))
                    continue;
                complete = false;
                context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, entry.Value.Location,
                    $"Serializer '{serializer}' ships '{entry.Key}', which names {record.Substring(0, 5)}'{RecordOf(record)}', but " +
                    $"{serializer}{ShippedWireBaselineSuffix} does not hold its lines. Restore them, or changes to it go unchecked"));
            }
        }

        return complete;
    }

    // Released holds the current keys that Shipped covers. Renames maps each renamed nested type or
    // enum, as "type Name" or "enum Name", to its new name.
    private sealed record WireComparison(bool Compatible, HashSet<string> Released, Dictionary<string, string> Renames);

    // Rows name the records of nested types and enums, so a removed record is reported once
    // instead of at each of its rows. No name of a nested type or enum goes on the wire, so a rename is
    // compatible: its rows are compared under the new name, and only an info asks to refresh Shipped.
    private static WireComparison CompareWireBaselines(SourceProductionContext context, string serializer,
        Dictionary<string, BaselineEntry> shipped, Dictionary<string, BaselineEntry> unshipped,
        Dictionary<string, WireEntry> current, LocationBag locations)
    {
        var compatible = true;
        void Break(Location location, string message)
        {
            compatible = false;
            context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, location, serializer, message));
        }

        var usage = new WireUsage(current);
        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var promoted = new Dictionary<string, string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var moved = FindChangedRecords(context, shipped, current, renames, promoted, removed);
        foreach (var rename in renames.OrderBy(rename => rename.Key, StringComparer.Ordinal))
        {
            var id = RecordKind(rename.Key) + rename.Value;
            var head = current.Values.First(row => IsRecordRow(row.Key) && RecordId(row.Key) == id);
            context.ReportDiagnostic(Diagnostic.Create(ShippedWireNameOutOfDate, WireSourceLocation(head.Source, locations),
                ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                $"renamed shipped {RecordKind(rename.Key)}'{RecordOf(rename.Key)}' to '{rename.Value}'{usage.Of(head.Key)}. No name of a nested type " +
                $"or enum goes on the wire, so the bytes are the same. Run 'dotnet akka-wire update' to write the new name in {serializer}{ShippedWireBaselineSuffix}"));
        }

        foreach (var record in removed.Where(record => !moved.ContainsKey(record)).OrderBy(record => record, StringComparer.Ordinal))
            Break(FirstLine(record), $"removed shipped {record.Substring(0, 5)}'{RecordOf(record)}' and every entry under it. Restore the contract");

        // A nested type that joined the protocol keeps its rows under its manifest. Its head row says that
        // the type shipped, so its fields stay protected, while the new manifest row is pending.
        var keys = promoted.Count == 0 ? renames : renames.Concat(promoted).ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var shippedRecords = new HashSet<string>(StringComparer.Ordinal);
        var released = new HashSet<string>(StringComparer.Ordinal);
        var renamedEnumMembers = new HashSet<string>(StringComparer.Ordinal);
        var explained = moved.Keys.ToDictionary(record => record, _ => new List<string>(), StringComparer.Ordinal);
        foreach (var entry in shipped)
        {
            if (removed.Contains(RecordId(entry.Key)))
                continue;
            if (entry.Key.StartsWith("type ", StringComparison.Ordinal) && promoted.TryGetValue(RecordId(entry.Key), out var manifest))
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
                // An enum that shipped with no members has since gained some.
                if (key.StartsWith("enum ", StringComparison.Ordinal) && key.IndexOf(' ', 5) < 0
                    && current.Keys.Any(other => other.StartsWith(key + " ", StringComparison.Ordinal)))
                    continue;

                // An enum member's name is part of its key, so a rename looks like a removal and an addition.
                var renamed = current.Values.FirstOrDefault(other => other.Value == value && !shipped.ContainsKey(other.Key)
                    && other.Scope.StartsWith("enum ", StringComparison.Ordinal)
                    && other.Scope == key.Substring(0, key.LastIndexOf(' ')));
                if (renamed is not null)
                    renamedEnumMembers.Add(renamed.Key);

                Break(entry.Value.Location, $"removed shipped entry '{key}'{usage.Of(key)}. " + (renamed is null ? "Restore the contract"
                    : AcceptIf("you only renamed the enum member", renamed, serializer)));
            }
            else if (wire.Value != value && Explains(value, wire.Value, isCase) is { } record)
                explained[record].Add(key);
            else if (wire.Value != value)
                Break(WireSourceLocation(wire.Source, locations), DescribeShippedChange(serializer, value, wire, current, usage.Of(key)));
        }

        // Rows that named one record now name others, and it is not a rename. When each record they now name
        // has the old record's lines under its own name, nothing on the wire changed: report it once, and leave
        // the rows of new records to that report. Otherwise show the lines that differ.
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in moved.Keys.OrderBy(record => record, StringComparer.Ordinal))
        {
            var rows = explained[record].OrderBy(row => row, StringComparer.Ordinal).ToArray();
            var gone = removed.Contains(record);
            var (kind, name) = (record.Substring(0, 5), RecordOf(record));
            if (rows.Length == 0)
            {
                if (gone)
                    Break(FirstLine(record), $"removed shipped {kind}'{name}' and every entry under it. Restore the contract");
                continue;
            }

            var targets = moved[record];
            var names = string.Join(" and ", targets.Select(target => $"'{RecordOf(target)}'"));
            var lines = string.Join(", ", rows.Select(row => $"'{current[row].BaselineLine}'"));
            var change = (gone ? $"removed shipped {kind}'{name}', and lines that named it now name {names}: {lines}. "
                : $"changed lines to name {names} in place of shipped {kind}'{name}', which is still in use: {lines}. ") + "This is not taken as a rename";
            var location = gone ? FirstLine(record) : WireSourceLocation(current[rows[0]].Source, locations);
            var differences = targets.Select(target => (Target: target, Lines: Differences(record, target)))
                .Where(pair => pair.Lines.Length > 0).ToArray();
            if (differences.Length > 0)
            {
                Break(location, change + ", and " + string.Join("; ", differences.Select(pair =>
                    $"the lines of '{RecordOf(pair.Target)}' differ from those of '{name}': {string.Join(", ", pair.Lines)}")) + ". Restore the contract");
                continue;
            }

            var added = targets.Where(target => !shipped.Keys.Any(key => IsRecordRow(key) && RecordId(RenameKey(key, keys)) == target)).ToArray();
            held.UnionWith(added);
            var steps = new List<string> { "write the lines above in place of the old ones" };
            if (added.Length > 0)
                steps.Add($"copy the shipped lines of '{name}' under the name{(added.Length == 1 ? "" : "s")} " +
                    string.Join(" and ", added.Select(target => $"'{RecordOf(target)}'")));
            if (gone)
                steps.Add($"delete the lines of '{name}'");
            Break(location, change + $". {(targets.Count == 1 ? names + " has" : "Each of " + names + " has")} the shipped lines of '{name}' " +
                "under its own name, and no name of a nested type or enum goes on the wire, so the bytes are the same. If you meant this, in " +
                $"{serializer}{ShippedWireBaselineSuffix} " + string.Join(", ", steps.Take(steps.Count - 1)) +
                (steps.Count > 1 ? " and " : "") + steps[steps.Count - 1] + ". Otherwise restore the contract");
        }

        foreach (var entry in unshipped)
        {
            if (!current.ContainsKey(entry.Key))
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
            else if (!unshipped.TryGetValue(wire.Key, out var entry))
            {
                if (!held.Contains(RecordId(wire.Key)))
                    context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, WireSourceLocation(wire.Source, locations),
                        ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                        $"has an unrecorded wire entry. Run 'dotnet akka-wire update', or put this line in {serializer}{UnshippedWireBaselineSuffix}: {wire.BaselineLine}"));
            }
            else if (wire.Value != entry.Value)
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, entry.Location,
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"changed an unshipped wire entry. Run 'dotnet akka-wire update', or replace this line with: {wire.BaselineLine}"));
        }

        return new WireComparison(compatible, released, renames);

        Location FirstLine(string record) => shipped.Where(entry => RecordId(entry.Key) == record)
            .OrderBy(entry => entry.Value.Location.SourceSpan.Start).First().Value.Location;

        // The moved record whose new name alone turns the shipped value into the current one.
        string? Explains(string value, string now, bool isCase)
        {
            foreach (var record in RecordIds(value).Where(moved.ContainsKey))
            {
                foreach (var target in moved[record])
                {
                    if (RenameValue(value, new Dictionary<string, string> { [record] = RecordOf(target) }, isCase) == now)
                        return record;
                }
            }

            return null;
        }

        // The current lines of target that are not the shipped lines of record under target's name, and the
        // shipped lines of record that target lacks.
        string[] Differences(string record, string target)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal) { [record] = RecordOf(target) };
            var was = new Dictionary<string, (string Line, string Value)>(StringComparer.Ordinal);
            foreach (var entry in shipped.Where(entry => RecordId(RenameKey(entry.Key, keys)) == record))
            {
                var isCase = entry.Key.StartsWith("case ", StringComparison.Ordinal);
                var value = RenameValue(RenameValue(RenameValue(entry.Value.Value, renames, isCase), promoted, isCase: false), map, isCase);
                was.Add(RenameKey(RenameKey(entry.Key, keys), map), (entry.Key + WireBaselineSeparator + entry.Value.Value, value));
            }

            var now = current.Values.Where(row => RecordId(row.Key) == target).ToArray();
            return now.Where(row => !was.TryGetValue(row.Key, out var old) || old.Value != row.Value).OrderBy(row => row.Key, StringComparer.Ordinal)
                .Select(row => was.TryGetValue(row.Key, out var old) ? $"'{row.BaselineLine}' in place of '{old.Line}'" : $"'{row.BaselineLine}' is new")
                .Concat(was.Where(pair => now.All(row => row.Key != pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => $"'{pair.Value.Line}' is gone")).ToArray();
        }
    }

    // A shipped nested type or enum that is gone is renamed, promoted to a top-level message, or removed.
    // A new top-level message with the type's CLR name is the type joining the protocol. Otherwise the
    // rows that named the old record decide: when shipped key K named A and current key K names B, a
    // new record, and no row pairs A or B with anything else, then B is A renamed. Each key is first
    // renamed by the pairs already found, so a move to another namespace pairs outward from the
    // messages, whose manifests stay. Shapes play no part, so types with the same fields cannot be
    // confused. Records are "type Name" and "enum Name", and renames and promoted are keyed by them.
    // Returns each record whose rows now name other records without a rename, with those records: a
    // gone record that did not pair, and a record still in use whose rows now name new records.
    private static Dictionary<string, SortedSet<string>> FindChangedRecords(SourceProductionContext context,
        Dictionary<string, BaselineEntry> shipped, Dictionary<string, WireEntry> current,
        Dictionary<string, string> renames, Dictionary<string, string> promoted, HashSet<string> removed)
    {
        var moved = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var present = new HashSet<string>(current.Keys.Where(IsRecordRow).Select(RecordId), StringComparer.Ordinal);
        var known = new HashSet<string>(shipped.Keys.Where(IsRecordRow).Select(RecordId), StringComparer.Ordinal);
        var gone = new SortedSet<string>(known.Where(record => !present.Contains(record)), StringComparer.Ordinal);
        var added = new HashSet<string>(present.Where(record => !known.Contains(record)), StringComparer.Ordinal);
        if (gone.Count == 0 && added.Count == 0)
            return moved;

        foreach (var row in current.Values)
        {
            if (row.Key.StartsWith("message ", StringComparison.Ordinal) && gone.Remove("type " + row.Name))
                promoted.Add("type " + row.Name, RecordOf(row.Key));
        }

        // A shipped row can be compared once the record its key belongs to has its current name, so each
        // row is read once: those of every record that is not gone first, then those of each new pair.
        var keys = new Dictionary<string, string>(promoted, StringComparer.Ordinal);
        var rows = shipped.GroupBy(entry => RecordId(entry.Key), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var pending = new Queue<string>(rows.Keys.Where(record => !gone.Contains(record)));
        var evidence = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        while (gone.Count > 0)
        {
            while (pending.Count > 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                foreach (var (named, names) in Pairs(rows[pending.Dequeue()]))
                {
                    if (!gone.Contains(named) || !added.Contains(names))
                        continue;
                    if (!evidence.TryGetValue(named, out var targets))
                        evidence.Add(named, targets = new HashSet<string>(StringComparer.Ordinal));
                    targets.Add(names);
                }
            }

            // Pair a gone record whose rows name one new record that no other gone record's rows name.
            var claims = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var record in gone.Where(evidence.ContainsKey))
            {
                foreach (var target in evidence[record].Where(added.Contains))
                    claims[target] = claims.TryGetValue(target, out var count) ? count + 1 : 1;
            }

            var pairs = new List<(string Record, string Target)>();
            foreach (var record in gone.Where(evidence.ContainsKey))
            {
                var targets = evidence[record].Where(added.Contains).Take(2).ToArray();
                if (targets.Length == 1 && claims[targets[0]] == 1)
                    pairs.Add((record, targets[0]));
            }

            if (pairs.Count == 0)
                break;
            foreach (var (record, target) in pairs)
            {
                renames.Add(record, RecordOf(target));
                keys.Add(record, RecordOf(target));
                gone.Remove(record);
                added.Remove(target);
                if (rows.ContainsKey(record))
                    pending.Enqueue(record);
            }
        }

        // A record that no surviving row names, or that rows pair with two records, is removed.
        removed.UnionWith(gone);
        foreach (var (named, names) in Pairs(shipped))
        {
            var record = keys.TryGetValue(named, out var name) ? RecordKind(named) + name : named;
            if (record != names && (gone.Contains(named) || present.Contains(record) && added.Contains(names)))
            {
                if (!moved.TryGetValue(record, out var targets))
                    moved.Add(record, targets = new SortedSet<string>(StringComparer.Ordinal));
                targets.Add(names);
            }
        }

        return moved;

        // The record each shipped row named, with the record that the current row with the same key names there.
        IEnumerable<(string Named, string Names)> Pairs(IEnumerable<KeyValuePair<string, BaselineEntry>> entries)
        {
            foreach (var entry in entries)
            {
                if (!current.TryGetValue(RenameKey(entry.Key, keys), out var row))
                    continue;
                var named = RecordIds(entry.Value.Value).ToArray();
                var names = RecordIds(row.Value).ToArray();
                if (named.Length != names.Length)
                    continue;
                for (var i = 0; i < named.Length; i++)
                {
                    if (RecordKind(named[i]) == RecordKind(names[i]))
                        yield return (named[i], names[i]);
                }
            }
        }
    }

    private static bool IsRecordRow(string key) =>
        key.StartsWith("type ", StringComparison.Ordinal) || key.StartsWith("enum ", StringComparison.Ordinal);

    private static string RecordKind(string key) => key.StartsWith("enum ", StringComparison.Ordinal) ? "enum " : "type ";

    // "type Name" for a nested type or top-level message, "enum Name" for an enum.
    private static string RecordId(string key) => RecordKind(key) + RecordOf(key);

    // The record a key belongs to: a manifest, nested type or enum name. None contains a space or a brace.
    private static string RecordOf(string key)
    {
        var start = key.IndexOf(' ') + 1;
        var end = key.IndexOfAny([' ', '{'], start);
        return end < 0 ? key.Substring(start) : key.Substring(start, end - start);
    }

    private static string RenameKey(string key, Dictionary<string, string> renames)
    {
        if (renames.Count == 0 || !renames.TryGetValue(RecordId(key), out var name))
            return key;
        var start = key.IndexOf(' ') + 1;
        return key.Substring(0, start) + name + key.Substring(start + RecordOf(key).Length);
    }

    private static string? ReferencedRecord(Match match) => match.Groups["kind"].Value switch
    {
        "Type" => "type " + match.Groups["name"].Value,
        "Enum" => "enum " + match.Groups["name"].Value,
        _ => null
    };

    // Only the shape contains references. In particular, a string default may contain arbitrary
    // baseline text. Replace each original token once, even if the new name contains the old one.
    private static string RenameValue(string value, Dictionary<string, string> renames, bool isCase)
    {
        if (renames.Count == 0 || value.IndexOf('<') < 0)
            return value;

        var (name, shape, qualifiers) = SplitWireValue(value);
        var renamed = RecordNames.Replace(shape, match =>
        {
            if (ReferencedRecord(match) is not { } record || !renames.TryGetValue(record, out var replacement))
                return match.Value;

            // A nested union case also spells out its CLR name before the payload reference.
            // Promotion changes the reference to a manifest but keeps that CLR name.
            if (isCase && record == "type " + name)
                name = replacement;
            return match.Groups["kind"].Value + "<" + replacement + ">";
        });

        return (name.Length == 0 ? "" : name + WireNameSeparator) + renamed + qualifiers;
    }

    private static IEnumerable<string> RecordIds(string value)
    {
        if (value.IndexOf('<') < 0)
            yield break;

        foreach (Match match in RecordNames.Matches(SplitWireValue(value).Type))
        {
            if (ReferencedRecord(match) is { } record)
                yield return record;
        }
    }

    // Counts the top-level messages that reach a nested type or enum, for diagnostics only.
    private sealed class WireUsage(Dictionary<string, WireEntry> current)
    {
        private Dictionary<string, HashSet<string>>? _users;

        public string Of(string key)
        {
            var record = RecordOf(key);
            if (!key.StartsWith("enum ", StringComparison.Ordinal) && !current.ContainsKey("type " + record))
                return "";

            if (_users is null)
            {
                _users = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var row in current.Values)
                {
                    foreach (var reference in RecordIds(row.Value))
                    {
                        var used = RecordOf(reference);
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
