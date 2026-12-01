using Discord;
using Discord.Interactions;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Data;
using OsrsChannelBot.Services;

namespace OsrsChannelBot.Modules;

public enum PostingSetting { open, closed }

/// <summary>Mod commands require one of ModeratorRoleIds (spec §10).</summary>
public sealed class RequireModAttribute : PreconditionAttribute
{
    public override Task<PreconditionResult> CheckRequirementsAsync(
        IInteractionContext context, ICommandInfo commandInfo, IServiceProvider services) =>
        Task.FromResult(services.GetRequiredService<GuildContext>().IsMod(context.User)
            ? PreconditionResult.FromSuccess()
            : PreconditionResult.FromError("Only moderators can do that."));
}

public abstract class BotModule : InteractionModuleBase<SocketInteractionContext>
{
    /// <summary>Replies privately, attaching the text as a file when it's over Discord's limit.</summary>
    protected async Task ReplyAsync(string text, bool ephemeral = true)
    {
        if (text.Length <= 2000)
        {
            if (Context.Interaction.HasResponded) await FollowupAsync(text, ephemeral: ephemeral, allowedMentions: AllowedMentions.None);
            else await RespondAsync(text, ephemeral: ephemeral, allowedMentions: AllowedMentions.None);
            return;
        }
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        var att = new FileAttachment(ms, "report.txt");
        if (!Context.Interaction.HasResponded) await DeferAsync(ephemeral);
        await FollowupWithFileAsync(att, text[..Math.Min(300, text.Length)].Split('\n')[0], ephemeral: ephemeral, allowedMentions: AllowedMentions.None);
    }

    protected Task ReplyAsync(OpResult r) => ReplyAsync(r.Ok ? r.Message : $"⚠ {r.Message}");
}

public sealed class RestrictionAutocomplete : AutocompleteHandler
{
    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction ai, IParameterInfo parameter, IServiceProvider services)
    {
        var typed = ai.Data.Current.Value?.ToString() ?? "";
        var list = await services.GetRequiredService<RestrictionService>().ListAsync();
        return AutocompletionResult.FromSuccess(list
            .Where(r => r.Name.Contains(typed, StringComparison.OrdinalIgnoreCase))
            .Take(25).Select(r => new AutocompleteResult(r.Name, r.Name)));
    }
}

/// <summary>The caller's own channels that still exist.</summary>
public sealed class OwnChannelAutocomplete : AutocompleteHandler
{
    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction ai, IParameterInfo parameter, IServiceProvider services)
    {
        var typed = ai.Data.Current.Value?.ToString() ?? "";
        await using var db = await services.GetRequiredService<IDbContextFactory<BotDbContext>>().CreateDbContextAsync();
        var mine = await db.AccountChannels.AsNoTracking()
            .Where(c => c.OwnerUserId == context.User.Id && c.State != ChannelState.Deleted).ToListAsync();
        return AutocompletionResult.FromSuccess(mine
            .Where(c => c.AccountName.Contains(typed, StringComparison.OrdinalIgnoreCase))
            .Take(25).Select(c => new AutocompleteResult(c.AccountName, c.AccountName)));
    }
}

/// <summary>The caller's channels whose transcript can be requested now (spec §9 Transcript requests).</summary>
public sealed class TranscriptEligibleAutocomplete : AutocompleteHandler
{
    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction ai, IParameterInfo parameter, IServiceProvider services)
    {
        var typed = ai.Data.Current.Value?.ToString() ?? "";
        var list = await services.GetRequiredService<TranscriptRequests>().EligibleAsync(context.User.Id);
        return AutocompletionResult.FromSuccess(list
            .Where(c => c.AccountName.Contains(typed, StringComparison.OrdinalIgnoreCase))
            .Take(25).Select(c => new AutocompleteResult(c.AccountName, c.AccountName)));
    }
}

/// <summary>Every channel the caller has owned, including deleted ones.</summary>
public sealed class AnyOwnChannelAutocomplete : AutocompleteHandler
{
    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction ai, IParameterInfo parameter, IServiceProvider services)
    {
        var typed = ai.Data.Current.Value?.ToString() ?? "";
        await using var db = await services.GetRequiredService<IDbContextFactory<BotDbContext>>().CreateDbContextAsync();
        var mine = await db.AccountChannels.AsNoTracking().Where(c => c.OwnerUserId == context.User.Id).ToListAsync();
        return AutocompletionResult.FromSuccess(mine
            .Where(c => c.AccountName.Contains(typed, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.AccountName).Distinct().Take(25).Select(n => new AutocompleteResult(n, n)));
    }
}
