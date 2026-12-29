//-----------------------------------------------------------------------
// <copyright file="Serialization.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Text;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Annotations;
using Akka.Util;
using Akka.Util.Internal;
using Akka.Util.Reflection;
using Akka.Configuration;
using Akka.Event;

namespace Akka.Serialization
{
    /// <summary>
    /// INTERNAL API.
    /// 
    /// Serialization information needed for serializing local actor refs.
    /// </summary>
    [InternalApi]
    public sealed class Information : IEquatable<Information>
    {
        public Information(Address address, ActorSystem system)
        {
            Address = address;
            System = system;
        }

        public Address Address { get; }

        public ActorSystem System { get; }

        public bool Equals(Information other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Address.Equals(other.Address);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((Information)obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (Address.GetHashCode() * 397);
            }
        }

        public static bool operator ==(Information left, Information right)
        {
            return Equals(left, right);
        }

        public static bool operator !=(Information left, Information right)
        {
            return !Equals(left, right);
        }
    }

#nullable enable
    /// <summary>
    /// What <see cref="Serialization.Serialize(object, IBufferWriter{byte}, string)"/> wrote. Store the serializer id and
    /// manifest next to the bytes: <see cref="Serialization.Deserialize(ReadOnlySequence{byte}, int, string)"/> needs both.
    /// </summary>
    public readonly struct SerializedPayloadMetadata
    {
        private readonly string? _manifest;

        internal SerializedPayloadMetadata(int serializerId, string? manifest, int bytesWritten)
        {
            SerializerId = serializerId;
            _manifest = manifest;
            BytesWritten = bytesWritten;
        }

        /// <summary>The <see cref="Serializer.Identifier"/> of the serializer that wrote the payload.</summary>
        public int SerializerId { get; }

        /// <summary>The serializer's manifest for the payload. Empty when the serializer has none, never null.</summary>
        public string Manifest => _manifest ?? string.Empty;

        /// <summary>The number of bytes appended to the writer.</summary>
        public int BytesWritten { get; }
    }
#nullable restore

    /// <summary>
    /// The serialization system used by Akka.NET to serialize and deserialize objects
    /// per the <see cref="ActorSystem"/>'s serialization configuration.
    /// </summary>
    public class Serialization
    {
        /// <summary>
        /// Used to determine the manifest for a message, if applicable.
        /// </summary>
        /// <param name="s">The serializer we want to use on the message.</param>
        /// <param name="msg">The message payload.</param>
        /// <returns>A populated string is applicable; <see cref="string.Empty"/> otherwise.</returns>
        /// <remarks>
        /// WARNING: if you change this method it's likely that the DaemonMsgCreateSerializer and other calls will need changes too.
        /// </remarks>
        public static string ManifestFor(SerializerV2 s, object msg)
        {
            var manifest = s.Manifest(msg);
            if (s is not SerializerV1Adapter and not ByteArraySerializer && string.IsNullOrEmpty(manifest))
                throw new SerializationException($"Native SerializerV2 [{s.GetType()}] must return a non-empty manifest for message type [{msg?.GetType()}] unless preserving a legacy serializer ID manifest contract.");
            return manifest;
        }

        /// <summary>
        /// Used to determine the manifest for a legacy serializer, if applicable.
        /// </summary>
        /// <param name="s">The serializer we want to use on the message.</param>
        /// <param name="msg">The message payload.</param>
        /// <returns>A populated string is applicable; <see cref="string.Empty"/> otherwise.</returns>
        public static string ManifestFor(Serializer s, object msg)
        {
            if (s is SerializerV2 v2)
                return ManifestFor(v2, msg);

            return s.Manifest(msg);
        }

        /// <summary>
        /// Needs to be INTERNAL so it can be accessed from tests. Should never be set directly.
        /// </summary>
        /// <remarks>
        /// LOAD-BEARING INVARIANT: this is <c>[ThreadStatic]</c>, so it is only visible on the OS
        /// thread that set it. Every serialize/deserialize call must run start-to-finish on a single
        /// OS thread, with the <see cref="WithTransport{T}(ExtendedActorSystem,System.Func{T})"/>
        /// set/restore bracketing the call directly - there must be no <c>await</c> or
        /// <c>Task.Run</c> (or any other thread hand-off) between the point where this is set and the
        /// point where a serializer reads it (e.g. via <see cref="SerializedActorPath"/>). If work is
        /// scheduled onto a different thread in between, that thread will see a stale or empty value
        /// and actor references will serialize with the wrong (or no) transport address. See
        /// <c>Akka.Serialization.V2.ActorPathFormatter</c> for how this same invariant is documented
        /// and upheld for the Artery/MessagePack serialization path.
        /// </remarks>
        [ThreadStatic]
        internal static Information CurrentTransportInformation;

        /// <summary>
        ///  Retrieves the <see cref="Information"/> used for serializing and deserializing
        /// <see cref="IActorRef"/> instances in all serializers.
        /// </summary>
        public static Information GetCurrentTransportInformation()
        {
            if (CurrentTransportInformation == null)
            {
                throw new InvalidOperationException(
                    "CurrentTransportInformation is not set. Use Serialization.WithTransport<T>.");
            }

            return CurrentTransportInformation;
        }

        /// <summary>
        /// Executes <paramref name="action"/> while temporarily setting the
        /// <see cref="CurrentTransportInformation"/> so that <see cref="IActorRef"/> instances
        /// are serialized with the correct remote address.
        /// </summary>
        /// <typeparam name="T">The return type of the <paramref name="action"/> delegate.</typeparam>
        /// <param name="system">The actor system used for serialization context.</param>
        /// <param name="address">The remote address to embed in serialized actor references.</param>
        /// <param name="action">The delegate to execute within the transport context.</param>
        /// <returns>The value produced by <paramref name="action"/>.</returns>
        [Obsolete("Obsolete. Use the SerializeWithTransport<T>(ExtendedActorSystem) method instead.")]
        public static T WithTransport<T>(ActorSystem system, Address address, Func<T> action)
        {
            CurrentTransportInformation = new Information(address, system);
            var res = action();
            CurrentTransportInformation = null;
            return res;
        }

        private readonly SerializerV2 _nullSerializer;

        private readonly ConcurrentDictionary<Type, SerializerV2> _serializerMap = new();
        // NOTE: populated ONLY during construction (every AddSerializer call site is in the ctor);
        // read-only thereafter, so plain Dictionary is safe for the concurrent reads on the
        // Deserialize/GetSerializerById hot path. Registration after startup is not supported.
        private readonly Dictionary<int, SerializerV2> _serializersById = new();
        private readonly Dictionary<string, SerializerV2> _serializersByName = new();

        // Aliases/types currently holding a module default, not a HOCON or Setup registration, plus (for an
        // id) which alias registered it as a default - overriding one of these never logs the "serializer
        // override" warning, and replacing a default alias moves its own bound types to the new serializer.
        // Construction-only: every field here is nulled out once the constructor is done with it, so nothing
        // outside the constructor - including the AddSerializationMap call on the Deserialize miss path - ever
        // consults stale default bookkeeping.
        private HashSet<string> _defaultSerializerAliases = new(StringComparer.Ordinal);
        private HashSet<Type> _defaultBoundTypes = new();

        // module messages that use the object serializer when nothing binds them
        private readonly List<Type> _objectSerializerTypes = new();
        private Dictionary<int, string> _defaultSerializerIdAlias = new();
        private Dictionary<string, (SerializerV2 Serializer, ImmutableHashSet<Type> UseFor)> _moduleDefaultsByAlias = new(StringComparer.Ordinal);

