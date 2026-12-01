using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

/// <summary>Runtime settings stored in <see cref="BotSetting"/> rows.</summary>
public sealed class Settings(IDbContextFactory<BotDbContext> dbf, IOptions<BotOptions> options)
{
    public const string AnchorKey = "ManagedBlockAnchorCategoryId";
    public const string LastDailyRunKey = "LastDailyRunUtc";
    public const string CostAlertLevelKey = "CostAlertLevelUsd";
    public const string CostAlertMonthKey = "CostAlertMonth";
    public const string CapacityAlertDayKey = "CapacityAlertDay";

    public async Task<string?> GetAsync(string key)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return (await db.Settings.FindAsync(key))?.Value;
    }

    public async Task SetAsync(string key, string? value)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var row = await db.Settings.FindAsync(key);
        if (value is null)
        {
            if (row is not null) db.Settings.Remove(row);
        }
        else if (row is null) db.Settings.Add(new BotSetting { Key = key, Value = value });
        else row.Value = value;
        await db.SaveChangesAsync();
    }

    /// <summary>The anchor set with /layout anchor, falling back to configuration.</summary>
    public async Task<ulong?> GetAnchorAsync()
    {
        var v = await GetAsync(AnchorKey);
        if (v is null) return options.Value.ManagedBlockAnchorCategoryId;
        return v.Length == 0 ? null : ulong.Parse(v, CultureInfo.InvariantCulture);
    }

    /// <summary>Stores the anchor; null clears it (stored as empty so config doesn't come back).</summary>
    public Task SetAnchorAsync(ulong? id) =>
        SetAsync(AnchorKey, id?.ToString(CultureInfo.InvariantCulture) ?? "");
}
