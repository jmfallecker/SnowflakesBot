using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;
using OsrsChannelBot.Services;

namespace OsrsChannelBot;

public static class ServiceRegistration
{
    public static IServiceCollection AddOsrsBot(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<BotOptions>().Bind(config.GetSection(BotOptions.Section))
            .Validate(o => !string.IsNullOrWhiteSpace(o.Token), "Bot:Token is required.")
            .Validate(o => o.GuildId != 0, "Bot:GuildId is required.")
            .Validate(o => o.PageSize is > 0 and <= 50, "Bot:PageSize must be 1-50.")
            .ValidateOnStart();

        var dbPath = config[$"{BotOptions.Section}:DatabasePath"] ?? "data/bot.db";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        services.AddDbContextFactory<BotDbContext>(o => o.UseSqlite($"Data Source={dbPath}"));

        services.AddSingleton(new DiscordSocketClient(new DiscordSocketConfig
        {
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMessages | GatewayIntents.MessageContent,
            AlwaysDownloadUsers = false,
            MessageCacheSize = 0,
        }));
        services.AddSingleton(sp => new InteractionService(sp.GetRequiredService<DiscordSocketClient>(),
            new InteractionServiceConfig { UseCompiledLambda = true, DefaultRunMode = RunMode.Async }));

        services.AddHttpClient<DiscordRest>();
        services.AddHttpClient("images", c => c.Timeout = TimeSpan.FromMinutes(5));

        services.AddSingleton<GuildContext>();
        services.AddSingleton<Audit>();
        services.AddSingleton<Settings>();
        services.AddSingleton<OwnEvents>();
        services.AddSingleton<BotReady>();
        services.AddSingleton<StructuralQueue>();
        services.AddHostedService(sp => sp.GetRequiredService<StructuralQueue>());
        services.AddSingleton<Reconciler>();
        services.AddSingleton<ChannelService>();
        services.AddSingleton<ActivityTracker>();
        services.AddSingleton<TranscriptStore>();
        services.AddSingleton<TranscriptBuilder>();
        services.AddSingleton<CostService>();
        services.AddSingleton<LifecycleService>();
        services.AddSingleton<TranscriptRequests>();
        services.AddSingleton<StorageRequests>();
        services.AddSingleton<ImportService>();
        services.AddSingleton<LookalikeService>();
        services.AddSingleton<RestrictionService>();
        services.AddSingleton<AuditReport>();
        services.AddHostedService<BotHost>();
        services.AddHostedService<Scheduler>();
        return services;
    }
}
