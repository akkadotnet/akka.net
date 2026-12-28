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
                          [--against DIRECTORY]

        describe  Show the resolved wire contracts, including untracked serializers.
        init      Start tracking one serializer in WireContracts/.
        check     Fail if tracked contracts differ from the current wire format.
        update    Refresh Unshipped without changing Shipped.
        promote   Move reviewed entries from Unshipped into Shipped at release.

        Run from a project directory or pass a .csproj path. Restore the project and
        build its dependencies first. The default configuration is Release.
        For multi-target projects select one declared framework with --framework.
        Specify a numeric --serializer ID to limit the command to one serializer.
        For CI, check --against DIRECTORY also verifies every previously shipped
        serializer against a trusted WireContracts directory from a prior release.
        Pass --dry-run to init, update or promote to preview changes without writing.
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
        if (command is not ("init" or "describe" or "check" or "update" or "promote"))
            throw new ArgumentException(Usage);

        string? path = null;
        string? selector = null;
        string? framework = null;
        string? against = null;
        string? configuration = null;
        var preview = false;
        for (var i = 1; i < args.Length; i++)
        {
            var argument = args[i];
            if (argument == "--dry-run" && !preview && command is "init" or "update" or "promote")
                preview = true;
            else if (argument == "--serializer" && selector is null)
            {
                if (!int.TryParse(Value(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
                    throw new ArgumentException("--serializer requires a positive integer ID.");
                selector = id.ToString(CultureInfo.InvariantCulture);
            }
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
        var project = await LoadAsync(path, framework, configuration ?? "Release", token);
        return Apply(project, Path.GetDirectoryName(path)!, command, selector, preview, token, against);
    }

    internal static int Apply(WireProject project, string root, string command, string? selector, bool preview,
        CancellationToken token, string? against = null)
    {
        token.ThrowIfCancellationRequested();
        var filter = selector ?? (command is "describe" or "init" ? "*" : "tracked");
        var request = new Input("Akka.WireFormat.Inspect", filter);
        var diagnostics = project.Run(project.Baselines.Append(request), token);
        var snapshots = diagnostics.Where(d => d.Id == "AKKASG064")
            .Select(d => d.Properties).OrderBy(p => p["serializer"], StringComparer.Ordinal).ToArray();
        if (snapshots.Length == 0)
            throw new InvalidOperationException(selector is null
                ? "No matching wire contracts. Check the generator version or run dotnet akka-wire init."
                : $"No wire contract for serializer ID {selector}. Run dotnet akka-wire describe to list the available IDs.");
        if (filter == "tracked" && snapshots.Length * 2 != project.Baselines.Count)
            throw new InvalidOperationException("Could not inspect every tracked serializer. Check the baseline file names and generator version.");
        if (command == "init" && snapshots.Length > 1)
            throw new ArgumentException("Select a serializer with --serializer ID. Run describe to see the available IDs.");

        // Ignore unrelated pending additions only for a targeted command. Broken shipped
        // contracts and malformed pairs anywhere in the project always fail in Run.
        var selectedName = selector is null ? null : snapshots.Single()["serializer"];
        void Validate(IEnumerable<Diagnostic> results) => FailOnErrors(results.Where(d =>
            d.Id != "AKKASG062" || selectedName is null ||
            !d.Properties.TryGetValue("serializer", out var name) || name == selectedName));

        if (command is "check" or "promote" or "init")
            Validate(diagnostics);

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
                    throw new InvalidOperationException("This serializer is untracked. Run init first.");
                if (!project.CanInitialize)
                    throw new InvalidOperationException("WireContracts is not enabled. Reference the Akka.Serialization.V2 package " +
                        "or import Akka.Serialization.V2.targets before running init.");
                var path = Path.Combine(root, "WireContracts", prefix);
                changes.Add(new BaselineChange(null, new Input(path + "Shipped.txt", "")));
                changes.Add(new BaselineChange(null, new Input(path + "Unshipped.txt", schema)));
                continue;
            }

            var pending = files[prefix + "Unshipped.txt"];
            if (command == "update")
            {
                var additions = Rows(schema).Except(Rows(shipped.Content), StringComparer.Ordinal).ToArray();
                if (!additions.SequenceEqual(Rows(pending.Content)))
                    changes.Add(ReplaceRows(pending, additions));
            }
            else if (command == "promote" && Rows(pending.Content).Any())
            {
                changes.Add(ReplaceRows(shipped, Rows(schema)));
                changes.Add(ReplaceRows(pending, []));
            }
        }

        if (command == "describe")
            return 0;
        if (against is not null)
            CheckRelease(project, against, token);
        if (changes.Count == 0)
        {
            Console.WriteLine(command == "check" ? "Wire contracts verified." : "No changes.");
            return 0;
        }

        // Validate the complete candidate pair in memory before modifying either file.
        var candidate = project.Baselines.Except(changes.Select(change => change.Before).OfType<Input>())
            .Concat(changes.Select(change => change.After));
        Validate(project.Run(candidate, token));
        foreach (var (before, after) in changes)
        {
            var old = Rows(before?.Content ?? "").ToArray();
            var current = Rows(after.Content).ToArray();
            Console.WriteLine(Path.GetFileName(after.Path));
            foreach (var line in old.Except(current))
                Console.WriteLine("- " + line);
            foreach (var line in current.Except(old))
                Console.WriteLine("+ " + line);
        }

        BaselineChange.Apply(changes, project.Baselines, preview, token);
        return 0;
    }

    // A build cannot tell whether a developer changed both the code and its baseline.
    // Compare by numeric ID so a CLR rename does not discard the released contract.
    private static void CheckRelease(WireProject project, string directory, CancellationToken token)
    {
        const string suffix = ".WireFormat.Shipped.txt";
        static string? Identifier(IEnumerable<string> rows) =>
            rows.FirstOrDefault(row => row.StartsWith("serializer-id = ", StringComparison.Ordinal));

        var current = project.Baselines.Where(file => file.Path.EndsWith(suffix, StringComparison.Ordinal))
            .Select(file => (File: file, Id: Identifier(Rows(file.Content))))
            .Where(item => item.Id is not null)
            .ToDictionary(item => item.Id!, item => item.File, StringComparer.Ordinal);
        var reference = new List<Input>();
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

            var removed = rows.Except(Rows(file.Content), StringComparer.Ordinal).FirstOrDefault();
            if (removed is not null)
                throw new InvalidOperationException($"Released entry '{removed}' from '{path}' is missing or changed in '{file.Path}'.");

            reference.Add(new Input(file.Path, content));
            reference.Add(new Input(file.Path[..^suffix.Length] + ".WireFormat.Unshipped.txt", ""));
        }

        if (reference.Count == 0)
            throw new InvalidOperationException($"No released wire contracts found in '{directory}'.");

        // Reuse the generator to reject required fields inserted directly into Shipped.
        // AKKASG062 is expected for compatible additions relative to this older release.
        project.Run(reference, token);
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
