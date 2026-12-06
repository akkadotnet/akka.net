// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using Akka.Cluster;

namespace Akka.DistributedData.Serialization;

internal static class UniqueAddressOrder
{
    internal static int Compare(UniqueAddress left, UniqueAddress right)
    {
        var compare = left.CompareTo(right);
        if (compare != 0)
            return compare;

        // Address.Comparer considers absent host/port equal to empty host/zero port.
        compare = string.CompareOrdinal(left.Address.Host, right.Address.Host);
        return compare != 0 ? compare : Nullable.Compare(left.Address.Port, right.Address.Port);
    }
}
