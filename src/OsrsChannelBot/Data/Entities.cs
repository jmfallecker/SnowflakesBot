using System.ComponentModel.DataAnnotations;

namespace OsrsChannelBot.Data;

// Spec §4. Timestamps are UTC. Restriction IDs are plain columns (no FK) so removed
// restrictions don't cascade into the history of deleted channels.

public enum CategoryKind { Active, Archive }
public enum ChannelState { Active, Archived, Deleting, Deleted }
public enum RequestStatus { Pending, Approved, AutoApproved, Denied }
public enum LookalikeStatus { Open, Declined, Approved }
public enum WarningKind { Archive, Delete }

[Flags]
public enum ImportFlags
{
    None = 0,
    NoOwner = 1,
    MultipleOwners = 2,
    DuplicateAccount = 4,
    OwnerOverLimit = 8,
    ExtraOverrides = 16,
}

public sealed class Restriction
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
}

public sealed class RestrictionCategory
{
    [Key] public ulong DiscordId { get; set; }
    public int RestrictionId { get; set; }
    public CategoryKind Kind { get; set; }
    public int Page { get; set; }
}

public sealed class AccountChannel
{
    [Key] public ulong DiscordId { get; set; }
    public ulong OwnerUserId { get; set; }
    public string AccountName { get; set; } = "";
    public int RestrictionId { get; set; }
    public bool AllowOthersToPost { get; set; } = true;
    public ChannelState State { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime LastOwnerPostUtc { get; set; }
    public DateTime? ImportedUtc { get; set; }
    public DateTime? ProtectedUntilUtc { get; set; }
    public bool ExemptIndefinitely { get; set; }
    public DateTime? ExemptUntilUtc { get; set; }
    public DateTime? ArchivedUtc { get; set; }
    public DateTime? DeletedUtc { get; set; }
    public long ImageBytesUsed { get; set; }
    public long? StorageLimitBytes { get; set; }
    public double? StorageWarnedAt { get; set; }
    public string? TranscriptUri { get; set; }
    public DateTime? ExportedUtc { get; set; }
    public ulong? ExportLastMessageId { get; set; }
}

public sealed class ChannelImage
{
    public long Id { get; set; }
    public ulong ChannelId { get; set; }
    public ulong MessageId { get; set; }
    public ulong AttachmentId { get; set; }
    public long Bytes { get; set; }
    public DateTime PostedUtc { get; set; }
}

public sealed class StorageIncreaseRequest
{
    public int Id { get; set; }
    public ulong ChannelId { get; set; }
    public ulong RequesterId { get; set; }
    public string Reason { get; set; } = "";
    public DateTime RequestedUtc { get; set; }
    public RequestStatus Status { get; set; }
    public long? NewLimitBytes { get; set; }
    public ulong? DecidedBy { get; set; }
    public DateTime? DecidedUtc { get; set; }
    public string? DenyReason { get; set; }
    public DateTime? LastRepostedUtc { get; set; }
}

public sealed class TranscriptRequest
{
    public int Id { get; set; }
    public ulong ChannelId { get; set; }
    public ulong RequesterId { get; set; }
    public DateTime RequestedUtc { get; set; }
    public DateTime DueUtc { get; set; }
    public RequestStatus Status { get; set; }
    public ulong? DecidedBy { get; set; }
    public DateTime? DecidedUtc { get; set; }
    public string? DenyReason { get; set; }
    public DateTime? LinkSentUtc { get; set; }
    public DateTime? LinkExpiresUtc { get; set; }
    /// <summary>Kept so /transcript status can show the link again if the DM failed.</summary>
    public string? LinkUrl { get; set; }
}

public sealed class ImportItem
{
    [Key] public ulong ChannelId { get; set; }
    public ulong SourceCategoryId { get; set; }
    public int RestrictionId { get; set; }
    public ulong? OwnerUserId { get; set; }
    public string AccountName { get; set; } = "";
    public bool AllowOthersToPost { get; set; } = true;
    public ChannelState State { get; set; }
    public ImportFlags Flags { get; set; }
    public string? FlagDetail { get; set; }
    public ulong StagedBy { get; set; }
    public DateTime StagedUtc { get; set; }
}

public sealed class LookalikeAlert
{
    [Key] public ulong CategoryId { get; set; }
    public int RestrictionId { get; set; }
    public bool HasChannels { get; set; }
    public LookalikeStatus Status { get; set; }
    public DateTime DetectedUtc { get; set; }
    public DateTime LastRemindedUtc { get; set; }
    public ulong? DecidedBy { get; set; }
    public DateTime? DecidedUtc { get; set; }
}

public sealed class WarningLog
{
    public long Id { get; set; }
    public ulong ChannelId { get; set; }
    public WarningKind Kind { get; set; }
    public TimeSpan Lead { get; set; }
    public DateTime IdlePeriodStartUtc { get; set; }
    public DateTime SentUtc { get; set; }
}

public sealed class RehydrationRequest
{
    public int Id { get; set; }
    public ulong ChannelId { get; set; }
    public ulong RequestedBy { get; set; }
    public DateTime RequestedUtc { get; set; }
    public DateTime? ReadyUtc { get; set; }
    /// <summary>Set when the rehydration serves an owner's approved request rather than a mod.</summary>
    public int? TranscriptRequestId { get; set; }
    public string DestinationPrefix { get; set; } = "";
}

public sealed class CostSnapshot
{
    [Key] public DateTime DayUtc { get; set; }
    public long ColdBytes { get; set; }
    public long ArchiveBytes { get; set; }
    public long ReadBytes { get; set; }
    public long UploadedBytes { get; set; }
    public decimal EstimatedMonthUsd { get; set; }
}

public sealed class AuditEntry
{
    public long Id { get; set; }
    public DateTime AtUtc { get; set; }
    public ulong Actor { get; set; }
    public string Action { get; set; } = "";
    public ulong? ChannelId { get; set; }
    public string Detail { get; set; } = "";
}

/// <summary>Runtime settings changed by commands (e.g. the layout anchor) and job bookkeeping.</summary>
public sealed class BotSetting
{
    [Key] public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}
