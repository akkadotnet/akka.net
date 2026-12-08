using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using FluentAssertions;
using Xunit;
using static FluentAssertions.FluentActions;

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
    
    [Fact]
    public async Task GetAsync_should_Cancel_after_Timeout()
    {
        // arrange
        var registry = new ActorRegistry();
        var cancellationTokenSource = new CancellationTokenSource();

        // act
        var task = registry.GetAsync<Nobody>(cancellationTokenSource.Token);
        // assert
        await Awaiting(async () =>
        {
            cancellationTokenSource.Cancel();
            await task.WaitAsync(TimeSpan.FromSeconds(3));
        }).Should().ThrowAsync<TaskCanceledException>();
    }

    private sealed class RaceKey { }

    [Fact(DisplayName = "Should_complete_GetAsync_When_actor_registered_concurrently")]
    public async Task Should_complete_GetAsync_When_actor_registered_concurrently()
    {
        const int iterations = 20_000;
        var tasks = new Task<IActorRef>[iterations];
        var registries = new ActorRegistry[iterations];
        for (var i = 0; i < iterations; i++)
            registries[i] = new ActorRegistry();

        // start each GetAsync and TryRegister pair together so they interleave as often as possible
        using var barrier = new Barrier(2);
        var getter = new Thread(() =>
        {
            for (var i = 0; i < iterations; i++)
            {
                barrier.SignalAndWait();
                tasks[i] = registries[i].GetAsync<RaceKey>();
            }
        });
        var registrar = new Thread(() =>
        {
            for (var i = 0; i < iterations; i++)
            {
                barrier.SignalAndWait();
                registries[i].TryRegister<RaceKey>(ActorRefs.Nobody);
            }
        });
        getter.Start();
        registrar.Start();
        getter.Join();
        registrar.Join();

        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            // fall through to the assertion below
        }

        var hung = tasks.Count(t => !t.IsCompleted);
        hung.Should().Be(0, "every GetAsync call must complete once the actor is registered");
    }

    [Fact(DisplayName = "Should_cancel_GetAsync_When_token_already_cancelled")]
    public async Task Should_cancel_GetAsync_When_token_already_cancelled()
    {
        var registry = new ActorRegistry();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Awaiting(() => registry.GetAsync<Nobody>(cts.Token).WaitAsync(TimeSpan.FromSeconds(3)))
            .Should().ThrowAsync<OperationCanceledException>();

        // a later registration still works and later waiters still complete
        registry.Register<Nobody>(Nobody.Instance);
        (await registry.GetAsync<Nobody>().WaitAsync(TimeSpan.FromSeconds(3))).Should().Be(Nobody.Instance);
    }

    [Fact(DisplayName = "Should complete remaining waiters when one caller cancels")]
    public async Task Should_CompleteRemainingWaiters_When_OneCallerCancels()
    {
        var registry = new ActorRegistry();
        using var cancellation = new CancellationTokenSource();
        var first = registry.GetAsync<Nobody>(cancellation.Token);
        var second = registry.GetAsync<Nobody>();

        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(3)));
        error.CancellationToken.Should().Be(cancellation.Token);
        registry.Register<Nobody>(Nobody.Instance);
        (await second.WaitAsync(TimeSpan.FromSeconds(3))).Should().Be(Nobody.Instance);
    }
}
