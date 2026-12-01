namespace OsrsChannelBot;

/// <summary>Bot configuration (spec §3). Bound from the "Bot" section; all durations are TimeSpan.</summary>
public sealed class BotOptions
{
    public const string Section = "Bot";

    // Connection and hosting (not in the spec table, needed to run).
    public string Token { get; set; } = "";
    public ulong GuildId { get; set; }
    public string DatabasePath { get; set; } = "data/bot.db";
    public string WorkDirectory { get; set; } = "data/work";
    public string? BlobConnectionString { get; set; }
    public string TranscriptContainer { get; set; } = "transcripts";
    public string RehydratedContainer { get; set; } = "transcript-rehydrated";

    // Spec §3.
    public ulong? ManagedBlockAnchorCategoryId { get; set; }
    public ulong[] ModeratorRoleIds { get; set; } = [];
    public ulong RequestChannelId { get; set; }
    public ulong AuditLogChannelId { get; set; }
    public ulong TranscriptLogChannelId { get; set; }
    public ulong ModRequestChannelId { get; set; }
    public TimeSpan ArchiveAfter { get; set; } = TimeSpan.FromDays(60);
    public TimeSpan DeleteAfter { get; set; } = TimeSpan.FromDays(365);
    public TimeSpan[] ArchiveWarnings { get; set; } = [TimeSpan.FromDays(14), TimeSpan.FromDays(3)];
    public TimeSpan[] DeleteWarnings { get; set; } = [TimeSpan.FromDays(30), TimeSpan.FromDays(7)];
    public TimeSpan ImportGrace { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan TranscriptPreviewLead { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan OwnerRequestWindow { get; set; } = TimeSpan.FromDays(30);
    public TimeSpan TranscriptRequestReviewWindow { get; set; } = TimeSpan.FromDays(7);
    public int MaxTranscriptRequestsPerChannel { get; set; } = 3;
    public long StorageDefaultLimitBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public double[] StorageWarnAt { get; set; } = [0.80, 0.95];
    public long StorageIncreaseStep { get; set; } = 2L * 1024 * 1024 * 1024;
    public decimal MonthlyBudgetUsd { get; set; } = 5.00m;
    public decimal CostAlertUsd { get; set; } = 2.00m;
    public decimal PriceColdPerGbMonth { get; set; } = 0.0036m;
    public decimal PriceArchivePerGbMonth { get; set; } = 0.00099m;
    public string TranscriptInitialTier { get; set; } = "Cold";
    public TimeSpan TranscriptArchiveAfter { get; set; } = TimeSpan.FromDays(90);
    public string TranscriptLongTermTier { get; set; } = "Archive";
    public TimeSpan TranscriptRetention { get; set; } = TimeSpan.FromDays(365);
    public string RehydratePriority { get; set; } = "Standard";
    public TimeSpan TranscriptLinkLifetime { get; set; } = TimeSpan.FromDays(7);
    public int PageSize { get; set; } = 50;
    public double CapacityAlertThreshold { get; set; } = 0.90;
    public int MaxChannelsPerUser { get; set; } = 2;

    // Operational extras.
    /// <summary>Discord's per-server channel cap (categories included).</summary>
    public int MaxServerChannels { get; set; } = 500;
    /// <summary>Phase 5 rollout: log lifecycle actions without applying them.</summary>
    public bool LifecycleDryRun { get; set; } = true;
    /// <summary>Time zone used to read dates mods type (e.g. /channel exempt until:).</summary>
    public string ModTimeZone { get; set; } = "UTC";
    /// <summary>Time of day (UTC) the daily job runs.</summary>
    public TimeSpan DailyRunAtUtc { get; set; } = TimeSpan.FromHours(4);
    public decimal PriceColdReadPerGb { get; set; } = 0.01m;
    public decimal PriceArchiveReadPerGb { get; set; } = 0.02m;
    public decimal PriceHotPerGbMonth { get; set; } = 0.0208m;
    public long SpikeTranscriptBytes { get; set; } = 5L * 1024 * 1024 * 1024;
    public long SpikeDailyUploadBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    public TimeSpan StorageRequestRepostAfter { get; set; } = TimeSpan.FromDays(7);

    public static readonly string[] DefaultRestrictions =
        ["Activity Restricted", "Area Restricted", "Item Restricted", "Other Restrictions", "Skill Restricted"];

    public long LimitFor(long? channelLimit) => channelLimit ?? StorageDefaultLimitBytes;
}
