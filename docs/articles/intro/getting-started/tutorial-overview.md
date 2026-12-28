---
uid: tutorial-overview
title: Tutorial Overview
---

# Tutorial Overview

In this tutorial you'll build a small Akka.NET application one piece at a time. Along the way you'll learn how to break a problem down into actors and how to test them. Translating a project into actors is the usual sticking point for people new to Akka.NET, and the patterns you'll use here come up in almost every real application.

The application is a simplified Internet of Things (IoT) system. Devices installed in people's homes report temperature readings from their sensors, and users can ask for the current readings. You won't write a network protocol or an HTTP API. You'll write the core logic, the actor API a network layer would call, and tests for each piece as you go.

The application runs on [Akka.Hosting](xref:akka-hosting) from the first page. The .NET generic host owns the `ActorSystem`, your top-level actors are registered when the host starts, and ordinary .NET services reach them through dependency injection. That's how we recommend building every Akka.NET application, so it's how this tutorial does it.

## What You Need

* The [.NET 10 SDK](https://dotnet.microsoft.com/download). The tutorial's code is built and tested on .NET 10.
* An editor: Visual Studio, JetBrains Rider or VS Code all work.
* Two NuGet packages. Add `Akka.Hosting` to your application project, and `Akka.Hosting.TestKit` to your test project:

```shell
dotnet add package Akka.Hosting
dotnet add package Akka.Hosting.TestKit
```

`Akka.Hosting` brings in Akka.NET itself. `Akka.Hosting.TestKit` targets xUnit v3 and brings in Akka.NET's standard TestKit for xUnit v3, `Akka.TestKit.Xunit`, which you'll use for tests that don't need a host.

The finished code for every part is in the akka.net repository under [`src/core/Akka.Docs.Tutorials`](https://github.com/akkadotnet/akka.net/tree/v1.5/src/core/Akka.Docs.Tutorials). Every snippet on these pages comes from that project, and its tests run on every build.

## Our Goals for the IoT System

The application has two main components:

* Device data collection keeps a local representation of each remote device. Devices are organized into device groups, one group for each home.
* User dashboards periodically collect the readings from a user's devices and present them as a report.

You'll only collect temperatures. In a real system, the actor that represents a device would do much more: read and change the device's configuration, notice when the device stops responding, and so on. Once the basics are in place, you can add them yourself.

You also won't write the code that connects real devices to their actors. You'll build the actor API that such a network layer would use, and cover it with tests.

The architecture looks like this:

![box diagram of the architecture](/images/arch_boxes_diagram.png)

This tutorial is divided into four parts:

* [Part 1: Top-level Architecture](tutorial-1.md) covers the actor hierarchy, lifecycle and supervision, and starts the application on Akka.Hosting.
* [Part 2: The Device Actor](tutorial-2.md) builds the actor that represents one device, and its first tests.
* [Part 3: Device Groups and Manager](tutorial-3.md) adds the actors that create and track devices, and tests them through the host.
* [Part 4: Querying a Group of Devices](tutorial-4.md) collects readings from every device in a group, and calls the actors from a hosted service.
