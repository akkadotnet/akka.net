//-----------------------------------------------------------------------
// <copyright file="ModuleSerializers.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using Akka.Actor;

namespace Akka.Serialization
{
    /// <summary>
    /// INTERNAL API. The serializers, bindings and ids of a first-party module, so <see cref="Serialization"/> can
    /// register them without <see cref="Type.GetType(string)"/> and without any HOCON row. <see cref="Create"/> has the same shape as
    /// <see cref="SerializationSetup.CreateSerializers"/>; unlike a <see cref="SerializationSetup"/>, every entry here
    /// is registered as a default as soon as the module loads - HOCON can still override an alias or a binding, and
    /// a <see cref="SerializationSetup"/> wins over both.
    /// </summary>
    internal abstract class ModuleSerializers
    {
        public abstract ImmutableHashSet<SerializerDetails> Create(ExtendedActorSystem system);

        /// <summary>
        /// Additional exact serializer types whose configured names resolve to an existing table alias.
        /// A native replacement can preserve a public legacy class without changing its inheritance or
        /// requiring dynamic type loading for copied configuration. This does not match subclasses.
        /// </summary>
        public virtual ImmutableDictionary<Type, string> SerializerTypeAliases => ImmutableDictionary<Type, string>.Empty;

        /// <summary>
        /// The legacy row each of this module's V2 rows supersedes, as V2 alias to legacy alias - for example
        /// <c>["reliable-delivery-v2"] = "reliable-delivery"</c>. Both rows must come from <see cref="Create"/>, and the
        /// V2 row ships read-only (empty <see cref="SerializerDetails.UseFor"/>). When the Serialization V2 switch
        /// (<c>akka.actor.serialization-v2</c>) is on, the V2 row takes over the
        /// legacy row's default bindings; when it is off, nothing moves. Both ids stay registered either way.
        /// </summary>
        public virtual ImmutableDictionary<string, string> Supersedes => ImmutableDictionary<string, string>.Empty;

        /// <summary>
        /// Messages of this module that have no serializer of their own. When nothing binds them they use the
        /// <see cref="object"/> serializer, even if <c>allow-unregistered-types</c> is off.
        /// </summary>
        public virtual ImmutableHashSet<Type> ObjectSerializerTypes => ImmutableHashSet<Type>.Empty;

        /// <summary>
        /// Types bound by a superseded legacy row that stay bound to it when the Serialization V2 switch is on, because
        /// the V2 row cannot write them. Every other type of a superseded row moves to its V2 row. Ignored when the
        /// switch is off, and for types no superseded row binds.
        /// </summary>
        public virtual ImmutableHashSet<Type> KeptOnLegacy => ImmutableHashSet<Type>.Empty;
    }

    /// <summary>
    /// INTERNAL API. A module's serializers, built and indexed by stripped full name for strict matching.
    /// </summary>
    internal sealed class LoadedModule
    {
        private readonly Dictionary<string, (SerializerDetails Details, string? Assembly, bool IsAkka)> _serializers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (Type Type, string? Assembly, bool IsAkka)> _boundTypes = new(StringComparer.Ordinal);

        // V2 row -> the legacy row it supersedes, and the reverse, both by alias
        private readonly Dictionary<string, SerializerDetails> _supersededBy = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SerializerDetails> _supersedes = new(StringComparer.Ordinal);

        private readonly ImmutableHashSet<Type> _keptOnLegacy;

        /// <summary>Types of a superseded row that stay on the legacy row when the V2 switch is on.</summary>
        internal ImmutableHashSet<Type> KeptOnLegacy => _keptOnLegacy;

        /// <summary>Every row <see cref="ModuleSerializers.Create"/> returned, for registering the module's defaults.</summary>
        internal ImmutableHashSet<SerializerDetails> Details { get; }

        /// <summary>Each V2 row with the legacy row it supersedes, as <see cref="ModuleSerializers.Supersedes"/> declared them.</summary>
        internal List<(SerializerDetails V2, SerializerDetails Legacy)> Takeovers { get; } = new();

        private LoadedModule(ImmutableHashSet<SerializerDetails> details, ImmutableDictionary<string, string> supersedes,
            ImmutableDictionary<Type, string> serializerTypeAliases, ImmutableHashSet<Type> keptOnLegacy, string moduleName)
        {
            Details = details;
            _keptOnLegacy = keptOnLegacy;
            foreach (var entry in details)
            {
                var serializerType = entry.Serializer.GetType();
                _serializers[KeyOf(serializerType)] = (entry, serializerType.Assembly.GetName().Name, IsAkka(serializerType));
                foreach (var type in entry.UseFor)
                    _boundTypes[KeyOf(type)] = (type, type.Assembly.GetName().Name, IsAkka(type));
            }

            foreach (var typeAlias in serializerTypeAliases)
            {
                if (!typeof(Serializer).IsAssignableFrom(typeAlias.Key))
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] declares a serializer type alias for [{typeAlias.Key}], which is not a Serializer.");

                SerializerDetails? target = null;
                foreach (var entry in details)
                {
                    if (!string.Equals(entry.Alias, typeAlias.Value, StringComparison.Ordinal))
                        continue;
                    if (target is not null)
                        throw new InvalidOperationException(
                            $"Module [{moduleName}] maps serializer type [{typeAlias.Key}] to ambiguous alias [{typeAlias.Value}].");
                    target = entry;
                }
                if (target is null)
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] maps serializer type [{typeAlias.Key}] to missing alias [{typeAlias.Value}].");

