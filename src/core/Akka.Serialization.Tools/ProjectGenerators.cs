//-----------------------------------------------------------------------
// <copyright file="ProjectGenerators.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Akka.Serialization.Tools;

// Replay the project's generators together, as Csc does. Running just the Akka generator
// would reject valid projects with e.g. GeneratedRegex or JSON source-generated contexts.
internal static class ProjectGenerators
{
    internal static GeneratorDriver Create(CSharpCommandLineArguments arguments, IEnumerable<string> files)
    {
        var loader = new Loader();
        var references = arguments.ResolveAnalyzerReferences(loader).DistinctBy(r => r.FullPath, WireProject.PathComparer).ToArray();
        if (references.Count(r => Path.GetFileName(r.FullPath) == "Akka.Serialization.V2.Generators.dll") != 1)
            throw new InvalidOperationException("Expected one Akka.Serialization.V2 generator. Restore the project and build its dependencies first.");

        var generators = new List<ISourceGenerator>();
        foreach (var reference in references)
        {
            if (reference is not AnalyzerFileReference assembly)
                throw new InvalidOperationException($"Cannot resolve analyzer '{reference.Display}'. Restore the project and build its dependencies first.");
            assembly.AnalyzerLoadFailed += (_, failure) =>
                throw new InvalidOperationException($"Cannot load generator from '{assembly.FullPath}': {failure.Message}");
            generators.AddRange(assembly.GetGenerators(LanguageNames.CSharp));
        }

        var configs = arguments.AnalyzerConfigPaths.Select(path =>
            AnalyzerConfig.Parse(File.ReadAllText(path), path)).ToArray();
        return CSharpGeneratorDriver.Create(generators, files.Select(path => new FileInput(path)),
            arguments.ParseOptions, new Configs(AnalyzerConfigSet.Create(configs)));
    }

    private sealed class FileInput(string path) : AdditionalText
    {
        public override string Path => path;
        public override SourceText? GetText(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                return null;
            using var stream = File.OpenRead(path);
            return SourceText.From(stream);
        }
    }

    private sealed class Configs(AnalyzerConfigSet configs) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(configs.GlobalConfigOptions.AnalyzerOptions);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => ForPath(tree.FilePath);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => ForPath(textFile.Path);
        private Options ForPath(string path) => new(configs.GetOptionsForSourcePath(path).AnalyzerOptions);
    }

    private sealed class Options(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override IEnumerable<string> Keys => values.Keys;
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
            => values.TryGetValue(key, out value);
    }

    // Two generator packages can carry different versions of the same helper assembly.
    // Keep their dependencies local to the analyzer directory, as the compiler does.
    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        private readonly Dictionary<string, DirectoryContext> _directories = new(WireProject.PathComparer);

        public void AddDependencyLocation(string fullPath)
        {
            var folder = Path.GetDirectoryName(fullPath)!;
            if (!_directories.TryGetValue(folder, out var context))
                _directories.Add(folder, context = new DirectoryContext());
            context.Paths.TryAdd(Path.GetFileNameWithoutExtension(fullPath), fullPath);
        }

        public Assembly LoadFromPath(string fullPath) =>
            _directories[Path.GetDirectoryName(fullPath)!].LoadFromAssemblyPath(fullPath);

        private sealed class DirectoryContext : AssemblyLoadContext
        {
            public Dictionary<string, string> Paths { get; } = new(StringComparer.OrdinalIgnoreCase);
            protected override Assembly? Load(AssemblyName name) =>
                name.Name is { } key && Paths.TryGetValue(key, out var path) ? LoadFromAssemblyPath(path) : null;
        }
    }
}
