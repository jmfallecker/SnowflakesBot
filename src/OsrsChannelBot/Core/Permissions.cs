namespace OsrsChannelBot.Core;

public enum OverwriteType { Role = 0, Member = 1 }

public sealed record OverwriteSpec(ulong Id, OverwriteType Type, ulong Allow, ulong Deny);

/// <summary>Raw permission bits and the overwrite sets the bot applies (spec §7, §9 Archive visibility).</summary>
public static class Permissions
{
    public const ulong ViewChannel = 1UL << 10;
    public const ulong SendMessages = 1UL << 11;
    public const ulong ManageMessages = 1UL << 13;
    public const ulong ReadMessageHistory = 1UL << 16;
    public const ulong CreatePublicThreads = 1UL << 35;
    public const ulong CreatePrivateThreads = 1UL << 36;
    public const ulong SendMessagesInThreads = 1UL << 38;
    public const ulong PinMessages = 1UL << 51;
    public const ulong BypassSlowmode = 1UL << 52;

    public const ulong Owner = ViewChannel | SendMessages | ReadMessageHistory | ManageMessages | PinMessages | BypassSlowmode;
    public const ulong Posting = SendMessages | SendMessagesInThreads | CreatePublicThreads | CreatePrivateThreads;

    /// <summary>What the bot grants itself so hidden or closed channels stay readable and postable for it.</summary>
    public const ulong Bot = ViewChannel | SendMessages | ReadMessageHistory;

    public sealed record Context(ulong EveryoneRoleId, IReadOnlySet<ulong> ModeratorRoleIds, ulong BotUserId);

    /// <summary>Overwrites for an Active channel: category template, posting option, owner, kept extras.</summary>
    public static List<OverwriteSpec> ActiveChannel(
        Context ctx, IReadOnlyList<OverwriteSpec> template, ulong ownerId, bool allowOthersToPost,
        IEnumerable<OverwriteSpec> current)
    {
        var result = template.Where(o => o.Id != ownerId).ToDictionary(o => o.Id);

        if (!allowOthersToPost)
        {
            Deny(result, ctx.EveryoneRoleId, OverwriteType.Role, Posting);
            foreach (var o in template)
            {
                if (o.Type is not OverwriteType.Role || o.Id == ctx.EveryoneRoleId || ctx.ModeratorRoleIds.Contains(o.Id)) continue;
                if ((o.Allow & SendMessages) != 0) Deny(result, o.Id, OverwriteType.Role, Posting);
            }
            // Moderators can always post.
            foreach (var mod in ctx.ModeratorRoleIds) Allow(result, mod, OverwriteType.Role, Posting);
        }

        result[ownerId] = new OverwriteSpec(ownerId, OverwriteType.Member, Owner, 0);
        result[ctx.BotUserId] = new OverwriteSpec(ctx.BotUserId, OverwriteType.Member, Bot, 0);

        foreach (var extra in Extras(ctx, template, ownerId, current))
            result.TryAdd(extra.Id, extra);

        return Sorted(result.Values);
    }

    /// <summary>Overwrites for an Archived channel: hidden from everyone except mods and the owner.</summary>
    public static List<OverwriteSpec> ArchivedChannel(
        Context ctx, IReadOnlyList<OverwriteSpec> activeTemplate, ulong ownerId, IEnumerable<OverwriteSpec> current)
    {
        var result = new Dictionary<ulong, OverwriteSpec>
        {
            [ctx.EveryoneRoleId] = new(ctx.EveryoneRoleId, OverwriteType.Role, 0, ViewChannel),
        };
        foreach (var mod in ctx.ModeratorRoleIds)
            result[mod] = new OverwriteSpec(mod, OverwriteType.Role, ViewChannel, 0);
        result[ownerId] = new OverwriteSpec(ownerId, OverwriteType.Member, Owner, 0);
        result[ctx.BotUserId] = new OverwriteSpec(ctx.BotUserId, OverwriteType.Member, Bot, 0);

        // Extras are kept, but never allowed to reveal the channel.
        foreach (var extra in Extras(ctx, activeTemplate, ownerId, current))
            result.TryAdd(extra.Id, extra with { Allow = extra.Allow & ~ViewChannel });

        return Sorted(result.Values);
    }

    public static List<OverwriteSpec> ArchiveCategory(Context ctx)
    {
        var list = new List<OverwriteSpec> { new(ctx.EveryoneRoleId, OverwriteType.Role, 0, ViewChannel) };
        list.AddRange(ctx.ModeratorRoleIds.Select(m => new OverwriteSpec(m, OverwriteType.Role, ViewChannel, 0)));
        list.Add(new OverwriteSpec(ctx.BotUserId, OverwriteType.Member, Bot, 0));
        return Sorted(list);
    }

    /// <summary>Overwrites the bot doesn't manage: not the template, @everyone, a mod role or the owner.</summary>
    public static IEnumerable<OverwriteSpec> Extras(
        Context ctx, IReadOnlyList<OverwriteSpec> template, ulong ownerId, IEnumerable<OverwriteSpec> current)
    {
        var managed = template.Select(t => t.Id).ToHashSet();
        managed.Add(ctx.EveryoneRoleId);
        managed.Add(ownerId);
        managed.Add(ctx.BotUserId);
        managed.UnionWith(ctx.ModeratorRoleIds);
        return current.Where(o => !managed.Contains(o.Id));
    }

    public static bool SameSet(IEnumerable<OverwriteSpec> a, IEnumerable<OverwriteSpec> b)
    {
        // Zero/zero overwrites are equivalent to no overwrite.
        static IEnumerable<OverwriteSpec> Norm(IEnumerable<OverwriteSpec> s) =>
            s.Where(o => o.Allow != 0 || o.Deny != 0).OrderBy(o => o.Id);
        return Norm(a).SequenceEqual(Norm(b));
    }

    private static void Deny(Dictionary<ulong, OverwriteSpec> set, ulong id, OverwriteType type, ulong bits)
    {
        set.TryGetValue(id, out var o);
        o ??= new OverwriteSpec(id, type, 0, 0);
        set[id] = o with { Allow = o.Allow & ~bits, Deny = o.Deny | bits };
    }

    private static void Allow(Dictionary<ulong, OverwriteSpec> set, ulong id, OverwriteType type, ulong bits)
    {
        set.TryGetValue(id, out var o);
        o ??= new OverwriteSpec(id, type, 0, 0);
        set[id] = o with { Allow = o.Allow | bits, Deny = o.Deny & ~bits };
    }

    private static List<OverwriteSpec> Sorted(IEnumerable<OverwriteSpec> s) => s.OrderBy(o => o.Id).ToList();
}
