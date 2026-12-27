//-----------------------------------------------------------------------
// <copyright file="LmdbDurableStore.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using Akka.Actor;
using Akka.Configuration;
using Akka.DistributedData.Durable;
using Akka.DistributedData.Serialization;
using Akka.Event;
using Akka.Serialization;
using LightningDB;

namespace Akka.DistributedData.LightningDB
{
    /// <summary>
    /// An actor implementing the durable store for the Distributed Data <see cref="Replicator"/>
    /// has to implement the protocol with the messages defined here.
    /// 
    /// At startup the <see cref="Replicator"/> creates the durable store actor and sends the
    /// <see cref="LoadAll"/> message to it. It must then reply with 0 or more <see cref="LoadData"/> messages
    /// followed by one <see cref="LoadAllCompleted"/> message to the <see cref="IActorContext.Sender"/> (the <see cref="Replicator"/>).
    /// 
    /// If the <see cref="LoadAll"/> fails it can throw <see cref="LoadFailedException"/> and the <see cref="Replicator"/> supervisor
    /// will stop itself and the durable store.
    /// 
    /// When the <see cref="Replicator"/> needs to store a value it sends a <see cref="Store"/> message
    /// to the durable store actor, which must then reply with the <see cref="StoreReply.SuccessMessage"/> or
    /// <see cref="StoreReply.FailureMessage"/> to the <see cref="StoreReply.ReplyTo"/>.
    /// </summary>
    public sealed class LmdbDurableStore : ReceiveActor, IWithTimers
    {
        public static Actor.Props Props(Config config) => Actor.Props.Create(() => new LmdbDurableStore(config));

        public const string DatabaseName = "ddata";

        private sealed class WriteBehind : IDeadLetterSuppression
        {
            public static readonly WriteBehind Instance = new();
            private WriteBehind() { }
        }

        // Protobuf field zero is invalid. A zero first byte distinguishes framed records from
        // the historical Protobuf payload. Version 1 stores the serializer ID and UTF-8 manifest length
        // as little-endian Int32s, followed by the manifest and payload.
        private const byte RecordMarker = 0;
        private const byte RecordVersion = 1;
        private const int SerializerIdOffset = 2;
        private const int ManifestLengthOffset = SerializerIdOffset + sizeof(int);
        private const int RecordHeaderSize = ManifestLengthOffset + sizeof(int);

        private readonly Config _config;
        private readonly Akka.Serialization.Serialization _serialization;
        private readonly Serializer _serializer;
        private readonly ReplicatorMessageSerializer _legacySerializer;
        private readonly string _legacyManifest;
        private readonly long _mapSize;
        private readonly bool _migrate;
        private FileStream? _lease;

        private readonly TimeSpan _writeBehindInterval;
        private readonly string _path;
        private string? _dir;

        private readonly Dictionary<string, DurableDataEnvelope> _pending = new();
        private readonly ArrayBufferWriter<byte> _recordBuffer = new();
        private readonly ILoggingAdapter _log;

