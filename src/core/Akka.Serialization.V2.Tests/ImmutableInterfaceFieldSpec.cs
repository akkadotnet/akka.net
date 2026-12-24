//-----------------------------------------------------------------------
// <copyright file="ImmutableInterfaceFieldSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Serialization.V2.Tests.Harness;
using FluentAssertions;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// <c>IImmutableList&lt;T&gt;</c>, <c>IImmutableSet&lt;T&gt;</c> and
/// <c>IImmutableDictionary&lt;TKey,TValue&gt;</c> fields. The wire format is identical to the concrete
/// sibling (<c>ImmutableList</c>/<c>ImmutableHashSet</c>/<c>ImmutableDictionary</c>); a read always
/// materializes that concrete default, whatever implementation the writer held.
/// </summary>
public sealed class ImmutableInterfaceFieldSpec : IAsyncLifetime
{
    private ActorSystem _system = null!;
    private ImmutableInterfaceTestSerializer _serializer = null!;

    public ValueTask InitializeAsync()
    {
        _system = ActorSystem.Create("immutable-interface-field-spec");
        _serializer = new ImmutableInterfaceTestSerializer((ExtendedActorSystem)_system);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _system.Terminate();
    }

    [Fact(DisplayName = "Should_RoundTripPopulatedIImmutableSet_When_BackedByImmutableHashSet")]
    public void Should_RoundTripPopulatedIImmutableSet_When_BackedByImmutableHashSet()
    {
        var recovered = RoundTrip(new ImmSetMessage(ImmutableHashSet.Create(1, 2, 3)));
        recovered.Values.Should().BeOfType<ImmutableHashSet<int>>();
        recovered.Values.OrderBy(x => x).Should().Equal(1, 2, 3);
    }

    [Fact(DisplayName = "Should_RoundTripPopulatedIImmutableList_When_BackedByImmutableList")]
    public void Should_RoundTripPopulatedIImmutableList_When_BackedByImmutableList()
    {
        var recovered = RoundTrip(new ImmListMessage(ImmutableList.Create("a", "b", "c")));
        recovered.Values.Should().BeOfType<ImmutableList<string>>();
        recovered.Values.Should().Equal("a", "b", "c");
    }

    [Fact(DisplayName = "Should_RoundTripPopulatedIImmutableDictionary_When_BackedByImmutableDictionary")]
    public void Should_RoundTripPopulatedIImmutableDictionary_When_BackedByImmutableDictionary()
    {
        var recovered = RoundTrip(new ImmDictMessage(ImmutableDictionary<string, int>.Empty.Add("one", 1).Add("two", 2)));
        recovered.Map.Should().BeOfType<ImmutableDictionary<string, int>>();
        recovered.Map.Should().BeEquivalentTo(new Dictionary<string, int> { ["one"] = 1, ["two"] = 2 });
    }

    [Fact(DisplayName = "Should_RoundTripEmptyAndNull_When_InterfaceFieldsAreNullable")]
    public void Should_RoundTripEmptyAndNull_When_InterfaceFieldsAreNullable()
    {
        var empty = RoundTrip(new ImmNullableMessage(ImmutableList<int>.Empty, ImmutableHashSet<int>.Empty, ImmutableDictionary<string, int>.Empty));
        empty.MaybeList.Should().NotBeNull().And.BeEmpty();
        empty.MaybeSet.Should().NotBeNull().And.BeEmpty();
        empty.MaybeMap.Should().NotBeNull().And.BeEmpty();

        var nulls = RoundTrip(new ImmNullableMessage(null, null, null));
        nulls.MaybeList.Should().BeNull();
        nulls.MaybeSet.Should().BeNull();
        nulls.MaybeMap.Should().BeNull();
    }

    [Fact(DisplayName = "Should_RoundTripNestedInterfaces_When_DictionaryOfSets")]
    public void Should_RoundTripNestedInterfaces_When_DictionaryOfSets()
    {
        var message = new ImmNestedMessage(ImmutableDictionary<string, IImmutableSet<int>>.Empty
            .Add("a", ImmutableHashSet.Create(1, 2))
            .Add("b", ImmutableSortedSet.Create(3)));

        var recovered = RoundTrip(message);
        recovered.Grouped.Should().HaveCount(2);
        recovered.Grouped["a"].OrderBy(x => x).Should().Equal(1, 2);
        recovered.Grouped["b"].Should().Equal(3);
        _serializer.SizeHint(message).Should().Be(_serializer.ToBinary(message).Length);
    }

    [Fact(DisplayName = "Should_RoundTripMessageElements_When_InterfaceElementIsAkkaSerializable")]
    public void Should_RoundTripMessageElements_When_InterfaceElementIsAkkaSerializable()
    {
        var recovered = RoundTrip(new ImmElementsMessage(
            ImmutableHashSet.Create(new ImmItem("x", 1), new ImmItem("y", 2)),
            ImmutableList.Create(new ImmItem("z", 3)),
            ImmutableDictionary<string, ImmItem>.Empty.Add("k", new ImmItem("w", 4))));

        recovered.Set.Should().BeEquivalentTo(new[] { new ImmItem("x", 1), new ImmItem("y", 2) });
        recovered.List.Should().Equal(new ImmItem("z", 3));
        recovered.Map["k"].Should().Be(new ImmItem("w", 4));
    }

