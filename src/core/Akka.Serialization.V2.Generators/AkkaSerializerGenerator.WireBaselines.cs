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
                var (shippedFile, shipped, unshipped) = pair;
                if (!IsExpandedBaseline(shipped) && !IsExpandedBaseline(unshipped))
                    CompareWireBaselines(context, name, shipped, unshipped, contract.ToDictionary(row => row.Key, StringComparer.Ordinal), locations);
                else if (!migrate)
                    context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, shippedFile.LineLocation(default),
                        $"Serializer '{name}' has wire baselines in the format of 1.6.0-rc.2, which repeats each nested type and enum " +
                        "at every use. Run 'dotnet akka-wire migrate' to rewrite both files. Migrating keeps every shipped entry"));
                else if (MigrateWireBaselines(context, name, serializer, shipped, unshipped, contract, locations, compilation) is { } migrated)
                    properties = properties?.Add("shipped", migrated.Shipped).Add("unshipped", migrated.Unshipped);
            }

            if (properties is not null)
                context.ReportDiagnostic(Diagnostic.Create(WireContractSnapshot, Location.None, properties));
        }

        foreach (var name in unmatched.OrderBy(name => name, StringComparer.Ordinal))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, tracked[name].First().LineLocation(default),
                $"No generated serializer is named '{name}'. Start both file names with the serializer's full type name, or delete the files if the serializer is gone"));
        }
    }

    private static (WireBaselineFile File, Dictionary<string, BaselineEntry> Shipped, Dictionary<string, BaselineEntry> Unshipped)?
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

        return (shippedFile, shipped, unshipped);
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
    // keyed by the field that uses it, or a union case whose payload follows in place.
    private static bool IsExpandedBaseline(Dictionary<string, BaselineEntry> entries)
    {
        foreach (var entry in entries)
        {
            var parts = entry.Key.Split(' ');
            var expanded = parts[0] switch
            {
                "field" => parts.Length != 3 || !parts[2].All(char.IsDigit) || IsExpandedShape(SplitWireValue(entry.Value.Value).Type),
                "enum" => parts.Length != 3 || parts[1].IndexOf('{') >= 0,
                "case" => SplitWireValue(entry.Value.Value).Type is var payload && !payload.StartsWith("Type<", StringComparison.Ordinal)
                    && !payload.StartsWith("Formatter<", StringComparison.Ordinal),
                _ => false
            };
            if (expanded)
                return true;
        }

        return false;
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
            || !CompareWireBaselines(context, name, shipped, unshipped, expanded.ToDictionary(row => row.Key, StringComparer.Ordinal), locations, compact: false))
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

    // Returns false if a shipped entry changed. Compact rows also name the records of nested types
    // and enums, so a renamed or removed record is reported once instead of at each of its rows.
    private static bool CompareWireBaselines(SourceProductionContext context, string serializer,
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
        var removed = new HashSet<string>(StringComparer.Ordinal);
        if (compact)
            FindChangedRecords(shipped, current, renames, removed);
        foreach (var rename in renames)
        {
            var head = current.TryGetValue("type " + rename.Value, out var type) ? type
                : current.Values.First(row => row.Key.StartsWith("enum " + rename.Value + " ", StringComparison.Ordinal));
            Break(WireSourceLocation(head.Source, locations), $"renamed shipped {RecordKind(head.Key)}'{rename.Key}' to '{rename.Value}'{usage.Of(head.Key)}. " +
                $"The bytes are the same, but the baseline names it. If you only renamed it, replace '{rename.Key}' with " +
                $"'{rename.Value}' throughout {serializer}{ShippedWireBaselineSuffix}. Otherwise restore the contract");
        }

        foreach (var record in removed)
        {
            var first = shipped.First(entry => RecordKind(entry.Key) + RecordOf(entry.Key) == record).Value.Location;
            Break(first, $"removed shipped {record.Substring(0, 5)}'{RecordOf(record)}' and every entry under it. Restore the contract");
        }

        var released = new HashSet<string>(StringComparer.Ordinal);
        var renamedEnumMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in shipped)
        {
            if (removed.Contains(RecordKind(entry.Key) + RecordOf(entry.Key)))
                continue;

            var key = RenameKey(entry.Key, renames);
            var value = RenameValue(entry.Value.Value, renames, entry.Key.StartsWith("case ", StringComparison.Ordinal));
            released.Add(key);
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

            if (wire.RequiredBy is { } record && released.Contains(record))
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

        return compatible;
    }

    // A shipped nested type or enum that is gone is either renamed, when exactly one new record has all
    // of its field numbers and names or enum members, or removed. Keys are "type Name" and "enum Name".
    private static void FindChangedRecords(Dictionary<string, BaselineEntry> shipped, Dictionary<string, WireEntry> current,
        Dictionary<string, string> renames, HashSet<string> removed)
    {
        var present = new HashSet<string>(current.Keys.Where(IsRecordRow).Select(key => RecordKind(key) + RecordOf(key)), StringComparer.Ordinal);
        var gone = shipped.Keys.Where(IsRecordRow).Select(key => RecordKind(key) + RecordOf(key)).Where(record => !present.Contains(record))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (gone.Length == 0)
            return;

        var before = Records(shipped.Select(entry => (entry.Key, entry.Value.Value)));
        var after = Records(current.Values.Select(row => (row.Key, row.Value)));
        var candidates = gone.ToDictionary(record => record, record => after
            .Where(next => !before.ContainsKey(next.Key) && RecordKind(next.Key) == RecordKind(record) && before[record].IsSubsetOf(next.Value))
            .Select(next => next.Key).ToArray(), StringComparer.Ordinal);
        foreach (var record in gone)
        {
            var match = candidates[record];
            if (match.Length == 1 && candidates.Count(other => other.Value.Contains(match[0])) == 1)
                renames.Add(RecordOf(record), RecordOf(match[0]));
            else
                removed.Add(record);
        }

        // Each record's keys without the record's name, with the field names and the kind of map.
        static Dictionary<string, HashSet<string>> Records(IEnumerable<(string Key, string Value)> rows)
        {
            var records = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            var all = rows.ToArray();
            var types = new HashSet<string>(all.Where(row => row.Key.StartsWith("type ", StringComparison.Ordinal))
                .Select(row => RecordOf(row.Key)), StringComparer.Ordinal);
            foreach (var (key, value) in all)
            {
                var name = RecordOf(key);
                var kind = key.Substring(0, key.IndexOf(' ') + 1);
                if (kind != "enum " && (kind == "message " || !types.Contains(name)))
                    continue;
                var record = (kind == "enum " ? "enum " : "type ") + name;
                if (!records.TryGetValue(record, out var set))
                    records.Add(record, set = new HashSet<string>(StringComparer.Ordinal));
                var signature = kind == "field " ? SplitWireValue(value).Name : kind == "type " ? value : "";
                set.Add(kind + key.Substring(kind.Length + name.Length) + WireBaselineSeparator + signature);
            }

            return records;
        }
    }

    private static bool IsRecordRow(string key) =>
        key.StartsWith("type ", StringComparison.Ordinal) || key.StartsWith("enum ", StringComparison.Ordinal);

    private static string RecordKind(string key) => key.StartsWith("enum ", StringComparison.Ordinal) ? "enum " : "type ";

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

    private static IEnumerable<string> RecordReferences(string shape)
    {
        foreach (Match match in RecordNames.Matches(shape))
        {
            if (shape[match.Index - 1] != 'r') // Formatter<...> names a formatter, not a record.
                yield return match.Value.Substring(1, match.Length - 2);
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

        static string WithoutEnumNames(string text) =>
            Regex.Replace(text, @"\bEnum<(?>[^<>]+|(?<open><)|(?<-open>>))*(?(open)(?!))>", "Int32");
        static string WithoutFormatterNames(string text) =>
            Regex.Replace(text, "Formatter<(?>[^<>]+|(?<open><)|(?<-open>>))*(?(open)(?!))>", "Formatter");
        static IEnumerable<string> SortedParts(string text) =>
            text.Split('(', ')', ',').OrderBy(part => part, StringComparer.Ordinal);
    }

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
