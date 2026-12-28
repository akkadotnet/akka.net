//-----------------------------------------------------------------------
// <copyright file="IsExternalInitPolyfill.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#if NETFRAMEWORK
namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// Records use init-only properties, which need this type. It is missing from
    /// .NET Framework, so the tutorial project defines it for its net48 build.
    /// Applications that target .NET 5 or later don't need this file.
    /// </summary>
    internal static class IsExternalInit { }
}
#endif
