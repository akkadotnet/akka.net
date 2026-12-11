//-----------------------------------------------------------------------
// <copyright file="MultiNodeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Preserve existing public nullability annotations; new startup code is checked below.
#nullable enable warnings

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Configuration.Hocon;
using Akka.Event;
using Akka.TestKit;
using Akka.Util.Internal;

namespace Akka.Remote.TestKit;

/// <summary>
/// Configure the role names and participants of the test, including configuration settings
/// </summary>
public abstract class MultiNodeConfig
{
    // allows us to avoid NullReferenceExceptions if we make this empty rather than null
    // so that way if a MultiNodeConfig doesn't explicitly set CommonConfig to some value
    // it will remain safe by defaut
    private Config _commonConf = ConfigurationFactory.Empty;

    private ImmutableDictionary<RoleName, Config> _nodeConf = ImmutableDictionary.Create<RoleName, Config>();
    private ImmutableList<RoleName> _roles = ImmutableList.Create<RoleName>();
    private ImmutableDictionary<RoleName, ImmutableList<string>> _deployments = ImmutableDictionary.Create<RoleName, ImmutableList<string>>();
    private ImmutableList<string> _allDeploy = ImmutableList.Create<string>();
    private bool _testTransport = false;

    /// <summary>
    /// Opt-in switch (not a public API) that lets the whole multi-node test run be
    /// re-pointed at the Artery TCP remoting transport instead of classic DotNetty, without
    /// touching individual specs. Set the <c>AKKA_MNTR_TRANSPORT</c> environment variable to
    /// <c>artery</c> (case-insensitive) before invoking `dotnet test` on a `*.Tests.MultiNode`
    /// project. Unset (the default) is byte-for-byte identical to today's DotNetty-only
    /// behavior. This is deliberately internal-only plumbing -- it layers in as the lowest
    /// non-default config tier, so any spec (or its <see cref="CommonConfig"/>/per-role
    /// <see cref="NodeConfig(IEnumerable{RoleName}, IEnumerable{Config})"/>) that explicitly
    /// sets `akka.remote.artery.*` keys of its own still wins.
    /// </summary>
    private static readonly bool UseArteryTransport = string.Equals(
        Environment.GetEnvironmentVariable("AKKA_MNTR_TRANSPORT"),
        "artery",
        StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Set <c>AKKA_MNTR_SERIALIZATION_V2=on</c> (case-insensitive) to enable Serialization V2
    /// as a fallback that specs can override.
    /// </summary>
    private static readonly bool UseSerializationV2 = string.Equals(
        Environment.GetEnvironmentVariable("AKKA_MNTR_SERIALIZATION_V2"),
        "on",
        StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Register a common base config for all test participants, if so desired.
    /// </summary>
    public Config CommonConfig
    {
        set { _commonConf = value; }
    }

    /// <summary>
    /// Register a config override for a specific participant.
    /// </summary>
    public void NodeConfig(IEnumerable<RoleName> roles, IEnumerable<Config> configs)
    {
        var c = configs.Aggregate((a, b) => a.WithFallback(b));
        _nodeConf = _nodeConf.AddRange(roles.Select(r => new KeyValuePair<RoleName, Config>(r, c)));
    }

    /// <summary>
    /// Include for verbose debug logging
    /// </summary>
    /// <param name="on">when `true` debug Config is returned, otherwise config with info logging</param>
    public Config DebugConfig(bool on)
    {
        if (on)
            return ConfigurationFactory.ParseString(@"
                    akka.loglevel = DEBUG
                    akka.remote {
                        log-received-messages = on
                        log-sent-messages = on
                    }
                    akka.actor.debug {
                        receive = on
                        fsm = on
                    }
                    akka.remote.log-remote-lifecycle-events = on
                    akka.log-dead-letters = on
                ");
        return ConfigurationFactory.Empty;
    }

    public RoleName Role(string name)
    {
        if (_roles.Exists(r => r.Name == name)) throw new ArgumentException("non-unique role name " + name);
        var roleName = new RoleName(name);
        _roles = _roles.Add(roleName);
        return roleName;
    }

    public void DeployOn(RoleName role, string deployment)
    {
        _deployments.TryGetValue(role, out var roleDeployments);
        _deployments = _deployments.SetItem(role,
            roleDeployments == null ? ImmutableList.Create(deployment) : roleDeployments.Add(deployment));
    }

    public void DeployOnAll(string deployment)
    {
        _allDeploy = _allDeploy.Add(deployment);
    }

    /// <summary>
    /// To be able to use `blackhole`, `passThrough`, and `throttle` you must
    /// activate the failure injector and throttler transport adapters by
    /// specifying `testTransport(on = true)` in your MultiNodeConfig.
    /// </summary>
    public bool TestTransport
    {
        set { _testTransport = value; }
    }

    private readonly Lazy<RoleName> _myself;

    protected MultiNodeConfig()
    {
        var roleName = CommandLine.GetPropertyOrDefault("multinode.role", null);

        if (string.IsNullOrEmpty(roleName))
        {
            _myself = new Lazy<RoleName>(() =>
            {
                if (MultiNodeSpec.SelfIndex > _roles.Count) throw new ArgumentException("not enough roles declared for this test");
                return _roles[MultiNodeSpec.SelfIndex];
            });
        }
        else
        {
            _myself = new Lazy<RoleName>(() =>
            {
                var myself = _roles.FirstOrDefault(r => r.Name.Equals(roleName, StringComparison.OrdinalIgnoreCase));
                if (myself is null) throw new ArgumentException($"cannot find {roleName} among configured roles");
                return myself;
            });
        }
    }

    public RoleName Myself => _myself.Value;

    internal Config Config
    {
        get
        {
            // TestTransport = true turns on BOTH transports' failure-injection machinery,
            // exactly like Pekko's MultiNodeSpec.testTransport (which injects the classic
            // trttl/gremlin adapters AND `artery.advanced.test-mode = on` from the one flag):
            // whichever transport the run actually uses picks up its own half; the other key is
            // inert. Artery test-mode supports blackhole/passThrough only -- a rate throttle
            // still requires the classic adapters (pin such specs to classic with
            // `akka.remote.artery.enabled = off` in their CommonConfig, which sits ABOVE the
            // arteryConfig tier below and therefore wins).
            var transportConfig = _testTransport ?
                ConfigurationFactory.ParseString(@"
                    akka.remote.dot-netty.tcp.applied-adapters = [trttl, gremlin]
                    akka.remote.artery.advanced.test-mode = on")
                : ConfigurationFactory.Empty;

            // AKKA_MNTR_TRANSPORT=artery: layer in Artery's canonical host/port (mirroring
            // MultiNodeSpec.NodeConfig's classic dot-netty.tcp block below) as a fallback tier
            // below CommonConfig/per-role NodeConfig but above BaseConfig, so specs are never
            // silently overridden. See `UseArteryTransport` above for the full rationale.
            var arteryConfig = UseArteryTransport
                ? ConfigurationFactory.ParseString(string.Format(
                    @"akka.remote.artery {{
                        enabled = on
                        canonical.hostname = ""{0}""
                        canonical.port = {1}
                    }}", MultiNodeSpec.SelfName, MultiNodeSpec.SelfPort))
                : ConfigurationFactory.Empty;

            var builder = ImmutableList.CreateBuilder<Config>();
            if (_nodeConf.TryGetValue(Myself, out var nodeConfig))
                builder.Add(nodeConfig);
            builder.Add(_commonConf);
            builder.Add(transportConfig);
            builder.Add(MultiNodeSpec.NodeConfig);
            builder.Add(arteryConfig);
            if (UseSerializationV2)
                builder.Add(ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on"));
            builder.Add(MultiNodeSpec.BaseConfig);

            return builder.ToImmutable().Aggregate((a, b) => a.WithFallback(b));
        }
    }

    internal ImmutableList<string> Deployments(RoleName node)
    {
        _deployments.TryGetValue(node, out var deployments);
        return deployments == null ? _allDeploy : deployments.AddRange(_allDeploy);
    }

    public ImmutableList<RoleName> Roles => _roles;
}

//TODO: Applicable?
/// <summary>
/// Note: To be able to run tests with everything ignored or excluded by tags
/// you must not use `testconductor`, or helper methods that use `testconductor`,
/// from the constructor of your test class. Otherwise the controller node might
/// be shutdown before other nodes have completed and you will see errors like:
/// `AskTimeoutException: sending to terminated ref breaks promises`. Using lazy
/// val is fine.
/// </summary>
public abstract class MultiNodeSpec : TestKitBase, IMultiNodeSpecCallbacks, IDisposable
{
    //TODO: Sort out references to Java classes in

    /// <summary>
    /// Marker used to indicate that <see cref="MaxNodes"/> has not been set yet.
    /// </summary>
    private const int MaxNodesUnset = -1;
    private static int _maxNodes = MaxNodesUnset;

    /// <summary>
    /// Number of nodes node taking part in this test.
    /// -Dmultinode.max-nodes=4
    /// </summary>
    public static int MaxNodes
    {
        get
        {
            if (_maxNodes == MaxNodesUnset)
            {
                _maxNodes = CommandLine.GetInt32("multinode.max-nodes");
            }

            if (_maxNodes <= 0) throw new InvalidOperationException("multinode.max-nodes must be greater than 0");
            return _maxNodes;
        }
    }

    private static string _multiNodeHost;

    /// <summary>
    /// Name (or IP address; must be resolvable)
    /// of the host this node is running on
    ///
    /// <code>-Dmultinode.host=host.example.com</code>
    ///
    /// InetAddress.getLocalHost.getHostAddress is used if empty or "localhost"
    /// is defined as system property "multinode.host".
    /// </summary>
    public static string SelfName
    {
        get
        {
            if (string.IsNullOrEmpty(_multiNodeHost))
            {
                _multiNodeHost = CommandLine.GetProperty("multinode.host");
            }

            //Run this assertion every time. Consistency is more important than performance.
            if (string.IsNullOrEmpty(_multiNodeHost)) throw new InvalidOperationException("multinode.host must not be empty");
            return _multiNodeHost;
        }
    }

    /// <summary>
    /// Marker used to indicate what the "not been set" value of <see cref="SelfPort"/> is.
    /// </summary>
    private const int SelfPortUnsetValue = -1;
    private static int _selfPort = SelfPortUnsetValue;


    /// <summary>
    /// Port number of this node. Defaults to 0 which means a random port.
    ///
    /// <code>-Dmultinode.port=0</code>
    /// </summary>
    public static int SelfPort
    {
        get
        {
            if (_selfPort == SelfPortUnsetValue) //unset
            {
                var selfPortStr = CommandLine.GetProperty("multinode.port");
                _selfPort = string.IsNullOrEmpty(selfPortStr) ? 0 : Int32.Parse(selfPortStr);
            }

            if (!(_selfPort >= 0 && _selfPort < 65535)) throw new InvalidOperationException("multinode.port is out of bounds: " + _selfPort);
            return _selfPort;
        }
    }

    private static string _serverName;
    /// <summary>
    /// Name (or IP address; must be resolvable using InetAddress.getByName)
    /// of the host that the server node is running on.
    ///
    /// <code>-Dmultinode.server-host=server.example.com</code>
    /// </summary>
    public static string ServerName
    {
        get
        {
            if (string.IsNullOrEmpty(_serverName))
            {
                _serverName = CommandLine.GetProperty("multinode.server-host");
            }
            if (string.IsNullOrEmpty(_serverName)) throw new InvalidOperationException("multinode.server-host must not be empty");
            return _serverName;
        }
    }

    /// <summary>
    /// Marker used to indicate what the "not been set" value of <see cref="ServerPort"/> is.
    /// </summary>
    private const int ServerPortUnsetValue = -1;

    /// <summary>
    /// Default value for <see cref="ServerPort"/>
    /// </summary>
    private const int ServerPortDefault = 47110;

    private static int _serverPort = ServerPortUnsetValue;

    /// <summary>
    /// Port number of the node that's running the server system. Defaults to 4711.
    ///
    /// <code>-Dmultinode.server-port=4711</code>
    ///
    /// A value of 0 means automatic allocation: the conductor node binds a free port and prints
    /// it as a <see cref="ConductorPortSentinel"/> line, and the runner passes that port to the
    /// other nodes. Only the conductor node (<c>multinode.index=0</c>) may be given 0.
    /// </summary>
    public static int ServerPort
    {
        get
        {
            if (_serverPort == ServerPortUnsetValue)
            {
                var serverPortStr = CommandLine.GetProperty("multinode.server-port");
                _serverPort = string.IsNullOrEmpty(serverPortStr) ? ServerPortDefault : Int32.Parse(serverPortStr);
            }

            if (!(_serverPort >= 0 && _serverPort < 65535)) throw new InvalidOperationException("multinode.server-port is out of bounds: " + _serverPort);
            return _serverPort;
        }
    }

    /// <summary>
    /// Marker value used to indicate that <see cref="SelfIndex"/> has not been set yet.
    /// </summary>
    private const int SelfIndexUnset = -1;

    private static int _selfIndex = SelfIndexUnset;

    /// <summary>
    /// Index of this node in the roles sequence. The TestConductor
    /// is started in "controller" mode on selfIndex 0, i.e. there you can inject
    /// failures and shutdown other nodes etc.
    /// </summary>
    public static int SelfIndex
    {
        get
        {
            if (_selfIndex == SelfIndexUnset)
            {
                _selfIndex = CommandLine.GetInt32("multinode.index");
            }

            if (!(_selfIndex >= 0 && _selfIndex < MaxNodes)) throw new InvalidOperationException("multinode.index is out of bounds: " + _selfIndex);
            return _selfIndex;
        }
    }

    public static Config NodeConfig
    {
        get
        {
            const string config = @"
                akka.actor.provider = ""Akka.Remote.RemoteActorRefProvider, Akka.Remote""
                akka.remote.dot-netty.tcp.hostname = ""{0}""
                akka.remote.dot-netty.tcp.port = {1}";

            return ConfigurationFactory.ParseString(String.Format(config, SelfName, SelfPort));
        }
    }

    public static Config BaseConfig
    {
        get
        {
            return ConfigurationFactory.ParseString(
                @"akka {
                        loglevel = ""WARNING""
                        stdout-loglevel = ""WARNING""
                        coordinated-shutdown.terminate-actor-system = off
                        coordinated-shutdown.run-by-actor-system-terminate = off
                        coordinated-shutdown.run-by-clr-shutdown-hook = off
                        log-dead-letters = off
                        log-dead-letters-during-shutdown = on
                        actor {
                          default-dispatcher {
                            executor = ""fork-join-executor""
                            fork-join-executor {
                              parallelism-min = 8
                              parallelism-factor = 2.0
                              parallelism-max = 8
                            }
                          }
                        }
                        cluster.downing-provider-class = """" #disable SBR by default
                      }").WithFallback(TestKitBase.DefaultConfig);
        }
    }

    public RoleName Myself { get; }

    private readonly ILoggingAdapter _log;
    private bool _isDisposed; //Automatically initialized to false;
    private readonly Func<RoleName, ImmutableList<string>> _deployments;
    private readonly ImmutableDictionary<RoleName, Replacement> _replacements;
    private readonly Address _myAddress;

    protected MultiNodeSpec(MultiNodeConfig config, Type type) :
        this(config.Myself, ActorSystem.Create(type.Name, config.Config), config.Roles, config.Deployments)
    {
    }

    protected MultiNodeSpec(
        RoleName myself,
        ActorSystem system,
        ImmutableList<RoleName> roles,
        Func<RoleName, ImmutableList<string>> deployments)
        : this(myself, system, null, roles, deployments)
    {
    }

    protected MultiNodeSpec(
        RoleName myself,
        ActorSystemSetup setup,
        ImmutableList<RoleName> roles,
        Func<RoleName, ImmutableList<string>> deployments)
        : this(myself, null, setup, roles, deployments)
    {
    }

    private MultiNodeSpec(
        RoleName myself,
        ActorSystem system,
        ActorSystemSetup setup,
        ImmutableList<RoleName> roles,
        Func<RoleName, ImmutableList<string>> deployments)
        : base(new XunitAssertions(), system, setup, null, null)
    {
        Myself = myself;
        _log = Logging.GetLogger(Sys, this);
        Roles = roles;
        _deployments = deployments;

        // Port 0 means "bind a free port and publish it". Only the conductor node can do that;
        // a client node given 0 has no address to connect to.
        if (ServerPort == 0 && SelfIndex != 0)
            throw new InvalidOperationException(
                "multinode.server-port=0 is only valid on the conductor node (multinode.index=0). " +
                "Client nodes must be given the port the conductor published.");

        var node = new IPEndPoint(Dns.GetHostAddresses(ServerName)[0], ServerPort);
        _controllerAddr = node;

        AttachConductor(new TestConductor(Sys));

        _replacements = Roles.ToImmutableDictionary(r => r, r => new Replacement("@" + r.Name + "@", r, this));

        InjectDeployments(Sys, myself);

        _myAddress = Sys.AsInstanceOf<ExtendedActorSystem>().Provider.DefaultAddress;

        Log.Info("Role [{0}] started with address [{1}]", myself.Name, _myAddress);
        MultiNodeSpecBeforeAll();
    }

    public void MultiNodeSpecBeforeAll()
    {
        AtStartup();
    }

    public void MultiNodeSpecAfterAll()
    {
        // wait for all nodes to remove themselves before we shut the conductor down
        if (SelfIndex == 0)
        {
            TestConductor.RemoveNode(Myself);
            Within(TestConductor.Settings.BarrierTimeout, () =>
                AwaitCondition(() => TestConductor.GetNodes().Result.All(n => n.Equals(Myself))));

        }
        Shutdown(Sys);
        AfterTermination();
    }

    protected virtual TimeSpan ShutdownTimeout { get { return TimeSpan.FromSeconds(5); } }

    /// <summary>
    /// Override this and return `true` to assert that the
    /// shutdown of the `ActorSystem` was done properly.
    /// </summary>
    protected virtual bool VerifySystemShutdown { get { return false; } }

    //Test Class Interface

    /// <summary>
    /// Override this method to do something when the whole test is starting up.
    /// </summary>
    protected virtual void AtStartup()
    {
    }

    /// <summary>
    /// Override this method to do something when the whole test is terminating.
    /// </summary>
    protected virtual void AfterTermination()
    {
    }

    /// <summary>
    /// All registered roles
    /// </summary>
    public ImmutableList<RoleName> Roles { get; }

    /// <summary>
    /// MUST BE DEFINED BY USER.
    ///
    /// Defines the number of participants required for starting the test. This
    /// might not be equals to the number of nodes available to the test.
    /// </summary>
    public int InitialParticipants
    {
        get
        {
            var initialParticipants = InitialParticipantsValueFactory;
            if (initialParticipants <= 0) throw new InvalidOperationException("InitialParticipantsValueFactory must be populated early on, and it must be greater zero");
            if (initialParticipants > MaxNodes) throw new InvalidOperationException("not enough nodes to run this test");
            return initialParticipants;
        }

    }

    /// <summary>
    /// Must be defined by user. Creates the values used by <see cref="InitialParticipants"/>
    /// </summary>
    protected abstract int InitialParticipantsValueFactory { get; }

    protected TestConductor TestConductor;

    /// <summary>
    /// Execute the given block of code only on the given nodes (names according
    /// to the `roleMap`).
    /// </summary>
    public void RunOn(Action thunk, params RoleName[] nodes)
    {
        if (IsNode(nodes)) thunk();
    }

    /// <summary>
    /// Execute the given block of code only on the given nodes (names according
    /// to the `roleMap`).
    /// </summary>
    public async Task RunOnAsync(Func<Task> thunkAsync, params RoleName[] nodes)
    {
        if (IsNode(nodes)) await thunkAsync();
    }

    /// <summary>
    /// Verify that the running node matches one of the given nodes
    /// </summary>
    public bool IsNode(params RoleName[] nodes)
    {
        return nodes.Contains(Myself);
    }

    /// <summary>
    /// Enter the named barriers in the order given. Use the remaining duration from
    /// the innermost enclosing `within` block or the default `BarrierTimeout`
    /// </summary>
    public void EnterBarrier(params string[] name)
    {
        TestConductor.Enter(RemainingOr(TestConductor.Settings.BarrierTimeout), Myself, name.ToImmutableList());
    }

    /// <summary>
    /// Async version of EnterBarrier. Enter the named barriers in the order given.
    /// Use the remaining duration from the innermost enclosing `within` block or the default `BarrierTimeout`
    /// </summary>
    public Task EnterBarrierAsync(params string[] name)
    {
        return EnterBarrierAsync(CancellationToken.None, name);
    }

    /// <summary>
    /// Async version of EnterBarrier with cancellation support. Enter the named barriers in the order given.
    /// Use the remaining duration from the innermost enclosing `within` block or the default `BarrierTimeout`
    /// </summary>
    public Task EnterBarrierAsync(CancellationToken cancellationToken, params string[] name)
    {
        return TestConductor.EnterAsync(RemainingOr(TestConductor.Settings.BarrierTimeout), Myself, name.ToImmutableList(), cancellationToken);
    }

    /// <summary>
    /// Query the controller for the transport address of the given node (by role name) and
    /// return that as an ActorPath for easy composition:
    ///
    /// <code>var serviceA = Sys.ActorSelection(Node(new RoleName("master")) / "user" / "serviceA");</code>
    /// </summary>
    public ActorPath Node(RoleName role)
    {
        return NodeAsync(role).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Async version of Node. Query the controller for the transport address of the given node (by role name) and
    /// return that as an ActorPath for easy composition.
    /// </summary>
    public async Task<ActorPath> NodeAsync(RoleName role, CancellationToken cancellationToken = default)
    {
        var address = await TestConductor.GetAddressForAsync(role, cancellationToken);
        return new RootActorPath(address);
    }

    public void MuteDeadLetters(ActorSystem system = null, params Type[] messageClasses)
    {
        if (system == null) system = Sys;
        if (!system.Log.IsDebugEnabled)
        {
            if (messageClasses.Any())
                foreach (var @class in messageClasses) EventFilter.DeadLetter(@class).Mute();
            else EventFilter.DeadLetter(typeof(object)).Mute();
        }
    }

    /*
     * Implementation (i.e. wait for start etc.)
     */

    private readonly IPEndPoint _controllerAddr;

    protected void AttachConductor(TestConductor tc)
    {
        AttachConductorAsync(tc, CancellationToken.None).GetAwaiter().GetResult();
    }

    protected async Task AttachConductorAsync(TestConductor tc, CancellationToken cancellationToken = default)
    {
        using var cts = cancellationToken is { CanBeCanceled: true } 
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : new CancellationTokenSource();
        cts.CancelAfter(tc.Settings.BarrierTimeout);
        try
        {
            if (SelfIndex == 0)
                await tc.StartControllerAsync(InitialParticipants, Myself, _controllerAddr, PublishConductorPort, cts.Token);
            else
                await tc.StartClientAsync(Myself, _controllerAddr, cts.Token);
        }
        catch (Exception e)
        {
            throw new Exception("failure while attaching new conductor", e);
        }
        TestConductor = tc;
    }

    /// <summary>
    /// Writes the conductor's bound port to stdout for the multi-node test runner to read.
    /// Emitted for explicitly configured ports too, so the runner sees one contract no matter
    /// how the port was chosen.
    /// </summary>
    private static void PublishConductorPort(IPEndPoint boundAddress)
    {
        Console.Out.WriteLine(ConductorPortSentinel.Format(boundAddress.Port));
        Console.Out.Flush();
    }

    // now add deployments, if so desired

    private sealed class Replacement
    {
        public string Tag { get; }
        public RoleName Role { get; }
        private readonly Lazy<string> _addr;
        public string Addr { get { return _addr.Value; } }

        public Replacement(string tag, RoleName role, MultiNodeSpec spec)
        {
            Tag = tag;
            Role = role;
            _addr = new Lazy<string>(() => spec.Node(role).Address.ToString());
        }
    }

    protected void InjectDeployments(ActorSystem system, RoleName role)
    {
        var deployer = system.AsInstanceOf<ExtendedActorSystem>().Provider.Deployer;
        foreach (var str in _deployments(role))
        {
            var deployString = _replacements.Values.Aggregate(str, (@base, r) =>
            {
                var indexOf = @base.IndexOf(r.Tag, StringComparison.Ordinal);
                if (indexOf == -1) return @base;
                string replaceWith;
                try
                {
                    replaceWith = r.Addr;
                }
                catch (Exception e)
                {
                    // might happen if all test cases are ignored (excluded) and
                    // controller node is finished/exited before r.addr is run
                    // on the other nodes
                    var unresolved = "akka://unresolved-replacement-" + r.Role.Name;
                    Log.Warning(unresolved + " due to: {0}", e.ToString());
                    replaceWith = unresolved;
                }
                return @base.Replace(r.Tag, replaceWith);
            });
            foreach (var pair in ConfigurationFactory.ParseString(deployString).AsEnumerable())
            {
                if (pair.Value.IsObject())
                {
                    var deploy = deployer.ParseConfig(pair.Key, new Config(new HoconRoot(pair.Value)));
                    deployer.SetDeploy(deploy);
                }
                else
                {
                    throw new ArgumentException($"key {pair.Key} must map to deployment section, not simple value {pair.Value}");
                }
            }
        }
    }

    protected ActorSystem StartNewSystem()
    {
        return StartNewSystemAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    protected async Task<ActorSystem> StartNewSystemAsync(CancellationToken cancellationToken = default)
    {
        // Pin the fresh system to the same wire address on both transports. Only one of
        // these key sets applies to any given run, and each transport ignores the other's
        // keys, so emitting both is safe. Without the artery keys, the inherited config's
        // `canonical.port = 0` fallback would make the fresh system bind a random port
        // instead of the address other nodes still expect.
        var sb =
            new StringBuilder("akka.remote.dot-netty.tcp{").AppendLine()
                .AppendFormat("port={0}", _myAddress.Port)
                .AppendLine()
                .AppendFormat(@"hostname=""{0}""", _myAddress.Host)
                .AppendLine("}")
                .AppendFormat(@"akka.remote.artery.canonical.hostname=""{0}""", _myAddress.Host)
                .AppendLine()
                .AppendFormat("akka.remote.artery.canonical.port={0}", _myAddress.Port)
                .AppendLine();
        var config =
            ConfigurationFactory
                .ParseString(sb.ToString())
                .WithFallback(Sys.Settings.Config);

        return await InitializeRestartedSystemAsync(ActorSystem.Create(Sys.Name, config), async system =>
        {
            InjectDeployments(system, Myself);
            await AttachConductorAsync(new TestConductor(system), cancellationToken);
        }, ShutdownTimeout);
    }

    internal static async Task<ActorSystem> InitializeRestartedSystemAsync(ActorSystem system,
        Func<ActorSystem, Task> initialize, TimeSpan shutdownTimeout)
    {
        try
        {
            await initialize(system).ConfigureAwait(false);
            return system;
        }
        catch (Exception initializationFailure)
        {
            try
            {
                await system.Terminate().WaitAsync(shutdownTimeout).ConfigureAwait(false);
            }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("Restarted multi-node system failed to initialize and terminate.",
                    initializationFailure, cleanupFailure);
            }
            throw;
        }
    }
        
    public void Dispose()
    {
        Dispose(true);
        //Take this object off the finalization queue and prevent finalization code for this object
        //from executing a second time.
        GC.SuppressFinalize(this);
    }


    /// <summary>Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.</summary>
    /// <param name="disposing">if set to <c>true</c> the method has been called directly or indirectly by a
    /// user's code. Managed and unmanaged resources will be disposed.<br />
    /// if set to <c>false</c> the method has been called by the runtime from inside the finalizer and only
    /// unmanaged resources can be disposed.</param>
    protected void Dispose(bool disposing)
    {
        // If disposing equals false, the method has been called by the
        // runtime from inside the finalizer and you should not reference
        // other objects. Only unmanaged resources can be disposed.

        //Make sure Dispose does not get called more than once, by checking the disposed field
        if (!_isDisposed)
        {
            if (disposing)
            {
                Console.WriteLine("---------------DISPOSING--------------------");
                MultiNodeSpecAfterAll();
            }
        }
        _isDisposed = true;
    }
}

//TODO: Improve docs
/// <summary>
/// Use this to hook <see cref="MultiNodeSpec"/> into your test framework lifecycle
/// </summary>
public interface IMultiNodeSpecCallbacks
{
    /// <summary>
    /// Call this before the start of the test run. NOT before every test case.
    /// </summary>
    void MultiNodeSpecBeforeAll();

    /// <summary>
    /// Call this after the all test cases have run. NOT after every test case.
    /// </summary>
    void MultiNodeSpecAfterAll();
}