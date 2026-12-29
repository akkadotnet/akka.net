---
uid: hosting-remoting
title: Configuring Akka.Remote With Akka.Hosting
---

# Configuring Akka.Remote With Akka.Hosting

Two `ActorSystem`s running in two different processes can't send each other a single message until something carries it over the network. Akka.Remote is that something: it's the transport that serializes your messages, sends them over TCP, and gives every actor an address another process can reach.

Most applications never use Akka.Remote on its own. Akka.Cluster, and everything built on it (Cluster.Sharding, Cluster.Singleton, Distributed Pub-Sub), runs on top of Akka.Remote, so every clustered application still has to tell Akka.Remote which address to listen on and which address to hand out to other nodes. This page covers that setup with the Akka.Remote.Hosting package: the `WithRemoting` extension method and its `RemoteOptions`.

For how Akka.Remote works under the covers (associations, location transparency, remote deployment) see [Akka.Remote Overview](../remoting/index.md).

## Do I Need Akka.Remote?

Yes, if any of these 3 things are true:

1. You use Akka.Cluster or any module built on it;
2. You want actors in one process to message actors in another process; or
3. You run more than one copy of your application and the copies need to talk to each other.

If every actor in your application lives in one process, you don't need it. Leave it out: a local `ActorSystem` has no network port to secure.

## Install

```shell
dotnet add package Akka.Remote.Hosting
```

Akka.Cluster.Hosting depends on Akka.Remote.Hosting, so if you've already installed it you have `WithRemoting` too.

## Turn On Remoting

Call `WithRemoting` inside `AddAkka`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-minimal)]

`WithRemoting` does two things. It writes the `akka.remote` HOCON for the hostname and port you gave it, and it switches the `ActorSystem` to the remote actor ref provider, so you never set `akka.actor.provider` yourself. If you've already chosen the cluster provider with `WithClustering`, `WithRemoting` leaves it alone. The order of the two calls doesn't matter.

Once the host starts, every actor in this `ActorSystem` has an address of the form `akka.tcp://MyActorSystem@localhost:8081/user/...`, and the log says where Akka.Remote is listening:

```text
Remoting started; listening on addresses : [akka.tcp://MyActorSystem@localhost:8081]
```

`localhost` is fine for a demo where every process runs on one machine. It's wrong everywhere else, because a socket bound to `localhost` only accepts connections from the same machine. The rest of this page is about picking the right address.

## Listening Address vs. Public Address

Akka.Remote keeps two addresses for every node, and most remoting problems in production come from mixing them up:

* The listening address (`HostName` and `Port`) is where the socket binds. It can be a specific IP, a hostname, or `0.0.0.0` for every network interface on the machine.
* The public address (`PublicHostName` and `PublicPort`) is what the node tells other nodes to use when they reply to it or reconnect to it. It's part of every `IActorRef` this node sends over the wire, and it's the address the `Remoting started` log line prints.

Other nodes can only reach a node through its public address, so the public address has to be a name or IP they can route to. `0.0.0.0` is a fine thing to listen on and a meaningless thing to advertise.

Here's the shape most servers use - listen on every interface, advertise a name the other nodes can resolve:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-bind-and-advertise)]

`publicHostName` == the DNS name or IP address other nodes use to reach this one. It has to match, character for character, the address other nodes have for this node, such as the entry in their seed node list. Akka.Remote treats `akka.tcp://MyActorSystem@node-1:4053` and `akka.tcp://MyActorSystem@10.0.0.5:4053` as two different nodes, even when `node-1` resolves to `10.0.0.5`.

### What Happens When You Leave Them Unset?

Every `RemoteOptions` property is optional. A property you don't set writes no HOCON, so Akka.Remote's own default applies (or whatever HOCON you loaded yourself):

| Setting | Default when unset |
|---|---|
| `HostName` | `0.0.0.0`, every interface |
| `Port` | `2552` |
| `PublicHostName` | the value of `HostName` |
| `PublicPort` | the port the socket actually bound to |

Put those defaults together and a node with neither `HostName` nor `PublicHostName` advertises `akka.tcp://MyActorSystem@0.0.0.0:2552`. It starts without an error, and nothing outside the process can reach it. Always set `PublicHostName` when you listen on `0.0.0.0`.

### When Should I Use Port 0?

`Port = 0` asks the operating system for any free port. Use it for nodes that only make outbound connections, such as a node that joins a cluster but is never a seed node, and for running several copies of the same application on one machine. Don't use it for seed nodes: other nodes need to know a seed node's port before they start.

Each `ActorSystem` on a machine needs a port of its own. If two processes ask for the same one, the second logs `Failed to bind to ...` and its `ActorSystem` doesn't start.

## Running in Containers and Kubernetes

