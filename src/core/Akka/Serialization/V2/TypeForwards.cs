//-----------------------------------------------------------------------
// <copyright file="TypeForwards.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Runtime.CompilerServices;
using Akka.Serialization.V2;

[assembly: TypeForwardedTo(typeof(AkkaSerializableAttribute))]
[assembly: TypeForwardedTo(typeof(AkkaFieldAttribute))]