        /// <summary>The HOCON key of the Serialization V2 switch.</summary>
        internal const string SerializationV2Key = "akka.actor.serialization-v2";

        // the last Serialization V2 line logged per system, so a rebuilt Serialization doesn't repeat it
        private static readonly ConditionalWeakTable<ExtendedActorSystem, StrongBox<string>> LoggedSerializationV2 = new();

        private readonly ImmutableHashSet<SerializerDetails> _serializerDetails;
        private readonly MinimalLogger _initializationLogger;

        private readonly bool _logSerializerOverrideOnStart;
        private readonly bool _allowUnregisteredTypes;

        /// <summary>
        /// The serializers named under <c>akka.actor.serializers</c> by Akka.NET's own <c>akka.conf</c>,
        /// constructed directly so the trimmer and the Native AOT compiler can see the types without looking
        /// through <see cref="Type.GetType(string)"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Keyed by bare type name; <see cref="Akka.Util.TypeExtensions.ToBuiltInAkkaTypeName"/> normalizes
        /// what HOCON carries, including the full versioned <see cref="Type.AssemblyQualifiedName"/> that
        /// Akka.Hosting writes. A name that is missing here falls through to the <see cref="ModuleSerializerTable"/>,
        /// then to the reflection path, which is unavailable (and therefore throws) once dynamic type loading is switched off.
        /// </para>
        /// <para>
        /// A factory returns <c>null</c> when the serializer ships inside Akka.dll but cannot work under the
        /// current feature switches, in which case the alias is skipped rather than registered.
        /// </para>
        /// </remarks>
        private static readonly Dictionary<string, Func<ExtendedActorSystem, Config, Serializer>> BuiltInSerializers =
            new(StringComparer.Ordinal)
            {
                ["Akka.Serialization.ByteArraySerializer"] = CreateByteArraySerializer,
                ["Akka.Serialization.NewtonSoftJsonSerializer"] = CreateNewtonSoftJsonSerializer
            };

        /// <summary>
        /// The message types bound under <c>akka.actor.serialization-bindings</c> by Akka.NET's own
        /// <c>akka.conf</c>, as <c>typeof</c> expressions so the trimmer and the Native AOT compiler can see
        /// them without looking through <see cref="Type.GetType(string)"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Keyed by bare type name. These two are framework types rather than Akka types, so
        /// <see cref="Akka.Util.TypeExtensions.ToBuiltInAkkaTypeName"/> does not apply here: the lookup instead
        /// runs the configured name through <see cref="Akka.Util.TypeExtensions.TrySplitTypeName"/> and accepts
        /// it when the assembly half is absent or is one of <see cref="FrameworkAssemblyNames"/> -
        /// <c>mscorlib</c>, <c>System.Private.CoreLib</c>, <c>System.Runtime</c> or <c>netstandard</c>, matched
        /// case-insensitively - which covers every runtime these two names can be written against. A key that
        /// is missing here falls through to the <see cref="ModuleSerializerTable"/>, then to the reflection path,
        /// which is unavailable (and therefore throws) once dynamic type loading is switched off.
        /// </para>
        /// <para>
        /// Unlike <see cref="BuiltInSerializers"/> this table is unconditional. Whether a binding survives is
        /// decided by whether the alias it points at got registered, not by the feature switch - see the
        /// bindings loop in the constructor.
        /// </para>
        /// </remarks>
        private static readonly Dictionary<string, Type> BuiltInSerializationBindings =
            new(StringComparer.Ordinal)
            {
                ["System.Byte[]"] = typeof(byte[]),
                ["System.Object"] = typeof(object)
            };

        /// <summary>
        /// The framework assembly names <see cref="BuiltInSerializationBindings"/> and <see cref="LoadedModule"/> accept alongside "no
        /// assembly at all" - every name the .NET runtimes Akka.NET targets have shipped <see cref="object"/>
        /// and <see cref="byte"/>[] under.
        /// </summary>
        internal static readonly HashSet<string> FrameworkAssemblyNames =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "mscorlib",
                "System.Private.CoreLib",
                "System.Runtime",
                "netstandard"
            };

        /// <summary>
        /// <see cref="ByteArraySerializer"/> has only a <c>(ExtendedActorSystem)</c> constructor, so any
        /// <c>akka.actor.serialization-settings.bytes</c> block is ignored - the parameter is here to satisfy
        /// the table's factory signature.
        /// </summary>
        private static Serializer CreateByteArraySerializer(ExtendedActorSystem system, Config _)
            => new ByteArraySerializer(system);

        /// <summary>
        /// Newtonsoft.Json is reflection-driven from top to bottom, so core does not register it at all when
        /// dynamic type loading is off. Leaving the <c>json</c> alias out is better than registering a
        /// serializer that throws the first time anything is serialized. An AOT application that wants JSON
        /// registers a serializer of its own through a <see cref="SerializationSetup"/>.
        /// </summary>
        private static Serializer CreateNewtonSoftJsonSerializer(ExtendedActorSystem system, Config config)
        {
            if (!AkkaFeatures.IsDynamicTypeLoadingSupported)
                return null;

            return config.IsNullOrEmpty()
                ? new NewtonSoftJsonSerializer(system)
                : new NewtonSoftJsonSerializer(system, config);
        }

        /// <summary>
        /// Serialization module. Contains methods for serialization and deserialization as well as
        /// locating a Serializer for a particular class as defined in the mapping in the configuration.
        /// </summary>
        /// <param name="system">The ActorSystem to which this serializer belongs.</param>
        public Serialization(ExtendedActorSystem system) : this(system, ModuleSerializerTable.Default)
        {
        }

