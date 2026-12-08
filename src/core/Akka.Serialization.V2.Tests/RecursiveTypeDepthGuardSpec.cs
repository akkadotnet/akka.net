//-----------------------------------------------------------------------
// <copyright file="RecursiveTypeDepthGuardSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using Akka.Actor;
using Akka.Configuration;
using Akka.Serialization.V2.Tests.Harness;
using Akka.TestKit;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Akka.Serialization.V2.Tests;

/// <summary>
/// A message type that can contain itself (directly, or through a union or collection) is read, written
/// and sized by generated methods that call themselves once per level. Without a limit, a payload a few
/// hundred kilobytes long nests deep enough to overflow the thread stack, which kills the process. The
/// generator finds those types from the type graph and wraps their methods in the nesting-depth guard
/// <see cref="AkkaSerializer"/> already applies to envelope payloads (100 levels, one shared counter), so
/// the 101st level throws a catchable <see cref="SerializationException"/>. Types that cannot recurse get
/// no guard.
/// </summary>
public sealed class RecursiveTypeDepthGuardSpec : AkkaSpec
{
    private const int MaxDepth = 100;
    private const int DepthGuardSerializerId = 120911;
    private const int GeneratedTestSerializerId = 120101;

    // Bound through HOCON so an envelope payload (an object-typed field of GeneratedTestSerializer's
    // AttributeInnerEnvelope) can hold a DepthChain and resolve its serializer at runtime.
    private static readonly Config SerializerConfig = ConfigurationFactory.ParseString(@"
        akka.actor {
            serializers {
                generated-test = ""Akka.Serialization.V2.Tests.GeneratedTestSerializer, Akka.Serialization.V2.Tests""
                depth-guard = ""Akka.Serialization.V2.Tests.DepthGuardSerializer, Akka.Serialization.V2.Tests""
            }
            serialization-bindings {
                ""Akka.Serialization.V2.Tests.IGeneratedTestProtocol, Akka.Serialization.V2.Tests"" = generated-test
                ""Akka.Serialization.V2.Tests.IDepthGuardProtocol, Akka.Serialization.V2.Tests"" = depth-guard
            }
        }");

    public RecursiveTypeDepthGuardSpec(ITestOutputHelper output) : base(SerializerConfig, output)
    {
    }

    private DepthGuardSerializer Serializer => (DepthGuardSerializer)Sys.Serialization.FindSerializerForType(typeof(DepthChain));

    private static DepthChain BuildChain(int nodes)
    {
        DepthNode? head = null;
        for (var i = nodes; i > 0; i--)
            head = new DepthNode(i, head);
        return new DepthChain(head!);
    }

    // { 1: { 1: 0, 2: { 1: 0, 2: ... nil } } }: four bytes per node, as an attacker would write it.
    private static byte[] CraftChain(int nodes)
    {
        var bytes = new List<byte> { 0x81, 0x01 };
        for (var i = 0; i < nodes; i++)
            bytes.AddRange(new byte[] { 0x82, 0x01, 0x00, 0x02 });
        bytes.Add(0xc0);
        return bytes.ToArray();
    }

    // An ElementTreeHolder whose root is `branches` nested ElementBranch union frames around one leaf.
    private static byte[] CraftUnionTree(int branches)
    {
        var bytes = new List<byte> { 0x81, 0x01 };
        for (var i = 0; i < branches; i++)
        {
            bytes.AddRange(new byte[] { 0x82, 0x01 });
            AddString(bytes, "element-branch-v1");
            bytes.AddRange(new byte[] { 0x02, 0x81, 0x01, 0x91 });
        }

        bytes.AddRange(new byte[] { 0x82, 0x01 });
        AddString(bytes, "element-leaf-v1");
        bytes.AddRange(new byte[] { 0x02, 0x81, 0x01, 0x01 });
        return bytes.ToArray();
    }

    private static void AddString(List<byte> bytes, string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        bytes.Add((byte)(0xa0 | utf8.Length));
        bytes.AddRange(utf8);
    }

    [Fact(DisplayName = "Should_ReadChain_When_RecursiveTypeNestsExactlyToTheLimit")]
    public void Should_ReadChain_When_RecursiveTypeNestsExactlyToTheLimit()
    {
        var chain = (DepthChain)Serializer.FromBinary(CraftChain(MaxDepth), "depth-chain-v1");

        var count = 0;
        for (var node = chain.Head; node is not null; node = node.Next)
            count++;
        count.Should().Be(MaxDepth);
    }

    [Fact(DisplayName = "Should_ThrowSerializationException_When_RecursiveTypeNestsOnePastTheLimitOnRead")]
    public void Should_ThrowSerializationException_When_RecursiveTypeNestsOnePastTheLimitOnRead()
    {
        // Before the guard, the same payload at 60,000 nodes (about 240 KB, under Artery's frame limit)
        // overflowed the stack and killed the process.
        Action read = () => Serializer.FromBinary(CraftChain(MaxDepth + 1), "depth-chain-v1");

        read.Should().Throw<SerializationException>().WithMessage("*maximum depth of 100*");
    }

    [Fact(DisplayName = "Should_ReadUnionTree_When_UnionMemberNestsExactlyToTheLimit")]
    public void Should_ReadUnionTree_When_UnionMemberNestsExactlyToTheLimit()
    {
        var serializer = new ElementUnionSerializer((ExtendedActorSystem)Sys);

        var tree = (ElementTreeHolder)serializer.FromBinary(CraftUnionTree(MaxDepth), "element-tree-v1");

        var branches = 0;
        for (var node = tree.Root; node is ElementBranch branch; node = branch.Children.Single())
            branches++;
        branches.Should().Be(MaxDepth);
    }

    [Fact(DisplayName = "Should_ThrowSerializationException_When_UnionMemberNestsOnePastTheLimitOnRead")]
    public void Should_ThrowSerializationException_When_UnionMemberNestsOnePastTheLimitOnRead()
    {
        // A union member holding a list of its own union: before the guard, 30,000 levels crashed the process.
        var serializer = new ElementUnionSerializer((ExtendedActorSystem)Sys);

        Action read = () => serializer.FromBinary(CraftUnionTree(MaxDepth + 1), "element-tree-v1");

        read.Should().Throw<SerializationException>().WithMessage("*maximum depth of 100*");
    }

    [Fact(DisplayName = "Should_RoundTripWithExactSize_When_RecursiveTypeNestsExactlyToTheLimit")]
    public void Should_RoundTripWithExactSize_When_RecursiveTypeNestsExactlyToTheLimit()
    {
        var chain = BuildChain(MaxDepth);

        var bytes = Serializer.ToBinary(chain);

        Serializer.SizeHint(chain).Should().Be(bytes.Length);
        bytes.Should().Equal(CraftChainWithValues(MaxDepth));
        ((DepthChain)Serializer.FromBinary(bytes, "depth-chain-v1")).Head.Value.Should().Be(1);
    }

    [Fact(DisplayName = "Should_ThrowSerializationException_When_RecursiveTypeNestsOnePastTheLimitOnWriteOrSize")]
    public void Should_ThrowSerializationException_When_RecursiveTypeNestsOnePastTheLimitOnWriteOrSize()
    {
        // The writer refuses what no reader would accept, so the failure surfaces on the sender.
        var chain = BuildChain(MaxDepth + 1);

        ((Action)(() => Serializer.ToBinary(chain))).Should().Throw<SerializationException>().WithMessage("*maximum depth of 100*");
        ((Action)(() => Serializer.SizeHint(chain))).Should().Throw<SerializationException>().WithMessage("*maximum depth of 100*");
    }

    [Fact(DisplayName = "Should_LeaveTheThreadUsable_When_TheDepthGuardHasThrown")]
    public void Should_LeaveTheThreadUsable_When_TheDepthGuardHasThrown()
    {
        // The counter is thread-static; every level exits in a finally, so a failure must not leave it raised.
        ((Action)(() => Serializer.FromBinary(CraftChain(MaxDepth + 1), "depth-chain-v1"))).Should().Throw<SerializationException>();
        ((Action)(() => Serializer.ToBinary(BuildChain(MaxDepth + 1)))).Should().Throw<SerializationException>();

        Serializer.FromBinary(CraftChain(MaxDepth), "depth-chain-v1").Should().BeOfType<DepthChain>();
        Serializer.ToBinary(BuildChain(MaxDepth)).Length.Should().Be(CraftChainWithValues(MaxDepth).Length);
    }

    [Fact(DisplayName = "Should_CountEnvelopeAndRecursiveNestingTogether_When_AnEnvelopeHoldsARecursiveType")]
    public void Should_CountEnvelopeAndRecursiveNestingTogether_When_AnEnvelopeHoldsARecursiveType()
    {
        // 10 envelope levels around a chain: the chain gets the remaining 90 levels.
        object Wrap(object payload)
        {
            for (var i = 0; i < 10; i++)
                payload = new AttributeInnerEnvelope("lvl-" + i, payload);
            return payload;
        }

        var fits = Wrap(BuildChain(MaxDepth - 10));
        var tooDeep = Wrap(BuildChain(MaxDepth - 9));

        var bytes = Sys.Serialization.Serialize(fits);
        Sys.Serialization.Deserialize(bytes, GeneratedTestSerializerId, "attribute-inner-envelope-v1").Should().BeOfType<AttributeInnerEnvelope>();
        ((Action)(() => Sys.Serialization.Serialize(tooDeep))).Should().Throw<SerializationException>().WithMessage("*maximum depth of 100*");
    }

    // The bytes BuildChain(nodes) writes: node values 1..nodes.
    private static byte[] CraftChainWithValues(int nodes)
    {
        var bytes = new List<byte> { 0x81, 0x01 };
        for (var i = 1; i <= nodes; i++)
            bytes.AddRange(new byte[] { 0x82, 0x01, (byte)i, 0x02 });
        bytes.Add(0xc0);
        return bytes.ToArray();
    }

    // ----- generated code -----

    private const string GoldenHintName = "RecursiveGoldenSerializer.AkkaSerialization.g.cs";

    private const string GoldenSource = """
        #nullable enable
        using System.Collections.Generic;
        using Akka.Serialization.V2;

        namespace RecursiveGolden;

        public interface IProtocol
        {
        }

        // Recursive through itself.
        [AkkaSerializable]
        public sealed record Node([property: AkkaField(1)] int Value, [property: AkkaField(2)] Node? Next);

        // Recursive through each other.
        [AkkaSerializable]
        public sealed record Ping([property: AkkaField(1)] Pong? Reply);

        [AkkaSerializable]
        public sealed record Pong([property: AkkaField(1)] Ping? Reply);

        // Recursive through a union in a collection; the leaf is not.
        public interface ITree
        {
        }

        [AkkaSerializable(Manifest = "leaf-v1")]
        public sealed record Leaf([property: AkkaField(1)] int Value) : ITree;

        [AkkaSerializable(Manifest = "branch-v1")]
        public sealed record Branch([property: AkkaField(1)] List<ITree> Children) : ITree;

        // Holds the recursive types, but is not recursive itself.
        [AkkaSerializable(Manifest = "holder-v1")]
        public sealed record Holder(
            [property: AkkaField(1)] Node Head,
            [property: AkkaField(2)] Ping Ping,
            [property: AkkaField(3)] ITree Tree) : IProtocol;

        [AkkaSerializer<IProtocol>("recursive-golden", 150311)]
        public sealed partial class RecursiveGoldenSerializer : AkkaSerializer
        {
            public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
        }
        """;

    [Fact(DisplayName = "Should_GuardOnlyTypesOnACycle_When_GeneratingRecursiveTypes")]
    public void Should_GuardOnlyTypesOnACycle_When_GeneratingRecursiveTypes()
    {
        var result = GeneratorTestHarness.Run(GoldenSource);

        result.GeneratorDiagnostics.Should().BeEmpty();
        result.CompileDiagnostics
            .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning && diagnostic.Id != "CS1701")
            .Select(diagnostic => diagnostic.ToString())
            .Should().BeEmpty();
        var generated = result.GeneratedSources[GoldenHintName];
        foreach (var guarded in new[] { "Node", "Ping", "Pong", "Branch" })
            GuardedMethods(generated, guarded).Should().Be(3, $"{guarded} is on a cycle, so its read, write and size are guarded");
        foreach (var unguarded in new[] { "Leaf", "Holder" })
            GuardedMethods(generated, unguarded).Should().Be(0, $"{unguarded} cannot recurse");

        GoldenBaseline.Compare(GoldenHintName, generated).Should().BeNull();
    }

