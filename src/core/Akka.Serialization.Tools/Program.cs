//-----------------------------------------------------------------------
// <copyright file="Program.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using static Akka.Serialization.Tools.WireProject;

namespace Akka.Serialization.Tools;

internal static class Program
{
    private const string Usage = """
        dotnet akka-wire <command> [project.csproj] [--serializer ID] [--framework TFM] [--configuration NAME] [--dry-run]
                          [--all] [--against DIRECTORY]

        describe  Show the resolved wire contracts, including untracked serializers.
        init      Start tracking one serializer in WireContracts/.
        check     Fail if tracked contracts differ from the current wire format.
        update    Refresh Unshipped, and the names of renamed nested types and enums in
                  Shipped. Fails if a shipped entry changed, even by a renamed field.
        promote   Move reviewed entries from Unshipped into Shipped at release.
        migrate   Rewrite every baseline from 1.6.0-rc.2, which repeats nested types and
                  enums at each use, so that each is recorded once. Keeps every shipped entry.

        Run from a project directory or pass a .csproj path. Restore the project and
        build its dependencies first. The default configuration is Release.
        Every target framework must have the same contract. Use --framework to inspect one.
        Specify a numeric --serializer ID to limit the command to one serializer.
        Use check --all to require a baseline for every generated serializer in the project.
        For CI, check --against DIRECTORY also verifies every previously shipped
        serializer against a trusted WireContracts directory from a prior release.
        Pass --dry-run to init, update, promote or migrate to preview changes without writing.
        """;