        /// <summary>
        /// INTERNAL API. Resolves HOCON rows that miss core's built-in tables through <paramref name="modules"/>
        /// before falling back to reflection.
        /// </summary>
        internal Serialization(ExtendedActorSystem system, ModuleSerializerTable modules)
        {
            // We have to use stdout-logger here because serialization system is set up before 
            // the logging system were set up
            _initializationLogger = system.Settings.StdoutLogger;
            
            System = system;
            _nullSerializer = AdaptSerializer(new NullSerializer(system));
            AddSerializer("null", _nullSerializer);

            _logSerializerOverrideOnStart = system.Settings.LogSerializerOverrideOnStart;

            // the Serialization V2 switch decides which module row holds a superseded legacy row's default bindings;
            // it never changes which ids are registered, so reads don't depend on it
            var serializationV2 = system.Settings.Config.GetBoolean(SerializationV2Key, false);
            List<LoadedModule> takeoverModules = null;

            // modules this system ships with, by assembly name. Every module the table knows about is built here,
            // up front - the first-party modules deployed with the app get their serializers registered as
            // defaults before any HOCON row is read. A module whose assembly isn't loaded counts as absent, silently.
            // One whose table hits a version-skew error contributes no defaults either, but that is logged as an error.
            var builtModules = new Dictionary<string, (LoadedModule Module, Exception SkewError)>(StringComparer.OrdinalIgnoreCase);
            foreach (var assembly in modules.AssemblyNames)
            {
                if (modules.ForAssembly(assembly) is not { } raw)
                {
                    // not deployed is fine and stays silent; deployed but broken is not
                    if (modules.LoadError(assembly) is { } loadError)
                        LogModuleSkew(assembly, loadError);
                    continue;
                }

                var built = LoadedModule.TryCreate(raw, system, out var skewError);
                builtModules[assembly] = (built, skewError);
                if (built is null)
                {
                    if (skewError is not null)
                        LogModuleSkew(assembly, skewError);
                    continue;
                }

                _objectSerializerTypes.AddRange(raw.ObjectSerializerTypes);

                if (serializationV2 && built.Takeovers.Count > 0)
                    (takeoverModules ??= new List<LoadedModule>()).Add(built);

                foreach (var details in built.Details)
                {
                    // with the V2 switch on, a superseded legacy row's types are bound to its V2 row instead - still
                    // as defaults, so a HOCON or Setup binding below (a user pin) overrides them like any other default
                    var useFor = built.DefaultBindings(details, serializationV2);

                    AddSerializer(details.Alias, details.SerializerV2, isDefault: true);
                    foreach (var type in useFor)
                        AddSerializationMap(type, details.SerializerV2, isDefault: true);

                    // the detail a later non-default AddSerializer needs to move this alias's own
                    // bound types to whatever replaces it
                    _moduleDefaultsByAlias[details.Alias] = (details.SerializerV2, useFor);
                }
            }

            var serializersConfig = system.Settings.Config.GetConfig("akka.actor.serializers").AsEnumerable().ToList();
            var serializerBindingConfig = system.Settings.Config.GetConfig("akka.actor.serialization-bindings").AsEnumerable().ToList();
            var serializerSettingsConfig = system.Settings.Config.GetConfig("akka.actor.serialization-settings");
            _allowUnregisteredTypes = serializerSettingsConfig.GetBoolean("allow-unregistered-types", false);

            _serializerDetails = system.Settings.Setup.Get<SerializationSetup>()
                .Select(x => x.CreateSerializers(system)).GetOrElse(ImmutableHashSet<SerializerDetails>.Empty);

            // Aliases naming a serializer that ships inside Akka.dll but cannot be registered under the current
            // feature switches - `json` with dynamic type loading off. A binding pointing at one of these is
            // dropped without a warning further down; a binding pointing at an alias nobody ever registered
            // still warns, because that one really is a misconfiguration.
            var skippedAliases = new HashSet<string>(StringComparer.Ordinal);

            // With dynamic type loading off, a HOCON row core cannot resolve on its own is still fine if a
            // SerializationSetup covers it: an application's HOCON can keep a serializer and binding row even
            // when it registers that serializer in code. The Setup is applied after the HOCON rows
            // either way, so these only decide whether a row is skipped or rejected - never what wins.
            var setupAliases = AkkaFeatures.IsDynamicTypeLoadingSupported
                ? null
                : new HashSet<string>(_serializerDetails.Select(d => d.Alias), StringComparer.Ordinal);
            Dictionary<string, Type> setupTypesByName = null;

            foreach (var kvp in serializersConfig)
            {
                // HOCON already trims a value, whatever syntax it was written in, so there is nothing to trim here
                var serializerTypeName = kvp.Value.GetString();
                var serializerConfig = serializerSettingsConfig.GetConfig(kvp.Key);

                if (FindCoreSerializerFactory(serializerTypeName) is { } builtInFactory)
                {
                    var serializer = builtInFactory(system, serializerConfig);
                    if (serializer == null)
                    {
                        // a built-in serializer that cannot work under the current feature switches
                        skippedAliases.Add(kvp.Key);
                        continue;
                    }
                    AddSerializer(kvp.Key, AdaptSerializer(serializer));
                    continue;
                }

                var (moduleDetails, moduleSkew) = FindModuleSerializer(serializerTypeName, builtModules);
                if (moduleDetails is not null)
                {
                    AddSerializer(kvp.Key, moduleDetails.SerializerV2);
                }
                else if (AkkaFeatures.IsDynamicTypeLoadingSupported)
                {
                    var serializer = CreateSerializerFromTypeName(serializerTypeName, system, serializerConfig);
                    if (serializer == null)
                    {
                        system.Log.Warning("The type name for serializer '{0}' did not resolve to an actual Type: '{1}'", kvp.Key, serializerTypeName);
                        continue;
                    }
                    AddSerializer(kvp.Key, serializer);
                }
                else if (setupAliases.Contains(kvp.Key))
                {
                    // the SerializationSetup registers this alias below
                    continue;
                }
                else
                {
                    var message = AkkaFeatures.NotBuiltIn(
                        $"akka.actor.serializers.{kvp.Key}", serializerTypeName, "a SerializationSetup to register the serializer");
                    // moduleSkew, when present, is the real reason the module's own serializer didn't build - e.g. a
                    // missing Google.Protobuf.dll - and "enable the switch" alone would hide that from whoever reads this
                    throw moduleSkew is null ? new ConfigurationException(message) : new ConfigurationException(message, moduleSkew);
                }
            }

            // Add any serializers that are registered via the SerializationSetup
            // This has to be done here because SerializationSetup ALWAYS win.
            foreach (var details in _serializerDetails)
            {
                AddSerializer(details.Alias, details.SerializerV2);
            }

            // A default alias may have been overridden above (by HOCON, then possibly again by Setup) without
            // anything re-pointing its own bound types - a module's defaults have no binding row of their own to
            // reprocess them. One pass, now that every alias override for this
            // Serialization is done, moves each default's still-unclaimed bound types to whatever its alias
            // currently resolves to. isDefault: true keeps them marked as defaults, so an explicit HOCON or
            // Setup binding for one of these types further down still overrides it silently, same as any other
            // default. This runs instead of moving types inline as each alias is overridden, so a second
            // override (HOCON, then Setup) ends up with the final alias's types, not whichever happened first.
            foreach (var kv in _moduleDefaultsByAlias)
            {
                if (!_serializersByName.TryGetValue(kv.Key, out var now) || ReferenceEquals(now, kv.Value.Serializer))
                    continue;

                foreach (var type in kv.Value.UseFor)
                    if (_serializerMap.TryGetValue(type, out var current) && ReferenceEquals(current, kv.Value.Serializer))
                        AddSerializationMap(type, now, isDefault: true);
            }

            foreach (var kvp in serializerBindingConfig)
            {
                // HOCON trims values but not keys; the key is used as written, as it was before the built-in tables.
                var typename = kvp.Key;
                var serializerName = kvp.Value.GetString();

                Type messageType;
                if (Akka.Util.TypeExtensions.TrySplitTypeName(typename, out var bindingName, out var bindingAssembly) &&
                    (bindingAssembly is null || FrameworkAssemblyNames.Contains(bindingAssembly)) &&
                    BuiltInSerializationBindings.TryGetValue(bindingName, out var builtInType))
                {
                    messageType = builtInType;
                }
                else if (FindModuleBoundType(bindingName, bindingAssembly, builtModules) is { } moduleType)
                {
                    messageType = moduleType;
                }
                else if (AkkaFeatures.IsDynamicTypeLoadingSupported)
                {
                    messageType = ResolveBindingType(typename);
                    if (messageType == null)
                    {
                        system.Log.Warning("The type name for message/serializer binding '{0}' did not resolve to an actual Type: '{1}'", serializerName, typename);
                        continue;
                    }
                }
                else if ((setupTypesByName ??= SetupTypesByName(_serializerDetails))
                         .TryGetValue(bindingName, out var setupType) &&
                         (bindingAssembly is null ||
                          string.Equals(bindingAssembly, setupType.Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase)))
                {
                    // one of the types a SerializationSetup binds, so the name resolves without reflection
                    messageType = setupType;
                }
                else
                {
                    throw new ConfigurationException(AkkaFeatures.NotBuiltIn(
                        "akka.actor.serialization-bindings", typename, "a SerializationSetup to bind the type"));
                }

                if (!_serializersByName.TryGetValue(serializerName, out var serializer))
                {
                    // Whether a built-in binding survives is decided by the alias, not by the feature switch:
                    // core's own "System.Object" = json row lands here when json was skipped, which is expected,
                    // but the very same row pointed at a SerializationSetup alias must still be honored.
                    if (!skippedAliases.Contains(serializerName))
                        system.Log.Warning("Serialization binding to non existing serializer: '{0}'", serializerName);

                    continue;
                }
                AddSerializationMap(messageType, serializer);
            }

            // Add any serializer bindings that are registered via the SerializationSetup
            // This has to be done here because SerializationSetup ALWAYS win.
            foreach (var details in _serializerDetails)
            {
                // populate the serialization map
                foreach (var t in details.UseFor)
                {
                    AddSerializationMap(t, details.SerializerV2);
                }
            }

            if (serializationV2)
                LogSerializationV2(system, takeoverModules);

            // default bookkeeping is construction-only - drop it now so nothing that runs after the
            // constructor (e.g. the Deserialize-miss caching path in FindSerializerV2ForType) can read it
            _defaultSerializerAliases = null;
            _defaultBoundTypes = null;
            _defaultSerializerIdAlias = null;
            _moduleDefaultsByAlias = null;
        }

