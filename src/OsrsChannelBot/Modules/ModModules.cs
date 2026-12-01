using System.Globalization;
using Discord;
using Discord.Interactions;
using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Data;
using OsrsChannelBot.Services;

namespace OsrsChannelBot.Modules;

[RequireMod]
[Group("channel", "Manage account channels (mods)")]
public sealed class ChannelModule(
    ChannelService channels, LifecycleService lifecycle, GuildContext guild,
    IDbContextFactory<BotDbContext> dbf, Audit audit) : BotModule
{
    [SlashCommand("archive", "Archive a channel now")]
    public async Task Archive(ITextChannel channel)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await channels.ArchiveAsync(channel.Id, Context.User.Id, "archived by a moderator"));
    }

    [SlashCommand("restore", "Restore an archived channel now")]
    public async Task Restore(ITextChannel channel)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await channels.RestoreAsync(channel.Id, Context.User.Id, "restored by a moderator"));
    }

    [SlashCommand("delete", "Export and verify the transcript, then delete the channel")]
    public async Task Delete(ITextChannel channel)
    {
        await DeferAsync(ephemeral: true);
        await using (var db = await dbf.CreateDbContextAsync())
        {
            var ac = await db.AccountChannels.FindAsync(channel.Id);
            if (ac is null || ac.State is ChannelState.Deleted)
            {
                await ReplyAsync("That isn't a managed account channel.");
                return;
            }
            ac.State = ChannelState.Deleting;
            await db.SaveChangesAsync();
        }
        await audit.LogAsync(Context.User.Id, "Delete requested", channel.Id, "a moderator asked for deletion");
        await ReplyAsync(await lifecycle.FinishDeleteAsync(channel.Id, Context.User.Id, CancellationToken.None));
    }

    [SlashCommand("exempt", "Skip warnings, archiving and deletion until a date, or indefinitely")]
    public async Task Exempt(ITextChannel channel,
        [Summary(description: "yyyy-MM-dd or yyyy-MM-dd HH:mm; leave out for indefinite")] string? until = null)
    {
        DateTime? untilUtc = null;
        if (until is not null)
        {
            if (!DateTime.TryParseExact(until.Trim(), ["yyyy-MM-dd", "yyyy-MM-dd HH:mm"], CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var local))
            {
                await ReplyAsync("Use the format yyyy-MM-dd or yyyy-MM-dd HH:mm.");
                return;
            }
            var tz = TimeZoneInfo.FindSystemTimeZoneById(guild.Options.ModTimeZone);
            untilUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz);
            if (untilUtc <= DateTime.UtcNow)
            {
                await ReplyAsync("That date is in the past.");
                return;
            }
        }
        await using var db = await dbf.CreateDbContextAsync();
        var ac = await db.AccountChannels.FindAsync(channel.Id);
        if (ac is null || ac.State is ChannelState.Deleted)
        {
            await ReplyAsync("That isn't a managed account channel.");
            return;
        }
        ac.ExemptIndefinitely = untilUtc is null;
        ac.ExemptUntilUtc = untilUtc;
        await db.SaveChangesAsync();
        var detail = untilUtc is { } u ? $"until {Fmt.When(u)}" : "indefinitely";
        await audit.LogAsync(Context.User.Id, "Exempted", channel.Id, detail);
        await ReplyAsync($"<#{channel.Id}> is exempt {detail}.");
    }

    [SlashCommand("unexempt", "End a channel's exemption")]
    public async Task Unexempt(ITextChannel channel)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ac = await db.AccountChannels.FindAsync(channel.Id);
        if (ac is null || ac.State is ChannelState.Deleted)
        {
            await ReplyAsync("That isn't a managed account channel.");
            return;
        }
        if (!ac.ExemptIndefinitely && ac.ExemptUntilUtc is null)
        {
            await ReplyAsync("That channel isn't exempt.");
            return;
        }
        ac.ExemptIndefinitely = false;
        ac.ExemptUntilUtc = null;
        var protect = DateTime.UtcNow + guild.Options.ImportGrace;
        if (ac.ProtectedUntilUtc is null || ac.ProtectedUntilUtc < protect) ac.ProtectedUntilUtc = protect;
        await db.SaveChangesAsync();
        await audit.LogAsync(Context.User.Id, "Exemption ended", channel.Id, $"protected until {Fmt.When(protect)}");
        await ReplyAsync($"<#{channel.Id}> is no longer exempt. Nothing happens to it before {Fmt.When(protect)}.");
    }

    [SlashCommand("posting", "Change a channel's posting option")]
    public async Task Posting(ITextChannel channel, PostingSetting setting)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await channels.SetPostingAsync(channel.Id, setting is PostingSetting.open, Context.User.Id));
    }
}

[RequireMod]
[Group("restriction", "Manage restrictions (mods)")]
public sealed class RestrictionModule(RestrictionService restrictions) : BotModule
{
    [SlashCommand("add", "Add a restriction by name, or adopt an existing category")]
    public async Task Add(
        [Summary(description: "New restriction name")] string? name = null,
        [Summary(description: "Existing category to adopt"), ChannelTypes(ChannelType.Category)] ICategoryChannel? category = null)
    {
        if ((name is null) == (category is null))
        {
            await ReplyAsync("Give exactly one of `name` or `category`.");
            return;
        }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(name is not null
            ? await restrictions.AddAsync(name, Context.User.Id)
            : await restrictions.AdoptAsync(category!.Id, Context.User.Id));
    }

