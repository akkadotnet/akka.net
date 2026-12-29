//-----------------------------------------------------------------------
// <copyright file="DependencyInjectionSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

// Samples for docs/articles/actors/dependency-injection.md - Akka.DependencyInjection without Akka.Hosting.
// The Akka.Hosting equivalents live in ../Hosting/DependencyInjectionSamples.cs.
namespace DocsExamples.Actors.DependencyInjection
{
    // ---------------------------------------------------------------
    // Messages and services (not shown on the page)
    // ---------------------------------------------------------------

    public sealed class HashRequest
    {
        public HashRequest(string input)
        {
            Input = input;
        }

        public string Input { get; }
    }

    public sealed class HashReply
    {
        public HashReply(string hasher, string input, string hash)
        {
            Hasher = hasher;
            Input = input;
            Hash = hash;
        }

        public string Hasher { get; }
        public string Input { get; }
        public string Hash { get; }
    }

    // stateless and thread-safe: registered as a singleton
    public interface IHashService
    {
        string Hash(string input);
    }

    public sealed class Sha256HashService : IHashService
    {
        public string Hash(string input)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                return BitConverter.ToString(bytes).Replace("-", string.Empty);
            }
        }
    }

    // stands in for a database: one instance for the whole application
    public sealed class InMemoryAuditLog
    {
        private int _disposedStores;

        public ConcurrentDictionary<string, string> Entries { get; } = new ConcurrentDictionary<string, string>();

        public int DisposedStores => Volatile.Read(ref _disposedStores);

        public void RecordDispose() => Interlocked.Increment(ref _disposedStores);
    }

    // stands in for a DbContext-backed repository: registered as scoped
    public interface IHashAuditStore
    {
        void Record(string input, string hash);
    }

    public sealed class InMemoryHashAuditStore : IHashAuditStore, IDisposable
    {
        private readonly InMemoryAuditLog _log;

        public InMemoryHashAuditStore(InMemoryAuditLog log)
        {
            _log = log;
        }

        public void Record(string input, string hash) => _log.Entries[input] = hash;

        public void Dispose() => _log.RecordDispose();
    }

    // ---------------------------------------------------------------
    // Samples shown on the page
    // ---------------------------------------------------------------

    #region di-hasher-actor
    public sealed class HasherActor : ReceiveActor
    {
        // hasherName is passed in by whoever creates the actor;
        // IHashService and IServiceScopeFactory come from the IServiceProvider
        public HasherActor(string hasherName, IHashService hashService, IServiceScopeFactory scopeFactory)
        {
            Receive<HashRequest>(request =>
            {
                // IHashService is a stateless singleton, so it's safe to keep for the actor's lifetime
                var hash = hashService.Hash(request.Input);

                // IHashAuditStore is scoped: create a scope for this unit of work
                // and dispose it, and everything resolved from it, as soon as the work is done
                using (var scope = scopeFactory.CreateScope())
                {
                    var auditStore = scope.ServiceProvider.GetRequiredService<IHashAuditStore>();
                    auditStore.Record(request.Input, hash);
                }

                Sender.Tell(new HashReply(hasherName, request.Input, hash));
            });
        }
    }
    #endregion

    public static class HashingSystem
    {
        public static IServiceProvider BuildServices()
        {
            #region di-services
            var services = new ServiceCollection();

            // singletons: actors can take these directly in their constructors
            services.AddSingleton<IHashService, Sha256HashService>();
            services.AddSingleton<InMemoryAuditLog>();

            // scoped: actors must create a scope to use these
            services.AddScoped<IHashAuditStore, InMemoryHashAuditStore>();

            var serviceProvider = services.BuildServiceProvider(validateScopes: true);
            #endregion

            return serviceProvider;
        }

        public static ActorSystem CreateActorSystem(IServiceProvider serviceProvider)
        {
            #region di-actor-system
            var config = ConfigurationFactory.ParseString("akka.loglevel = INFO");

            // combine the HOCON configuration and the IServiceProvider into a single ActorSystemSetup
            var bootstrap = BootstrapSetup.Create().WithConfig(config);
            var di = DependencyResolverSetup.Create(serviceProvider);
            var actorSystemSetup = bootstrap.And(di);

            var actorSystem = ActorSystem.Create("HashingSystem", actorSystemSetup);
            #endregion

            return actorSystem;
        }

        public static IActorRef StartHasher(ActorSystem actorSystem)
        {
            #region di-resolver-props
            var resolver = DependencyResolver.For(actorSystem);

            // "hasher-1" fills the hasherName parameter;
            // every other constructor parameter is resolved from the IServiceProvider
            var hasherProps = resolver.Props<HasherActor>("hasher-1");
            var hasher = actorSystem.ActorOf(hasherProps, "hasher");
            #endregion

            return hasher;
        }
    }

    #region di-test
    public class DependencyInjectionSamples
    {
        [Fact]
        public async Task HasherActor_should_use_a_new_scope_for_each_message()
        {
            var serviceProvider = HashingSystem.BuildServices();
            var actorSystem = HashingSystem.CreateActorSystem(serviceProvider);

            try
            {
                var hasher = HashingSystem.StartHasher(actorSystem);

                var first = await hasher.Ask<HashReply>(new HashRequest("foo"), TimeSpan.FromSeconds(3));
                var second = await hasher.Ask<HashReply>(new HashRequest("bar"), TimeSpan.FromSeconds(3));

                var hashService = serviceProvider.GetRequiredService<IHashService>();
                Assert.Equal("hasher-1", first.Hasher);
                Assert.Equal(hashService.Hash("foo"), first.Hash);
                Assert.Equal(hashService.Hash("bar"), second.Hash);

                // each message got its own IHashAuditStore, disposed before the reply was sent
                var auditLog = serviceProvider.GetRequiredService<InMemoryAuditLog>();
                Assert.Equal(2, auditLog.Entries.Count);
                Assert.Equal(2, auditLog.DisposedStores);
            }
            finally
            {
                await actorSystem.Terminate();
            }
        }
    }
    #endregion
}