        /// <summary>
        /// Every type a <see cref="SerializationSetup"/> binds, keyed by bare full name. A binding row is split
        /// with <see cref="Akka.Util.TypeExtensions.TrySplitTypeName"/> like every other lookup here, and its
        /// assembly half, when present, has to match the type's assembly simple name.
        /// </summary>
        private static Dictionary<string, Type> SetupTypesByName(IEnumerable<SerializerDetails> details)
        {
            var byName = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (var type in details.SelectMany(d => d.UseFor))
            {
                if (type.FullName is null)
                    continue;

                // a closed generic's FullName carries full identities for its type arguments, which the
                // binding row's name has already had stripped
                byName[Akka.Util.TypeExtensions.StripAssemblyIdentity(type.FullName)] = type;
            }

            return byName;
        }

        /// <summary>Core's own factory for <paramref name="typeName"/> - the two serializers that ship inside Akka.dll itself.</summary>
        private static Func<ExtendedActorSystem, Config, Serializer> FindCoreSerializerFactory(string typeName)
            => Akka.Util.TypeExtensions.ToBuiltInAkkaTypeName(typeName) is { } builtInName &&
               BuiltInSerializers.TryGetValue(builtInName, out var builtInFactory)
                ? builtInFactory
                : null;

        /// <summary>
        /// Looks up <paramref name="typeName"/>'s assembly half in <paramref name="builtModules"/> - every module
        /// this system ships with is already built there, before any row is read. Returns the serializer this row
        /// names, and separately, the exception the module's build threw, if it threw a version-skew one - the
        /// caller can surface that instead of a plain "not built in" when it has nothing else to resolve the row with.
        /// </summary>
        private static (SerializerDetails Details, Exception SkewError) FindModuleSerializer(
            string typeName, Dictionary<string, (LoadedModule Module, Exception SkewError)> builtModules)
        {
            if (!Akka.Util.TypeExtensions.TrySplitTypeName(typeName, out var name, out var assembly) || assembly is null)
                return (null, null);

            return builtModules.TryGetValue(assembly, out var built)
                ? (built.Module?.FindSerializer(name, assembly), built.SkewError)
                : (null, null);
        }

        /// <summary>
        /// Resolves a binding row's type from the modules this system ships with (<paramref name="builtModules"/>,
        /// already built before any row is read). Null when no module lists it.
        /// </summary>
        /// <remarks>
        /// Two lookups, in order:
        /// <list type="number">
        /// <item>The module the row's assembly half names.
        /// <c>"Akka.Remote.RemoteWatcher+Heartbeat, Akka.Remote"</c> is answered by Akka.Remote's module.</item>
        /// <item>Every other built module. This covers bound types that live outside their module: Akka.Remote
        /// binds <c>"System.String"</c> and <c>"Akka.Actor.Identify, Akka"</c> to its own serializers, and no
        /// module owns CoreLib or Akka.dll, so lookup 1 can't answer for them. A HOCON row can still name one.</item>
        /// </list>
        /// Two modules that list the same name list the same <see cref="Type"/>, so the order they are asked in
        /// doesn't matter.
        /// </remarks>
        private static Type FindModuleBoundType(
            string name, string assembly, Dictionary<string, (LoadedModule Module, Exception SkewError)> builtModules)
        {
            if (assembly is not null && builtModules.TryGetValue(assembly, out var owned) &&
                owned.Module?.FindBoundType(name, assembly) is { } ownedType)
                return ownedType;

            foreach (var built in builtModules.Values)
            {
                if (built.Module?.FindBoundType(name, assembly) is { } type)
                    return type;
            }

            return null;
        }

        [RequiresUnreferencedCode("Loads a serializer named under [akka.actor.serializers] by name and activates it. The trimmer cannot tell which type that is, so it may have been trimmed away.")]
        private static SerializerV2 CreateSerializerFromTypeName(string serializerTypeName, ExtendedActorSystem system, Config serializerConfig)
        {
            var serializerType = Type.GetType(serializerTypeName);
            if (serializerType == null)
                return null;

            var serializer = !serializerConfig.IsNullOrEmpty()
                ? Activator.CreateInstance(serializerType, system, serializerConfig)
                : Activator.CreateInstance(serializerType, system);

            // the type came from a string, so nothing guarantees it is a serializer at all - AdaptSerializer
            // rejects anything that is neither a Serializer nor a SerializerV2, and wraps a V1 Serializer
            return AdaptSerializer(serializer);
        }

        [RequiresUnreferencedCode("Loads a message type named under [akka.actor.serialization-bindings] by name. The trimmer cannot tell which type that is, so it may have been trimmed away.")]
        private static Type ResolveBindingType(string typeName)
            => Type.GetType(typeName);

        private Information SerializationInfo => System.Provider.SerializationInformation;

        /// <summary>
        /// Performs the requested serialization function while also setting
        /// the <see cref="CurrentTransportInformation"/> based on available data
        /// from the <see cref="ActorSystem"/>. Useful when serializing <see cref="IActorRef"/>s.
        /// </summary>
        /// <typeparam name="T">The type of message being serialized.</typeparam>
        /// <param name="system">The <see cref="ActorSystem"/> performing serialization.</param>
        /// <param name="action">The serialization function.</param>
        /// <returns>The serialization output.</returns>
        public static T WithTransport<T>(ExtendedActorSystem system, Func<T> action)
        {
            var info = system.Provider.SerializationInformation;
            if (CurrentTransportInformation == info)
            {
                // already set
                return action();
            }

            var oldInfo = CurrentTransportInformation;
            try
            {
                CurrentTransportInformation = info;
                return action();
            }
            finally
            {
                CurrentTransportInformation = oldInfo;
            }
        }

        /// <summary>
        /// Performs the requested serialization function while also setting
        /// the <see cref="CurrentTransportInformation"/> based on available data
        /// from the <see cref="ActorSystem"/>. Useful when serializing <see cref="IActorRef"/>s.
        /// </summary>
        /// <typeparam name="T">The type of message being serialized.</typeparam>
        /// <typeparam name="TState">The type of caller input state to be used in the function</typeparam>
        /// <param name="system">The <see cref="ActorSystem"/> performing serialization.</param>
        /// <param name="state">the other input state to be passed in to the serialization function</param>
        /// <param name="action">The serialization function.</param>
        /// <returns>The serialization output.</returns>
        public static T WithTransport<TState, T>(ExtendedActorSystem system, TState state, Func<TState, T> action)
        {
            var info = system.Provider.SerializationInformation;
            if (CurrentTransportInformation == info)
            {
                // already set
                return action(state);
            }

            var oldInfo = CurrentTransportInformation;
            try
            {
                CurrentTransportInformation = info;
                return action(state);
            }
            finally
            {
                CurrentTransportInformation = oldInfo;
            }
        }

