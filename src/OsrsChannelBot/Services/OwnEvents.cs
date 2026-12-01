using System.Collections.Concurrent;

namespace OsrsChannelBot.Services;

/// <summary>
/// Remembers changes the bot is about to make so their gateway events aren't mistaken for manual
/// changes or lookalikes (spec §3 Lookalike categories: "the queue records the name it's about to use").
/// </summary>
public sealed class OwnEvents
{
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, DateTime> _names = new();
    private readonly ConcurrentDictionary<ulong, (ulong? Parent, DateTime At)> _parents = new();
    private readonly ConcurrentDictionary<ulong, DateTime> _renames = new();
    private readonly ConcurrentDictionary<ulong, DateTime> _deletes = new();

    public void ExpectCategoryName(string name) => _names[name] = DateTime.UtcNow + Ttl;

    public bool ConsumeCategoryName(string name) =>
        _names.TryRemove(name, out var exp) && exp > DateTime.UtcNow;

    public void ExpectParent(ulong channelId, ulong? parentId) => _parents[channelId] = (parentId, DateTime.UtcNow + Ttl);

    public bool IsExpectedParent(ulong channelId, ulong? parentId) =>
        _parents.TryGetValue(channelId, out var e) && e.At > DateTime.UtcNow && e.Parent == parentId;

    public void ExpectRename(ulong channelId) => _renames[channelId] = DateTime.UtcNow + Ttl;

    public bool ConsumeRename(ulong channelId) =>
        _renames.TryRemove(channelId, out var exp) && exp > DateTime.UtcNow;

    public void ExpectDelete(ulong channelId) => _deletes[channelId] = DateTime.UtcNow + Ttl;

    public bool ConsumeDelete(ulong channelId) =>
        _deletes.TryRemove(channelId, out var exp) && exp > DateTime.UtcNow;
}