    private static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            return await ExecuteAsync(args, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("Wire inspection canceled.");
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static async Task<int> ExecuteAsync(string[] args, CancellationToken token)
    {
        if (args is [] or ["--help" or "-h"] or [_, "--help" or "-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        var command = args[0];
        if (command is not ("init" or "describe" or "check" or "update" or "promote" or "migrate"))
            throw new ArgumentException(Usage);

        string? path = null;
        string? selector = null;
        string? framework = null;
        string? against = null;
        string? configuration = null;
        var preview = false;
        var requireAll = false;
        for (var i = 1; i < args.Length; i++)
        {
            var argument = args[i];
            if (argument == "--dry-run" && !preview && command is "init" or "update" or "promote" or "migrate")
                preview = true;
            else if (argument == "--serializer" && selector is null)
            {
                if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                    throw new ArgumentException("--serializer requires a positive integer ID.");
                selector = id.ToString(CultureInfo.InvariantCulture);
            }
            else if (argument == "--all" && command == "check" && !requireAll)
                requireAll = true;
            else if (argument == "--against" && command == "check" && against is null)
                against = Path.GetFullPath(Value());
            else if (argument == "--framework" && framework is null)
                framework = Value();
            else if (argument == "--configuration" && configuration is null)
            {
                configuration = Value();
                if (configuration.IndexOfAny([';', ',', '%', '\r', '\n']) >= 0)
                    throw new ArgumentException("Specify a single build configuration.");
            }
            else if (path is null && argument.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                path = argument;
            else
                throw new ArgumentException($"Unexpected argument '{argument}'.{Environment.NewLine}{Usage}");

            string Value() => ++i < args.Length && !string.IsNullOrWhiteSpace(args[i]) && !args[i].StartsWith('-')
                ? args[i] : throw new ArgumentException($"{argument} requires a value.");
        }

        if (against is not null && selector is not null)
            throw new ArgumentException("--against checks every shipped serializer. Omit --serializer.");
        if (requireAll && selector is not null)
            throw new ArgumentException("--all checks every serializer. Omit --serializer.");
        if (command == "migrate" && selector is not null)
            throw new ArgumentException("migrate rewrites every tracked serializer. Omit --serializer.");

        if (path is null)
        {
            var candidates = Directory.GetFiles(".", "*.csproj");
            if (candidates.Length != 1)
                throw new ArgumentException("Pass a .csproj path or run from a directory containing exactly one C# project.");
            path = candidates[0];
        }

        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Project '{path}' does not exist.");
        configuration ??= "Release";
        var targets = await FrameworksAsync(path, framework, configuration, token);
        IReadOnlyList<BaselineChange>? changes = null;
        IReadOnlyList<Input> originals = [];
        foreach (var target in targets)
        {
            if (targets.Length > 1)
                Console.WriteLine($"[{target}]");
            var project = await LoadAsync(path, target, configuration, token);
            var proposed = PrepareChanges(project, Path.GetDirectoryName(path)!, command, selector, token, against, requireAll);

            // All frameworks share the same files. Even a dry run must check each target
            // before publishing the first target's proposed contract.
            if (changes is null)
            {
                changes = proposed;
                originals = project.Baselines;
            }
            else if (!changes.Select(c => (c.After.Path, c.After.Content))
                         .SequenceEqual(proposed.Select(c => (c.After.Path, c.After.Content))))
            {
                throw new InvalidOperationException($"Wire baseline changes differ between {targets[0]} and {target}.");
            }
        }

        if (changes is { Count: > 0 })
            BaselineChange.Apply(changes, originals, preview, token);
        return 0;
    }

    internal static IReadOnlyList<BaselineChange> PrepareChanges(WireProject project, string root, string command,
        string? selector, CancellationToken token, string? against = null, bool requireAll = false)
    {
        token.ThrowIfCancellationRequested();
        var filter = selector ?? (requireAll || command is "describe" or "init" ? "*" : "tracked");
        var request = new Input("Akka.WireFormat.Inspect", command == "migrate" ? "migrate:" + filter : filter);
        var diagnostics = project.Run(project.Baselines.Append(request), token);
        var snapshots = diagnostics.Where(d => d.Id == "AKKASG064")
            .Select(d => d.Properties).OrderBy(p => p["serializer"], StringComparer.Ordinal).ToArray();
        if (snapshots.Length == 0)
            throw new InvalidOperationException(selector is null
                ? "No matching wire contracts. Check the generator version or run dotnet akka-wire init."
                : $"No wire contract for serializer ID {selector}. Run dotnet akka-wire describe to list the available IDs.");
        if (command == "init" && snapshots.Length > 1)
            throw new ArgumentException("Select a serializer with --serializer ID. Run describe to see the available IDs.");

        // Ignore unrelated pending additions only for a targeted command. Broken shipped
        // contracts and malformed pairs anywhere in the project always fail in Run.
        var selectedName = selector is null ? null : snapshots.Single()["serializer"];
        void Validate(IEnumerable<Diagnostic> results) => FailOnErrors(results.Where(d =>
            d.Id != "AKKASG062" || selectedName is null ||
            !d.Properties.TryGetValue("serializer", out var name) || name == selectedName));

        if (command is "check" or "promote" or "init" or "migrate")
            Validate(diagnostics);
        foreach (var rename in diagnostics.Where(d => d.Id == "AKKASG065"))
            Console.WriteLine(rename.GetMessage(CultureInfo.InvariantCulture));

        var changes = new List<BaselineChange>();
        var files = project.Baselines.ToDictionary(file => Path.GetFileName(file.Path), StringComparer.Ordinal);
        foreach (var snapshot in snapshots)
        {
            var name = snapshot["serializer"]!;
            var schema = snapshot["schema"]!;
            Console.WriteLine($"{name} (ID {snapshot["id"]})");
            if (command == "describe")
            {
                Console.Write(schema);
                continue;
            }

            // The generator has already checked pairing and every shipped entry.
            var prefix = name + ".WireFormat.";
            var shipped = files.GetValueOrDefault(prefix + "Shipped.txt");
            if (shipped is null)
            {
                if (command != "init")
                    throw new InvalidOperationException($"Serializer '{name}' is untracked. Run dotnet akka-wire init --serializer {snapshot["id"]} first.");
                if (!project.CanInitialize)
                    throw new InvalidOperationException("WireContracts is not enabled. Reference the Akka.Serialization.V2 package " +
                        "or import Akka.Serialization.V2.targets before running init.");
                var path = Path.Combine(root, "WireContracts", prefix);
                changes.Add(new BaselineChange(null, new Input(path + "Shipped.txt", "")));
                changes.Add(new BaselineChange(null, new Input(path + "Unshipped.txt", schema)));
                continue;
            }

            // The generator supplies new Shipped rows after a migration or a rename, and the rows still pending.
            var pending = files[prefix + "Unshipped.txt"];
            var refreshed = snapshot.GetValueOrDefault("shipped");
            if (command is "migrate" or "update")
            {
                foreach (var (file, rows) in new[] { (shipped, refreshed), (pending, snapshot.GetValueOrDefault("unshipped")) })
                {
                    if (rows is not null && !Rows(rows).SequenceEqual(Rows(file.Content)))
                        changes.Add(ReplaceRows(file, Rows(rows)));
                }
            }
            else if (command == "promote" && (Rows(pending.Content).Any() || refreshed is not null))
            {
                changes.Add(ReplaceRows(shipped, Rows(schema)));
                changes.Add(ReplaceRows(pending, []));
            }
        }

        if ((filter == "tracked" || requireAll) && snapshots.Length * 2 != project.Baselines.Count)
            throw new InvalidOperationException("Could not inspect every tracked serializer. Check the baseline file names and generator version.");
        if (command == "describe")
            return changes;
        if (against is not null)
            CheckRelease(project, against, snapshots, token);
        if (changes.Count == 0)
        {
            Console.WriteLine(command == "check" ? "Wire contracts verified." : "No changes.");
            return changes;
        }

        // Validate the complete candidate pair in memory before modifying either file.
        var candidate = project.Baselines.Except(changes.Select(change => change.Before).OfType<Input>())
            .Concat(changes.Select(change => change.After));
        Validate(project.Run(candidate, token));
        foreach (var (before, after) in changes)
        {
            var old = Rows(before?.Content ?? "").ToArray();
            var current = Rows(after.Content).ToArray();
            if (command == "migrate")
            {
                Console.WriteLine($"{Path.GetFileName(after.Path)}: {old.Length} -> {current.Length} entries");
                continue;
            }

            Console.WriteLine(Path.GetFileName(after.Path));
            foreach (var line in old.Except(current))
                Console.WriteLine("- " + line);
            foreach (var line in current.Except(old))
                Console.WriteLine("+ " + line);
        }

        return changes;
    }

    // A build cannot tell whether a developer changed both the code and its baseline.
    // Compare by numeric ID so a CLR rename does not discard the released contract.
    private static void CheckRelease(WireProject project, string directory, IEnumerable<IReadOnlyDictionary<string, string?>> snapshots,
        CancellationToken token)
    {
        const string suffix = ".WireFormat.Shipped.txt";
        static string? Identifier(IEnumerable<string> rows) =>
            rows.FirstOrDefault(row => row.StartsWith("serializer-id = ", StringComparison.Ordinal));

        var current = project.Baselines.Where(file => file.Path.EndsWith(suffix, StringComparison.Ordinal))
            .Select(file => (File: file, Id: Identifier(Rows(file.Content))))
            .Where(item => item.Id is not null)
            .ToDictionary(item => item.Id!, item => item.File, StringComparer.Ordinal);
        var reference = new List<Input>();
        var released = new List<(string Serializer, string[] Rows, Input File)>();
        foreach (var path in Directory.EnumerateFiles(directory, "*" + suffix).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var content = File.ReadAllText(path);
            var rows = Rows(content).ToArray();
            if (rows.Length == 0)
                continue;

            var id = Identifier(rows)
                ?? throw new InvalidOperationException($"Missing serializer-id in '{path}'.");
            if (!current.TryGetValue(id, out var file))
                throw new InvalidOperationException($"Released '{id}' from '{path}' is no longer tracked as shipped.");
            if (PathComparer.Equals(ResolvedPath(file.Path), ResolvedPath(path)))
                throw new ArgumentException("--against requires a separate copy of the released wire baselines.");

            var serializer = Path.GetFileName(file.Path)[..^suffix.Length];
            released.Add((serializer, rows, file));
            var name = Path.Combine(directory, serializer);
            reference.Add(new Input(name + suffix, content));
            reference.Add(new Input(name + ".WireFormat.Unshipped.txt", ""));
        }

        if (reference.Count == 0)
            throw new InvalidOperationException($"No released wire contracts found in '{directory}'.");

        // Compare the code with the release itself, so that editing Shipped cannot hide a change. The generator
        // tells a rename from a swap. AKKASG062 is expected for additions made since the release. A release
        // in the format of 1.6.0-rc.2 is checked as that version did. For each side, the generator names the
        // current rows that its Shipped covers, so a renamed nested type matches under either name.
        IReadOnlyList<Diagnostic> diagnostics;
        try
        {
            diagnostics = project.Run(reference.Append(new Input("Akka.WireFormat.Inspect", "migrate:tracked")), token);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException($"The contract released in '{directory}' has changed.{Environment.NewLine}{error.Message}{Environment.NewLine}" +
                "A renamed field, enum member or message type also fails here, even if Shipped has the new name, " +
                "so that a reviewer can confirm it.", error);
        }

        static Dictionary<string, string[]> Covered(IEnumerable<IReadOnlyDictionary<string, string?>> found) => found
            .Where(p => p.TryGetValue("covered", out var rows) && rows is not null)
            .ToDictionary(p => p["serializer"]!, p => Rows(p["covered"]!).ToArray(), StringComparer.Ordinal);
        var releaseCovers = Covered(diagnostics.Where(d => d.Id == "AKKASG064").Select(d => d.Properties));
        var shippedCovers = Covered(snapshots);
        var missing = released.SelectMany(release => releaseCovers.GetValueOrDefault(release.Serializer, release.Rows)
            .Except(shippedCovers.GetValueOrDefault(release.Serializer, Rows(release.File.Content).ToArray()), StringComparer.Ordinal)).ToList();
        if (missing.Count != 0)
            throw new InvalidOperationException($"Released entries are missing from Shipped:{Environment.NewLine}{string.Join(Environment.NewLine, missing)}");
    }

    private static string ResolvedPath(string path)
    {
        var file = new FileInfo(path);
        var target = file.ResolveLinkTarget(true) ?? file;
        var parent = new DirectoryInfo(Path.GetDirectoryName(target.FullName)!);
        return Path.Combine((parent.ResolveLinkTarget(true) ?? parent).FullName, target.Name);
    }

    // Read exactly the same line boundaries as the Roslyn baseline parser.
    private static IEnumerable<string> Lines(string text) =>
        SourceText.From(text).Lines.Select(line => line.ToString().Trim()).Where(line => line.Length > 0);

    private static IEnumerable<string> Rows(string text) => Lines(text).Where(line => !line.StartsWith('#'));

    private static BaselineChange ReplaceRows(Input file, IEnumerable<string> rows)
    {
        var comments = Lines(file.Content).Where(line => line.StartsWith('#'));
        var content = string.Concat(comments.Concat(rows).Select(line => line + "\n"));
        return new BaselineChange(file, new Input(file.Path, content));
    }
}
