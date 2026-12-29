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
    private const string WireFormatterPrefix = "Formatter<";

    private sealed record WireBaselineFile(string Serializer, bool IsShipped, string Path, SourceText? Text)
    {
        public Location LineLocation(TextSpan span) =>
            Location.Create(Path, span, Text?.Lines.GetLinePositionSpan(span) ?? default);
    }

    private sealed record BaselineEntry(string Value, Location Location);

    // Scope groups the rows whose names must stay distinct: the fields of one message, the cases of
    // one union, or the serializer's messages.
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
                    $"Serializer '{name}' needs exactly one shipped and one unshipped wire baseline"));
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
                    "A nonempty shipped wire baseline must include serializer-id"));
                continue;
            }

            CompareWireBaselines(context, name, shipped, unshipped,
                contract.ToDictionary(row => row.Key, StringComparer.Ordinal), locations);
        }

        foreach (var name in unmatched.OrderBy(name => name, StringComparer.Ordinal))
        {
            context.ReportDiagnostic(Diagnostic.Create(InvalidWireBaseline, tracked[name].First().LineLocation(default),
                $"No generated serializer named '{name}' matches the wire baseline filenames"));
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
        foreach (var entry in shipped)
        {
            if (!current.TryGetValue(entry.Key, out var wire))
                context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, entry.Value.Location, serializer,
                    $"removed shipped entry '{entry.Key}'. Restore the contract" + (entry.Key.StartsWith("enum ", StringComparison.Ordinal)
                        ? $". If you only renamed the enum member, change its name in {serializer}{ShippedWireBaselineSuffix}" : "")));
            else if (wire.Value != entry.Value.Value)
                context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, WireSourceLocation(wire.Source, locations), serializer,
                    DescribeShippedChange(serializer, entry.Value.Value, wire, current)));
        }

        foreach (var entry in unshipped)
        {
            if (!current.ContainsKey(entry.Key))
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, entry.Value.Location,
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"has a stale entry. Remove '{entry.Key}' from the unshipped wire baseline with 'dotnet akka-wire update'"));
        }

        foreach (var wire in current.Values)
        {
            if (shipped.ContainsKey(wire.Key))
                continue;

            if (wire.RequiredBy is { } message && shipped.ContainsKey(message))
                context.ReportDiagnostic(Diagnostic.Create(ShippedWireContractChanged, WireSourceLocation(wire.Source, locations), serializer,
                    $"added required '{wire.Key}' to shipped '{message}'. Make the field nullable or supply a constructor default"));
            else if (!unshipped.TryGetValue(wire.Key, out var entry) || wire.Value != entry.Value)
                context.ReportDiagnostic(Diagnostic.Create(UnshippedWireContractOutOfDate, WireSourceLocation(wire.Source, locations),
                    ImmutableDictionary<string, string?>.Empty.Add("serializer", serializer), serializer,
                    $"needs '{wire.BaselineLine}' in its unshipped wire baseline. Review with 'dotnet akka-wire update --dry-run'"));
        }
    }

    private static string DescribeShippedChange(string serializer, string shipped, WireEntry wire, Dictionary<string, WireEntry> current)
    {
        var change = $"changed shipped entry '{wire.Key}' from '{shipped}' to '{wire.Value}'. ";
        var separator = shipped.IndexOf(WireNameSeparator, StringComparison.Ordinal);
        var name = separator < 0 ? "" : shipped.Substring(0, separator);
        if (wire.Name.Length == 0 || shipped.Substring(separator < 0 ? 0 : separator + WireNameSeparator.Length) != wire.Shape)
            return change + "Restore the contract" + (shipped.Contains(WireFormatterPrefix) && wire.Shape.Contains(WireFormatterPrefix)
                ? $". If the change is only a formatter whose replacement reads and writes the same bytes, write '{wire.BaselineLine}' in {serializer}{ShippedWireBaselineSuffix}" : "");

        // The bytes are the same, so only the name can show that the entry now means something else.
        var moved = current.Values.FirstOrDefault(other => other.Scope == wire.Scope && other.Name == name);
        return change + (moved is not null
            ? $"'{name}' is now '{moved.Key}', so existing data would be read into the wrong place. Restore the contract"
            : $"If you only renamed it, write '{wire.BaselineLine}' in {serializer}{ShippedWireBaselineSuffix}. Otherwise existing data would be read into the wrong place, so restore the contract");
    }

    private static Location WireSourceLocation(LocationKey source, LocationBag locations) =>
        locations.TryGetLocation(source, out var location) ? location.ToLocation() : Location.None;
}
