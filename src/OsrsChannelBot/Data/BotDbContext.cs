using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace OsrsChannelBot.Data;

public sealed class BotDbContext(DbContextOptions<BotDbContext> options) : DbContext(options)
{
    public DbSet<Restriction> Restrictions => Set<Restriction>();
    public DbSet<RestrictionCategory> RestrictionCategories => Set<RestrictionCategory>();
    public DbSet<AccountChannel> AccountChannels => Set<AccountChannel>();
    public DbSet<ChannelImage> ChannelImages => Set<ChannelImage>();
    public DbSet<StorageIncreaseRequest> StorageIncreaseRequests => Set<StorageIncreaseRequest>();
    public DbSet<TranscriptRequest> TranscriptRequests => Set<TranscriptRequest>();
    public DbSet<ImportItem> ImportItems => Set<ImportItem>();
    public DbSet<LookalikeAlert> LookalikeAlerts => Set<LookalikeAlert>();
    public DbSet<WarningLog> WarningLogs => Set<WarningLog>();
    public DbSet<RehydrationRequest> RehydrationRequests => Set<RehydrationRequest>();
    public DbSet<CostSnapshot> CostSnapshots => Set<CostSnapshot>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<BotSetting> Settings => Set<BotSetting>();

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        // SQLite drops DateTimeKind; everything stored is UTC.
        b.Properties<DateTime>().HaveConversion<UtcConverter>();
        b.Properties<DateTime?>().HaveConversion<NullableUtcConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Restriction>().HasIndex(r => r.Name).IsUnique();
        b.Entity<RestrictionCategory>().Property(c => c.DiscordId).ValueGeneratedNever();
        b.Entity<AccountChannel>().Property(c => c.DiscordId).ValueGeneratedNever();
        b.Entity<AccountChannel>().HasIndex(c => c.OwnerUserId);
        b.Entity<AccountChannel>().HasIndex(c => c.State);
        b.Entity<ChannelImage>().HasIndex(i => new { i.ChannelId, i.MessageId, i.AttachmentId }).IsUnique();
        b.Entity<ImportItem>().Property(i => i.ChannelId).ValueGeneratedNever();
        b.Entity<LookalikeAlert>().Property(a => a.CategoryId).ValueGeneratedNever();
        b.Entity<WarningLog>().HasIndex(w => new { w.ChannelId, w.Kind, w.IdlePeriodStartUtc });
        b.Entity<TranscriptRequest>().HasIndex(r => r.ChannelId);
        b.Entity<AuditEntry>().HasIndex(a => a.AtUtc);
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.Kind == DateTimeKind.Utc ? v : v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcConverter() : ValueConverter<DateTime?, DateTime?>(
        v => v == null ? null : v.Value.Kind == DateTimeKind.Utc ? v : v.Value.ToUniversalTime(),
        v => v == null ? null : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc));
}