Containers are where the two addresses split for real. Inside a container, the process should listen on `0.0.0.0`, because the container's network interface is assigned at runtime. The public address is whatever the rest of the cluster can route to:

* In a Kubernetes `Deployment`, advertise the pod IP;
* In a Kubernetes `StatefulSet` with a headless service, advertise the pod's stable DNS name (`<pod-name>.<service-name>`); and
* In Docker with a published port, advertise the host's name and set `PublicPort` to the host port, when it differs from the port inside the container.

None of those values is known when you build the image, so read them from configuration instead of hard-coding them. `RemoteOptions` is a plain options class, which means it binds straight from `IConfiguration`. Wrap that in an `AkkaConfigurationBuilder` extension method of your own:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-from-configuration)]

Then call it from your host:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-from-configuration-host)]

Your `appsettings.json` holds the values that are the same everywhere:

```json
{
  "AkkaSettings": {
    "Remote": {
      "HostName": "0.0.0.0",
      "Port": 4053
    }
  }
}
```

The section is named `AkkaSettings` rather than `Akka` on purpose: configuration keys are case-insensitive, and an `Akka` section would also be picked up by the HOCON adapter. See [Bind Settings With IOptions](configuration.md#bind-settings-with-ioptions) for the full settings-class pattern.

Kubernetes fills in the value that's different for every pod, through an environment variable. The double underscore in `AkkaSettings__Remote__PublicHostName` is how Microsoft.Extensions.Configuration spells the `AkkaSettings:Remote:PublicHostName` key:

```yaml
env:
  - name: POD_IP
    valueFrom:
      fieldRef:
        fieldPath: status.podIP
  - name: AkkaSettings__Remote__PublicHostName
    value: "$(POD_IP)"
```

For a `StatefulSet`, read `metadata.name` into `POD_NAME` instead and set the value to `"$(POD_NAME).<service-name>"`.

Static seed nodes are awkward in Kubernetes, since pod IPs change on every restart. Use Akka.Management with Akka.Discovery to form the cluster instead; see [Automatic Cluster Formation with Akka.Management](../discovery/akka-management.md).

## Using Akka.Remote With Akka.Cluster

Akka.Cluster doesn't configure the transport. Call `WithRemoting` for the addresses and `WithClustering` for membership:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-with-clustering)]

Each seed node address has to match the seed node's advertised address exactly: same system name, same hostname or IP, same port. A seed address that uses a hostname while the seed advertises its IP is the most common reason a node never joins. For the cluster options themselves, see [Configuring Akka.Cluster With Akka.Hosting](clustering.md).

## Message Size Limits

Akka.Remote rejects any single serialized message larger than `MaxFrameSize`. The default is 128,000 bytes and the minimum is 32,000 bytes.

What happens when a message is too big depends on which side notices:

1. On the sending node, the message is dropped and the node logs `Discarding oversized payload sent to ...` at error level. The connection stays up; and
2. On the receiving node, a frame over its own limit fails the connection, and the two nodes disassociate. Other messages in flight on that connection can be lost along with the large one.

The second case happens when nodes disagree about the limit, so raise `MaxFrameSize` on every node at once:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-frame-size)]

Before you raise it, look at the message. Akka.Remote sends everything between two nodes over a single connection, so a multi-megabyte message delays every message queued behind it, including the heartbeats the failure detectors depend on. Large payloads are better split into chunks (see [Reliable Delivery](../actors/reliable-delivery.md), which can chunk large messages for you) or moved out of band, with the actor message carrying a reference to the data instead of the data itself.

## Encrypt Traffic With TLS

Treat an Akka.Remote port like a database port. Anything that can connect to it and complete the handshake can join your cluster, read the messages that flow through it, and send commands to your actors. So the first line of defense is the network: Akka.Remote belongs on a private network, behind a firewall or inside a VPC or Kubernetes network policy, and never on the public internet. If outside callers need your actors, put a web API, gRPC service, or message broker in front of them.

Inside a network only your own software can reach, network isolation is often enough. Turn on TLS when traffic crosses a boundary you don't control:

1. Traffic between data centers or cloud regions that isn't on a private, peered network;
2. Devices or applications you don't fully trust that share a network with your cluster;
3. Shared infrastructure, where other teams' workloads can reach your nodes; and
4. Compliance rules that require encryption in transit.

Akka.Remote's TLS is mutual: both sides of every connection present a certificate, and both sides validate the other's. That matters because Akka.Remote nodes are peers. Whichever node opens a connection plays the client, so every node needs a certificate and every node checks the certificates it's shown. Mutual authentication is on by default.

> [!WARNING]
> Akka.NET versions before v1.5.52 never asked connecting nodes for a certificate (CVE-2025-61778), so any process that could reach the port could join. If you rely on TLS, run a current v1.5 release.