    [Fact(DisplayName = "Should_RoundTripFormatterServedElements_When_InterfaceElementHasFormatter")]
    public void Should_RoundTripFormatterServedElements_When_InterfaceElementHasFormatter()
    {
        var local = new Address("akka.tcp", "sys", "host", 1);
        var remote = new Address("akka.tcp", "sys", "other", 2);
        var message = new ImmAddressMessage(
            ImmutableHashSet.Create(local, remote),
            ImmutableList.Create(remote, local),
            ImmutableDictionary<Address, int>.Empty.Add(local, 1));

        var recovered = RoundTrip(message);
        recovered.Set.Should().BeEquivalentTo(new[] { local, remote });
        recovered.List.Should().Equal(remote, local);
        recovered.Map.Should().BeEquivalentTo(new Dictionary<Address, int> { [local] = 1 });
        _serializer.SizeHint(message).Should().Be(_serializer.ToBinary(message).Length);
    }

    [Fact(DisplayName = "Should_RoundTripNullableElements_When_InterfaceListHoldsNullableInts")]
    public void Should_RoundTripNullableElements_When_InterfaceListHoldsNullableInts()
    {
        RoundTrip(new ImmNullableElementMessage(ImmutableList.Create<int?>(1, null, 3))).Values
            .Should().Equal(1, null, 3);
    }

    [Fact(DisplayName = "Should_ReadBackConcreteDefaults_When_WriterHeldSortedOrCustomComparerImplementations")]
    public void Should_ReadBackConcreteDefaults_When_WriterHeldSortedOrCustomComparerImplementations()
    {
        var set = RoundTrip(new ImmSetMessage(ImmutableSortedSet.Create(3, 1, 2)));
        set.Values.Should().BeOfType<ImmutableHashSet<int>>();
        set.Values.OrderBy(x => x).Should().Equal(1, 2, 3);

        var caseInsensitive = RoundTrip(new ImmStringSetMessage(ImmutableHashSet.Create(System.StringComparer.OrdinalIgnoreCase, "A", "b")));
        caseInsensitive.Values.Should().BeOfType<ImmutableHashSet<string>>();
        caseInsensitive.Values.OrderBy(x => x, System.StringComparer.Ordinal).Should().Equal("A", "b");

        var map = RoundTrip(new ImmDictMessage(ImmutableSortedDictionary<string, int>.Empty.Add("b", 2).Add("a", 1)));
        map.Map.Should().BeOfType<ImmutableDictionary<string, int>>();
        map.Map.Should().BeEquivalentTo(new Dictionary<string, int> { ["a"] = 1, ["b"] = 2 });

        var list = RoundTrip(new ImmListMessage(ImmutableArray.Create("p", "q")));
        list.Values.Should().BeOfType<ImmutableList<string>>();
        list.Values.Should().Equal("p", "q");
    }

    [Fact(DisplayName = "Should_WriteSameBytesAsConcreteSibling_When_InterfaceFieldHoldsSameContent")]
    public void Should_WriteSameBytesAsConcreteSibling_When_InterfaceFieldHoldsSameContent()
    {
        var set = ImmutableHashSet.Create(10, 20, 30);
        _serializer.ToBinary(new ImmSetMessage(set)).Should().Equal(_serializer.ToBinary(new ImmConcreteSetMessage(set)));

        var list = ImmutableList.Create("a", "b");
        _serializer.ToBinary(new ImmListMessage(list)).Should().Equal(_serializer.ToBinary(new ImmConcreteListMessage(list)));

        var map = ImmutableDictionary<string, int>.Empty.Add("a", 1).Add("b", 2).Add("c", 3);
        _serializer.ToBinary(new ImmDictMessage(map)).Should().Equal(_serializer.ToBinary(new ImmConcreteDictMessage(map)));

        // The fallback (non-concrete) enumeration path writes the same elements in its own order.
        var sorted = ImmutableSortedSet.Create(1, 2, 3);
        _serializer.ToBinary(new ImmSetMessage(sorted)).Should().Equal(0x81, 0x01, 0x93, 0x01, 0x02, 0x03);
    }

