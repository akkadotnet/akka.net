//-----------------------------------------------------------------------
// <copyright file="ExceptionSupport.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Remote.Serialization.Proto.Msg;
using Akka.Util;
using Google.Protobuf;

namespace Akka.Remote.Serialization
{
    internal sealed class ExceptionSupport
    {
        private readonly WrappedPayloadSupport _wrappedPayloadSupport;
        private readonly HashSet<string> _defaultProperties = new()
        {
            "ClassName",
            "Message",
            "StackTraceString",
            "Source",
            "InnerException",
            "HelpURL",
            "RemoteStackTraceString",
            "RemoteStackIndex",
            "ExceptionMethod",
            "HResult",
            "Data",
            "TargetSite",
            "HelpLink",
            "StackTrace",
            "WatsonBuckets"
        };

        public ExceptionSupport(ExtendedActorSystem system)
        {
            _wrappedPayloadSupport = new WrappedPayloadSupport(system);
        }

        public byte[] SerializeException(Exception? exception)
        {
            return ExceptionToProto(exception).ToByteArray();
        }

        internal Proto.Msg.ExceptionData ExceptionToProto(Exception? exception)
        {
            return ExceptionToProtoNet(exception);
        }

        public Exception? DeserializeException(byte[] bytes)
        {
            var proto = Proto.Msg.ExceptionData.Parser.ParseFrom(bytes);
            return ExceptionFromProto(proto);
        }

        internal Exception? ExceptionFromProto(Proto.Msg.ExceptionData? proto)
        {
            return ExceptionFromProtoNet(proto);
        }

        private readonly FormatterConverter _defaultFormatterConverter = new();

        public Proto.Msg.ExceptionData ExceptionToProtoNet(Exception? exception)
        {
            var message = new Proto.Msg.ExceptionData();

            if (exception == null)
                return message;

            var exceptionType = exception.GetType();

            // an exception from another node keeps the type it had there, so sending it on changes nothing
            message.TypeName = GetOriginalTypeName(exception);
            message.Message = exception.Message;
            message.StackTrace = exception.StackTrace ?? "";
            message.Source = exception.Source ?? "";
            message.InnerException = ExceptionToProto(exception.InnerException);
            
            var forwardedFrom = exceptionType.GetCustomAttribute<TypeForwardedFromAttribute>();
            message.TypeForwardedFrom = forwardedFrom is not null 
                ? forwardedFrom.AssemblyFullName[..forwardedFrom.AssemblyFullName.IndexOf(',')] 
                : string.Empty;

            var serializable = (ISerializable)exception;
            var serializationInfo = new SerializationInfo(exceptionType, _defaultFormatterConverter);
            serializable.GetObjectData(serializationInfo, new StreamingContext());

            foreach (var info in serializationInfo)
            {
                if (_defaultProperties.Contains(info.Name)) continue;
                if (info.Value is Exception exceptionValue)
                {
                    var exceptionPayload = ExceptionToProto(exceptionValue);
                    var preparedValue = _wrappedPayloadSupport.PayloadToProto(exceptionPayload);
                    message.CustomFields.Add(info.Name, preparedValue);
                } else
                {
                    // 1.5 nodes rebuild the exception from these fields and fail if one is missing
                    var preparedValue = _wrappedPayloadSupport.PayloadToProto(info.Value, allowUnregistered: true);
                    message.CustomFields.Add(info.Name, preparedValue);
                }
            }

            return message;
        }

        /// <summary>
        /// Reads an exception as a <see cref="RemoteException"/>. The types Akka's own code matches on keep their type;
        /// they are built through their public constructors. Custom fields are not read.
        /// </summary>
        public Exception? ExceptionFromProtoNet(Proto.Msg.ExceptionData? proto)
        {
            if (proto is null || string.IsNullOrEmpty(proto.TypeName))
                return null;

            return RestoreException(proto.TypeName, proto.Message, proto.Source, proto.StackTrace,
                ExceptionFromProto(proto.InnerException));
        }

        internal static string GetOriginalTypeName(Exception exception)
            => exception is RemoteException remote ? remote.OriginalTypeName : exception.GetType().TypeQualifiedName();

        internal static Exception RestoreException(string originalTypeName, string? message, string? source,
            string? stackTrace, Exception? inner)
        {
            var typeName = originalTypeName.AsSpan();
            var comma = typeName.IndexOf(',');
            Exception exception = (comma < 0 ? typeName : typeName[..comma]) switch
            {
                // supervision deciders and Create; the two restart exceptions derive from ActorInitializationException
                "Akka.Actor.ActorInitializationException" or
                "Akka.Actor.PreRestartException" or
                "Akka.Actor.PostRestartException" => new ActorInitializationException(message, inner),
                "Akka.Actor.ActorKilledException" => new ActorKilledException(message),
                "Akka.Actor.DeathPactException" => new DeathPactException(ActorRefs.Nobody),
                // TailChopping routees catch these two
                "Akka.Actor.AskTimeoutException" => new AskTimeoutException(message),
                "System.Threading.Tasks.TaskCanceledException" => new TaskCanceledException(message, inner),
                _ => new RemoteException(originalTypeName, message, inner)
            };

            exception.Source = string.IsNullOrEmpty(source) ? null : source;
            if (!string.IsNullOrEmpty(stackTrace))
                ExceptionDispatchInfo.SetRemoteStackTrace(exception, stackTrace);

            return exception;
        }
    }
}
