//-----------------------------------------------------------------------
// <copyright file="RemindersHostingSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Akka.Reminders;
using Akka.Reminders.SqlServer.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace DocsExamples.Reminders;

public static class RemindersHostingSamples
{
    #region reminders-hosting-setup
    public static IServiceCollection AddSubscriptionsActorSystem(
        this IServiceCollection services, string remindersConnectionString)
    {
        return services.AddAkka("SubscriptionsSystem", (builder, provider) =>
        {
            builder
                .WithRemoting("localhost", 8081)
                .WithClustering(new ClusterOptions
                {
                    Roles = new[] { "subscriptions", "reminder-host" },
                    SeedNodes = new[] { "akka.tcp://SubscriptionsSystem@localhost:8081" }
                })
                .WithShardRegion<SubscriptionActor>(
                    SubscriptionActor.RegionName,
                    entityId => Props.Create(() => new SubscriptionActor(entityId)),
                    new SubscriptionMessageExtractor(),
                    new ShardOptions { Role = "subscriptions" })
                // the scheduler singleton runs on nodes with the "reminder-host" role
                .WithReminders("reminder-host", reminders => reminders
                    .WithSqlServerStorage(remindersConnectionString, autoInitialize: false));
        });
    }
    #endregion

    #region reminders-scheduler-only-node
    public static AkkaConfigurationBuilder ConfigureSchedulerOnlyNode(
        AkkaConfigurationBuilder builder, string remindersConnectionString)
    {
        return builder
            .WithRemoting("localhost", 8082)
            .WithClustering(new ClusterOptions
            {
                Roles = new[] { "reminder-host" },
                SeedNodes = new[] { "akka.tcp://SubscriptionsSystem@localhost:8081" }
            })
            // this node hosts no subscription entities, so give the scheduler a proxy to deliver through
            .WithShardRegionProxy<SubscriptionActor>(
                SubscriptionActor.RegionName,
                "subscriptions",
                new SubscriptionMessageExtractor())
            .WithReminders("reminder-host", reminders => reminders
                .WithSqlServerStorage(remindersConnectionString, autoInitialize: false));
    }
    #endregion

    #region reminders-settings
    public static AkkaConfigurationBuilder ConfigureReminderSettings(
        AkkaConfigurationBuilder builder, string remindersConnectionString)
    {
        return builder.WithReminders("reminder-host", reminders => reminders
            .WithSqlServerStorage(remindersConnectionString, autoInitialize: false)
            .WithSettings(settings => settings with
            {
                // expire occurrences that are more than a day late instead of replaying them
                DefaultMaxDeliveryWindow = TimeSpan.FromHours(24),
                AckTimeout = TimeSpan.FromSeconds(30),
                MaxDeliveryAttempts = 5
            }));
    }
    #endregion
}
