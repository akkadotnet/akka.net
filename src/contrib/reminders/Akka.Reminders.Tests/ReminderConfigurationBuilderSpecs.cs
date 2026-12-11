namespace Akka.Reminders.Tests;

public sealed class ReminderConfigurationBuilderSpecs
{
    [Fact(DisplayName = "Should_ComposeClusteredSettings_When_TransformationsAreChained")]
    public void Should_ComposeClusteredSettings_When_TransformationsAreChained()
    {
        var initial = new ReminderSettings { MaxDeliveryAttempts = 3 };
        var builder = new ReminderConfigurationBuilder()
            .WithSettings(initial)
            .WithSettings(s => s with { MaxSlippage = TimeSpan.FromSeconds(1) });

        Assert.Equal(initial with { MaxSlippage = TimeSpan.FromSeconds(1) }, builder.Build().Settings);

        builder.WithSettings(s => s with { MaxBatchSize = 20 });

        Assert.Equal(initial with { MaxSlippage = TimeSpan.FromSeconds(1), MaxBatchSize = 20 }, builder.Build().Settings);
    }

    [Fact(DisplayName = "Should_ComposeLocalSettings_When_TransformationsAreChained")]
    public void Should_ComposeLocalSettings_When_TransformationsAreChained()
    {
        var initial = new ReminderSettings { MaxDeliveryAttempts = 3 };
        var builder = new LocalReminderConfigurationBuilder()
            .WithSettings(initial)
            .WithSettings(s => s with { MaxSlippage = TimeSpan.FromSeconds(1) });

        Assert.Equal(initial with { MaxSlippage = TimeSpan.FromSeconds(1) }, builder.GetSettings());

        builder.WithSettings(s => s with { MaxBatchSize = 20 });

        Assert.Equal(initial with { MaxSlippage = TimeSpan.FromSeconds(1), MaxBatchSize = 20 }, builder.GetSettings());
    }

    [Fact(DisplayName = "Should_PreserveClusteredSettings_When_InvokingTheLegacyAction")]
    public void Should_PreserveClusteredSettings_When_InvokingTheLegacyAction()
    {
        var initial = new ReminderSettings { MaxDeliveryAttempts = 3 };
        var builder = new ReminderConfigurationBuilder().WithSettings(initial);
        // Bind the obsolete overload without emitting a compiler warning.
        var legacyOverload = typeof(ReminderConfigurationBuilder)
            .GetMethod(nameof(ReminderConfigurationBuilder.WithSettings), [typeof(Action<ReminderSettings>)])!
            .CreateDelegate<Func<ReminderConfigurationBuilder, Action<ReminderSettings>, ReminderConfigurationBuilder>>();

        var returned = legacyOverload(builder, settings => Assert.Same(initial, settings));

        Assert.Same(builder, returned);
        Assert.Same(initial, builder.Build().Settings);
    }

    [Fact(DisplayName = "Should_RejectNullCallbacks_When_TransformingSettings")]
    public void Should_RejectNullCallbacks_When_TransformingSettings()
    {
        Assert.Throws<ArgumentNullException>("configure",
            () => new ReminderConfigurationBuilder().WithSettings((Func<ReminderSettings, ReminderSettings>)null!));
        Assert.Throws<ArgumentNullException>("configure",
            () => new LocalReminderConfigurationBuilder().WithSettings((Func<ReminderSettings, ReminderSettings>)null!));
    }
}