                var key = KeyOf(typeAlias.Key);
                var assembly = typeAlias.Key.Assembly.GetName().Name;
                if (_serializers.TryGetValue(key, out var existing) &&
                    (!ReferenceEquals(existing.Details, target) || !string.Equals(existing.Assembly, assembly, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] maps serializer type [{typeAlias.Key}] more than once with conflicting targets or assemblies.");
                _serializers[key] = (target, assembly, IsAkka(typeAlias.Key));
            }

            if (supersedes.IsEmpty)
            {
                if (!keptOnLegacy.IsEmpty)
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] keeps types on a legacy row, but declares no superseded row.");
                return;
            }

            var byAlias = new Dictionary<string, SerializerDetails>(StringComparer.Ordinal);
            foreach (var entry in details)
                byAlias[entry.Alias] = entry;

            // a broken declaration is a first-party bug: fail every system that loads the module, so no test run misses it
            foreach (var kv in supersedes)
            {
                if (!byAlias.TryGetValue(kv.Key, out var v2) || !byAlias.TryGetValue(kv.Value, out var legacy))
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] declares that [{kv.Key}] supersedes [{kv.Value}], but its table has no row for one of them.");
                // no chains, no self-reference, and one V2 row per legacy row
                if (supersedes.ContainsKey(kv.Value) || _supersededBy.ContainsKey(kv.Value))
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] declares that [{kv.Key}] supersedes [{kv.Value}], but [{kv.Value}] is a V2 row itself or is already superseded.");
                if (!v2.UseFor.IsEmpty)
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] declares that [{kv.Key}] supersedes [{kv.Value}], but [{kv.Key}] binds types of its own; a V2 row ships read-only.");

                _supersedes[kv.Key] = legacy;
                _supersededBy[kv.Value] = v2;
                Takeovers.Add((v2, legacy));
            }

            if (keptOnLegacy.IsEmpty)
                return;

            // a kept type must be one a superseded row binds, and must not overlap a type that moves: the V2 row would
            // resolve either of them for it, whichever the serializer map finds first
            var superseded = Takeovers.SelectMany(t => t.Legacy.UseFor).ToImmutableHashSet();
            var moved = superseded.Except(keptOnLegacy);
            foreach (var kept in keptOnLegacy)
            {
                if (!superseded.Contains(kept))
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] keeps [{kept}] on a legacy row, but no superseded row binds it.");
                var overlap = moved.FirstOrDefault(m => kept.IsAssignableFrom(m) || m.IsAssignableFrom(kept));
                if (overlap is not null)
                    throw new InvalidOperationException(
                        $"Module [{moduleName}] keeps [{kept}] on a legacy row, but it overlaps [{overlap}], which moves to the V2 row.");
            }
        }

        /// <summary>
        /// The types <paramref name="row"/> binds as a module default. With <paramref name="serializationV2"/> off, that is
        /// its own <see cref="SerializerDetails.UseFor"/>. With it on, a superseded legacy row binds only the types the module
        /// keeps on it (<see cref="ModuleSerializers.KeptOnLegacy"/>), and the V2 row that supersedes it binds the rest.
        /// </summary>
        internal ImmutableHashSet<Type> DefaultBindings(SerializerDetails row, bool serializationV2)
        {
            if (!serializationV2)
                return row.UseFor;
            if (_supersededBy.ContainsKey(row.Alias))
                return row.UseFor.Intersect(_keptOnLegacy);
            return _supersedes.TryGetValue(row.Alias, out var legacy) ? row.UseFor.Union(legacy.UseFor.Except(_keptOnLegacy)) : row.UseFor;
        }

        /// <summary>
        /// Builds <paramref name="module"/>'s serializers against <paramref name="system"/>; null when that fails
        /// with a version-skew error, in which case <paramref name="skewError"/> is that exception - the caller
        /// decides whether to surface it.
        /// </summary>
        internal static LoadedModule? TryCreate(ModuleSerializers module, ExtendedActorSystem system, out Exception? skewError)
        {
            try
            {
                skewError = null;
                return new LoadedModule(module.Create(system), module.Supersedes, module.SerializerTypeAliases,
                    module.KeptOnLegacy, module.GetType().FullName ?? module.GetType().Name);
            }
            catch (Exception e) when (ModuleSerializerTable.IsVersionSkew(e))
            {
                // the module, or something its serializers reference, is missing from this build: it counts as absent
                skewError = e;
                return null;
            }
        }

        internal SerializerDetails? FindSerializer(string name, string? assembly)
            => _serializers.TryGetValue(name, out var s) && Accepts(s.Assembly, s.IsAkka, assembly) ? s.Details : null;

        internal Type? FindBoundType(string name, string? assembly)
            => _boundTypes.TryGetValue(name, out var t) && Accepts(t.Assembly, t.IsAkka, assembly) ? t.Type : null;

        private static string KeyOf(Type type) => Akka.Util.TypeExtensions.StripAssemblyIdentity(type.FullName ?? string.Empty);

        private static bool IsAkka(Type type) => type.Assembly == typeof(Serialization).Assembly;

        /// <summary>
        /// What <see cref="Type.GetType(string)"/> called from Akka.dll accepts: a bare name finds Akka.dll and framework
        /// types only; a framework type also matches any framework assembly name; anything else needs its own assembly.
        /// </summary>
        private static bool Accepts(string? actual, bool isAkka, string? assembly)
        {
            if (assembly is null)
                return isAkka || Serialization.FrameworkAssemblyNames.Contains(actual!);

            return Serialization.FrameworkAssemblyNames.Contains(assembly)
                ? Serialization.FrameworkAssemblyNames.Contains(actual!)
                : string.Equals(assembly, actual, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// INTERNAL API. Finds a module's table by assembly simple name, loading it lazily and at most once per table.
    /// </summary>
    internal sealed class ModuleSerializerTable
    {
        /// <summary>The process-wide table behind the public <see cref="Serialization"/> constructor.</summary>
        internal static readonly ModuleSerializerTable Default = new(new Dictionary<string, Func<ModuleSerializers?>>
        {
            // one entry per module, each passing its own literal to Load so the trimmer can see the type
            ["Akka.Remote"] = () => Load("Akka.Remote.Serialization.RemoteSerializers, Akka.Remote"),
            ["Akka.Streams"] = () => Load("Akka.Streams.Serialization.StreamsSerializers, Akka.Streams"),
            ["Akka.Cluster"] = () => Load("Akka.Cluster.Serialization.ClusterSerializers, Akka.Cluster"),
            ["Akka.Cluster.Tools"] = () => Load("Akka.Cluster.Tools.ToolsSerializers, Akka.Cluster.Tools"),
            ["Akka.Cluster.Sharding"] = () => Load("Akka.Cluster.Sharding.Serialization.ShardingSerializers, Akka.Cluster.Sharding"),
            ["Akka.DistributedData"] = () => Load("Akka.DistributedData.Serialization.DistributedDataSerializers, Akka.DistributedData"),
            ["Akka.Cluster.Metrics"] = () => Load("Akka.Cluster.Metrics.Serialization.MetricsSerializers, Akka.Cluster.Metrics"),
            ["Akka.Persistence"] = () => Load("Akka.Persistence.Serialization.PersistenceSerializers, Akka.Persistence"),
        });

        private readonly Dictionary<string, Func<ModuleSerializers?>> _modules;
        private readonly ConcurrentDictionary<string, ModuleSerializers?> _loaded = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Exception> _loadErrors = new(StringComparer.OrdinalIgnoreCase);

        internal ModuleSerializerTable(IDictionary<string, Func<ModuleSerializers?>> modules)
            => _modules = new Dictionary<string, Func<ModuleSerializers?>>(modules, StringComparer.OrdinalIgnoreCase);

        /// <summary>The assembly names of every module this table knows about, loaded or not.</summary>
        internal IEnumerable<string> AssemblyNames => _modules.Keys;

        /// <summary>The module shipped as <paramref name="assembly"/>; null when it is not a known module or fails to load.</summary>
        internal ModuleSerializers? ForAssembly(string assembly)
        {
            if (!_modules.TryGetValue(assembly, out var load))
                return null;

            // a race can load a module twice; the copies are equivalent and only one is kept
            return _loaded.GetOrAdd(assembly, _ => TryLoad(assembly, load));
        }

        /// <summary>
        /// The version-skew error that stopped <paramref name="assembly"/>'s table from loading, or null when it loaded
        /// or simply is not deployed - an absent module is not an error, a broken one is.
        /// </summary>
        internal Exception? LoadError(string assembly) => _loadErrors.TryGetValue(assembly, out var error) ? error : null;

        private ModuleSerializers? TryLoad(string assembly, Func<ModuleSerializers?> load)
        {
            try
            {
                return load();
            }
            catch (Exception e) when (IsVersionSkew(e))
            {
                // the module's table is missing from this build: the module counts as absent, and the caller
                // can ask LoadError why
                _loadErrors[assembly] = e;
                return null;
            }
        }

        internal static bool IsVersionSkew(Exception e)
        {
            while (e is TargetInvocationException or TypeInitializationException && e.InnerException is { } inner)
                e = inner;
            return e is TypeLoadException or MissingMemberException or FileNotFoundException or FileLoadException;
        }

        /// <summary>Loads a module's table. Pass a literal: the annotation lets the trimmer keep that type and its constructor.</summary>
        internal static ModuleSerializers? Load(
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] string typeName)
        {
            var type = Type.GetType(typeName);
            return type is null ? null : (ModuleSerializers?)Activator.CreateInstance(type);
        }
    }
}