        public LmdbDurableStore(Config config)
        {
            _config = config.GetConfig("lmdb");
            if (_config.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<LmdbDurableStore>("akka.cluster.distributed-data.durable.lmdb");

            _log = Context.GetLogger();

            var system = (ExtendedActorSystem)Context.System;
            _serialization = system.Serialization;
            _serializer = _serialization.FindSerializerForType(typeof(DurableDataEnvelope));
            _legacySerializer = new ReplicatorMessageSerializer(system);
            _legacyManifest = _legacySerializer.Manifest(new DurableDataEnvelope(GCounter.Empty));

            var useWriteBehind = _config.GetString("write-behind-interval", "").ToLowerInvariant();
            _writeBehindInterval = 
                useWriteBehind is "off" or "false" or "no" ? 
                    TimeSpan.Zero :
                    _config.GetTimeSpan("write-behind-interval");

            _mapSize = _config.GetByteSize("map-size") ?? 100 * 1024 * 1024;

            _migrate = _config.GetString("migration-mode", "auto").ToLowerInvariant() switch
            {
                "auto" => true,
                "off" => false,
                _ => throw new ConfigurationException("Expected durable.lmdb.migration-mode to be auto or off.")
            };
            _path = _config.GetString("dir");

            if (string.IsNullOrEmpty(_path))
            {
                _log.Warning("No directory path configured for LMDB durable store, using default path");
                _path = DatabaseName;
            }

            Init();
        }

        protected override void PostRestart(Exception reason)
        {
            base.PostRestart(reason);
            if (reason is LoadFailedException)
            {
                Context.Stop(Self);
                return;
            }

            // The replicator does not send LoadAll again after a write failure.
            _lease = LmdbFiles.Acquire(_dir!);
            try
            {
                LmdbStartup.CheckCurrent(_dir!, _mapSize);
                Become(Active);
            }
            catch
            {
                _lease.Dispose();
                throw;
            }
        }

        protected override void PostStop()
        {
            try
            {
                base.PostStop();
                DoWriteBehind();
            }
            finally
            {
                _lease?.Dispose();
            }
        }

        protected override void PreStart()
        {
            base.PreStart();

            _dir = _path.EndsWith(DatabaseName)
                ? Path.GetFullPath($"{_path}-{Context.System.Name}-{Self.Path.Parent?.Name}-{Cluster.Cluster.Get(Context.System).SelfAddress.Port}")
                : Path.GetFullPath(_path);
            if (!Directory.Exists(_dir))
                Directory.CreateDirectory(_dir);
            
            _log.Info($"Using durable data in LMDB directory [{_dir}]");
        }

        private LightningEnvironment GetLightningEnvironment()
        {
            var t0 = Stopwatch.StartNew();      
         
            var env = new LightningEnvironment(_dir ?? throw new InvalidOperationException("The LMDB directory is not initialized."))
            {
                MapSize = _mapSize,
                MaxDatabases = 1
            };
            env.Open(EnvironmentOpenFlags.NoLock);

            using (var tx = env.BeginTransaction())
            using (tx.OpenDatabase(DatabaseName, new DatabaseConfiguration { Flags = DatabaseOpenFlags.Create }))
            {
                tx.Commit();
            }

            t0.Stop();
            if (_log.IsDebugEnabled)
                _log.Debug($"Init of LMDB in directory [{_dir}] took [{t0.ElapsedMilliseconds} ms]");

            return env;
        }

        private ReadOnlySpan<byte> WriteRecord(DurableDataEnvelope envelope)
        {
            _recordBuffer.ResetWrittenCount();
            var manifest = Akka.Serialization.Serialization.ManifestFor(_serializer, envelope);
            var manifestLength = Encoding.UTF8.GetByteCount(manifest);
            var headerLength = checked(RecordHeaderSize + manifestLength);
            var header = _recordBuffer.GetSpan(headerLength);

            header[0] = RecordMarker;
            header[1] = RecordVersion;
            BinaryPrimitives.WriteInt32LittleEndian(header[SerializerIdOffset..], _serializer.Identifier);
            BinaryPrimitives.WriteInt32LittleEndian(header[ManifestLengthOffset..], manifestLength);
            Encoding.UTF8.GetBytes(manifest, header.Slice(RecordHeaderSize, manifestLength));
            _recordBuffer.Advance(headerLength);

            if (_serializer is SerializerV2 serializerV2)
                serializerV2.Serialize(envelope, _recordBuffer);
            else
                _recordBuffer.Write(_serializer.ToBinary(envelope));

            return _recordBuffer.WrittenSpan;
        }

        private void PutRecord(LightningTransaction tx, LightningDatabase db, string key, DurableDataEnvelope envelope)
        {
            const int MaxStackKeySize = 512;
            var keyLength = Encoding.UTF8.GetByteCount(key);
            Span<byte> keyBytes = keyLength <= MaxStackKeySize ? stackalloc byte[keyLength] : new byte[keyLength];
            Encoding.UTF8.GetBytes(key, keyBytes);
            tx.Put(db, keyBytes, WriteRecord(envelope));
        }

        private DurableDataEnvelope ReadRecord(byte[] record)
        {
            if (record.Length == 0 || record[0] != RecordMarker)
                return (DurableDataEnvelope)_legacySerializer.FromBinary(record, _legacyManifest);

            if (record.Length < RecordHeaderSize || record[1] != RecordVersion)
                throw new SerializationException("Invalid or unsupported LMDB record header.");

            var serializerId = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(SerializerIdOffset));
            var manifestLength = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(ManifestLengthOffset));
            if (manifestLength < 0 || manifestLength > record.Length - RecordHeaderSize)
                throw new SerializationException("Invalid LMDB record manifest length.");