Here's a node that reads its certificate from a folder, such as a Kubernetes secret mounted as a volume:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-tls)]

A few things worth pointing out:

* `TlsCertificateSource` lives in the `Akka.IO` namespace. A folder source reads PKCS#12 files and, on .NET 6 or later, PEM files, and it picks the valid certificate in the folder that was issued last.
* The node reads the folder again in the background, so when the certificate is renewed, new connections use the new one with no restart. `TlsCertificateSource.FromStore` does the same for a certificate store, by common name.
* Setting `Ssl.CertificateSource` turns TLS on unless `EnableSsl` is `false`. `Ssl.X509Certificate` and `Ssl.CertificateOptions` don't: with those, TLS is on only when `EnableSsl` is `true`.
* Set either `Ssl.CertificateSource` or `Ssl.X509Certificate`, never both. Setting both throws a `ConfigurationException` at startup.

By default a node accepts any peer whose certificate chains to a root it trusts. To narrow that down, for example to certificates issued for your own nodes, add a `CustomValidator`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-tls-validator)]

`CertificateValidation` lives in `Akka.Remote.Transport.DotNetty` and also has `ValidateHostname`, `ValidateIssuer`, `PinnedCertificate`, and `ChainPlusThen`. `Combine` accepts a peer only if every validator passes. A `CustomValidator` can't be expressed in HOCON, so if you set one with TLS on, the options must name the certificate too (through `CertificateSource`, `X509Certificate`, or `CertificateOptions`), or `WithRemoting` throws a `ConfigurationException`.

The `Ssl` options and their defaults:

| Property | Default | What it does |
|---|---|---|
| `CertificateSource` | none | Where the node looks up its certificate on each new connection. Renewals need no restart. |
| `X509Certificate` | none | One certificate you've loaded, used until the node restarts. |
| `CertificateOptions` | none | A file path, folder, thumbprint, or common name, written to HOCON for you. |
| `RequireMutualAuthentication` | `true` | Both sides of every connection must present a valid certificate. |
| `SuppressValidation` | `false` | Skips chain validation. For local testing with self-signed certificates only. |
| `ValidateCertificateHostname` | `false` | Requires the peer certificate's CN or SAN to match the host being connected to. |
| `CustomValidator` | none | Your own check, run on every peer certificate. |

That's enough to get TLS running. Two pages cover the rest:

* [Network Security](../remoting/security.md) explains the validation settings, mutual TLS, self-signed certificates for development, and the TLS error messages; and
* [Rotating TLS Certificates](../remoting/certificate-rotation.md) covers certificate sources in depth: how a node picks a certificate, how to renew one without downtime, loading certificates from a secrets store, and troubleshooting.

## Verify Your Remoting Configuration

The address settings are the part most likely to be wrong in production, and they're easy to get under test coverage without opening a socket. Because the configuration lives in an `AkkaConfigurationBuilder` extension method, a test can run that method against the same configuration keys your deployment uses, then read back the HOCON it produced:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/RemotingSamples.cs?name=remoting-config-test)]

The test never starts an `ActorSystem`, so it runs in milliseconds and doesn't fight other tests for ports. For tests that start actors, keep remoting out of the test host entirely: Akka.Hosting.TestKit tests run fine with a local `ActorSystem`.

At runtime, check the `Remoting started; listening on addresses` line in each node's log. It prints the public address, so a node that will be unreachable usually shows it here first, with `0.0.0.0` or `localhost` in the address.

## What Goes Wrong in Production

| Symptom | Cause | Fix |
|---|---|---|
| Nodes start, but messages to one of them disappear and replies never arrive. The startup log shows `@0.0.0.0:`. | The node listens on `0.0.0.0` and advertises it too. | Set `PublicHostName` to a name or IP other nodes can reach. |
| Nothing can connect to a node running in a container. The startup log shows `@localhost:` or `@127.0.0.1:`. | The socket is bound to the loopback interface inside the container. | Set `HostName` to `0.0.0.0` and `PublicHostName` to an address other nodes can reach. |
| The receiving node logs `Dropping message [...] for non-local recipient [...]`. | The sender addressed the node by a different hostname or IP than the one it advertises. | Use exactly the advertised address in seed node lists and actor paths. |
| A node logs `Failed to bind to ...` and the `ActorSystem` doesn't start. | Another process already holds that port. | Give each `ActorSystem` on the machine its own port, or use `Port = 0` for nodes that aren't seed nodes. |
| The sender logs `Discarding oversized payload sent to ...`. | The serialized message is larger than `MaxFrameSize`. | Split or slim the message, or raise `MaxFrameSize` on every node. |
| Two nodes disassociate every time one sends a large message. | The nodes have different `MaxFrameSize` values. | Set the same `MaxFrameSize` everywhere. |
| TLS handshakes fail, or a node won't start with TLS on. | Certificate, trust chain, or private key access. | See the troubleshooting sections of [Network Security](../remoting/security.md) and [Rotating TLS Certificates](../remoting/certificate-rotation.md). |

