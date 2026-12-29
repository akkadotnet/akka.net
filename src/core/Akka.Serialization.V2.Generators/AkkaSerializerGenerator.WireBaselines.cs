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

            if (inspect)
            {
                var properties = ImmutableDictionary<string, string?>.Empty
                    .Add("serializer", name).Add("id", id)
                    .Add("schema", string.Concat(contract.Select(row => row.BaselineLine + "\n")));
                context.ReportDiagnostic(Diagnostic.Create(WireContractSnapshot, Location.None, properties));
            }

            if (!enrolled)
                continue;

            var pair = tracked[name].ToArray();
            if (pair.Length != 2 || pair[0].IsShipped == pair[1].IsShipped)
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, pair[0].LineLocation(default),
                    $"Serializer '{name}' needs exactly one '{name}{ShippedWireBaselineSuffix}' and one '{name}{UnshippedWireBaselineSuffix}'. Both may be empty"));
                continue;
            }

            var shippedFile = pair[0].IsShipped ? pair[0] : pair[1];
            var unshippedFile = pair[0].IsShipped ? pair[1] : pair[0];
            var shipped = ParseWireBaseline(context, shippedFile);
            var unshipped = ParseWireBaseline(context, unshippedFile);
            if (shipped is null || unshipped is null)
                continue;

            var duplicates = unshipped.Keys.Where(shipped.ContainsKey).ToArray();
            foreach (var key in duplicates)
                context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, unshipped[key].Location,
                    $"'{key}' already appears in the shipped wire baseline"));
            if (duplicates.Length > 0)
                continue;

            if (shipped.Count != 0 && !shipped.ContainsKey("serializer-id"))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, shippedFile.LineLocation(default),
                    "A shipped wire baseline with entries must include serializer-id. Move that line from the unshipped file too"));
                continue;
            }

            CompareWireBaselines(context, name, shipped, unshipped,
                contract.ToDictionary(row => row.Key, StringComparer.Ordinal), locations);
        }

        foreach (var name in unmatched.OrderBy(name => name, StringComparer.Ordinal))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, tracked[name].First().LineLocation(default),
                $"No generated serializer is named '{name}'. Start both file names with the serializer's full type name, or delete the files if the serializer is gone"));
        }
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

    private static void CompareWireBaselines(SourceProductionContext context, string serializer,
        Dictionary<string, BaselineEntry> shipped, Dictionary<string, BaselineEntry> unshipped,
        Dictionary<string, WireEntry> current, LocationBag locations)
    {
        var renamedEnumMembers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in shipped)
        {
            if (!current.TryGetValue(entry.Key, out var wire))
            {
                // An enum member's name is part of its key, so a rename looks like a removal and an addition.
                var renamed = current.Values.FirstOrDefault(other => other.Value == entry.Value.Value && !shipped.ContainsKey(other.Key)
                    && other.Scope.StartsWith("enum ", StringComparison.Ordinal)
                    && other.Scope == entry.Key.Substring(0, entry.Key.LastIndexOf(' ')));
                if (renamed is not null)
                    renamedEnumMembers.Add(renamed.Key);

                context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, entry.Value.Location, serializer,
                    $"removed shipped entry '{entry.Key}'. " + (renamed is null ? "Restore the contract"
                        : AcceptIf("you only renamed the enum member", renamed, serializer))));
            }
            else if (wire.Value != entry.Value.Value)
                context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, WireSourceLocation(wire.Source, locations), serializer,
                    DescribeShippedChange(serializer, entry.Value.Value, wire, current)));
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
            if (shipped.ContainsKey(wire.Key) || renamedEnumMembers.Contains(wire.Key))
                continue;

            if (wire.RequiredBy is { } message && shipped.ContainsKey(message))
                context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, WireSourceLocation(wire.Source, locations), serializer,
                    $"added required '{wire.Key}' to shipped '{message}'. Make the field nullable or supply a constructor default"));
            else if (!unshipped.TryGetValue(wire.Key, out var entry))
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, WireSourceLocation(wire.Source, locations),
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"has an unrecorded wire entry. Run 'dotnet akka-wire update', or put this line in {serializer}{UnshippedWireBaselineSuffix}: {wire.BaselineLine}"));
            else if (wire.Value != entry.Value)
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, entry.Location,
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"changed an unshipped wire entry. Run 'dotnet akka-wire update', or replace this line with: {wire.BaselineLine}"));
        }
    }

    private static string DescribeShippedChange(string serializer, string shipped, WireEntry wire, Dictionary<string, WireEntry> current)
    {
        var change = $"changed shipped entry '{wire.Key}' from '{shipped}' to '{wire.Value}'. ";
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
            string plain = WithoutFormatterNames(type), newPlain = WithoutFormatterNames(newType);
            if (WithoutTupleNames(plain) != WithoutTupleNames(newPlain))
                return change + restore;
            if (WithoutTupleNames(type) != WithoutTupleNames(newType))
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
        static string WithoutTupleNames(string text) => Regex.Replace(text, @"(?<=>)\([^()]*\)", "");
        static IEnumerable<string> SortedParts(string text) =>
            text.Split('(', ')', ',').OrderBy(part => part, StringComparer.Ordinal);
    }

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
