//-----------------------------------------------------------------------
// <copyright file="RemoteMetricsExtension.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using Akka.Actor;
using Akka.Event;
using Akka.Routing;

namespace Akka.Remote
{
    /// <summary>
    ///     INTERNAL API
    ///     Extension that keeps track of remote metrics, such
    ///     as max size of different message types.
    /// </summary>
    internal sealed class RemoteMetricsExtension : ExtensionIdProvider<IRemoteMetrics>
    {
        /// <summary>
        /// Creates the enabled or disabled remote metrics implementation according to actor system configuration.
        /// </summary>
        /// <param name="system">The actor system whose remote metrics configuration is read.</param>
        /// <returns>A remote metrics implementation.</returns>
        public override IRemoteMetrics CreateExtension(ExtendedActorSystem system)
        {
            // TODO: Need to assert that config key exists. 
            var useLogFrameSize = 
                system.Settings.Config.GetString("akka.remote.log-frame-size-exceeding", string.Empty)
                .ToLowerInvariant();
            if (useLogFrameSize.Equals("off") ||
                useLogFrameSize.Equals("false") ||
                useLogFrameSize.Equals("no"))
            {
                return new RemoteMetricsOff();
            }
            return new RemoteMetricsOn(system);
        }

        /// <summary>
        /// Gets the remote metrics extension for an actor system.
        /// </summary>
        /// <param name="system">The actor system that owns the extension.</param>
        /// <returns>The actor system's remote metrics extension.</returns>
        public static IRemoteMetrics Create(ExtendedActorSystem system)
        {
            return system.WithExtension<IRemoteMetrics, RemoteMetricsExtension>();
        }
    }

    /// <summary>
    ///     INTERNAL API
    /// </summary>
    internal sealed class RemoteMetricsOn : IRemoteMetrics
    {
        private readonly ILoggingAdapter _log;
        private readonly long? _logFrameSizeExceeding;
        private readonly ConcurrentDictionary<Type, long> _maxPayloadBytes = new();

        /// <summary>
        /// Creates a metrics implementation that logs large payload sizes.
        /// </summary>
        /// <param name="system">The actor system whose threshold configuration and logger are used.</param>
        public RemoteMetricsOn(ExtendedActorSystem system)
        {
            // TODO: Need to assert that config key exists
            _logFrameSizeExceeding = system.Settings.Config.GetByteSize("akka.remote.log-frame-size-exceeding", null);
            _log = Logging.GetLogger(system, this);
        }

        /// <summary>
        /// Logs the payload size when it meets the configured threshold and exceeds the previous logged maximum for its message type.
        /// </summary>
        /// <param name="msg">The message whose serialized payload size was measured.</param>
        /// <param name="payloadBytes">The measured payload size in bytes.</param>
        public void LogPayloadBytes(object msg, long payloadBytes)
        {
            if (payloadBytes >= _logFrameSizeExceeding)
            {
                Type type;
                if (msg is ActorSelectionMessage message)
                {
                    type = message.Message.GetType();
                }
                else if (msg is RouterEnvelope envelope)
                {
                    type = envelope.Message.GetType();
                }
                else if (msg is Artery.SystemMessageEnvelope systemMessage)
                {
                    type = systemMessage.Message.GetType();
                }
                else
                {
                    type = msg.GetType();
                }

                // 10% threshold until next log
                var newMax = Convert.ToInt64(payloadBytes*1.1);
                Check(type, payloadBytes, newMax);
            }
        }
        private void Check(Type type, long payloadBytes, long newMax)
        {
            if (_maxPayloadBytes.TryGetValue(type, out long max))
            {
                if (payloadBytes > max)
                {
                    if (_maxPayloadBytes.TryUpdate(type, newMax, max))
                        _log.Info("New maximum payload size for [{0}] is [{1}] bytes", type.FullName, payloadBytes);
                    else
                        Check(type, payloadBytes, newMax);
                }
            }
            else
            {
                if (_maxPayloadBytes.TryAdd(type, newMax))
                    _log.Info("Payload size for [{0}] is [{1}] bytes", type.FullName, payloadBytes);
                else
                    Check(type, payloadBytes, newMax);
            }
        }
    }

    /// <summary>
    ///     INTERNAL API
    /// </summary>
    internal sealed class RemoteMetricsOff : IRemoteMetrics
    {
        /// <summary>
        /// Ignores payload-size logging when remote metrics are disabled.
        /// </summary>
        /// <param name="msg">The message whose serialized payload size was measured.</param>
        /// <param name="payloadBytes">The measured payload size in bytes.</param>
        public void LogPayloadBytes(object msg, long payloadBytes)
        {
            //do nothing
        }
    }

    /// <summary>
    ///     INTERNAL API
    /// </summary>
    internal interface IRemoteMetrics : IExtension
    {
        /// <summary>
        ///     Logging of the size of different message types.
        ///     Maximum detected size per message type is logged once, with
        ///     and increase threshold of 10%.
        /// </summary>
        /// <param name="msg">The message whose serialized payload size was measured.</param>
        /// <param name="payloadBytes">The measured payload size in bytes.</param>
        void LogPayloadBytes(object msg, long payloadBytes);
    }
}
