using System.Text;
using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OsrsChannelBot.Core;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

/// <summary>Guild-level helpers: posting, DMs, mod checks and the permission context.</summary>
public sealed class GuildContext(DiscordSocketClient client, IOptions<BotOptions> options)
{
    public BotOptions Options => options.Value;
    public SocketGuild Guild => client.GetGuild(options.Value.GuildId)
        ?? throw new InvalidOperationException($"Bot is not in guild {options.Value.GuildId}.");
    public ulong BotUserId => client.CurrentUser.Id;

    public Permissions.Context PermContext => new(Options.GuildId, Options.ModeratorRoleIds.ToHashSet(), BotUserId);

    public string ModMentions => string.Join(' ', Options.ModeratorRoleIds.Select(r => $"<@&{r}>"));

    public bool IsMod(IUser user) =>
        user is IGuildUser gu && gu.RoleIds.Any(r => Options.ModeratorRoleIds.Contains(r));

    public bool IsMod(ulong userId) => Guild.GetUser(userId) is { } u && IsMod(u);

    public ITextChannel? TextChannel(ulong id) => Guild.GetTextChannel(id);

    public async Task<IUserMessage?> PostAsync(
        ulong channelId, string text, MessageComponent? components = null, bool allowRoleMentions = false)
    {
        if (TextChannel(channelId) is not { } ch) return null;
        var mentions = allowRoleMentions
            ? new AllowedMentions(AllowedMentionTypes.Roles | AllowedMentionTypes.Users)
            : new AllowedMentions(AllowedMentionTypes.Users);
        if (text.Length <= 2000)
            return await ch.SendMessageAsync(text, components: components, allowedMentions: mentions);
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return await ch.SendFileAsync(stream, "message.txt", text[..Math.Min(text.Length, 300)].Split('\n')[0],
            components: components, allowedMentions: mentions);
    }

    /// <summary>DMs a user. Returns false when they can't be reached.</summary>
    public async Task<bool> DmAsync(ulong userId, string text)
    {
        try
        {
            var user = await client.Rest.GetUserAsync(userId);
            if (user is null) return false;
            var dm = await user.CreateDMChannelAsync();
            await dm.SendMessageAsync(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>Audit log (spec §10): every change is posted to AuditLogChannelId and saved as an AuditEntry.</summary>
public sealed class Audit(IDbContextFactory<BotDbContext> dbf, GuildContext guild, ILogger<Audit> log)
{
    public const ulong BotActor = 0;

    public async Task LogAsync(ulong actor, string action, ulong? channelId, string detail)
    {
        await using (var db = await dbf.CreateDbContextAsync())
        {
            db.AuditEntries.Add(new AuditEntry
            {
                AtUtc = DateTime.UtcNow, Actor = actor, Action = action, ChannelId = channelId, Detail = detail,
            });
            await db.SaveChangesAsync();
        }
        var who = actor == BotActor ? "bot" : $"<@{actor}>";
        var where = channelId is { } c ? $" <#{c}>" : "";
        log.LogInformation("Audit {Action} by {Actor}: {Detail}", action, actor, detail);
        await SafePost($"**{action}** by {who}{where}: {detail}");
    }

    /// <summary>Posts an alert to the audit channel mentioning every moderator role.</summary>
    public async Task AlertAsync(string text, MessageComponent? components = null)
    {
        log.LogWarning("Alert: {Text}", text);
        try
        {
            await guild.PostAsync(guild.Options.AuditLogChannelId, $"{guild.ModMentions} {text}", components, allowRoleMentions: true);
        }
        catch (Exception e)
        {
            log.LogError(e, "Failed to post alert");
        }
    }

    private async Task SafePost(string text)
    {
        try { await guild.PostAsync(guild.Options.AuditLogChannelId, text); }
        catch (Exception e) { log.LogError(e, "Failed to post audit entry"); }
    }
}
