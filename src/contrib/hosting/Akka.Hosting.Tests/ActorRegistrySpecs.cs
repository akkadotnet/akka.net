#nullable enable

using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using FluentAssertions;
using Xunit;

namespace Akka.Hosting.Tests;

public class ActorRegistrySpecs
{
    [Fact]
    public void Should_throw_upon_duplicate_registration()
    {
        // arrange
        var registry = new ActorRegistry();
        registry.Register<Nobody>(Nobody.Instance);
        
        // act

        var register = () => registry.Register<Nobody>(Nobody.Instance);

        // assert
        register.Should().Throw<DuplicateActorRegistryException>();
    }
    
    [Fact]
    public void Should_not_throw_upon_duplicate_registration_when_overwrite_allowed()
    {
        // arrange
        var registry = new ActorRegistry();
        registry.Register<Nobody>(Nobody.Instance);
        
        // act

        var register = () => registry.Register<Nobody>(Nobody.Instance, true);

        // assert
        register.Should().NotThrow<DuplicateActorRegistryException>();
    }
    
    [Fact]
    public void Should_throw_NullReferenceException_for_Null_IActorRef()
    {
        // arrange
        var registry = new ActorRegistry();

        // act

        var register = () => registry.Register<Nobody>(null!); // intentionally null for the test

        // assert
        register.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Should_throw_on_missing_entry_during_Get()
    {
        // arrange
        var registry = new ActorRegistry();
        
        // assert
        registry.Invoking(x => x.Get<Nobody>()).Should().Throw<MissingActorRegistryEntryException>();
    }
    
    [Fact]
    public void Should_not_throw_on_missing_entry_during_TryGet()
    {
        // arrange
        var registry = new ActorRegistry();
        
        // assert
        registry.Invoking(x => x.TryGet<Nobody>(out var actor)).Should().NotThrow<MissingActorRegistryEntryException>();
    }

    [Fact]
    public async Task Should_complete_GetAsync_upon_KeyRegistered()
    {
        // arrange
        var registry = new ActorRegistry();
        
        // act
        var task = registry.GetAsync<Nobody>();
        task.IsCompletedSuccessfully.Should().BeFalse();
        
        registry.Register<Nobody>(Nobody.Instance);
        var result = await task;

        // assert
        result.Should().Be(Nobody.Instance);
    }
    
    [Fact]
    public async Task Should_complete_multiple_GetAsync_upon_KeyRegistered()
    {
        // arrange
        var registry = new ActorRegistry();
        
        // act
        var task1 = registry.GetAsync<Nobody>();
        var task2 = registry.GetAsync<Nobody>();
        var task3 = registry.GetAsync<Nobody>();

        // validate that all three tasks are distinct
        task1.Should().NotBe(task2).And.NotBe(task3);

        var aggregate = Task.WhenAll(task1, task2, task3);

        registry.Register<Nobody>(Nobody.Instance);
        var result = await aggregate;

        // assert
        result.First().Should().Be(Nobody.Instance);
    }
    
    [Fact]
    public void GetAsync_should_return_CompletedTask_if_Key_AlreadyExists()
    {
        // arrange
        var registry = new ActorRegistry();
        registry.Register<Nobody>(Nobody.Instance);
        
        // act
        var task = registry.GetAsync<Nobody>();

        // assert
        task.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Theory(DisplayName = "GetAsync should release the last waiter when cancelled")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_release_waiter_when_cancelled(bool alreadyCancelled)
    {
        var registry = new ActorRegistry();
        using var cancellation = new CancellationTokenSource();
        if (alreadyCancelled)
        {
            cancellation.Cancel();
        }

        var pending = registry.GetAsync<Nobody>(cancellation.Token);
        if (!alreadyCancelled)
        {
            cancellation.Cancel();
        }

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(cancellation.Token, thrown.CancellationToken);

        // A successful cancellation alone says nothing about whether the registry kept the waiter or key.
        var field = typeof(ActorRegistry).GetField("_actorWaiters", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Empty((IDictionary)field.GetValue(registry)!);
    }

    [Fact(DisplayName = "GetAsync should complete when registration happens before waiter publication")]
    public async Task Should_complete_GetAsync_When_registered_before_waiter_publication()
    {
        var registry = new ActorRegistry();
        var key = new RegistrationKey(type => Assert.True(registry.TryRegister(type, Nobody.Instance)));

        var actor = await registry.GetAsync(key).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Same(Nobody.Instance, actor);
    }

    private sealed class RegistrationKey(Action<Type> register) : TypeDelegator(typeof(Nobody))
    {
        private int _hashCalls;

        public override int GetHashCode()
        {
            // The first lookup misses in the actor dictionary. The second hash starts publishing the waiter.
            if (++_hashCalls == 2)
            {
                register(this);
            }

            return base.GetHashCode();
        }
    }
}