    [SlashCommand("remove", "Remove a restriction and its categories")]
    public async Task Remove([Autocomplete(typeof(RestrictionAutocomplete))] string restriction)
    {
        if (await restrictions.FindAsync(restriction) is not { } r) { await ReplyAsync("Unknown restriction."); return; }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await restrictions.RemoveAsync(r.Id, Context.User.Id));
    }

    [SlashCommand("rename", "Rename a restriction and its categories")]
    public async Task Rename([Autocomplete(typeof(RestrictionAutocomplete))] string restriction, string name)
    {
        if (await restrictions.FindAsync(restriction) is not { } r) { await ReplyAsync("Unknown restriction."); return; }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await restrictions.RenameAsync(r.Id, name, Context.User.Id));
    }

    [SlashCommand("merge", "Move every channel of one restriction into another, then remove it")]
    public async Task Merge(
        [Autocomplete(typeof(RestrictionAutocomplete))] string from,
        [Autocomplete(typeof(RestrictionAutocomplete))] string into)
    {
        if (await restrictions.FindAsync(from) is not { } f || await restrictions.FindAsync(into) is not { } i)
        {
            await ReplyAsync("Unknown restriction.");
            return;
        }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await restrictions.MergeAsync(f.Id, i.Id, Context.User.Id));
    }
}

[RequireMod]
[Group("layout", "Channel list layout (mods)")]
public sealed class LayoutModule : BotModule
{
    [Group("anchor", "Where the managed categories start")]
    public sealed class AnchorModule(Settings settings, StructuralQueue queue, IDbContextFactory<BotDbContext> dbf, Audit audit) : BotModule
    {
        [SlashCommand("set", "Start the restriction categories directly after this category")]
        public async Task Set([ChannelTypes(ChannelType.Category)] ICategoryChannel category)
        {
            await using (var db = await dbf.CreateDbContextAsync())
                if (await db.RestrictionCategories.AnyAsync(c => c.DiscordId == category.Id))
                {
                    await ReplyAsync("⚠ The anchor can't be a bot-managed category.");
                    return;
                }
            await settings.SetAnchorAsync(category.Id);
            await audit.LogAsync(Context.User.Id, "Anchor set", null, category.Name);
            queue.MarkDirty();
            await ReplyAsync($"Restriction categories will start directly after **{category.Name}**.");
        }

        [SlashCommand("clear", "Move the restriction categories to the bottom")]
        public async Task Clear()
        {
            await settings.SetAnchorAsync(null);
            await audit.LogAsync(Context.User.Id, "Anchor cleared", null, "managed block moves to the bottom");
            queue.MarkDirty();
            await ReplyAsync("Anchor cleared; the restriction categories move to the bottom of the list.");
        }

        [SlashCommand("show", "Show the current anchor")]
        public async Task Show() =>
            await ReplyAsync(await settings.GetAnchorAsync() is { } id
                ? $"The anchor is <#{id}>."
                : "No anchor is set; the restriction categories sit at the bottom.");
    }
}

[RequireMod]
public sealed class OpsModule(StructuralQueue queue, RestrictionService restrictions, AuditReport report) : BotModule
{
    [SlashCommand("reconcile", "Force a re-layout (mods)")]
    public async Task Reconcile([Autocomplete(typeof(RestrictionAutocomplete))] string? restriction = null)
    {
        if (restriction is not null)
        {
            if (await restrictions.FindAsync(restriction) is not { } r) { await ReplyAsync("Unknown restriction."); return; }
            queue.MarkDirty(r.Id);
        }
        else queue.MarkDirty();
        await ReplyAsync("Re-layout queued. Changes are posted to the audit log.");
    }

    [SlashCommand("audit", "Capacity, category fill, mismatches and pending work (mods)")]
    public async Task Audit()
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await report.BuildAsync());
    }
}

[RequireMod]
[Group("import", "Bring existing channels under the bot (mods)")]
public sealed class ImportModule(ImportService imports, RestrictionService restrictions) : BotModule
{
    [SlashCommand("category", "Stage every channel in a category")]
    public async Task Category(
        [ChannelTypes(ChannelType.Category)] ICategoryChannel category,
        [Autocomplete(typeof(RestrictionAutocomplete))] string restriction)
    {
        if (await restrictions.FindAsync(restriction) is not { } r) { await ReplyAsync("Unknown restriction."); return; }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await imports.StageCategoryAsync(category.Id, r.Id, Context.User.Id));
    }

    [SlashCommand("channel", "Stage or correct one channel")]
    public async Task Channel(
        ITextChannel channel,
        [Autocomplete(typeof(RestrictionAutocomplete))] string restriction,
        IUser? owner = null,
        [Summary(description: "Account name (default: the channel name)")] string? account = null,
        [Summary(description: "Default: detected from current permissions"), Choice("open", "open"), Choice("closed", "closed")] string? posting = null)
    {
        if (await restrictions.FindAsync(restriction) is not { } r) { await ReplyAsync("Unknown restriction."); return; }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await imports.StageChannelAsync(channel.Id, r.Id, Context.User.Id, owner?.Id, account,
            posting is null ? null : posting == "open"));
    }

    [SlashCommand("skip", "Remove a channel from the staged import")]
    public async Task Skip(ITextChannel channel) => await ReplyAsync(await imports.SkipAsync(channel.Id));

    [SlashCommand("review", "Show the import report (changes nothing)")]
    public async Task Review()
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await imports.ReviewAsync());
    }

    [SlashCommand("apply", "Import the staged channels")]
    public async Task Apply([Summary("skip-unresolved")] bool skipUnresolved = false)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await imports.ApplyAsync(skipUnresolved, Context.User.Id));
    }

    [SlashCommand("cancel", "Discard everything staged")]
    public async Task Cancel() => await ReplyAsync(await imports.CancelAsync(Context.User.Id));
}
