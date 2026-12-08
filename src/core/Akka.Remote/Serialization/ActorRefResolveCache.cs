//-----------------------------------------------------------------------
// <copyright file="ActorRefResolveCache.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Collections.Generic;
using System.Threading;
using Akka.Actor;
using Akka.Util.Internal;

namespace Akka.Remote.Serialization
{
    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class ActorRefResolveThreadLocalCache : ExtensionIdProvider<ActorRefResolveThreadLocalCache>, IExtension
    {
        private readonly IRemoteActorRefProvider _provider;

        public ActorRefResolveThreadLocalCache() { }

        public ActorRefResolveThreadLocalCache(IRemoteActorRefProvider provider)
        {
            _provider = provider;
            _current = new ThreadLocal<ActorRefResolveCache>(() => new ActorRefResolveCache(_provider));
        }

        public override ActorRefResolveThreadLocalCache CreateExtension(ExtendedActorSystem system)
        {
            return new ActorRefResolveThreadLocalCache((IRemoteActorRefProvider)system.Provider);
        }

        private readonly ThreadLocal<ActorRefResolveCache> _current;

        public ActorRefResolveCache Cache => _current.Value;

        public static ActorRefResolveThreadLocalCache For(ActorSystem system)
        {
            return system.WithExtension<ActorRefResolveThreadLocalCache, ActorRefResolveThreadLocalCache>();
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class ActorRefResolveCache : LruBoundedCache<string, IActorRef>
    {
        private readonly IRemoteActorRefProvider _provider;

        public ActorRefResolveCache(IRemoteActorRefProvider provider, int capacity = 1024, int evictAgeThreshold = 600) 
            : base(capacity, evictAgeThreshold, FastHashComparer.Default)
        {
            _provider = provider;
        }

        protected override IActorRef Compute(string k)
        {
            return _provider.InternalResolveActorRef(k);
        }

        protected override bool IsCacheable(IActorRef v) => IsCacheableRef(v);

        /// <summary>
        /// Whether a resolved ref may be cached by path. A <see cref="MinimalActorRef"/> other than a
        /// <see cref="FunctionRef"/> may not: an Ask future would keep its reply alive after the Ask
        /// completed, and an <see cref="EmptyLocalActorRef"/> or dead letters would keep answering the
        /// path after an actor is created there. The classic PDU codec's resolve cache uses this too.
        /// </summary>
        internal static bool IsCacheableRef(IActorRef v) => !(v is MinimalActorRef && v is not FunctionRef);
    }
}
