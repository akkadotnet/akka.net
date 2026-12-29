// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System.Runtime.Serialization;
using System.Text;
using Akka.Actor;
using Akka.Configuration;
using Akka.Serialization;

namespace Akka.DistributedData.Tests.LightningDb;

internal sealed record GoldenNote(string Text);

internal sealed class GoldenNoteSerializer(ExtendedActorSystem system) : SerializerWithStringManifest(system)
{
    private const string NoteManifest = "note-v1";
    internal const int Id = 871601;

    internal static Config Binding { get; } = ConfigurationFactory.ParseString($$"""
        akka.actor.serializers.golden-note = "{{typeof(GoldenNoteSerializer).AssemblyQualifiedName}}"
        akka.actor.serialization-bindings."{{typeof(GoldenNote).AssemblyQualifiedName}}" = golden-note
        """);

    public override int Identifier => Id;
    public override string Manifest(object o) => NoteManifest;
    public override byte[] ToBinary(object obj) => Encoding.UTF8.GetBytes(((GoldenNote)obj).Text);

    public override object FromBinary(byte[] bytes, string manifest) => manifest == NoteManifest
        ? new GoldenNote(Encoding.UTF8.GetString(bytes))
        : throw new SerializationException($"Unexpected note manifest {manifest}.");
}
