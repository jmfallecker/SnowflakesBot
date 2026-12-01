using System.Reflection;
using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OsrsChannelBot.Data;
using OsrsChannelBot.DiscordApi;
using OsrsChannelBot.Services;

namespace OsrsChannelBot;

/// <summary>Owns the gateway connection: login, slash commands, events and startup sync.</summary>
public sealed class BotHost(
    DiscordSocketClient client, InteractionService interactions, IServiceProvider services,
    IOptions<BotOptions> options, IDbContextFactory<BotDbContext> dbf, BotReady ready, ILogger<BotHost> log)
    : BackgroundService
{
    private BotOptions O => options.Value;
    private int _started;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await using (var db = await dbf.CreateDbContextAsync(ct))
            await db.Database.EnsureCreatedAsync(ct);

        client.Log += LogAsync;
        interactions.Log += LogAsync;
        client.Ready += OnReadyAsync;
        client.InteractionCreated += async i =>
        {
            var ctx = new SocketInteractionContext(client, i);
            var result = await interactions.ExecuteCommandAsync(ctx, services);
            if (!result.IsSuccess && result.Error is not InteractionCommandError.UnknownCommand)
            {
                log.LogWarning("Interaction failed: {Error} {Reason}", result.Error, result.ErrorReason);
                var text = result.Error is InteractionCommandError.UnmetPrecondition ? result.ErrorReason : "Something went wrong.";
                try
                {
                    if (i.HasResponded) await i.FollowupAsync(text, ephemeral: true);
                    else await i.RespondAsync(text, ephemeral: true);
                }
                catch (Exception e) { log.LogDebug(e, "Couldn't report interaction failure"); }
            }
        };

        Track(client);
        await interactions.AddModulesAsync(Assembly.GetExecutingAssembly(), services);
        await client.LoginAsync(TokenType.Bot, O.Token);
        await client.StartAsync();
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { }
        await client.StopAsync();
    }

    private async Task OnReadyAsync()
    {
        // Ready fires again on reconnects; startup sync runs once.
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        try
        {
            await interactions.RegisterCommandsToGuildAsync(O.GuildId);
            await services.GetRequiredService<RestrictionService>().SeedAsync();
            await services.GetRequiredService<TranscriptStore>().EnsureContainersAsync(CancellationToken.None);
            await SyncDeletedWhileOfflineAsync();
            services.GetRequiredService<StructuralQueue>().MarkDirty();
            await services.GetRequiredService<LookalikeService>().ScanAsync();
            _ = Task.Run(() => services.GetRequiredService<ActivityTracker>().CatchUpAsync(CancellationToken.None));
            ready.Set();
            log.LogInformation("Bot ready in guild {Guild}", O.GuildId);
        }
        catch (Exception e)
        {
            log.LogCritical(e, "Startup sync failed");
            Interlocked.Exchange(ref _started, 0);
        }
    }

    /// <summary>Managed channels deleted by hand while the bot was offline are marked Deleted (spec §10).</summary>
    private async Task SyncDeletedWhileOfflineAsync()
    {
        var snap = await services.GetRequiredService<DiscordRest>().GetGuildChannelsAsync();
        var present = snap.Select(c => c.Id).ToHashSet();
        await using var db = await dbf.CreateDbContextAsync();
        var gone = await db.AccountChannels.Where(c => c.State != ChannelState.Deleted).ToListAsync();
        gone = gone.Where(c => !present.Contains(c.DiscordId)).ToList();
        foreach (var ac in gone) MarkDeletedByHand(ac);
        db.ImportItems.RemoveRange((await db.ImportItems.ToListAsync()).Where(i => !present.Contains(i.ChannelId)));
        await db.SaveChangesAsync();
        var audit = services.GetRequiredService<Audit>();
        foreach (var ac in gone)
            await audit.LogAsync(Audit.BotActor, "Deleted by hand", ac.DiscordId, $"`{ac.AccountName}` was deleted while the bot was offline; no transcript");
    }

    private static void MarkDeletedByHand(AccountChannel ac)
    {
        ac.State = ChannelState.Deleted;
        ac.DeletedUtc = DateTime.UtcNow;
    }

    private void Track(DiscordSocketClient c)
    {
        c.MessageReceived += m => Background("message", () => services.GetRequiredService<ActivityTracker>().OnMessageAsync(m));
        c.MessageDeleted += (m, ch) => Background("message deleted",
            () => services.GetRequiredService<ActivityTracker>().OnMessagesDeletedAsync(ch.Id, [m.Id]));
        c.MessagesBulkDeleted += (ms, ch) => Background("bulk delete",
            () => services.GetRequiredService<ActivityTracker>().OnMessagesDeletedAsync(ch.Id, ms.Select(m => m.Id).ToList()));
        c.ChannelCreated += ch => Background("channel created", async () =>
        {
            if (ch is SocketCategoryChannel cat)
                await services.GetRequiredService<LookalikeService>().OnCategoryEventAsync(cat.Id, cat.Name);
        });
        c.ChannelUpdated += (before, after) => Background("channel updated", () => OnChannelUpdatedAsync(before, after));
        c.ChannelDestroyed += ch => Background("channel destroyed", () => OnChannelDestroyedAsync(ch));
    }

    private async Task OnChannelUpdatedAsync(SocketChannel before, SocketChannel after)
    {
        var own = services.GetRequiredService<OwnEvents>();
        var queue = services.GetRequiredService<StructuralQueue>();
        await using var db = await dbf.CreateDbContextAsync();

        if (after is SocketCategoryChannel cat && before is SocketCategoryChannel old && old.Name != cat.Name)
        {
            var managed = await db.RestrictionCategories.FindAsync(cat.Id);
            if (managed is null)
            {
                await services.GetRequiredService<LookalikeService>().OnCategoryEventAsync(cat.Id, cat.Name);
            }
            else if (!own.ConsumeRename(cat.Id))
            {
                // A managed category renamed by hand: the reconciler names it back.
                own.ConsumeCategoryName(cat.Name);
                queue.MarkDirty(managed.RestrictionId);
            }
            return;
        }

        if (after is not SocketTextChannel text || before is not SocketTextChannel prev) return;
        var ac = await db.AccountChannels.FindAsync(text.Id);
        if (ac is null || ac.State is ChannelState.Deleted)
        {
            // A staged channel moved out of its category by a mod is no longer part of the import.
            var item = await db.ImportItems.FindAsync(text.Id);
            if (item is not null && prev.CategoryId != text.CategoryId && text.CategoryId != item.SourceCategoryId)
            {
                db.ImportItems.Remove(item);
                await db.SaveChangesAsync();
                await services.GetRequiredService<Audit>().LogAsync(Audit.BotActor, "Import skipped", text.Id, "moved out of its staged category");
                queue.MarkDirty(item.RestrictionId);
            }
            return;
        }

        var audit = services.GetRequiredService<Audit>();
        if (prev.Name != text.Name)
        {
            ac.AccountName = text.Name;
            await db.SaveChangesAsync();
            await audit.LogAsync(Audit.BotActor, "Renamed by hand", text.Id, $"{prev.Name} → {text.Name}");
            queue.MarkDirty(ac.RestrictionId);
        }
        if (prev.CategoryId != text.CategoryId && !own.IsExpectedParent(text.Id, text.CategoryId))
        {
            int oldRestriction = ac.RestrictionId;
            if (text.CategoryId is { } p && await db.RestrictionCategories.FindAsync(p) is { } target && target.RestrictionId != ac.RestrictionId)
                ac.RestrictionId = target.RestrictionId;
            await db.SaveChangesAsync();
            await audit.LogAsync(Audit.BotActor, "Moved by hand", text.Id,
                oldRestriction == ac.RestrictionId ? "moved back into place" : "restriction changed to match its new category");
            queue.MarkDirty(oldRestriction, ac.RestrictionId);
        }
    }

    private async Task OnChannelDestroyedAsync(SocketChannel ch)
    {
        var own = services.GetRequiredService<OwnEvents>();
        if (own.ConsumeDelete(ch.Id)) return;
        var queue = services.GetRequiredService<StructuralQueue>();
        var audit = services.GetRequiredService<Audit>();
        await using var db = await dbf.CreateDbContextAsync();

        if (await db.RestrictionCategories.FindAsync(ch.Id) is { } cat)
        {
            db.RestrictionCategories.Remove(cat);
            await db.SaveChangesAsync();
            await audit.LogAsync(Audit.BotActor, "Category deleted by hand", null, $"managed category {ch.Id}; it will be recreated if needed");
            queue.MarkDirty(cat.RestrictionId);
            return;
        }
        if (ch is SocketCategoryChannel)
        {
            // Might be the anchor or a lookalike; the reconciler and scan handle both.
            queue.MarkDirty();
            await services.GetRequiredService<LookalikeService>().OnCategoryEventAsync(ch.Id, "");
            return;
        }

        if (await db.ImportItems.FindAsync(ch.Id) is { } item) db.ImportItems.Remove(item);
        var ac = await db.AccountChannels.FindAsync(ch.Id);
        if (ac is not null && ac.State is not ChannelState.Deleted)
        {
            MarkDeletedByHand(ac);
            await audit.LogAsync(Audit.BotActor, "Deleted by hand", ch.Id, $"`{ac.AccountName}` was deleted by hand; no transcript");
            queue.MarkDirty(ac.RestrictionId);
        }
        await db.SaveChangesAsync();
    }

    private Task Background(string what, Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try { await work(); }
            catch (Exception e) { log.LogError(e, "Handling {Event} failed", what); }
        });
        return Task.CompletedTask;
    }

    private Task LogAsync(LogMessage m)
    {
        var level = m.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error => LogLevel.Error,
            LogSeverity.Warning => LogLevel.Warning,
            LogSeverity.Info => LogLevel.Information,
            _ => LogLevel.Debug,
        };
        log.Log(level, m.Exception, "[{Source}] {Message}", m.Source, m.Message);
        return Task.CompletedTask;
    }
}
