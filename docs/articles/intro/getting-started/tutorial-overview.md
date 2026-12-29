---
uid: tutorial-overview
title: Tutorial Overview
---

# Tutorial Overview

Most people who are new to Akka.NET pick up the API quickly. What takes longer is learning how to take a real problem and carve it up into [actors](xref:actors). That's what this tutorial is for: you'll build a small Akka.NET application one piece at a time, write tests for each piece as you go, and use the same patterns you'll reach for in almost every real application.

The application is a simplified Internet of Things (IoT) system. Devices in people's homes report temperature readings from their sensors, and users can ask for the current readings. You won't write a network protocol or an HTTP API. You'll write the core logic, the actor API a network layer would call, and the tests.

The application runs on [Akka.Hosting](xref:akka-hosting) from the first page. The .NET generic host owns the `ActorSystem`, your top-level actors start when the host starts, and the rest of your .NET code reaches them through [dependency injection](xref:hosting-dependency-injection). That's how we recommend building every Akka.NET application, so that's how the tutorial does it.

## What You Need

* The [.NET 10 SDK](https://dotnet.microsoft.com/download). The tutorial's code is built and tested on .NET 10.
* An editor. Visual Studio, JetBrains Rider and VS Code all work.
* An application project and a test project.

Create the application from the Worker Service template, which already references `Microsoft.Extensions.Hosting`, and add Akka.Hosting to it:

```shell
dotnet new worker -o IotApp
dotnet add IotApp package Akka.Hosting
```

Akka.Hosting only depends on the hosting abstractions, so a plain `dotnet new console` project won't have `Host.CreateApplicationBuilder`. If you'd rather start from a console app, add the `Microsoft.Extensions.Hosting` package to it as well.

The test project uses xUnit v3. The `xunit` template that ships with the .NET SDK creates an xUnit v2 project, so install the xUnit v3 templates first:

```shell
dotnet new install xunit.v3.templates
dotnet new xunit3 -o IotApp.Tests
dotnet add IotApp.Tests package Akka.Hosting.TestKit
dotnet add IotApp.Tests reference IotApp
```

`Akka.Hosting` brings in Akka.NET itself. `Akka.Hosting.TestKit` brings in Akka.NET's standard [TestKit](xref:testing-actor-systems) for xUnit v3, `Akka.TestKit.Xunit`, which you'll use for tests that don't need a host.

The finished code for every part lives in the akka.net repository under [`src/core/Akka.Docs.Tutorials`](https://github.com/akkadotnet/akka.net/tree/v1.5/src/core/Akka.Docs.Tutorials). Every snippet on these pages comes from that project, and CI runs its tests on .NET 10.

## Our Goals for the IoT System

The application has two main components:

* Device data collection keeps a local representation of each remote device. Devices are organized into device groups, one group per home.
* User dashboards periodically collect the readings from a user's devices and present them as a report.

You'll only collect temperatures. In a real system the actor that represents a device would do a lot more (read and change the device's configuration, notice when the device stops responding, and so on), and once the basics are in place you can add those yourself.

You also won't write the code that connects real devices to their actors. You'll build the actor API that a network layer would use, and cover it with tests.

Here's the architecture:

![box diagram of the architecture](/images/arch_boxes_diagram.png)

The tutorial has four parts:

* [Part 1: Top-level Architecture](tutorial-1.md) covers the [actor hierarchy](xref:actor-systems), lifecycle and [supervision](xref:supervision), and starts the application on Akka.Hosting.
* [Part 2: The Device Actor](tutorial-2.md) builds the actor that represents one device, along with its first tests.
* [Part 3: Device Groups and Manager](tutorial-3.md) adds the actors that create and track devices, and tests them through the host.
* [Part 4: Querying a Group of Devices](tutorial-4.md) collects readings from every device in a group, and calls the actors from a hosted service.
