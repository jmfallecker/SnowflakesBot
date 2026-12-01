using Discord.Interactions;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Data;
using OsrsChannelBot.Services;

namespace OsrsChannelBot.Modules;

public sealed class MemberModule(
    ChannelService channels, GuildContext guild, IDbContextFactory<BotDbContext> dbf) : BotModule
{
    [SlashCommand("request", "Request a channel for your account")]
    public async Task Request(
        [Summary(description: "Your account name")] string account,
        [Summary(description: "The account's restriction"), Autocomplete(typeof(RestrictionAutocomplete))] string restriction,
        [Summary(description: "Whether other members can post (default open)")] PostingSetting posting = PostingSetting.open)
    {
        if (Context.Channel.Id != guild.Options.RequestChannelId)
        {
            await ReplyAsync($"Please use this command in <#{guild.Options.RequestChannelId}>.");
            return;
        }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await channels.RequestAsync(Context.User.Id, account, restriction, posting is PostingSetting.open));
    }

    [SlashCommand("posting", "Choose whether other members can post in your channel")]
    public async Task Posting([Summary(description: "open or closed")] PostingSetting setting)
    {
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var ac = await db.AccountChannels.FindAsync(Context.Channel.Id);
            if (ac is null || ac.State is ChannelState.Deleted || ac.OwnerUserId != Context.User.Id)
            {
                await ReplyAsync("Run this in your own account channel.");
                return;
            }
        }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await channels.SetPostingAsync(Context.Channel.Id, setting is PostingSetting.open, Context.User.Id));
    }
}

[Group("transcript", "Channel transcripts")]
public sealed class TranscriptModule(TranscriptRequests requests) : BotModule
{
    [SlashCommand("request", "Ask moderators for a copy of your channel's transcript")]
    public async Task Request([Autocomplete(typeof(TranscriptEligibleAutocomplete))] string account)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await requests.RequestAsync(Context.User.Id, account));
    }

    [SlashCommand("status", "See the status of your transcript request")]
    public async Task Status([Autocomplete(typeof(AnyOwnChannelAutocomplete))] string account) =>
        await ReplyAsync(await requests.StatusAsync(Context.User.Id, account));

    [RequireMod]
    [SlashCommand("link", "Get a read-only link to a deleted channel's transcript (mods)")]
    public async Task Link([Summary("channel-id", "The deleted channel's ID")] string channelId)
    {
        if (!ulong.TryParse(channelId, out var id))
        {
            await ReplyAsync("That isn't a channel ID.");
            return;
        }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await requests.ModLinkAsync(id, Context.User.Id));
    }
}

[Group("storage", "Image storage for account channels")]
public sealed class StorageModule(StorageRequests storage) : BotModule
{
    [SlashCommand("status", "Show image storage used by your channel")]
    public async Task Status([Autocomplete(typeof(OwnChannelAutocomplete))] string account) =>
        await ReplyAsync(await storage.StatusAsync(Context.User.Id, account));

    [SlashCommand("increase", "Ask moderators for a permanent storage increase")]
    public async Task Increase(
        [Autocomplete(typeof(OwnChannelAutocomplete))] string account,
        [Summary(description: "Why you need more")] string reason) =>
        await ReplyAsync(await storage.RequestIncreaseAsync(Context.User.Id, account, reason));

    [RequireMod]
    [SlashCommand("set-limit", "Set a channel's image storage limit permanently (mods)")]
    public async Task SetLimit(Discord.ITextChannel channel, [Summary("limit-gb")] double limitGb)
    {
        if (limitGb <= 0)
        {
            await ReplyAsync("The limit must be positive.");
            return;
        }
        await ReplyAsync(await storage.SetLimitAsync(channel.Id, (long)(limitGb * 1024 * 1024 * 1024), Context.User.Id));
    }

    [RequireMod]
    [SlashCommand("usage", "Show storage used against each limit (mods)")]
    public async Task Usage(Discord.ITextChannel? channel = null) =>
        await ReplyAsync(await storage.UsageReportAsync(channel?.Id));
}
