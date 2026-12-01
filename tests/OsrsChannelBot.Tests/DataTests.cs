using Microsoft.EntityFrameworkCore;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Tests;

public class DataTests
{
    [Fact]
    public async Task SchemaCreatesAndRoundTripsSnowflakesTimeSpansAndUtc()
    {
        var path = Path.Combine(Path.GetTempPath(), $"osrs-data-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<BotDbContext>().UseSqlite($"Data Source={path}").Options;
        const ulong big = 1_300_000_000_000_000_000UL;
        var when = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

        await using (var db = new BotDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            db.AccountChannels.Add(new AccountChannel { DiscordId = big, OwnerUserId = big - 1, AccountName = "x", LastOwnerPostUtc = when, CreatedUtc = when });
            db.WarningLogs.Add(new WarningLog { ChannelId = big, Lead = TimeSpan.FromDays(14), IdlePeriodStartUtc = when, SentUtc = when });
            db.CostSnapshots.Add(new CostSnapshot { DayUtc = when.Date, EstimatedMonthUsd = 1.2345m });
            await db.SaveChangesAsync();
        }
        await using (var db = new BotDbContext(options))
        {
            var ac = await db.AccountChannels.SingleAsync(c => c.DiscordId == big);
            Assert.Equal(big - 1, ac.OwnerUserId);
            Assert.Equal(DateTimeKind.Utc, ac.LastOwnerPostUtc.Kind);
            Assert.Equal(when, ac.LastOwnerPostUtc);
            var w = await db.WarningLogs.SingleAsync(x => x.ChannelId == big && x.IdlePeriodStartUtc == when);
            Assert.Equal(TimeSpan.FromDays(14), w.Lead);
            Assert.Equal(1.2345m, (await db.CostSnapshots.SingleAsync()).EstimatedMonthUsd);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}
