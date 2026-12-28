using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Akka.Hosting.Tests.TestHelpers;

namespace Akka.Hosting.Tests;

public class HoconSpecs
{
    [Fact]
    public async Task Should_load_HOCON_from_file()
    {
        // arrange
        using var host = await StartHost(collection => collection.AddAkka("Test", builder =>
        {
            builder.AddHoconFile("test.hocon", HoconAddMode.Append);
        }));
        
        // act
        var sys = host.Services.GetRequiredService<ActorSystem>();
        var hocon = sys.Settings.Config;
        
        // assert
        hocon.HasPath("petabridge.cmd").Should().BeTrue();
    }

    [Fact(DisplayName = "Should_drop_previous_HOCON_When_HoconAddMode_Replace")]
    public void Should_drop_previous_HOCON_When_HoconAddMode_Replace()
    {
        var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");
        builder.AddHocon(ConfigurationFactory.ParseString("old.key = 1"), HoconAddMode.Append);
        builder.AddHocon(ConfigurationFactory.ParseString("new.key = 2"), HoconAddMode.Replace);

        var config = builder.Configuration.Value;
        config.GetInt("new.key").Should().Be(2);
        config.HasPath("old.key").Should().BeFalse("HoconAddMode.Replace must drop all previously added HOCON");
    }

    [Fact(DisplayName = "Should_keep_previous_HOCON_as_fallback_When_HoconAddMode_Prepend")]
    public void Should_keep_previous_HOCON_as_fallback_When_HoconAddMode_Prepend()
    {
        var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");
        builder.AddHocon(ConfigurationFactory.ParseString("old.key = 1\nshared = old"), HoconAddMode.Append);
        builder.AddHocon(ConfigurationFactory.ParseString("new.key = 2\nshared = new"), HoconAddMode.Prepend);

        var config = builder.Configuration.Value;
        config.GetInt("old.key").Should().Be(1);
        config.GetInt("new.key").Should().Be(2);
        config.GetString("shared").Should().Be("new");
    }
}