            var manifest = new ReadOnlySequence<byte>(record.AsMemory(RecordHeaderSize, manifestLength));
            var payload = new ReadOnlySequence<byte>(record.AsMemory(RecordHeaderSize + manifestLength));
            if (_serialization.Deserialize(payload, serializerId, manifest) is DurableDataEnvelope envelope)
                return envelope;

            throw new SerializationException($"Serializer [{serializerId}] did not return a durable DistributedData envelope.");
        }

        private void Active()
        {
            Receive<Store>(store =>
            {
                try
                {
                    if (_writeBehindInterval == TimeSpan.Zero)
                    {
                        using (var env = GetLightningEnvironment())
                        using(var tx = env.BeginTransaction())
                        using (var db = tx.OpenDatabase(DatabaseName))
                        {
                            try
                            {
                                PutRecord(tx, db, store.Key, store.Data);
                                tx.Commit();
                            }
                            catch (Exception)
                            {
                                tx.Abort();
                                throw;
                            }
                        }
                    }
                    else
                    {
                        // Start the flush timer with the first pending write only. Restarting it on
                        // every Store would postpone the flush for as long as writes keep coming.
                        if (_pending.Count == 0)
                            Timers.StartSingleTimer("write-behind", WriteBehind.Instance, _writeBehindInterval);
                        _pending[store.Key] = store.Data;
                    }

                    store.Reply?.ReplyTo.Tell(store.Reply.SuccessMessage);
                }
                catch (Exception cause)
                {
                    _log.Error(cause, "Failed to store [{0}]:{1}", store.Key, cause);
                    store.Reply?.ReplyTo.Tell(store.Reply.FailureMessage);
                    throw;
                }
            });

            Receive<WriteBehind>(_ => DoWriteBehind());
        }

        private void Init()
        {
            Receive<LoadAll>(_ =>
            {
                var t0 = Stopwatch.StartNew();
                try
                {
                    _lease = LmdbFiles.Acquire(_dir!);
                    var data = ImmutableDictionary.CreateBuilder<string, DurableDataEnvelope>();
                    LmdbStartup.Load(_dir!, _mapSize, _migrate, (key, value) =>
                    {
                        // Deserialized objects may retain payload slices after the transaction ends.
                        data.Add(Encoding.UTF8.GetString(key), ReadRecord(value.ToArray()));
                    }, _log);

                    if (data.Count > 0)
                        Sender.Tell(new LoadData(data.ToImmutable()));
                    Sender.Tell(LoadAllCompleted.Instance);
                    if (_log.IsDebugEnabled)
                        _log.Debug($"Load all of [{data.Count}] entries took [{t0.ElapsedMilliseconds} ms]");

                    Become(Active);
                }
                catch (Exception e)
                {
                    _lease?.Dispose();
                    throw new LoadFailedException($"failed to load durable distributed-data in [{_dir}]. Check directory ownership, volume and store format before retrying.", e);
                }
            });
        }

        private void DoWriteBehind()
        {
            if (_pending.Count > 0)
            {
                var t0 = Stopwatch.StartNew();
                using (var env = GetLightningEnvironment())
                using (var tx = env.BeginTransaction())
                {
                    try
                    {
                        using (var db = tx.OpenDatabase(DatabaseName))
                        {
                            foreach (var entry in _pending)
                                PutRecord(tx, db, entry.Key, entry.Value);
                            tx.Commit();

                            t0.Stop();
                            if (_log.IsDebugEnabled)
                            {
                                _log.Debug($"store and commit of [{_pending.Count}] entries took {t0.ElapsedMilliseconds} ms");
                            }
                        }
                    }
                    catch (Exception cause)
                    {
                        _log.Error(cause, "failed to store [{0}]", string.Join(", ", _pending.Keys));
                        tx.Abort();
                        throw;
                    }
                    finally
                    {
                        t0.Stop();
                        _pending.Clear();
                    }
                }
            }
        }

        public ITimerScheduler Timers { get; set; } = null!; // Injected by the actor system.
    }
}
