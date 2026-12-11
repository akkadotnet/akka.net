---
uid: aspnet-core-scenario
title: ASP.NET Core
---

# ASP.NET Core

Use [Akka.Hosting](xref:akka-hosting) to run Akka.NET in an ASP.NET Core application. Call `AddAkka` on `builder.Services` before building the web application. Akka.Hosting starts and stops the `ActorSystem` with the ASP.NET Core host.

Use `WithActors` in your `AddAkka` configuration to start the actors your application needs and register their references in the `ActorRegistry` under type keys. See [Configuring Akka.Hosting](xref:hosting-configuration-builder) for an example.

Inject `IRequiredActor<T>` into a controller constructor or declare it as a parameter on a minimal API handler. Use its `ActorRef` property to get the actor registered under the type key `T`. You can also inject `ActorRegistry` and call `Get<T>()` to look up the same actor reference. See [Akka.Hosting Dependency Injection](xref:hosting-dependency-injection) for registration and lookup examples.

> [!NOTE]
> The video and the [companion article on ASP.NET Core and SignalR](https://petabridge.com/blog/akkadotnet-aspnetcore/) show how to integrate actors with SignalR using a manually implemented `IHostedService`.

<!-- markdownlint-disable MD033 -->
<iframe width="560" height="315" src="https://www.youtube.com/embed/_BVC9Is8Tnk" title="Best Practices for Integrating Akka.NET and ASP.NET Core" frameborder="0" allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share" allowfullscreen></iframe>
<!-- markdownlint-enable MD033 -->