        private T WithTransport<T>(Func<T> action)
        {
            var oldInfo = CurrentTransportInformation;
            try
            {
                if (oldInfo == null)
                    CurrentTransportInformation = SerializationInfo;
                return action();
            }
            finally
            {
                CurrentTransportInformation = oldInfo;
            }
        }

        private SerializerV2 GetSerializerByName(string name)
        {
            if (name == null)
                return null;

            _serializersByName.TryGetValue(name, out SerializerV2 serializer);
            return serializer;
        }

        /// <summary>
        /// The ActorSystem to which <see cref="Serialization"/> is bound.
        /// </summary>
        public ExtendedActorSystem System { get; }

        internal static SerializerV2 AdaptSerializer(object serializer)
        {
            return serializer switch
            {
                SerializerV2 v2 => v2,
                Serializer v1 => new SerializerV1Adapter(v1.ExtendedSystem, v1),
                null => throw new ArgumentNullException(nameof(serializer)),
                _ => throw new ArgumentException($"Serializer [{serializer.GetType()}] must inherit from [{typeof(Serializer)}] or [{typeof(SerializerV2)}].", nameof(serializer))
            };
        }

        private static Serializer AsPublicSerializer(SerializerV2 serializer)
        {
            return serializer is SerializerV1Adapter adapter ? adapter.Inner : serializer;
        }

