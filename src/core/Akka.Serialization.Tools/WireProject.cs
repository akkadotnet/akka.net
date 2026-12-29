//-----------------------------------------------------------------------
// <copyright file="WireProject.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Akka.Serialization.Tools;

internal sealed class WireProject(CSharpCompilation compilation, GeneratorDriver driver,
    IReadOnlyList<WireProject.Input> baselines, bool canInitialize = true)
{
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal bool CanInitialize { get; } = canInitialize;
    internal IReadOnlyList<Input> Baselines => baselines;

    internal sealed class Input(string path, string text) : AdditionalText
    {
        public override string Path => path;
        public string Content => text;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }

    // Ask the SDK for the same sources, symbols, nullable settings and references used by Csc.
    // Skip the consuming compiler so that AKKASG062 from the previous build cannot block update.
    internal static async Task<WireProject> LoadAsync(string project, string target, string configuration, CancellationToken token)
    {
        var root = Path.GetDirectoryName(project)!;
        using var document = await QueryAsync(project, configuration,
        [
            "-p:TargetFramework=" + target, "-t:Compile", "-p:BuildProjectReferences=false",
            "-p:SkipCompilerExecution=true", "-p:ProvideCommandLineArgs=true",
            "-p:NonExistentFile=" + Path.GetRandomFileName(), "-getItem:CscCommandLineArgs",
            "-getProperty:AkkaWireContractsEnabled"
        ], token);
        var json = document.RootElement;
        var enabled = bool.TryParse(json.GetProperty("Properties").GetProperty("AkkaWireContractsEnabled").GetString(),
            out var wired) && wired;
        var arguments = json.GetProperty("Items").GetProperty("CscCommandLineArgs").EnumerateArray()
            .Select(item => item.GetProperty("Identity").GetString()!).ToArray();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var parsed = CSharpCommandLineParser.Default.Parse(arguments, root, sdkDirectory: null);
        FailOnErrors(parsed.Errors);

        var trees = parsed.SourceFiles.Select(source =>
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(source.Path);
            var text = SourceText.From(stream, parsed.Encoding, parsed.ChecksumAlgorithm);
            return CSharpSyntaxTree.ParseText(text, parsed.ParseOptions, source.Path, cancellationToken: token);
        });
        var references = parsed.MetadataReferences.Select(reference =>
            MetadataReference.CreateFromFile(Path.GetFullPath(reference.Reference, root), reference.Properties));
        var compilation = CSharpCompilation.Create(parsed.CompilationName, trees, references, parsed.CompilationOptions);
        var files = parsed.AdditionalFiles.Where(file => IsBaseline(file.Path))
            .Select(file => new Input(file.Path, File.ReadAllText(file.Path))).ToArray();
        CheckAdditionalFiles(root, files);
        var otherFiles = parsed.AdditionalFiles.Where(file => !IsBaseline(file.Path)).Select(file => file.Path);
        return new WireProject(compilation, ProjectGenerators.Create(parsed, otherFiles), files, enabled);
    }

    // An outer multi-targeting build has no Csc inputs, so each framework is loaded separately.
    internal static async Task<string[]> FrameworksAsync(string project, string? requested, string configuration, CancellationToken token)
    {
        using var evaluation = await QueryAsync(project, configuration,
            ["-getProperty:TargetFramework,TargetFrameworks"], token);
        var properties = evaluation.RootElement.GetProperty("Properties");
        return SelectFrameworks(properties.GetProperty("TargetFramework").GetString()!,
            properties.GetProperty("TargetFrameworks").GetString()!, requested);
    }

    internal static string[] SelectFrameworks(string target, string targets, string? requested)
    {
        var choices = string.IsNullOrWhiteSpace(targets)
            ? [target]
            : targets.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (choices.Length == 0 || string.IsNullOrWhiteSpace(choices[0]))
            throw new InvalidOperationException("The project does not declare a target framework.");
        if (requested is null)
            return choices;

        return choices.FirstOrDefault(t => t.Equals(requested, StringComparison.OrdinalIgnoreCase)) is { } choice ? [choice]
            : throw new ArgumentException($"The project does not target '{requested}'. Available frameworks: {string.Join(", ", choices)}.");
    }

    private static async Task<JsonDocument> QueryAsync(string project, string configuration, string[] arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var output = Path.GetTempFileName();
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Path.GetDirectoryName(project)!,
                UseShellExecute = false,
                ArgumentList =
                {
                    "msbuild", project, "-nologo", "-p:Configuration=" + configuration, "-getResultOutputFile:" + output
                }
            }
        };

        try
        {
            foreach (var argument in arguments)
                process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            try
            {
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                throw;
            }

            if (process.ExitCode != 0)
                throw new InvalidOperationException($"MSBuild failed for '{project}'. Restore the project and build its {configuration} dependencies first.");

            return JsonDocument.Parse(await File.ReadAllTextAsync(output, token));
        }
        finally
        {
            File.Delete(output);
        }
    }

    internal static void CheckAdditionalFiles(string root, IReadOnlyList<Input> files)
    {
        var directory = Path.Combine(root, "WireContracts");
        if (!Directory.Exists(directory))
            return;

        // Checking a subset of the files on disk would give false assurance if the targets
        // file is missing, or a project removes a serializer's files from AdditionalFiles.
        var paths = files.Select(f => f.Path).ToHashSet(PathComparer);
        foreach (var path in Directory.EnumerateFiles(directory).Where(p => IsBaseline(p, StringComparison.OrdinalIgnoreCase)))
        {
            if (!paths.Contains(path))
                throw new InvalidOperationException($"'{path}' is missing from the compiler's AdditionalFiles. " +
                    "Check the file name and the Akka.Serialization.V2.targets import.");
        }
    }

    private static bool IsBaseline(string path, StringComparison comparison = StringComparison.Ordinal) =>
        path.EndsWith(".WireFormat.Shipped.txt", comparison) ||
        path.EndsWith(".WireFormat.Unshipped.txt", comparison);

    internal IReadOnlyList<Diagnostic> Run(IEnumerable<Input> files, CancellationToken token)
    {
        var run = driver.AddAdditionalTexts(files.ToImmutableArray<AdditionalText>())
            .RunGeneratorsAndUpdateCompilation(compilation, out var result, out var diagnostics, token);
        foreach (var output in run.GetRunResult().Results)
        {
            if (output.Exception is { } failure)
                throw new InvalidOperationException($"Source generation failed: {failure.Message}", failure);
        }
        FailOnErrors(diagnostics.Where(d => d.Id != "AKKASG062"));
        FailOnErrors(result.GetDiagnostics(token));
        return diagnostics;
    }

    internal static void FailOnErrors(IEnumerable<Diagnostic> diagnostics)
    {
        // The build decides which warnings are errors. It also honors #pragma and .editorconfig, which this
        // compilation does not, so only a real error can stop the inspection.
        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error && !d.IsWarningAsError).Select(d => d.ToString()).ToArray();
        if (errors.Length != 0)
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors.Length <= 10
                ? errors : errors.Take(10).Append($"... and {errors.Length - 10} more errors")));
    }
}
