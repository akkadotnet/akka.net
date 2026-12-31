---
uid: dependency-injection
title: Dependency Injection Support in Akka.NET
---
# Dependency Injection

As of Akka.NET v1.4.15 we recommend to Akka.NET users adopt the Akka.DependencyInjection library, which integrates directly with Microsoft.Extensions.DependencyInjection and deprecates the previous Akka.DI.Core and Akka.DI.* libraries.

> [!TIP]
> Akka.Hosting is the recommended way to set up Akka.NET in new applications. It configures Akka.DependencyInjection for you, using the same `IServiceProvider` as the rest of your application, and adds the `ActorRegistry` and `IRequiredActor<T>` so non-actor code can get your actors. See [Dependency Injection with Akka.Hosting](../hosting/dependency-injection.md).
>
> This page shows how Akka.DependencyInjection works on its own, which is useful if you can't use Akka.Hosting or want to know what it does for you.

<!-- markdownlint-disable MD033 -->
<iframe width="560" height="315" src="https://www.youtube.com/embed/XNIVS5hBTUk?si=_B3MtEj-vBfmSNLi" title="YouTube video player" frameborder="0" allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share" referrerpolicy="strict-origin-when-cross-origin" allowfullscreen></iframe>
 <!-- markdownlint-enable MD033 -->

You can install Akka.DependencyInjection via NuGet:

```console
PS> Install-Package Akka.DependencyInjection
```

Akka.DependencyInjection allows users to pass in an [`IServiceProvider`](https://docs.microsoft.com/en-us/dotnet/api/system.iserviceprovider) into the `ActorSystem` before the latter is created, via [a new kind of programmatic configuration `Setup` that was introduced in Akka.NET v1.4](xref:configuration#programmatic-configuration-with-setup)

## Integrating with Microsoft.Extensions.DependencyInjection

Start by registering your services in an `IServiceCollection` and building an `IServiceProvider` from it, the same way any other .NET application does:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/DependencyInjectionSamples.cs?name=di-services)]

To incorporate the `IServiceProvider` into our `ActorSystem`, we use a `DependencyResolverSetup` and combine it with the `BootstrapSetup` that carries our HOCON configuration:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/DependencyInjectionSamples.cs?name=di-actor-system)]

Once the `ActorSystem` is created, we can access the resolver by calling `DependencyResolver.For(ActorSystem)`. Its `Props<T>()` method creates a set of `Props` for our actor, whose constructor arguments are populated from the services registered with the `IServiceProvider`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/DependencyInjectionSamples.cs?name=di-resolver-props)]

Inside an actor, use `DependencyResolver.For(Context.System)` the same way to create child actors whose dependencies come from the container.

Here's the actor itself. Nothing in it knows about Akka.DependencyInjection - it takes its dependencies through its constructor like any other .NET class:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/DependencyInjectionSamples.cs?name=di-hasher-actor)]

> [!NOTE]
> Akka.DependencyInjection is not going to manage the lifecycle of your dependencies for you. Keep reading.

### Managing Lifecycle Dependencies with Akka.DependencyInjection

Akka.DependencyInjection allows Akka.NET developers to mix and match injected dependencies along with non-injected dependencies. The `HasherActor` above accepts:

1. A `string` argument, `hasherName`, that _is not_ provided via dependency injection;
2. A singleton `IHashService`, injected directly via the constructor; and
3. An `IServiceScopeFactory`, which is also populated directly via the DI system.

The `DependencyResolver.Props` method accepts additional arguments that are used to instantiate the actor alongside the arguments provided by your dependency injection container. Akka.DependencyInjection matches the arguments you pass to constructor parameters by type, which is how `"hasher-1"` ends up in `hasherName` in the example above.