    [Fact(DisplayName = "Should_ReportSizeHintEqualToWrittenBytes_When_InterfaceFieldsArePopulated")]
    public void Should_ReportSizeHintEqualToWrittenBytes_When_InterfaceFieldsArePopulated()
    {
        var messages = new IImmutableInterfaceProtocol[]
        {
            new ImmSetMessage(ImmutableHashSet.Create(1, 2, 3)),
            new ImmSetMessage(ImmutableSortedSet.Create(1, 2, 3)),
            new ImmListMessage(ImmutableList.Create("a", "bb")),
            new ImmListMessage(ImmutableArray.Create("a", "bb")),
            new ImmDictMessage(ImmutableDictionary<string, int>.Empty.Add("a", 1)),
            new ImmDictMessage(ImmutableSortedDictionary<string, int>.Empty.Add("a", 1)),
            new ImmNullableMessage(null, ImmutableHashSet.Create(1), null),
        };

        foreach (var message in messages)
            _serializer.SizeHint(message).Should().Be(_serializer.ToBinary(message).Length);
    }

    [Fact(DisplayName = "Should_NotReportAKKASG003_When_FieldIsImmutableInterfaceCollection")]
    public void Should_NotReportAKKASG003_When_FieldIsImmutableInterfaceCollection()
    {
        const string source = """
            #nullable enable
            using System.Collections.Immutable;
            using Akka.Serialization.V2;

            namespace ImmutableInterfaces.Diagnostics;

            public interface IDrawing { }

            [AkkaSerializer<IDrawing>("drawing", 160002)]
            public sealed partial class DrawingSerializer : AkkaSerializer
            { public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system); }

            [AkkaSerializable(Manifest = "holder")]
            public sealed record Holder(
                [property: AkkaField(1)] IImmutableSet<int> Set,
                [property: AkkaField(2)] IImmutableList<string> List,
                [property: AkkaField(3)] IImmutableDictionary<string, IImmutableSet<int>> Map) : IDrawing;
            """;

        var result = GeneratorTestHarness.Run(source);

        result.GeneratorDiagnostics.Should().NotContain(d => d.Id == "AKKASG003");
        result.AllDiagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).Should().BeEmpty();
    }

    private TMessage RoundTrip<TMessage>(TMessage message)
        where TMessage : class, IImmutableInterfaceProtocol
    {
        var bytes = _serializer.ToBinary(message);
        var manifest = _serializer.Manifest(message);
        return _serializer.FromBinary(bytes, manifest).Should().BeOfType<TMessage>().Subject;
    }
}

public interface IImmutableInterfaceProtocol
{
}

[AkkaSerializer<IImmutableInterfaceProtocol>("immutable-interface-test", 120107)]
[AkkaSerializerFormatter<Address, AddressFormatter>]
public sealed partial class ImmutableInterfaceTestSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

[AkkaSerializable]
public sealed record ImmItem(
    [property: AkkaField(1)] string Name,
    [property: AkkaField(2)] int Value);

[AkkaSerializable(Manifest = "iimm-set-v1")]
public sealed record ImmSetMessage(
    [property: AkkaField(1)] IImmutableSet<int> Values) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-string-set-v1")]
public sealed record ImmStringSetMessage(
    [property: AkkaField(1)] IImmutableSet<string> Values) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-list-v1")]
public sealed record ImmListMessage(
    [property: AkkaField(1)] IImmutableList<string> Values) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-dict-v1")]
public sealed record ImmDictMessage(
    [property: AkkaField(1)] IImmutableDictionary<string, int> Map) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-concrete-set-v1")]
public sealed record ImmConcreteSetMessage(
    [property: AkkaField(1)] ImmutableHashSet<int> Values) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-concrete-list-v1")]
public sealed record ImmConcreteListMessage(
    [property: AkkaField(1)] ImmutableList<string> Values) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-concrete-dict-v1")]
public sealed record ImmConcreteDictMessage(
    [property: AkkaField(1)] ImmutableDictionary<string, int> Map) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-nullable-v1")]
public sealed record ImmNullableMessage(
    [property: AkkaField(1)] IImmutableList<int>? MaybeList,
    [property: AkkaField(2)] IImmutableSet<int>? MaybeSet,
    [property: AkkaField(3)] IImmutableDictionary<string, int>? MaybeMap) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-nested-v1")]
public sealed record ImmNestedMessage(
    [property: AkkaField(1)] IImmutableDictionary<string, IImmutableSet<int>> Grouped) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-elements-v1")]
public sealed record ImmElementsMessage(
    [property: AkkaField(1)] IImmutableSet<ImmItem> Set,
    [property: AkkaField(2)] IImmutableList<ImmItem> List,
    [property: AkkaField(3)] IImmutableDictionary<string, ImmItem> Map) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-address-v1")]
public sealed record ImmAddressMessage(
    [property: AkkaField(1)] IImmutableSet<Address> Set,
    [property: AkkaField(2)] IImmutableList<Address> List,
    [property: AkkaField(3)] IImmutableDictionary<Address, int> Map) : IImmutableInterfaceProtocol;

[AkkaSerializable(Manifest = "iimm-nullable-elements-v1")]
public sealed record ImmNullableElementMessage(
    [property: AkkaField(1)] IImmutableList<int?> Values) : IImmutableInterfaceProtocol;
