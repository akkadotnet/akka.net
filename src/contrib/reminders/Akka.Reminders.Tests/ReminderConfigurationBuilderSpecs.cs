namespace Akka.Reminders.Tests;

public sealed class ReminderConfigurationBuilderSpecs
{
    [Fact(DisplayName = "Chained WithSettings transformations on the clustered builder should keep earlier settings")]
    public void Should_ComposeClusteredSettings_When_TransformationsAreChained()
    {
        var initial = new ReminderSettings { MaxDeliveryAttempts = 3 };
        var builder = new ReminderConfigurationBuilder()
            .WithSettings(initial)
            .WithSettings(s => s with { MaxSlippage = TimeSpan.FromSeconds(1) })
            .WithSettings(s => s with { MaxBatchSize = 20 });

        Assert.Equal(initial with { MaxSlippage = TimeSpan.FromSeconds(1), MaxBatchSize = 20 }, builder.Build().Settings);
    }

    [Fact(DisplayName = "Chained WithSettings transformations on the local builder should keep earlier settings")]
    public void Should_ComposeLocalSettings_When_TransformationsAreChained()
    {
        var initial = new ReminderSettings { MaxDeliveryAttempts = 3 };
        var builder = new LocalReminderConfigurationBuilder()
            .WithSettings(initial)
            .WithSettings(s => s with { MaxSlippage = TimeSpan.FromSeconds(1) })
            .WithSettings(s => s with { MaxBatchSize = 20 });

        Assert.Equal(initial with { MaxSlippage = TimeSpan.FromSeconds(1), MaxBatchSize = 20 }, builder.GetSettings());
    }

    [Fact(DisplayName = "The obsolete WithSettings(Action) overload on the clustered builder should not reset settings")]
    public void Should_PreserveClusteredSettings_When_InvokingTheLegacyAction()
    {
        var initial = new ReminderSettings { MaxDeliveryAttempts = 3 };
        var builder = new ReminderConfigurationBuilder().WithSettings(initial);

#pragma warning disable CS0618 // the obsolete overload is what this test covers
        builder.WithSettings(settings => Assert.Same(initial, settings));
#pragma warning restore CS0618

        Assert.Same(initial, builder.Build().Settings);
    }
}