## RemoteOptions Reference

`WithRemoting` has three overloads. `WithRemoting(hostname, port, publicHostname, publicPort)` covers the four address settings; `WithRemoting(options => ...)` and `WithRemoting(RemoteOptions)` expose all of `RemoteOptions`, the second one for options you've already bound from configuration. A property you leave unset writes no HOCON, so the default in this table applies.

| Property | HOCON key under `akka.remote` | Default | What it does |
|---|---|---|---|
| `HostName` | `dot-netty.tcp.hostname` | `0.0.0.0` | Address the socket listens on. |
| `Port` | `dot-netty.tcp.port` | `2552` | Port the socket listens on. `0` picks a free port. |
| `PublicHostName` | `dot-netty.tcp.public-hostname` | `HostName` | Hostname or IP this node advertises to other nodes. |
| `PublicPort` | `dot-netty.tcp.public-port` | the bound port | Port this node advertises, for port forwarding and NAT. |
| `MaxFrameSize` | `dot-netty.tcp.maximum-frame-size` | 128,000 bytes | Largest serialized message the node sends or accepts. Minimum 32,000 bytes. |
| `SendBufferSize` | `dot-netty.tcp.send-buffer-size` | 256,000 bytes | Socket send buffer. `0` uses the platform default. |
| `ReceiveBufferSize` | `dot-netty.tcp.receive-buffer-size` | 256,000 bytes | Socket receive buffer. `0` uses the platform default. |
| `EnableSsl` | `dot-netty.tcp.enable-ssl` | `false` | Turns TLS on. See [Encrypt Traffic With TLS](#encrypt-traffic-with-tls). |
| `Ssl` | `dot-netty.tcp.ssl` | | Certificate and validation settings for TLS. |
| `TransportFailureDetector` | `transport-failure-detector` | heartbeat every 4 seconds, 120-second pause allowed | Detects a dead connection between two nodes. |
| `WatchFailureDetector` | `watch-failure-detector` | heartbeat every 1 second, 10-second pause allowed, threshold 10 | Decides when the node behind a remotely watched actor is gone, so `Context.Watch` across processes delivers `Terminated`. |

Leave the two failure detectors at their defaults unless you've measured a reason to change them. In a cluster, actors on member nodes are watched through cluster membership instead, which uses `ClusterOptions.FailureDetector`, so `WatchFailureDetector` only applies to nodes outside the cluster. See [Detecting & Handling Network Failures with Remote DeathWatch](../remoting/deathwatch.md) for how remote watching works.

## HOCON Reference

`WithRemoting` is the recommended way to configure Akka.Remote. For reference, this is the HOCON equivalent of the container example above:

```hocon
akka.actor.provider = remote
akka.remote.dot-netty.tcp {
  hostname = "0.0.0.0"
  port = 4053
  public-hostname = "10.1.2.3"
}
```

`WithRemoting` adds its HOCON in front of anything already in the builder, so its values win over HOCON you loaded earlier with `AddHocon` or `AddHoconFile`. If a library already called `WithRemoting` and you need to change TLS settings, call `WithRemoting` again with only the settings you're adding: the two calls combine, and a setting both calls set takes the later value.

The full list of keys and their defaults is in the [Akka.Remote configuration reference](../configuration/modules/akka.remote.md).

## Further Reading

1. For the guided version of Akka.Hosting setup, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. Bootcamp: ["Using IOptions and Microsoft.Extensions.Configuration"](https://petabridge.com/bootcamp/lessons/unit-1/msft-configuration/) covers binding settings from `appsettings.json` and environment variables.
3. [Akka.Remote Overview](../remoting/index.md)
4. [Network Security](../remoting/security.md)
5. [Rotating TLS Certificates](../remoting/certificate-rotation.md)
6. [Automatic Cluster Formation with Akka.Management](../discovery/akka-management.md)
7. [Akka.Remote Transports](../remoting/transports.md)
8. [Microsoft.Extensions.Configuration Integration](configuration.md)
9. [Configuring Akka.Cluster With Akka.Hosting](clustering.md)
10. ["The Worst Security Vulnerability in Akka.NET - And How to Fix It"](https://petabridge.com/blog/akka-net-tls-vulnerability/)
11. ["Akka.NET + Kubernetes: Everything You Need to Know"](https://petabridge.com/blog/akkadotnet-guide-to-kubernetes/)
12. ["Akka.NET v1.5: No Hocon, No Lighthouse, No Problem"](https://petabridge.com/blog/akkadotnet-1.5-no-hocon-no-lighthouse-no-problem/)
