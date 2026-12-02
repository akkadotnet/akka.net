//-----------------------------------------------------------------------
// <copyright file="MessageContainerSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Configuration;
using Akka.Remote.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests.Serialization
{
    public class MessageContainerSerializerSpec : AkkaSpec
    {
        public MessageContainerSerializerSpec() : base(RemoteConfigFactory.Default())
        {
        }

        [Fact]
        public void MessageContainerSerializer_must_resolve_serializer_for_ActorSelectionMessage()
        {
            Sys.Serialization.FindSerializerForType(typeof(ActorSelectionMessage))
                .Should()
                .BeOfType<MessageContainerSerializer>();
        }

        [Fact]
        public void MessageContainerSerializer_must_serialize_and_deserialize_ActorSelectionMessage()
        {
            var elements = new List<SelectionPathElement>()
            {
                new SelectChildName("user"),
                new SelectChildName("a"),
                new SelectChildName("b"),
                new SelectParent(),
                new SelectChildPattern("*"),
                new SelectChildName("c")
            };
            var message = new ActorSelectionMessage("hello", elements.ToArray());
            var actual = AssertAndReturn(message);

            // a byte[] payload goes through unchanged, so these bytes do not depend on the runtime's type names
            var bytesMessage = new ActorSelectionMessage(new byte[] { 1, 2, 3 }, elements.ToArray());
            BitConverter.ToString(Sys.Serialization.FindSerializerFor(bytesMessage).ToBinary(bytesMessage)).Replace("-", "").Should().Be("0A070A030102031004120808021204757365721205080212016112050802120162120208011205080312012A12050802120163");

            actual.Message.Should().Be(message.Message);
            for (var i = 0; i < elements.Count; i++)
            {
                actual.Elements[i].Should().Be(elements[i]);
            }
            
        }

        private T AssertAndReturn<T>(T message)
        {
            var serializer = Sys.Serialization.FindSerializerFor(message);
            serializer.Should().BeOfType<MessageContainerSerializer>();
            var serializedBytes = serializer.ToBinary(message);
            return (T)serializer.FromBinary(serializedBytes, typeof(T));
        }
    }
}
