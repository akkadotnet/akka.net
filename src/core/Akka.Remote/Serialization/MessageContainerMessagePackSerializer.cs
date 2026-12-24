// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>

#nullable enable
using System;
using System.Buffers;
using System.Runtime.Serialization;
using System.Text;
using Akka.Actor;
using Akka.Serialization;
using Akka.Serialization.V2;
using MessagePack;
using SerializerFoundation;

namespace Akka.Remote.Serialization;

internal interface IActorSelectionContainer;

// Id 6 has no manifest. The new native id uses a stable manifest for generated dispatch.
[AkkaSerializer<IActorSelectionContainer>("akka-containers-v2", SerializerId)]
[AkkaSerializerIncludes<ActorSelectionMessage>(Manifest = SelectionManifest)]
[AkkaSerializerFormatter<ActorSelectionMessage, MessageContainerMessagePackSerializer.SelectionFormatter>]
internal sealed partial class MessageContainerMessagePackSerializer : AkkaSerializer
{
    internal const int SerializerId = 46;
    internal const string SelectionManifest = "a";

    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);

    // ActorSelectionMessage is declared in Akka.dll, which cannot reference Akka.Serialization.V2.
    internal sealed class SelectionFormatter(MessageContainerMessagePackSerializer serializer)
        : IAkkaMessagePackFormatter<ActorSelectionMessage>
    {
        private const int PayloadField = 1;
        private const int PathField = 2;
        private const int WildCardFanOutField = 3;
        private const int SelectorKindField = 1;
        private const int MatcherField = 2;

        private enum SelectorKind
        {
            ChildName = 0,
            ChildPattern = 1,
            Parent = 2
        }

        public void Write(ref BufferWriterWriteBuffer writer, ActorSelectionMessage value)
        {
            // Validate the path before writing to the caller's buffer or invoking the payload serializer.
            foreach (var element in value.Elements)
            {
                if (element is not (SelectChildName or SelectChildPattern or SelectParent))
                    throw new ArgumentException($"Unsupported selection path element [{element?.GetType()}].", nameof(value));
            }

            writer.WriteMapHeader(3);
            writer.WriteInt32(PayloadField);
            serializer.WriteEnvelopePayload(ref writer, value.Message);
            writer.WriteInt32(PathField);
            writer.WriteArrayHeader(value.Elements.Length);
            foreach (var element in value.Elements)
            {
                var (kind, matcher) = element switch
                {
                    SelectChildName name => (SelectorKind.ChildName, name.Name ?? string.Empty),
                    SelectChildPattern pattern => (SelectorKind.ChildPattern, pattern.PatternStr ?? string.Empty),
                    _ => (SelectorKind.Parent, null)
                };

                writer.WriteMapHeader(2);
                writer.WriteInt32(SelectorKindField);
                writer.WriteInt32((int)kind);
                writer.WriteInt32(MatcherField);
                if (matcher is null)
                    writer.WriteNil();
                else
                    writer.WriteString(matcher);
            }

            writer.WriteInt32(WildCardFanOutField);
            writer.WriteBoolean(value.WildCardFanOut);
        }

        public ActorSelectionMessage Read(ref MessagePackReader reader) => Read(ref reader, default);

        public ActorSelectionMessage Read(ref MessagePackReader reader, in ReadOnlySequence<byte> source)
        {
            var start = reader.BytesConsumed;
            var fieldCount = reader.ReadMapHeader();
            object? message = null;
            var hasPayload = false;
            SelectionPathElement[]? path = null;
            var wildCardFanOut = false;

            for (var index = 0; index < fieldCount; index++)
            {
                switch (reader.ReadInt32())
                {
                    case PayloadField:
                        try
                        {
                            message = serializer.ReadEnvelopePayload(ref reader, in source);
                            hasPayload = true;
                        }
                        catch (Exception error)
                        {
                            var laneKey = source.IsEmpty ? null : TryReadLaneKey(source.Slice(start));
                            throw new SerializationException(
                                $"Failed to deserialize the payload of {nameof(ActorSelectionMessage)} addressed to [{PeerText.ForLog(laneKey ?? "unknown")}].",
                                error);
                        }
                        break;
                    case PathField:
                        path = new SelectionPathElement[reader.ReadArrayHeader()];
                        for (var element = 0; element < path.Length; element++)
                        {
                            var (kind, matcher) = ReadPathElement(ref reader);
                            path[element] = kind switch
                            {
                                SelectorKind.ChildName => new SelectChildName(matcher),
                                SelectorKind.ChildPattern => new SelectChildPattern(matcher),
                                _ => new SelectParent()
                            };
                        }
                        break;
                    case WildCardFanOutField:
                        wildCardFanOut = reader.ReadBoolean();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (!hasPayload)
                throw new SerializationException($"Missing payload in {nameof(ActorSelectionMessage)}.");
            if (path is null)
                throw new SerializationException($"Missing selection path in {nameof(ActorSelectionMessage)}.");

            return new ActorSelectionMessage(message!, path, wildCardFanOut);
        }

        public int SizeOf(ActorSelectionMessage value) => SerializerV2.UnknownSize;

        internal static string? TryReadLaneKey(in ReadOnlySequence<byte> bytes)
        {
            var reader = new MessagePackReader(bytes);
            try
            {
                string? key = null;
                var fieldCount = reader.ReadMapHeader();
                for (var index = 0; index < fieldCount; index++)
                {
                    if (reader.ReadInt32() != PathField)
                    {
                        // Skip the payload value without resolving its application serializer.
                        reader.Skip();
                        continue;
                    }

                    key = null;
                    var pathLength = reader.ReadArrayHeader();
                    if (pathLength == 0)
                        continue;

                    var builder = new StringBuilder();
                    for (var element = 0; element < pathLength; element++)
                    {
                        var (_, matcher) = ReadPathElement(ref reader);
                        // Legacy SelectionEnvelope writes no matcher for SelectParent.
                        builder.Append('/').Append(matcher);
                    }

                    key = builder.ToString();
                }

                return reader.End ? key : null;
            }
            catch (Exception)
            {
                // Invalid outer metadata takes the existing recipient-based fallback.
                return null;
            }
            finally
            {
                reader.Dispose();
            }
        }

        private static (SelectorKind Kind, string? Matcher) ReadPathElement(ref MessagePackReader reader)
        {
            var fieldCount = reader.ReadMapHeader();
            SelectorKind? kind = null;
            string? matcher = null;
            for (var index = 0; index < fieldCount; index++)
            {
                switch (reader.ReadInt32())
                {
                    case SelectorKindField:
                        kind = (SelectorKind)reader.ReadInt32();
                        break;
                    case MatcherField:
                        matcher = reader.ReadString();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return kind switch
            {
                SelectorKind.ChildName or SelectorKind.ChildPattern when matcher is not null => (kind.Value, matcher),
                SelectorKind.Parent => (SelectorKind.Parent, null),
                _ => throw new SerializationException($"Invalid selection path element [{kind}].")
            };
        }
    }
}
