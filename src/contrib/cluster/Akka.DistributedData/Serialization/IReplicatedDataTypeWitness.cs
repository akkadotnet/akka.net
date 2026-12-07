// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable

namespace Akka.DistributedData.Serialization;

/// <summary>
/// INTERNAL API. Lets a generated serializer supply the self-typed CRDTs it owns as
/// dictionary value types without runtime generic construction.
/// </summary>
public interface IReplicatedDataTypeWitness
{
    /// <summary>Visits the CRDT named by an owned type manifest.</summary>
    bool TryVisitReplicatedDataType<TResult>(string manifest, IReplicatedDataTypeVisitor<TResult> visitor, out TResult result);

    /// <summary>Returns whether the visitor matched any owned self-typed CRDT.</summary>
    bool MatchesReplicatedDataType(IReplicatedDataTypeVisitor<bool> matcher);
}

/// <summary>
/// INTERNAL API. A type visitor for values that satisfy the constraint on <see cref="ORDictionary{TKey,TValue}"/>.
/// </summary>
public interface IReplicatedDataTypeVisitor<out TResult>
{
    /// <summary>Applies the operation to the compiled CRDT type.</summary>
    TResult Visit<T>() where T : IReplicatedData<T>;
}
