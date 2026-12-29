using Akka.Actor;
using Akka.Cluster.Sharding;

namespace Akka.Reminders.Sharding;

/// <summary>
/// Thin abstraction for resolving the ShardRegion for a given reminder entity.
/// </summary>
/// <remarks>
/// <see cref="DefaultShardRegionResolver"/> delivers through Akka.Cluster.Sharding.
/// <see cref="TestShardRegionResolver"/> delivers to actors you register by name, without sharding.
/// </remarks>
public interface IShardRegionResolver
{
    public IActorRef? TryResolve(ReminderEntity entity);

    /// <summary>
    /// Delivers a reminder message to the target entity.
    /// Implementations handle the delivery mechanism (e.g., wrapping in ShardingEnvelope for cluster sharding).
    /// </summary>
    /// <param name="entity">The target entity for the reminder.</param>
    /// <param name="envelope">The reminder envelope containing the payload and metadata.</param>
    /// <param name="sender">Optional sender actor reference. Defaults to <see cref="ActorRefs.NoSender"/>.</param>
    public void DeliverReminder(ReminderEntity entity, ReminderEnvelope envelope, IActorRef? sender = null);
}

/// <summary>
/// Resolves the ShardRegion for a given reminder entity using Akka.Cluster.Sharding.
/// </summary>
/// <remarks>
/// Returns the shard region this node hosts, or else a shard region proxy started on this node.
/// The scheduler's node does not need to host the region it delivers to.
/// </remarks>
public sealed class DefaultShardRegionResolver : IShardRegionResolver
{
    private readonly ActorSystem _system;
    private ClusterSharding? _sharding;

    public DefaultShardRegionResolver(ActorSystem system)
    {
        _system = system;
    }

    public IActorRef? TryResolve(ReminderEntity entity)
    {
        // Lazy initialization - defer getting ClusterSharding until first use
        // This allows sharding to be fully initialized before we try to resolve regions
        _sharding ??= ClusterSharding.Get(_system);

        try
        {
            // The hosted region if there is one, otherwise a proxy. Don't check ShardTypeNames
            // first: it only lists hosted regions.
            return _sharding.ShardRegion(entity.ShardRegionName);
        }
        catch (ArgumentException)
        {
            // Neither a region nor a proxy with this name was started on this node
            return null;
        }
    }

    public void DeliverReminder(ReminderEntity entity, ReminderEnvelope envelope, IActorRef? sender = null)
    {
        var shardRegion = TryResolve(entity);
        shardRegion?.Tell(new ShardingEnvelope(entity.EntityId, envelope), sender ?? ActorRefs.NoSender);
    }
}

/// <summary>
/// An <see cref="IShardRegionResolver"/> that delivers reminders to actors registered by shard region name,
/// without Akka.Cluster.Sharding.
/// </summary>
/// <remarks>
/// <para>
/// This is the default resolver for <c>WithLocalReminders</c>. Despite its name it is not limited to tests:
/// it is what delivers reminders in single-node, non-sharded applications, and it also lets tests run
/// without a cluster.
/// </para>
/// <para>
/// The registered actor receives the <see cref="ReminderEnvelope"/> itself, not wrapped in a
/// <c>ShardingEnvelope</c>, for every entity of that region name; the target entity is in
/// <see cref="ReminderEnvelope.Entity"/>.
/// </para>
/// <para>
/// Register shard regions with the constructor or <see cref="RegisterShardRegion"/> before the scheduler starts. This
/// type is not thread-safe, and a reminder that is due before its region is registered uses up a delivery attempt.
/// </para>
/// </remarks>
public sealed class TestShardRegionResolver : IShardRegionResolver
{
    private readonly Dictionary<string, IActorRef> _shardRegions;

    /// <summary>
    /// Creates a new <see cref="TestShardRegionResolver"/> with no registered shard regions.
    /// </summary>
    public TestShardRegionResolver()
    {
        _shardRegions = new Dictionary<string, IActorRef>();
    }

    /// <summary>
    /// Creates a new <see cref="TestShardRegionResolver"/> with the specified shard regions.
    /// </summary>
    /// <param name="shardRegions">A dictionary mapping shard region names to actor references.</param>
    public TestShardRegionResolver(IReadOnlyDictionary<string, IActorRef> shardRegions)
    {
#if NET5_0_OR_GREATER
        _shardRegions = new Dictionary<string, IActorRef>(shardRegions);
#else
        _shardRegions = new Dictionary<string, IActorRef>();
        foreach (var kvp in shardRegions)
            _shardRegions[kvp.Key] = kvp.Value;
#endif
    }

    /// <summary>
    /// Registers a shard region with the resolver.
    /// </summary>
    /// <param name="regionName">The name of the shard region.</param>
    /// <param name="region">The actor reference for the shard region.</param>
    public void RegisterShardRegion(string regionName, IActorRef region)
    {
        _shardRegions[regionName] = region;
    }

    /// <summary>
    /// Removes a shard region registration from the resolver.
    /// </summary>
    /// <param name="regionName">The name of the shard region to remove.</param>
    /// <returns>True if the region was removed, false if it wasn't registered.</returns>
    public bool UnregisterShardRegion(string regionName)
    {
        return _shardRegions.Remove(regionName);
    }

    /// <summary>
    /// Gets the registered shard region names.
    /// </summary>
    public IEnumerable<string> RegisteredRegions => _shardRegions.Keys;

    public IActorRef? TryResolve(ReminderEntity entity)
    {
        return _shardRegions.GetValueOrDefault(entity.ShardRegionName);
    }

    public void DeliverReminder(ReminderEntity entity, ReminderEnvelope envelope, IActorRef? sender = null)
    {
        var actor = TryResolve(entity);
        actor?.Tell(envelope, sender ?? ActorRefs.NoSender);
    }
}