using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace OsrsChannelBot.Tests;

public class CommandTests
{
    [Fact]
    public async Task EveryCommandInTheSpecIsDefined()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bot:Token"] = "test", ["Bot:GuildId"] = "1",
            ["Bot:DatabasePath"] = Path.Combine(Path.GetTempPath(), $"osrs-test-{Guid.NewGuid():N}.db"),
        }).Build();
        await using var sp = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(config)
            .AddOsrsBot(config).BuildServiceProvider();
        var interactions = sp.GetRequiredService<InteractionService>();
        await interactions.AddModulesAsync(typeof(BotHost).Assembly, sp);

        var names = interactions.SlashCommands.Select(c =>
        {
            var parts = new List<string> { c.Name };
            for (var m = c.Module; m is not null; m = m.Parent)
                if (m.IsSlashGroup) parts.Insert(0, m.SlashGroupName);
            return string.Join(' ', parts);
        }).ToHashSet();

        string[] expected =
        [
            "request", "posting", "transcript request", "transcript status", "transcript link",
            "storage status", "storage increase", "storage set-limit", "storage usage",
            "channel archive", "channel restore", "channel delete", "channel exempt", "channel unexempt", "channel posting",
            "restriction add", "restriction remove", "restriction rename", "restriction merge",
            "layout anchor set", "layout anchor clear", "layout anchor show", "reconcile", "audit",
            "import category", "import channel", "import skip", "import review", "import apply", "import cancel",
        ];
        Assert.Equal(expected.Order(), names.Order());
        Assert.Equal(6, interactions.ComponentCommands.Count);
        Assert.Equal(3, interactions.ModalCommands.Count);
    }
}
