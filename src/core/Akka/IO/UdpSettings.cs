//-----------------------------------------------------------------------
// <copyright file="UdpSettings.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using Akka.Actor;
using Akka.Configuration;

namespace Akka.IO
{
    public class UdpSettings
    {
        /// <summary>
        /// Creates a new instance of <see cref="UdpSettings"/> class 
        /// and fills it with values parsed from `akka.io.udp` HOCON
        /// path found in actor system.
        /// </summary>
        public static UdpSettings Create(ActorSystem system)
        {
            var config = system.Settings.Config.GetConfig("akka.io.udp");
            if (config.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<UdpSettings>("akka.io.udp");

            return Create(config);
        }

        /// <summary>
        /// Creates a new instance of <see cref="UdpSettings"/> class 
        /// and fills it with values parsed from provided HOCON config.
        /// </summary>
        /// <param name="config">The HOCON configuration to parse UDP settings from.</param>
        public static UdpSettings Create(Config config)
        {
            if (config.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<UdpSettings>();

            return new UdpSettings(
                bufferPoolConfigPath: null,
                traceLogging: false,
                initialSocketAsyncEventArgs: config.GetInt("nr-of-socket-async-event-args", 32),
                batchReceiveLimit: config.GetInt("receive-throughput", 0),
                managementDispatcher: config.GetString("management-dispatcher", "akka.actor.default-dispatcher"),
                fileIoDispatcher: config.GetString("file-io-dispatcher", "akka.actor.default-dispatcher"));
        }
        
        private readonly bool _traceLogging;

        public UdpSettings(string bufferPoolConfigPath, bool traceLogging, int initialSocketAsyncEventArgs, int batchReceiveLimit, string managementDispatcher, string fileIoDispatcher)
        {
#pragma warning disable CS0618 // set here so the ctor can still accept a caller-supplied value
            BufferPoolConfigPath = bufferPoolConfigPath;
#pragma warning restore CS0618
            _traceLogging = traceLogging;
            InitialSocketAsyncEventArgs = initialSocketAsyncEventArgs;
            BatchReceiveLimit = batchReceiveLimit;
            ManagementDispatcher = managementDispatcher;
            FileIODispatcher = fileIoDispatcher;
        }

        /// <summary>
        /// A config path to the section defining which byte buffer pool to use.
        /// </summary>
        [Obsolete("Obsolete since v1.6.0; UDP always uses the disabled buffer pool")]
        public string BufferPoolConfigPath { get; }

        /// <summary>
        /// Retained for compatibility. Socket diagnostics now use <c>akka.loglevel = TRACE</c>.
        /// </summary>
        [Obsolete("Obsolete since v1.6.0. Use akka.loglevel = TRACE for socket diagnostics.")]
        public bool TraceLogging => _traceLogging;

        /// <summary>
        /// The initial number of SocketAsyncEventArgs to be preallocated. This value
        /// will grow infinitely if needed.
        /// </summary>
        public int InitialSocketAsyncEventArgs { get; }

        /// <summary>
        /// The maximum number of datagrams to receive in a single batch read cycle before
        /// yielding back to the dispatcher. Higher values decrease latency; lower values
        /// increase fairness on the worker dispatcher.
        /// </summary>
        public int BatchReceiveLimit { get; }

        /// <summary>
        /// Fully qualified config path which holds the dispatcher configuration
        /// for the selector management actors
        /// </summary>
        public string ManagementDispatcher { get; }

        /// <summary>
        /// Fully qualified config path which holds the dispatcher configuration
        /// on which file IO tasks are scheduled
        /// </summary>
        public string FileIODispatcher { get; }
    }
}