        /// <summary>
        /// Adds the serializer to the internal state of the serialization subsystem
        /// </summary>
        /// <param name="serializer">Serializer instance</param>
        [Obsolete("No longer supported. Use the AddSerializer(name, serializer) overload instead.", true)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSerializer(Serializer serializer)
        {
            AddSerializer(AdaptSerializer(serializer));
        }

        /// <summary>
        /// Adds the serializer to the internal state of the serialization subsystem
        /// </summary>
        /// <param name="serializer">Serializer instance</param>
        [Obsolete("No longer supported. Use the AddSerializer(name, serializer) overload instead.", true)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSerializer(SerializerV2 serializer)
        {
            var id = serializer.Identifier;
            if(_logSerializerOverrideOnStart && _serializersById.ContainsKey(id) && _serializersById[id].GetType() != serializer.GetType())
            {
                LogWarning(
                    $"Serializer with identifier [{id}] are being overriden  " +
                    $"from [{_serializersById[id].GetType()}] to [{serializer.GetType()}]. " +
                    "Did you mean to do this?");
            }
            
            _serializersById[id] = serializer;
        }

        /// <summary>
        /// Adds the serializer to the internal state of the serialization subsystem
        /// </summary>
        /// <param name="name">Configuration name of the serializer</param>
        /// <param name="serializer">Serializer instance</param>
        public void AddSerializer(string name, Serializer serializer)
        {
            AddSerializer(name, AdaptSerializer(serializer));
        }

        /// <summary>
        /// Adds the serializer to the internal state of the serialization subsystem
        /// </summary>
        /// <remarks>
        /// Must only be called during <see cref="ActorSystem"/> initialization (all framework call
        /// sites are in this class's constructor). The serializer registries are read without
        /// synchronization on the deserialization hot path and are treated as immutable once the
        /// system has started — registering a serializer after startup is not supported.
        /// </remarks>
        /// <param name="name">Configuration name of the serializer</param>
        /// <param name="serializer">Serializer instance</param>
        public void AddSerializer(string name, SerializerV2 serializer) => AddSerializer(name, serializer, isDefault: false);

        /// <summary>
        /// INTERNAL API. Same as the public overload, but <paramref name="isDefault"/> marks the registration as a
        /// module default rather than a HOCON or Setup one - overriding a default never logs the warning below,
        /// and overriding this registration later clears its default marker.
        /// </summary>
        /// <remarks>
        /// A default is only "replaced" when <paramref name="name"/> is the same alias that registered it - an
        /// unrelated alias that happens to reuse a default's id is not replacing that default, and still warns.
        /// This does not move a replaced default alias's own bound types - see the pass over
        /// <see cref="_moduleDefaultsByAlias"/> in the constructor, which runs once every alias override for this
        /// <see cref="Serialization"/> is done, rather than moving types here as each override happens.
        /// </remarks>
        private void AddSerializer(string name, SerializerV2 serializer, bool isDefault)
        {
            var id = serializer.Identifier;
            var overridingDefaultId = _defaultSerializerIdAlias?.TryGetValue(id, out var idOwner) == true && idOwner == name;
            if(_logSerializerOverrideOnStart && !overridingDefaultId &&
               _serializersById.ContainsKey(id) && _serializersById[id].GetType() != serializer.GetType())
            {
                LogWarning(
                    $"Serializer with identifier [{id}] are being overriden  " +
                    $"from [{_serializersById[id].GetType()}] to [{serializer.GetType()}]. " +
                    "Did you mean to do this?");
            }

            var overridingDefaultName = _defaultSerializerAliases?.Contains(name) == true;
            if(_logSerializerOverrideOnStart && !overridingDefaultName &&
               _serializersByName.ContainsKey(name) && _serializersByName[name].GetType() != serializer.GetType())
                LogWarning(
                    $"Serializer with name [{serializer.Identifier}] are being overriden  " +
                    $"from [{_serializersByName[name].GetType()}] to [{serializer.GetType()}]. " +
                    "Did you mean to do this?");

            _serializersById[id] = serializer;
            _serializersByName[name] = serializer;

            SetDefault(_defaultSerializerAliases, name, isDefault);
            if (isDefault)
            {
                if (_defaultSerializerIdAlias is { } idAliases)
                    idAliases[id] = name;
            }
            else
            {
                // this id no longer belongs to a default, whether or not it was this alias's own default id -
                // a later registration that reuses it (under any alias) must still warn
                _defaultSerializerIdAlias?.Remove(id);
            }
        }

        private static void SetDefault<T>(HashSet<T> defaults, T key, bool isDefault)
        {
            if (defaults is null)
                return;

            if (isDefault)
                defaults.Add(key);
            else
                defaults.Remove(key);
        }

        /// <summary>
        /// Registers a mapping from <paramref name="type"/> to <paramref name="serializer"/>
        /// so that instances of that type (and its subtypes) will be handled by the given serializer.
        /// Logs a warning if an existing mapping for the same type is being overridden.
        /// </summary>
        /// <param name="type">The <see cref="Type"/> to associate with the serializer.</param>
        /// <param name="serializer">The <see cref="Akka.Serialization.Serializer"/> that will handle the type.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSerializationMap(Type type, Serializer serializer)
        {
            AddSerializationMap(type, AdaptSerializer(serializer));
        }

        /// <summary>
        /// Registers a serializer for a type without marking the mapping as a module default.
        /// </summary>
        /// <param name="type">The type associated with the serializer.</param>
        /// <param name="serializer">The serializer used for instances of <paramref name="type"/> and its subtypes.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSerializationMap(Type type, SerializerV2 serializer) => AddSerializationMap(type, serializer, isDefault: false);

        /// <summary>
        /// INTERNAL API. Same as the public overload, but <paramref name="isDefault"/> marks the mapping as a
        /// module default rather than a HOCON or Setup one - overriding a default never logs the warning below,
        /// and overriding this mapping later clears its default marker.
        /// </summary>
        private void AddSerializationMap(Type type, SerializerV2 serializer, bool isDefault)
        {
            if(_logSerializerOverrideOnStart && _defaultBoundTypes?.Contains(type) != true &&
               _serializerMap.ContainsKey(type) && _serializerMap[type].GetType() != serializer.GetType())
                LogWarning(
                    $"Serializer for type [{type}] are being overriden  " +
                    $"from [{_serializerMap[type].GetType()}] to [{serializer.GetType()}]. " +
                    "Did you mean to do this?");

            _serializerMap[type] = serializer;

            SetDefault(_defaultBoundTypes, type, isDefault);
        }

        /// <summary>
        /// Replaces the binding of <paramref name="type"/> with the <see cref="object"/> serializer, if there is one.
        /// </summary>
        internal void UseObjectSerializer(Type type)
        {
            if (_serializerMap.TryGetValue(_objectType, out var serializer))
                _serializerMap[type] = serializer;
        }

        /// <summary>
        /// A deployed module whose serializer table fails with a version-skew error contributes no defaults. Startup
        /// carries on, since an app that never uses the module should still run, but nothing may hide the loss: its
        /// messages fail to serialize or use other serializers.
        /// </summary>
        private void LogModuleSkew(string assembly, Exception error)
        {
            _initializationLogger.Tell(new Error(error, nameof(Serialization), typeof(Serialization),
                $"The serializers of module [{assembly}] are not registered: its serializer table failed to load, " +
                $"most likely because [{assembly}] and Akka.dll are different versions. Its messages will " +
                $"fail to serialize or use other serializers. Cause: {error.GetType().Name}: {error.Message}"), ActorRefs.Nobody);
        }

        /// <summary>
        /// One line saying which legacy aliases the V2 switch moved to their V2 rows, and how many of each one's
        /// bindings a user pin kept. A system rebuilds its <see cref="Serialization"/> whenever a module injects
        /// config, so a line identical to the last one logged for the same system is skipped.
        /// </summary>
        private void LogSerializationV2(ExtendedActorSystem system, List<LoadedModule> takeoverModules)
        {
            var takeovers = (takeoverModules ?? Enumerable.Empty<LoadedModule>())
                .SelectMany(m => m.Takeovers.Select(t => (Module: m, Takeover: t)))
                .OrderBy(x => x.Takeover.Legacy.Alias, StringComparer.Ordinal)
                .Select(x =>
                {
                    var t = x.Takeover;
                    // types the module keeps on the legacy row never take part in the takeover
                    var candidates = t.Legacy.UseFor.Except(x.Module.KeptOnLegacy).ToList();
                    var moved = candidates.Count(type =>
                        _serializerMap.TryGetValue(type, out var now) && ReferenceEquals(now, t.V2.SerializerV2));
                    var kept = candidates.Count - moved;
                    var stay = t.Legacy.UseFor.Count - candidates.Count;
                    return $"[{t.Legacy.Alias}] -> [{t.V2.Alias}] ({moved} of {candidates.Count} bindings" +
                           (stay > 0 ? $", {stay} stay on legacy" : "") +
                           (kept > 0 ? $", {kept} kept by user configuration)" : ")");
                })
                .ToList();

            var message = takeovers.Count == 0
                ? $"Serialization V2 is on ({SerializationV2Key}), but no deployed module has a V2 serializer yet; every binding stays on its legacy serializer."
                : $"Serialization V2 is on ({SerializationV2Key}): {string.Join("; ", takeovers)}. Legacy serializers stay registered for reads.";

            var last = LoggedSerializationV2.GetValue(system, _ => new StrongBox<string>());
            lock (last)
            {
                if (last.Value == message)
                    return;
                last.Value = message;
            }

            _initializationLogger.Tell(new Info(nameof(Serialization), typeof(Serialization), message), ActorRefs.Nobody);
        }

        private void LogWarning(string str)
        {
            // Logging.StandardOutLogger is a MinimalActorRef, i.e. not a "real" actor
            _initializationLogger.Tell(new Warning(nameof(Serialization), typeof(Serialization), str), ActorRefs.Nobody);
        }

        /// <summary>
        /// Serializes the given message into an array of bytes using whatever serializer is currently configured.
        /// </summary>
        /// <param name="o">The message being serialized.</param>
        /// <returns>A byte array containing the serialized message.</returns>
        public byte[] Serialize(object o)
        {
            return WithTransport(() => FindSerializerFor(o).ToBinary(o));
        }

#nullable enable
        /// <summary>
        /// Appends the serialized form of <paramref name="o"/> to <paramref name="writer"/>. Journals and snapshot stores
        /// can use it to serialize a payload into a buffer they own instead of getting a new array from
        /// <see cref="Serializer.ToBinary"/>.
        /// </summary>
        /// <param name="o">The object to serialize.</param>
        /// <param name="writer">The destination. The caller owns it and decides when its memory can be reused.</param>
        /// <param name="defaultSerializerName">
        /// The config name of the serializer to use when the type has no binding of its own, with the same rule as
        /// <see cref="FindSerializerForType"/>. A persistence plugin passes its <c>serializer</c> setting.
        /// </param>
        /// <returns>The serializer id and manifest to store with the bytes, and the number of bytes written.</returns>
        /// <remarks>
        /// <para>
        /// The id and manifest are the ones <see cref="FindSerializerForType"/> and
        /// <see cref="ManifestFor(Serializer, object)"/> give for the same payload. A <see cref="SerializerV2"/> writes
        /// straight into <paramref name="writer"/>. Any other serializer runs its own <see cref="Serializer.ToBinary"/>
        /// and the result is copied, so its bytes do not change.
        /// </para>
        /// <para>
        /// Transport information is set for the call unless the caller already set it, so actor references inside the
        /// payload serialize with this system's address.
        /// </para>
        /// <para>
        /// If this method throws, <paramref name="writer"/> may hold part of the payload. Nothing is rolled back, because
        /// <see cref="IBufferWriter{T}"/> has no way to do that. Discard the writer, or reset it to the position it had
        /// before the call, before using it again. With one writer per payload that is
        /// <see cref="PooledPayloadWriter.Dispose"/> or <see cref="PooledPayloadWriter.Reset"/>.
        /// </para>
        /// </remarks>
        /// <exception cref="SerializationException">
        /// No serializer was found for the type of <paramref name="o"/>, or a <see cref="SerializerV2"/> returned an empty manifest.
        /// </exception>
        public SerializedPayloadMetadata Serialize(object? o, IBufferWriter<byte> writer, string? defaultSerializerName = null)
        {
            if (writer is null)
                throw new ArgumentNullException(nameof(writer));

            // no WithTransport: its delegate would allocate a closure per call
            var oldInfo = CurrentTransportInformation;
            try
            {
                CurrentTransportInformation ??= SerializationInfo;
                var serializer = FindSerializerV2For(o, defaultSerializerName);
                var manifest = ManifestFor(serializer, o);
                var bytesWritten = serializer.Serialize(o!, writer);
                return new SerializedPayloadMetadata(serializer.Identifier, manifest, bytesWritten);
            }
            finally
            {
                CurrentTransportInformation = oldInfo;
            }
        }
#nullable restore

        /// <summary>
        /// Deserializes the given array of bytes using the specified serializer id, using the optional type hint to the Serializer.
        /// </summary>
        /// <param name="bytes">The serialized byte array to deserialize.</param>
        /// <param name="serializerId">The identifier of the serializer that produced <paramref name="bytes"/>.</param>
        /// <param name="type">An optional type hint passed to the serializer to aid deserialization.</param>
        /// <exception cref="SerializationException">
        /// This exception is thrown if the system cannot find the serializer with the given <paramref name="serializerId"/>.
        /// </exception>
        /// <returns>The resulting object</returns>
        public object Deserialize(byte[] bytes, int serializerId, Type type)
        {
            return WithTransport(() =>
            {
                if (!_serializersById.TryGetValue(serializerId, out var serializer))
                    throw new SerializationException(
                        $"Cannot find serializer with id [{serializerId}] (class [{type?.Name}]). The most probable reason" +
                        " is that the configuration entry 'akka.actor.serializers' is not in sync between the two systems." +
                        $" {Serializer.GetErrorForSerializerId(serializerId)}");

                // A wrapped V1 serializer keeps its own FromBinary(byte[], Type): the adapter's override of it is
                // sealed (SerializerV2 is a SerializerWithStringManifest), and the type -> manifest -> type round
                // trip would need dynamic type loading for a type the TypeCache has not seen.
                return serializer is SerializerV1Adapter adapter
                    ? adapter.Inner.FromBinary(bytes, type)
                    : serializer.FromBinary(bytes, type);
            });
        }

        /// <summary>
        /// Deserializes the given array of bytes using the specified serializer id, using the optional type hint to the Serializer.
        /// </summary>
        /// <param name="bytes">The serialized byte array to deserialize.</param>
        /// <param name="serializerId">The identifier of the serializer that produced <paramref name="bytes"/>.</param>
        /// <param name="manifest">A string manifest identifying the type, used by <see cref="SerializerWithStringManifest"/> implementations.</param>
        /// <exception cref="SerializationException">
        /// This exception is thrown if the system cannot find the serializer with the given <paramref name="serializerId"/>
        /// or it couldn't find the given <paramref name="manifest"/> with the given <paramref name="serializerId"/>.
        /// </exception>
        /// <returns>The resulting object</returns>
        public object Deserialize(byte[] bytes, int serializerId, string manifest)
        {
            if (!_serializersById.TryGetValue(serializerId, out var serializer))
                throw new SerializationException(
                    $"Cannot find serializer with id [{serializerId}] (manifest [{manifest}]). The most probable reason" +
                    " is that the configuration entry 'akka.actor.serializers' is not in sync between the two systems." +
                    $" {Serializer.GetErrorForSerializerId(serializerId)}");

            // not using `withTransportInformation { () =>` because deserializeByteBuffer is supposed to be the
            // possibility for allocation free serialization
            var oldInfo = Serialization.CurrentTransportInformation;
            try
            {
                if (oldInfo == null)
                    Serialization.CurrentTransportInformation = SerializationInfo;

                if (string.IsNullOrEmpty(manifest))
                    return serializer.FromBinary(bytes, string.Empty);
                return serializer.FromBinary(bytes, manifest);
            }
            finally
            {
                Serialization.CurrentTransportInformation = oldInfo;
            }
        }

        /// <summary>
        /// Deserializes the given bytes using the V2 serializer contract.
        /// </summary>
        /// <remarks>
        /// <paramref name="bytes"/> is only borrowed for the call, so the caller can reuse or return the memory behind it
        /// afterwards. A serializer that is not a <see cref="SerializerV2"/> gets its own copy.
        /// </remarks>
        public object Deserialize(ReadOnlySequence<byte> bytes, int serializerId, string manifest)
        {
            if (!_serializersById.TryGetValue(serializerId, out var serializer))
                throw new SerializationException(
                    $"Cannot find serializer with id [{serializerId}] (manifest [{manifest}]). The most probable reason" +
                    " is that the configuration entry 'akka.actor.serializers' is not in sync between the two systems." +
                    $" {Serializer.GetErrorForSerializerId(serializerId)}");

            var oldInfo = Serialization.CurrentTransportInformation;
            try
            {
                if (oldInfo == null)
                    Serialization.CurrentTransportInformation = SerializationInfo;

                return serializer.Deserialize(bytes, manifest ?? string.Empty);
            }
            finally
            {
                Serialization.CurrentTransportInformation = oldInfo;
            }
        }

        internal IEnumerable<SerializerV2> RegisteredSerializers => _serializersById.Values;

        internal SerializerV2 TryGetSerializerById(int serializerId)
            => _serializersById.TryGetValue(serializerId, out var serializer) ? serializer : null;

        /// <summary>
        /// Deserializes sequence-backed bytes using a borrowed UTF-8 manifest, which must not be retained by the serializer.
        /// </summary>
        public object Deserialize(ReadOnlySequence<byte> bytes, int serializerId, ReadOnlySequence<byte> manifest)
        {
            if (!_serializersById.TryGetValue(serializerId, out var serializer))
                return Deserialize(bytes, serializerId, Encoding.UTF8.GetString(in manifest));

            var oldInfo = CurrentTransportInformation;
            try
            {
                if (oldInfo == null)
                    CurrentTransportInformation = SerializationInfo;

                return serializer.Deserialize(bytes, manifest);
            }
            finally
            {
                CurrentTransportInformation = oldInfo;
            }
        }

        /// <summary>
        /// Returns the Serializer configured for the given object, returns the NullSerializer if it's null.
        /// </summary>
        /// <param name="obj">The object that needs to be serialized</param>
        /// <param name="defaultSerializerName">The config name of the serializer to use when no specific binding config is present</param>
        /// <returns>The serializer configured for the given object type</returns>
        public Serializer FindSerializerFor(object obj, string defaultSerializerName = null)
        {
            return AsPublicSerializer(FindSerializerV2For(obj, defaultSerializerName));
        }

        internal SerializerV2 FindSerializerV2For(object obj, string defaultSerializerName = null)
        {
            return obj == null ? _nullSerializer : FindSerializerV2ForType(obj.GetType(), defaultSerializerName);
        }

        //cache to eliminate lots of typeof operator calls
        private readonly Type _objectType = typeof(object);

        /// <summary>
        /// Returns the configured Serializer for the given Class. The configured Serializer
        /// is used if the configured class `IsAssignableFrom` from the <see cref="Type">type</see>, i.e.
        /// the configured class is a super class or implemented interface. In case of
        /// ambiguity it is primarily using the most specific configured class,
        /// and secondly the entry configured first.
        /// </summary>
        /// <param name="objectType">The <see cref="Type"/> whose serializer should be resolved.</param>
        /// <param name="defaultSerializerName">The config name of the serializer to use when no specific binding config is present</param>
        /// <exception cref="SerializationException">
        /// This exception is thrown if the serializer of the given <paramref name="objectType"/> could not be found.
        /// </exception>
        /// <returns>The serializer configured for the given object type</returns>
        public Serializer FindSerializerForType(Type objectType, string defaultSerializerName = null)
        {
            return AsPublicSerializer(FindSerializerV2ForType(objectType, defaultSerializerName));
        }

        /// <summary>
        /// Plain values, actor references, Akka's own core types and the types modules declare can always use the
        /// <see cref="object"/> serializer. Core types include envelopes such as <see cref="Routing.Broadcast"/>, whose
        /// inner message is written along with them.
        /// </summary>
        private bool CanAlwaysUseObjectSerializer(Type type)
            => type.IsPrimitive
               || type == typeof(string)
               || type == typeof(decimal)
               || type == typeof(Guid)
               || type == typeof(DateTime)
               || type == typeof(DateTimeOffset)
               || type == typeof(TimeSpan)
               || type.Assembly == typeof(Serialization).Assembly
               || typeof(IActorRef).IsAssignableFrom(type)
               || _objectSerializerTypes.Exists(t => t.IsAssignableFrom(type));

        /// <summary>
        /// Finds a serializer without requiring a binding, for data that is not a message of its own.
        /// </summary>
        internal Serializer FindSerializerAllowingUnregistered(object obj)
            => AsPublicSerializer(obj == null ? _nullSerializer : FindSerializerV2ForType(obj.GetType(), allowUnregistered: true));

        internal SerializerV2 FindSerializerV2ForType(Type objectType, string defaultSerializerName = null, bool allowUnregistered = false)
        {
            if (_serializerMap.TryGetValue(objectType, out var fullMatchSerializer))
                return fullMatchSerializer;

            SerializerV2 serializer = null;
            Type type = objectType;

            // TODO: see if we can do a better job with proper type sorting here - most specific to least specific (object serializer goes last)
            foreach (var serializerType in _serializerMap)
            {
                // force deferral of the base "object" serializer until all other higher-level types have been evaluated
                if (serializerType.Key.IsAssignableFrom(type) && serializerType.Key != _objectType)
                {
                    serializer = serializerType.Value;
                    break;
                }
            }

            if (serializer == null)
                serializer = GetSerializerByName(defaultSerializerName);

            // do a final check for the "object" serializer (if allowed)
            if (serializer == null && (_allowUnregisteredTypes || allowUnregistered || CanAlwaysUseObjectSerializer(type)))
                _serializerMap.TryGetValue(_objectType, out serializer);

            if (serializer == null)
            {
                var message = _allowUnregisteredTypes
                    ? $"Serializer not found for type {objectType.Name}"
                    : $"No serializer binding found for type {objectType.Name}. " +
                      "Configure a binding in 'akka.actor.serialization-bindings' or set " +
                      "'akka.actor.serialization-settings.allow-unregistered-types = true' to use the default fallback.";

                // On a default config the only reason there is no 'object' fallback is that json - and with it
                // the 'System.Object' binding - was never registered. Say so, otherwise the message reads like a
                // missing binding the user forgot to write.
                if (!AkkaFeatures.IsDynamicTypeLoadingSupported && !_serializerMap.ContainsKey(_objectType))
                    message += " The default 'System.Object' -> json binding is not registered because the " +
                               "[Akka.DynamicTypeLoading] feature switch is disabled; register a serializer for " +
                               "this type through a SerializationSetup.";

                throw new SerializationException(message);
            }

            // caching the fallback would register the type
            if (!allowUnregistered)
                AddSerializationMap(type, serializer);
            return serializer;
        }
        
        /// <summary>
        /// Deserializes an <see cref="IActorRef"/> from its string representation.
        /// </summary>
        /// <param name="path">The serialized path of the actor represented as a string.</param>
        /// <returns>The <see cref="IActorRef"/>. If no such actor exists, it will be (equivalent to) a dead letter reference.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public IActorRef DeserializeActorRef(string path)
        {
            return System.Provider.ResolveActorRef(path);
        }

        /// <summary>
        /// The serialized path of an actorRef, based on the current transport serialization information.
        /// If there is no external address available for the requested address then the systems default
        /// address will be used.
        ///
        /// If there is no external address available in the given <see cref="IActorRef"/> then the systems default
        /// address will be used and that is retrieved from the ThreadLocal <see cref="Information"/>
        /// that was set with <see cref="WithTransport{T}(ActorSystem, Address, Func{T})"/>
        /// </summary>
        /// <param name="actorRef">The <see cref="IActorRef"/> to be serialized.</param>
        /// <returns>Absolute path to the serialized actor.</returns>
        public static string SerializedActorPath(IActorRef actorRef)
        {
            // Keep in sync with TryGetSerializedActorPathUtf8Length, which mirrors these branches.
            if (Equals(actorRef, ActorRefs.NoSender))
                return string.Empty;

            var path = actorRef.Path;
            ExtendedActorSystem originalSystem = null;
            if (actorRef is ActorRefWithCell actorRefWithCell)
            {
                originalSystem = actorRefWithCell.Underlying.System.AsInstanceOf<ExtendedActorSystem>();
            }

            if (CurrentTransportInformation == null)
            {
                if (originalSystem == null)
                {
                    var res = path.ToSerializationFormat();
                    return res;
                }

                try
                {
                    var defaultAddress = originalSystem.Provider.DefaultAddress;
                    var res = path.ToSerializationFormatWithAddress(defaultAddress);
                    return res;
                }
                catch
                {
                    return path.ToSerializationFormat();
                }
            }

            //CurrentTransportInformation exists
            var system = CurrentTransportInformation.System;
            var address = CurrentTransportInformation.Address;
            if (originalSystem == null || originalSystem == system)
            {
                var res = path.ToSerializationFormatWithAddress(address);
                return res;
            }
            else
            {
                var provider = originalSystem.Provider;
                var res =
                    path.ToSerializationFormatWithAddress(provider.GetExternalAddressFor(address) ?? provider.DefaultAddress);
                return res;
            }
        }

        /// <summary>
        /// INTERNAL API. The UTF-8 byte count of <see cref="SerializedActorPath"/> for <paramref name="actorRef"/>,
        /// computed without building the string. Returns <c>false</c> for the branches that can't be counted
        /// exactly without allocating, so the caller must fall back to <see cref="SerializedActorPath"/>.
        /// </summary>
        /// <remarks>
        /// This must stay in sync with <see cref="SerializedActorPath"/>, branch for branch.
        /// </remarks>
        internal static bool TryGetSerializedActorPathUtf8Length(IActorRef actorRef, out int byteCount)
        {
            byteCount = 0;

            // NoSender is null
            if (Equals(actorRef, ActorRefs.NoSender))
                return true;

            var path = actorRef.Path;
            ExtendedActorSystem originalSystem = null;
            if (actorRef is ActorRefWithCell actorRefWithCell)
            {
                originalSystem = actorRefWithCell.Underlying.System.AsInstanceOf<ExtendedActorSystem>();
            }

            var info = CurrentTransportInformation;
            if (info == null)
            {
                if (originalSystem == null)
                {
                    // ToSerializationFormat: the path's own address
                    byteCount = SerializedActorPathUtf8Length(path, path.Address);
                    return true;
                }

                Address defaultAddress;
                try
                {
                    defaultAddress = originalSystem.Provider.DefaultAddress;
                }
                catch
                {
                    byteCount = SerializedActorPathUtf8Length(path, path.Address);
                    return true;
                }

                byteCount = SerializedActorPathUtf8Length(path, defaultAddress);
                return true;
            }

            if (originalSystem == null || originalSystem == info.System)
            {
                byteCount = SerializedActorPathUtf8Length(path, info.Address);
                return true;
            }

            // a ref from a different system resolves its external address through the provider; not counted here
            return false;
        }

        // Must match ActorPath.ToSerializationFormatWithAddress.
        private static int SerializedActorPathUtf8Length(ActorPath path, Address address)
        {
            // IgnoreActorRef is formatted with ToString() and no uid
            if (IgnoreActorRef.IsIgnoreRefPath(path))
                return IgnoreActorRef.PathUtf8Length;

            var prefixAddress = path.Address is { Host: not null, Port: not null } ? path.Address : address;
            return prefixAddress.ToStringUtf8Length + path.ElementsWithUidUtf8Length;
        }

        /// <summary>
        /// Returns the "serializer is missing" hint for <paramref name="serializerId"/>, or an empty string when a
        /// serializer is registered for that id (in which case a deserialization failure came from the serializer itself).
        /// </summary>
        internal string GetMissingSerializerHint(int serializerId)
            => _serializersById.ContainsKey(serializerId) ? string.Empty : Serializer.GetErrorForSerializerId(serializerId);

        internal Serializer GetSerializerById(int serializerId)
        {
            return AsPublicSerializer(_serializersById[serializerId]);
        }
    }
}