    // How many of the type's generated Read/Write/SizeOf methods enter the depth guard.
    private static int GuardedMethods(string generated, string typeName)
    {
        var count = 0;
        foreach (var declaration in new[] { $"global::RecursiveGolden.{typeName} Read", "private void Write", "private int SizeOf" })
        {
            var start = generated.IndexOf(declaration + typeName + "_", StringComparison.Ordinal);
            start.Should().BeGreaterThan(0, $"{declaration}{typeName} is generated");
            var end = generated.IndexOf("\n    }\n", start, StringComparison.Ordinal);
            if (generated.Substring(start, end - start).Contains("EnterNestedMessage();", StringComparison.Ordinal))
                count++;
        }

        return count;
    }
}

// ----- types the build generates a serializer for -----

public interface IDepthGuardProtocol
{
}

[AkkaSerializer<IDepthGuardProtocol>("depth-guard", 120911)]
public sealed partial class DepthGuardSerializer : AkkaSerializer
{
    public static partial global::Akka.Serialization.SerializerDetails CreateSerializerDetails(global::Akka.Actor.ExtendedActorSystem system);
}

[AkkaSerializable]
public sealed record DepthNode([property: AkkaField(1)] int Value, [property: AkkaField(2)] DepthNode? Next);

[AkkaSerializable(Manifest = "depth-chain-v1")]
public sealed record DepthChain([property: AkkaField(1)] DepthNode Head) : IDepthGuardProtocol;