Akka.DependencyInjection does not manage the lifecycle of your dependencies automatically - in fact, Akka.NET recommends that you follow [Microsoft's own dependency injection guidelines](https://docs.microsoft.com/en-us/dotnet/core/extensions/dependency-injection-guidelines). An actor can live for the whole life of the process, so there is no natural point at which Akka.NET could dispose a scope for you. Holding a scoped service, such as a `DbContext`, for an actor's whole lifetime is the same mistake as injecting a scoped service into a singleton.

A best practice for working with Akka.NET actors and Microsoft.Extensions.DependencyInjection:

1. Inject singletons, stateless services and factories directly into your actor's constructor;
2. For scoped or disposable services, inject an `IServiceScopeFactory` (or an `IServiceProvider`) instead;
3. Create an `IServiceScope` for each unit of work, such as a single message, and resolve your scoped dependencies from it; and
4. Dispose the `IServiceScope` as soon as that unit of work is done, never at the end of the actor's lifetime.

The `HasherActor` follows this pattern: it creates a new scope for every `HashRequest` and disposes it before replying. Here's a test that verifies it:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/DependencyInjectionSamples.cs?name=di-test)]

## Akka.DI - Deprecated Akka.NET DI Support

> [!WARNING]
> As of [Akka.NET v1.4.15](https://github.com/akkadotnet/akka.net/releases/tag/1.4.15), Akka.DI.Core and all of the libraries that implement it are deprecated. Going forward Akka.NET users are encouraged to use the [Akka.DependencyInjection library](xref:dependency-injection) instead, which uses the Microsoft.Extensions.DependencyInjection interfaces to integration DI directly into your Akka.NET actors.

If your actor has a constructor that takes parameters then those need
to be part of the `Props` as well, as described above. But there are cases when
a factory method must be used, for example when the actual constructor arguments
are determined by a dependency injection framework.

The basic functionality is provided by a `DependencyResolver` class,
that can create `Props` using the DI container.

```csharp
// Create your DI container of preference
var someContainer = ... ;

// Create the actor system
var system = ActorSystem.Create("MySystem");

// Create the dependency resolver for the actor system
IDependencyResolver resolver = new XyzDependencyResolver(someContainer, system);
```

When creating actorRefs straight off your ActorSystem instance, you can use the DI() Extension.

```csharp
// Create the Props using the DI extension on your ActorSystem instance
var worker1Ref = system.ActorOf(system.DI().Props<TypedWorker>(), "Worker1");
var worker2Ref = system.ActorOf(system.DI().Props<TypedWorker>(), "Worker2");
```

### Creating Child Actors Using DI

When you want to create child actors from within your existing actors using
Dependency Injection you can use the Actor Content extension just like in
the following example.

```csharp
// For example in the PreStart...
protected override void PreStart()
{
    var actorProps = Context.DI().Props<MyActor>()
        .WithRouter(/* options here */);
    
    var myActorRef = Context.ActorOf(actorProps, "myChildActor");
}
```

> [!NOTE]
> There is currently still an extension method available for the actor Context. `Context.DI().ActorOf<>`. However this has been officially **deprecated** and will be removed in future versions.

### Notes

> [!WARNING]
> You might be tempted at times to use an `IndirectActorProducer`
which always returns the same instance, e.g. by using a static field. This is
not supported, as it goes against the meaning of an actor restart, which is
described here: [What Restarting Means](xref:supervision#what-restarting-means).

When using a dependency injection framework, there are a few things you have
to keep in mind.

When scoping actor type dependencies using your DI container, only
`TransientLifestyle` or `InstancePerDependency` like scopes are supported.
This is due to the fact that Akka explicitly manages the lifecycle of its
actors. So any scope which interferes with that is not supported.

This also means that when injecting dependencies into your actor, using a
Singleton or Transient scope is fine. But having that dependency scoped per
`HttpWebRequest` for example won't work.

Techniques for dependency injection and integration with dependency injection
frameworks are described in more depth in the
[Using Akka with Dependency Injection](http://letitcrash.com/post/55958814293/akka-dependency-injection)
guideline.

----

Currently the following Akka.NET Dependency Injection plugins are available:

#### AutoFac

In order to use this plugin, install the Nuget package with
`Install-Package Akka.DI.AutoFac`, then follow the instructions:

```csharp
// Create and build your container
var builder = new Autofac.ContainerBuilder();
builder.RegisterType<WorkerService>().As<IWorkerService>();
builder.RegisterType<TypedWorker>();
var container = builder.Build();

// Create the ActorSystem and Dependency Resolver
var system = ActorSystem.Create("MySystem");
system.UseAutofac(container);
```

#### CastleWindsor

In order to use this plugin, install the Nuget package with
`Install-Package Akka.DI.CastleWindsor`, then follow the instructions:

```csharp
// Create and build your container
var container = new WindsorContainer();
container.Register(Component.For<IWorkerService>().ImplementedBy<WorkerService>());
container.Register(Component.For<TypedWorker>().Named("TypedWorker").LifestyleTransient());

// Create the ActorSystem and Dependency Resolver
var system = ActorSystem.Create("MySystem");
var propsResolver = new WindsorDependencyResolver(container, system);
```

#### Ninject

In order to use this plugin, install the Nuget package with
`Install-Package Akka.DI.Ninject`, then follow the instructions:

```csharp
// Create and build your container
var container = new Ninject.StandardKernel();
container.Bind<TypedWorker>().To(typeof(TypedWorker));
container.Bind<IWorkerService>().To(typeof(WorkerService));

// Create the ActorSystem and Dependency Resolver
var system = ActorSystem.Create("MySystem");
var propsResolver = new NinjectDependencyResolver(container,system);
```

#### DryIoc

In order to use this plugin, install the [Nuget package](https://www.nuget.org/packages/Akka.DI.DryIoc) with
`Install-Package Akka.DI.DryIoc`, then follow the instructions:

```csharp
// Create and build your container
var container = new DryIoc.Container();
container.Register<WorkerService>(Reuse.Transient);
container.Register<TypedWorker>(Reuse.Transient);

// Create the ActorSystem and Dependency Resolver
var system = ActorSystem.Create("MySystem")
                        .UseDryIoC(container);
```

#### Other Frameworks

Support for additional dependency injection frameworks may be added in the
future, but you can easily implement your own by implementing an
[Actor Producer Extension](xref:di-core).
