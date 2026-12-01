# OSRS Account Channel Bot — Spec

Nov 20, 2026 · @Joe

## 1. Scope and constraints

The bot owns every per-account channel and the restriction categories that hold them. It creates, sorts, pages, archives, restores, exports and deletes them. It never touches any category it hasn't been told to manage (section 3).

Discord limits that drive the design:

- **50 channels per category.** Each restriction is paged across categories named "Skill Restricted", "Skill Restricted (2)" and so on.
- **500 channels per server, and categories count.** Archived channels and archive categories count too. This is the real capacity ceiling.
- **Rate limits** on creating, moving and editing channels. All structural changes go through one queue that runs one job at a time.

## 2. Stack, intents and permissions

| Concern | Choice |
| --- | --- |
| Runtime | .NET, with Discord.Net or NetCord |
| Store | SQLite through EF Core |
| Transcript storage | Azure Blob Storage, with private containers read through short-lived SAS links. `transcripts` holds **one copy** of each transcript: in the Cold tier for its first 90 days (one tier above Archive, so approved links open immediately), then in the Archive tier until it's deleted. `transcript-rehydrated` holds temporary readable copies for mods in the Hot tier |
| Hosting | Docker container (Azure Container Apps or an existing Docker host) |
| Gateway intents | `Guilds`, `GuildMessages`, `MessageContent` (approved; needed so transcripts include message text) |
| Bot permissions | Manage Channels, Manage Roles, View Channels, Read Message History, Send Messages, Attach Files, Manage Messages, Pin Messages, Bypass Slowmode. The last three are needed because the bot can only grant owners permissions it holds itself |
| Role position | The bot's role sits above every role it overrides |

## 3. Configuration

All durations are `TimeSpan`. Discord objects are referenced by ID, never by name, so renaming something doesn't break the config.

| Key | Type | Default |
| --- | --- | --- |
| `ManagedBlockAnchorCategoryId` | `ulong?` | Empty, meaning the bottom of the list. Set with `/layout anchor`; must be an unmanaged category |
| `ModeratorRoleIds` | `ulong[]` | Roles that always see archive categories and can use mod commands |
| `RequestChannelId` | `ulong` | — |
| `AuditLogChannelId` | `ulong` | — |
| `TranscriptLogChannelId` | `ulong` | — |
| `ModRequestChannelId` | `ulong` | Mod-only channel where transcript and storage requests are queued |
| `ArchiveAfter` | `TimeSpan` | 60 days |
| `DeleteAfter` | `TimeSpan` | 365 days |
| `ArchiveWarnings` | `TimeSpan[]` | 14 days, 3 days |
| `DeleteWarnings` | `TimeSpan[]` | 30 days, 7 days |
| `ImportGrace` | `TimeSpan` | 30 days. Imported channels, and channels whose exemption has just ended, can't be archived or deleted before this has passed |
| `TranscriptPreviewLead` | `TimeSpan` | 7 days before deletion, when the transcript is exported and requests open |
| `OwnerRequestWindow` | `TimeSpan` | 30 days after deletion, when owner requests close |
| `TranscriptRequestReviewWindow` | `TimeSpan` | 7 days. A request still undecided after this is approved automatically |
| `MaxTranscriptRequestsPerChannel` | `int` | 3 approved requests |
| `StorageDefaultLimitBytes` | `long` | 2 GB per channel |
| `StorageWarnAt` | `double[]` | 0.80, 0.95 |
| `StorageIncreaseStep` | `long` | 2 GB |
| `MonthlyBudgetUsd` | `decimal` | 5.00 (Azure budget) |
| `CostAlertUsd` | `decimal` | 2.00 (bot estimate) |
| `PriceColdPerGbMonth` / `PriceArchivePerGbMonth` | `decimal` | 0.0036 / 0.00099 (East US LRS, November 2026) |
| `TranscriptInitialTier` | `string` | `Cold` |
| `TranscriptArchiveAfter` | `TimeSpan` | 90 days after upload, which is the end of Cold's minimum storage period |
| `TranscriptLongTermTier` | `string` | `Archive` |
| `TranscriptRetention` | `TimeSpan` | 365 days after deletion |
| `RehydratePriority` | `string` | `Standard` |
| `TranscriptLinkLifetime` | `TimeSpan` | 7 days |
| `PageSize` | `int` | 50 |
| `CapacityAlertThreshold` | `double` | 0.90 |
| `MaxChannelsPerUser` | `int` | 2 (Active and Archived channels both count) |

### Restrictions

Restrictions replace the earlier idea of builds. The list is fixed and maintained by mods with `/restriction` (section 10). It starts as the complete current set, in sorted order:

1. Activity Restricted
2. Area Restricted
3. Item Restricted
4. Other Restrictions
5. Skill Restricted

### Managed categories

The bot manages only the categories it has been told about. Every other category is unmanaged, and the bot never reads, changes or tracks anything in it.

A category is **managed** only if it is recorded in `RestrictionCategory`. A category gets recorded in one of two ways:

1. **The bot created it:** a new restriction's first category, an overflow page `N (n)`, or an archive page `Archive - N` / `Archive - N (n)`.
2. **It already existed when it was adopted:** `/restriction add category:<c>` records `c`, whose name becomes the restriction `N`. In the same step it records every category that exists at that moment with exactly the name `N (n)` (n ≥ 2), `Archive - N` or `Archive - N (n)`. Their channels are staged for import automatically (section 11).

After that, the bot matches categories by recorded ID, not by name. A category a mod creates by hand later is never adopted, even if its name matches exactly. Names must match exactly when a category is adopted: `Skill Restricted 2`, with no brackets, is not a derivative.

`/restriction add name:<n>` creates a new restriction and its first category.

### Lookalike categories

A **lookalike** is any category the bot didn't create or adopt whose name fits the naming scheme for a configured restriction `N`: `N`, `N (n)`, `Archive - N` or `Archive - N (n)`. Lookalikes shouldn't exist. The bot never manages, moves or counts one until mods approve it.

- **Detection:** the bot checks on every category create and rename event, and again in the daily job.
- **The bot's own categories:** before creating a category, the queue records the name it's about to use, so the bot's own create event is never flagged.
- **Empty lookalike:** the bot posts a warning in `AuditLogChannelId`, mentioning every role in `ModeratorRoleIds`, and asks mods to delete or rename the category.
- **Lookalike with channels:** the bot posts the same warning plus an approval prompt with **Approve** and **Decline** buttons. Only `ModeratorRoleIds` can use them.
  - **Approve:** the bot adopts the category into `RestrictionCategory`, with the kind its name implies, and stages its channels for import (section 11). It posts the `/import review` report for those channels, and a mod finishes with `/import apply`. The next reconcile renumbers pages as needed.
  - **Decline:** the category stays unmanaged.
- **Reminders:** an unresolved lookalike, whether empty or declined, is reminded once a day until it's deleted, renamed out of the scheme or approved.
- Alerts are tracked in `LookalikeAlert`.

**For unmanaged categories, the bot never:**

- creates, renames, moves, deletes or changes permissions on them or any channel inside them
- tracks activity, warns, archives or exports anything in them
- treats channels with no category as managed

**Where the managed categories go:**

- Every managed category sits in one block **directly after** the category in `ManagedBlockAnchorCategoryId`. Unmanaged categories after the anchor stay below the block.
- If no anchor is set, or the anchor has been deleted, the block goes to the **bottom** of the channel list. A deleted anchor clears the setting and alerts mods.
- Unmanaged categories keep their order relative to each other. The bot sends position updates for managed categories only. If Discord's renumbering forces unmanaged categories into the update, it keeps them in the same order.

The request, audit-log and transcript-log channels live in unmanaged categories.

## 4. Data model

Timestamps are `DateTime` in UTC.

| Entity | Fields |
| --- | --- |
| `Restriction` | `Id`, `Name` |
| `RestrictionCategory` | `DiscordId`, `RestrictionId`, `Kind` (Active or Archive), `Page` (1, 2, …) |
| `AccountChannel` | `DiscordId`, `OwnerUserId`, `AccountName`, `RestrictionId`, `AllowOthersToPost` (default `true`), `State` (Active, Archived, Deleting or Deleted), `CreatedUtc`, `LastOwnerPostUtc`, `ImportedUtc?`, `ProtectedUntilUtc?`, `ExemptIndefinitely` (default `false`), `ExemptUntilUtc?`, `ArchivedUtc?`, `DeletedUtc?`, `ImageBytesUsed`, `StorageLimitBytes?` (empty means the default), `StorageWarnedAt?`, `TranscriptUri?`, `ExportedUtc?`, `ExportLastMessageId?` |
| `ChannelImage` | `ChannelId`, `MessageId`, `AttachmentId`, `Bytes`, `PostedUtc` |
| `StorageIncreaseRequest` | `Id`, `ChannelId`, `RequesterId`, `Reason`, `RequestedUtc`, `Status` (Pending, Approved or Denied), `NewLimitBytes?`, `DecidedBy?`, `DecidedUtc?`, `DenyReason?` |
| `TranscriptRequest` | `Id`, `ChannelId`, `RequesterId`, `RequestedUtc`, `DueUtc`, `Status` (Pending, Approved, AutoApproved or Denied), `DecidedBy?`, `DecidedUtc?`, `DenyReason?`, `LinkSentUtc?`, `LinkExpiresUtc?` |
| `ImportItem` | `ChannelId`, `SourceCategoryId`, `RestrictionId`, `OwnerUserId?`, `AccountName`, `AllowOthersToPost`, `State`, `Flags`, `StagedBy`, `StagedUtc` |
| `LookalikeAlert` | `CategoryId`, `RestrictionId`, `HasChannels`, `Status` (Open, Declined or Approved), `DetectedUtc`, `LastRemindedUtc`, `DecidedBy?`, `DecidedUtc?` |
| `WarningLog` | `ChannelId`, `Kind` (Archive or Delete), `Lead` (TimeSpan), `IdlePeriodStartUtc`, `SentUtc` |
| `RehydrationRequest` | `Id`, `ChannelId`, `RequestedBy`, `RequestedUtc`, `ReadyUtc?` |
| `CostSnapshot` | `DayUtc`, `ColdBytes`, `ArchiveBytes`, `ReadBytes`, `EstimatedMonthUsd` |
| `AuditEntry` | `Id`, `AtUtc`, `Actor` (bot or mod ID), `Action`, `ChannelId?`, `Detail` |

The database is the source of truth for state and ownership. Discord is the source of truth for whether a channel or category still exists.

## 5. Sort order and layout rule

Within a restriction, channels form one list sorted in natural order (numbers compared by value). The list is cut into pages of 50, and page *i* is category *i*.

### Natural-order comparer

1. Normalize the name to lowercase, the same way Discord stores channel names.
2. Split the name into alternating runs of digits and non-digits.
3. Compare the two names run by run:
   - **Digit run against digit run:** strip leading zeros, then compare by length, then character by character. This compares by numeric value with no overflow. If the values are equal, the run with fewer leading zeros comes first.
   - **Text run against text run:** compare character by character.
   - **Digit run against text run:** the digit run comes first.
4. If one name is a prefix of the other, the shorter one comes first.
5. If everything else is equal, compare Discord channel IDs.

Examples: `acct2` < `acct10` < `acct10b` < `acct11`, and `iron-7` < `iron-07`.

### Layout

For each restriction `R` and each kind (Active or Archive):

```
L       = channels of R in that state, sorted with the comparer above
pages   = L split into groups of PageSize
cat[i]  holds pages[i]; positions inside cat[i] follow L
```

- **Category names:** Active categories use the restriction name: `Skill Restricted`, `Skill Restricted (2)`, … Archive categories are `Archive - {Restriction Name}`, with a plain hyphen (for example `Archive - Skill Restricted`), then `Archive - {Restriction Name} (2)`, … if a restriction has more than 50 archived channels.
- **Restriction order:** always natural alphabetical order by name: Activity Restricted, Area Restricted, Item Restricted, Other Restrictions, Skill Restricted.
- **Category order inside the managed block:** all Active categories in restriction order, then by page. Then all Archive categories, in the same restriction order. A restriction's pages always stay together.
- **What this guarantees:** if Skill Restricted has 51 channels, page 2 holds exactly one channel, and it is the last one in natural order. Inserting a channel that sorts early pushes every later channel down one slot, across category boundaries.
- **Visibility:** Active categories follow their permission template, adjusted per channel by the posting option (section 7). Archive categories follow the rules in section 9, Archive visibility.

## 6. Reconciler

The bot never makes one-off edits to the layout. Each event marks a restriction as needing a re-layout. The single-threaded queue then makes Discord match the layout the database calls for.

**Events that mark a restriction:** a channel created, archived, restored or deleted; a channel renamed; a restriction renamed or merged; a channel's posting option changed; a mod moving or deleting something by hand; startup.

**Steps for each marked restriction, run once per kind:**

1. Compute the target layout from the database (section 5).
2. If more pages are needed than categories exist, create the missing categories from the restriction's permission template.
3. Send **one** bulk channel-position update that sets `parent_id` and `position` for every channel or category that is out of place, with `lock_permissions: false`.
4. If Discord rejects that update because a category would briefly hold more than 50 channels, move channels one at a time instead, starting from the last page. Move each page's overflow channel into the next page before filling the earlier page, so no category ever exceeds 50.
5. Delete trailing categories left empty, and rename pages if numbering changed.
6. Reorder the managed block (section 3, Managed categories).
7. Write one audit entry summarizing the moves.

**Rules:**

- **Idempotent:** running it again on a restriction that is already correct changes nothing.
- **New channels:** create the channel in the restriction's last page, or in a new category if that page is full, then reconcile. Never create a channel directly into a full category.
- **Cost:** an insert that sorts early moves one channel for each later page, plus the position changes. It normally takes one bulk call per restriction.

## 7. Requests

Members request a channel with `/request account:<name> restriction:<choice> [posting:<open|closed>]`, and only in `RequestChannelId`. `posting` defaults to `open`.

1. **Validate** the request:
   - The restriction must already exist. Autocomplete lists only existing restrictions, and any other value is rejected with the list of valid restrictions. Only mods add restrictions (section 10).
   - The account name must not already have an Active or Archived channel.
   - The user must own fewer than `MaxChannelsPerUser` (2) Active or Archived channels.
   - The channel name is normalized to Discord's rules, and it is rejected if empty or a duplicate.
2. **Capacity:** if creating the channel and any new category would push the server over 500 channels, refuse the request and alert mods.
3. **Queue the create:** make the channel in the restriction's last page and apply the owner permissions (below). Insert the `AccountChannel` with `LastOwnerPostUtc = CreatedUtc`, apply the posting option (below), then reconcile the restriction.
4. **Reply** to the requester with only them able to see it, including a link to the channel, and write an audit entry.

### Owner permissions

The bot gives the owner one member override on their channel, with these permissions allowed. The set is the same for Active and Archived channels, and it is reapplied after every create, restore, import and move.

| Permission | Flag | Why the owner needs it |
| --- | --- | --- |
| View Channel | `VIEW_CHANNEL` | See their channel, including once it's archived |
| Send Messages | `SEND_MESSAGES` | Post, which also resets the idle clock or restores the channel |
| Read Message History | `READ_MESSAGE_HISTORY` | Read earlier posts |
| Manage Messages | `MANAGE_MESSAGES` | Delete other people's messages in their channel |
| Pin Messages | `PIN_MESSAGES` (`1 << 51`) | Pin and unpin. Since Discord split this from Manage Messages, it has to be granted separately |
| Bypass Slowmode | `BYPASS_SLOWMODE` (`1 << 52`) | Post without slowmode limits. Since February 23, 2026 this is no longer included in Manage Messages |

- Discord only lets a bot grant permissions it has itself, so the bot's role needs all six (section 2).
- If the .NET library has no names yet for `PIN_MESSAGES` or `BYPASS_SLOWMODE`, set the raw bits.

### Posting option

The owner chooses whether other members can post in their channel. The default is that they can.

| Setting | Effect |
| --- | --- |
| `open` (default) | Other members can post, following the category's normal permissions. No extra overrides are added |
| `closed` | Other members can still see and read the channel but can't post. The bot denies Send Messages, Send Messages in Threads, Create Public Threads and Create Private Threads, for @everyone and for every non-moderator role the category template lets post |

- The setting is stored as `AllowOthersToPost`.
- Moderators and the owner can always post, whatever the setting.
- The bot reapplies the setting after every create, restore, move and import. In an archived channel it has no effect, because only mods and the owner can see it, but it's kept for when the channel is restored.
- **Changing it later:** the owner can change the setting later by running `/posting setting:<open|closed>` in their own channel, and mods can change it with `/channel posting`.
- Posts by other members never reset the idle clock, whichever setting is used.

## 8. Activity tracking

Only posts by the owner reset a channel's idle clock.

- **New message:** if the channel is managed and the author is its owner, set `LastOwnerPostUtc` to the message's timestamp. If the channel is Archived, start a restore (section 9). Messages from bots, mods or anyone else are ignored.
- **Catch-up after restart:** for each managed channel, read the message history after `LastOwnerPostUtc` and take the newest post by the owner. This covers messages sent while the bot was down. It runs in the background and is rate limited.
- **Definition of idle:** `idle = UtcNow − LastOwnerPostUtc`, a `TimeSpan`.

## 9. Lifecycle

A scheduled job runs once a day. Every threshold is measured from `LastOwnerPostUtc`.

| From | Trigger | To | Actions |
| --- | --- | --- | --- |
| Active | `idle ≥ ArchiveAfter − lead`, for each lead in `ArchiveWarnings` not yet sent | Active | Ping the owner in their channel and record it in `WarningLog` |
| Active | `idle ≥ ArchiveAfter` | Archived | Apply the archive permissions (below), set `ArchivedUtc`, move to `Archive - {Restriction Name}`, reconcile Active and Archive |
| Archived | Owner posts | Active | Apply the Active permission template plus the owner override, clear `ArchivedUtc`, delete any exported transcript, reconcile Active and Archive |
| Archived | `idle ≥ DeleteAfter − lead`, for each lead in `DeleteWarnings` not yet sent | Archived | Ping the owner in their archived channel (they can still see it) and record it in `WarningLog` |
| Archived | `idle ≥ DeleteAfter − TranscriptPreviewLead` | Archived | Export the transcript and tell the owner they can request it (below). This goes in the same message as the 7-day delete warning |
| Archived | `idle ≥ DeleteAfter` | Deleting | Finish the export (below) |
| Deleting | Transcript verified | Deleted | Delete the channel, set `DeletedUtc`, reconcile Archive |
| Deleting | Export or verification failed | Deleting | Retry on the next run and alert mods. **Never delete without a verified transcript.** |

For imported channels, every archive and delete date is the later of the normal date and `ProtectedUntilUtc` (section 11). Warning and preview times count back from those dates.

**Exempt channels:** while `ExemptIndefinitely` is true, or `UtcNow < ExemptUntilUtc`, the job sends no warnings and doesn't archive, export or delete the channel. When an exemption ends, either by its date passing or through `/channel unexempt`, the bot sets `ProtectedUntilUtc = end + ImportGrace`. The usual dates then apply, never earlier than that, so the owner gets every warning first.

### Archive visibility

Moderators always see every archive category and channel. A member sees an archive category only if they own an archived channel in it, and then sees only their own channel.

| Object | @everyone | Each role in `ModeratorRoleIds` | Owner |
| --- | --- | --- | --- |
| `Archive - {Restriction Name}` category | Deny View | Allow View | — |
| Archived channel | Deny View | Allow View | The owner permissions (section 7) |

- Discord shows a category to a member only when they can see at least one channel in it. With the overrides above, the archive category appears for an owner, holding only their channel, and stays hidden for everyone else.
- The bot sets every archived channel's overrides explicitly, with `lock_permissions: false`. The owner override is the only per-member override.
- The owner keeps Send Messages so a post can trigger a restore.
- Moderators can see an archive category even when it's empty. The reconciler deletes empty archive categories, so this never lasts.

### Warnings

- A warning is sent only once for each (`Kind`, `Lead`, `IdlePeriodStartUtc`). A new owner post starts a new idle period, which clears the old warnings.
- If the bot was down past several thresholds, it sends only the most urgent warning that is still pending.
- The message names the action, the date it will happen in UTC (shown with Discord's `<t:unix:F>` timestamp so it displays in each viewer's local time), and "post here to keep this channel".

### Transcript export

Both exports produce the same bundle:

1. Fetch the full message history, oldest first.
2. **Images:** download every attachment and embed image posted by the owner whose content type is `image/*` right away, because Discord attachment URLs expire. Store each unique image once, unchanged at full original quality, as `images/{sha256}.{ext}`.
3. **Other attachments:** including images posted by anyone other than the owner, record the file name, size and original URL only.
4. Write `transcript.json` (author ID and name, time in UTC, content, embeds, replies, and attachments with their stored path or original URL) and `transcript.html`, which shows images from the stored copies by relative path.
5. Write `manifest.json` listing every file with its byte size and MD5 hash.

**Design assumption:** reading a transcript is expected to be very rare. Most owners and mods will never open one. So storage is optimised for the cost of keeping data, not for read speed or read cost. Each channel has exactly **one copy**.

**Export (`TranscriptPreviewLead` before deletion)**

1. Build the bundle and upload it once to `transcripts/{guildId}/{channelId}/`, with the access tier set to `TranscriptInitialTier` (Cold, one tier above Archive) at upload.
2. Set `TranscriptUri`, `ExportedUtc` and `ExportLastMessageId`.
3. Add a note to the 7-day delete warning, both in the channel and by DM: the transcript will be kept, and the owner can ask for a copy with `/transcript request` until `OwnerRequestWindow` after deletion. **No link is sent.**
4. If the owner posts and the channel is restored, delete the blobs and clear the fields.

**At deletion**

1. If the channel has messages after `ExportLastMessageId`, for example because a mod posted, rebuild the bundle and overwrite the blobs in place. Otherwise nothing is uploaded.
2. **Verify:** compare each blob's `Content-Length` and `Content-MD5` against the manifest. Deletion goes ahead only if every blob matches.
3. Post a summary to `TranscriptLogChannelId`.

### Transcript requests

Only mods get transcript links directly. Owners have to ask, and mods decide. If mods don't decide in time, the request is approved automatically.

1. **Request:** the owner runs `/transcript request account:<name>`. Autocomplete lists only their own channels that are in their final `TranscriptPreviewLead`, or that were deleted less than `OwnerRequestWindow` ago. The request is refused if one is already pending for that channel, or if `MaxTranscriptRequestsPerChannel` requests have already been approved.
2. **Queue:** the bot creates a `TranscriptRequest` (Pending, with `DueUtc = RequestedUtc + TranscriptRequestReviewWindow`) and posts it to `ModRequestChannelId`, mentioning `ModeratorRoleIds`. The post has **Approve** and **Deny** buttons that only mods can use. Deny asks for a short reason.
3. **Decision:**
   - Approve sets the status to Approved.
   - Deny sets it to Denied, and the owner is DM'd the reason.
   - If nobody decides by `DueUtc`, an hourly check sets it to **AutoApproved** and logs it in the audit log.
4. **Delivery:** on Approved or AutoApproved, the bot DMs the owner a read-only SAS link to `transcript.html`, valid for `TranscriptLinkLifetime`. The transcript is still in Cold at that point, so the link opens immediately. If the DM fails, the owner can get the link from `/transcript status`.
5. **Status:** `/transcript status account:<name>` replies privately with Pending and the due date, Approved with the link while it's valid, or Denied with the reason.

**Timing:** requests close 30 days after deletion (37 days after upload), and a review takes at most 7 days. Every approved link is therefore served from Cold, well within its 90 days. If an approval ever lands after the move to Archive, the bot rehydrates the transcript first and sends the link when it's ready.

**Moving to Archive and deleting:** Azure Blob lifecycle-management rules on `transcripts/` do this, with no bot code:

- **Move to Archive:** 90 days after creation (`TranscriptArchiveAfter`). That's when Cold's 90-day minimum ends, so there's no early-deletion fee. Owner requests have closed by then, and every approved link has been sent.
- **Delete:** 372 days after creation, which is the 7-day lead plus 365 days (`TranscriptRetention`) after the channel is deleted. That leaves 282 days in Archive, more than its 180-day minimum.
- **`transcript-rehydrated/`:** deleted 7 days after creation.

**Reading a transcript (mods):** `/transcript link`

- **In the first 90 days,** while the transcript is still in Cold, the bot sends a SAS link straight away.
- **After that,** the bot copies the bundle into `transcript-rehydrated` in the Hot tier at `RehydratePriority` (Standard: up to about 15 hours), leaving the Archive original untouched. It sends the link when the copy is ready. Either link is valid for `TranscriptLinkLifetime`.

**Cost per GB of transcript, East US, list prices as of November 2026:**

| Phase | Tier | Cost per GB |
| --- | --- | --- |
| Days 0–90 after upload | Cold ($0.0036 per GB-month) | about $0.0108 |
| Days 90–372 | Archive ($0.00099 per GB-month) | about $0.0092 |
| **Whole life, unread** |  | **about $0.020** |
| A read, if one ever happens | Cold read fee, or Archive retrieval plus 7 days of Hot | about $0.03, or about $0.025 |

A typical transcript is a few MB, so most cost a small fraction of a cent over their whole life.

### Lowest-cost storage settings

Every setting below is chosen for the lowest storage cost, given that reads are expected to be very rare.

| Setting | Choice | Why |
| --- | --- | --- |
| Account type | General-purpose v2 (StorageV2) | Needed for the Cold and Archive tiers and lifecycle rules |
| Redundancy | LRS (locally redundant) | The cheapest option. Losing a transcript to a datacenter-level failure is an acceptable risk for data that is rarely read |
| Region | East US or West US 2, matching the bot's host | The lowest listed Archive rate ($0.00099 per GB-month). East US 2 lists Archive at about double that. The same region also avoids transfer charges on uploads |
| Tier at upload | Cold, set on the upload itself | Avoids a separate tier-change operation |
| Blob versioning, soft delete, change feed, point-in-time restore | All off | Each keeps extra billable copies or history |
| Text files | `transcript.json` and `transcript.html` gzip-compressed, stored with `Content-Encoding: gzip` | Text shrinks by roughly 70–90%, and browsers decompress it automatically |
| Images | Kept at **full original quality**, byte for byte | A deliberate choice. Images are most of a transcript's size |
| Duplicate images | Stored once per transcript, by SHA-256 | Lossless: a reposted image isn't paid for twice |
| Reserved capacity | Not used | Only offered for commitments of 100 TB or more |

The bundle's manifest lists each image's original file name, size and hash.

### Storage limits

Images are what fill transcripts, so each account channel has an image storage limit. These channels work like diaries, often with lots of screenshots, so the default is generous.

- **Default limit:** `StorageDefaultLimitBytes`, 2 GB per channel. That's roughly 1,300 screenshots at about 1.5 MB each.
- **What counts:** only image attachments and embedded images posted by the channel owner, at the size Discord reports. Images from anyone else, mods included, are never saved or counted; the transcript records them as links. Text doesn't count. To stop others posting at all, the owner can set posting to `closed`.
- **Tracking:** when a message is created, the bot records the size of each image posted by the owner in `ChannelImage` and adds it to `ImageBytesUsed`. When a message is deleted, it subtracts them. The catch-up after a restart and the import history scan record images the same way.
- **Warnings:** at each threshold in `StorageWarnAt` (80% and 95%), the bot pings the owner in their channel once. The message shows current usage and how to ask for more. At 100% it says that further images won't be saved in the transcript. They still post normally in Discord.
- **Over the limit:** at export, images are saved oldest first up to the limit. The rest are recorded as links only, and the transcript says how many.

**Permanent increases**

1. The owner runs `/storage increase account:<name> reason:<text>`.
2. The request is posted to `ModRequestChannelId` with **Approve** and **Deny** buttons, mentioning `ModeratorRoleIds`. Approve asks for the new limit, defaulting to the current limit plus `StorageIncreaseStep` (2 GB).
3. An approved increase is **permanent for that channel**: it's stored in `StorageLimitBytes` and survives archiving, restoring and moving. Denied requests are DM'd to the owner with the reason.
4. There's no automatic approval. Requests still undecided after 7 days are re-posted to mods once a day.
5. Mods can set any channel's limit at any time with `/storage set-limit`.

### Cost alerts

- **Azure budget (backstop):** a Cost Management budget on the storage account's resource group, `MonthlyBudgetUsd` ($5). It emails the owner at 50%, 80% and 100% of actual spend, and at 100% of forecast spend. It's set up once in Azure, with no bot code. Budgets only alert; they don't stop spending.
- **Bot estimate (early warning):** every day, the bot adds up the GB it holds in Cold and in Archive, plus this month's reads and rehydrations. It multiplies these by the configured prices to estimate the month's cost. It posts to `AuditLogChannelId` when the estimate passes `CostAlertUsd` ($2), and again each time the estimate doubles. `/audit` always shows the current estimate.
- **Spike alerts:** the bot also alerts when a single transcript is over 5 GB, or when more than 20 GB is uploaded in one day.

**Monthly cost estimate (storage only, list prices):** at steady state, each GB of transcript costs about $0.0108 for 3 months in Cold, plus about $0.0092 for about 9.3 months in Archive. That works out to about **$0.020 per GB of transcripts deleted per month**.

| Scenario | Deleted per month | Average size | Monthly storage cost |
| --- | --- | --- | --- |
| Typical | 20 channels | 200 MB | about $0.08 |
| Busy | 50 channels | 1 GB | about $1.00 |
| Every channel at the 2 GB limit, all 450 deleted over a year | about 38 channels | 2 GB | about $1.50 |
| Extreme one-off: all 450 deleted in one month at 2 GB | 450 channels | 2 GB | about $3.24 for 3 months, then about $0.89 |

Operations (hundreds of writes per transcript, priced per 10,000) add fractions of a cent. Reads are expected to be rare. Bot hosting is estimated separately below.

**Monthly bot hosting estimate (separate from storage).** The bot needs one always-on process that holds the Discord gateway connection, plus a persistent local disk for SQLite. Prices are East US Linux pay-as-you-go, 730 hours a month.

| Option | Compute | Other costs | Approximate total | Notes |
| --- | --- | --- | --- | --- |
| Existing Docker host | $0 | Power and internet you already pay for | about $0 | Uptime depends on that machine. Missed posts are caught up after restarts |
| Azure B1ls VM (1 vCPU, 0.5 GB) | $3.80 | OS disk about $1.50–2.50. A public IP for outbound traffic, if the network needs one, about $3.65 | about $5–10 | Cheapest Azure option. 0.5 GB is tight for .NET and Docker together |
| **Azure B1s VM (1 vCPU, 1 GB)** | $7.59 (about $5.11 on a 1-year savings plan) | Same as above | **about $9–14** | **Recommended Azure option**: comfortable headroom, and SQLite sits on a local disk |
| Azure Container Apps, 1 always-on replica (0.25 vCPU, 0.5 GiB) | about $4–15 after the monthly free grant, depending on how much of the time it's billed at the idle rate rather than the active rate | Persistent storage for SQLite (Azure Files) | about $5–16 | Not recommended: SQLite file locking over an Azure Files (SMB) share is unreliable |

**Total monthly estimate:** hosting about $0–14 plus storage about $0.10–1.50. That's **about $9–16 a month on an Azure B1s**, or **under $2 a month on an existing host**. The VM figures are list prices; disk, public IP and Container Apps figures are approximate and should be checked in the Azure pricing calculator.

## 10. Mod commands, audit and capacity

### Command reference

This is the complete list of commands. Parameter types are Discord slash-command option types. *choice* means autocomplete from the bot's list. A date is entered in local time and stored as a UTC `DateTime`.

**Members and owners**

| Command | Parameters | Where / who | Effect |
| --- | --- | --- | --- |
| `/request` | `account` (text, required); `restriction` (choice, required); `posting` (`open` \| `closed`, optional, default `open`) | `RequestChannelId` only; any member | Requests a channel (section 7) |
| `/posting` | `setting` (`open` \| `closed`, required) | In the owner's own channel; owner only | Changes the posting option |
| `/transcript request` | `account` (choice: the owner's own eligible channels, required) | Anywhere; owner only | Asks mods for a copy of the transcript (section 9, Transcript requests) |
| `/transcript status` | `account` (choice, required) | Anywhere; owner only; private reply | Shows the request's status, and the link once approved |
| `/storage status` | `account` (choice, required) | Anywhere; owner only; private reply | Shows image storage used, the limit, and any pending increase request |
| `/storage increase` | `account` (choice, required); `reason` (text, required) | Anywhere; owner only | Asks mods for a permanent increase to that channel's limit |

**Channels (mods)**

| Command | Parameters | Effect |
| --- | --- | --- |
| `/channel archive` | `channel` (channel, required) | Archives now |
| `/channel restore` | `channel` (channel, required) | Restores now |
| `/channel delete` | `channel` (channel, required) | Exports the transcript if it hasn't been already, verifies it, then deletes the channel |
| `/channel exempt` | `channel` (channel, required); `until` (date, optional; if left out, the exemption is indefinite) | Skips warnings, archiving and deletion until the date, or indefinitely |
| `/channel unexempt` | `channel` (channel, required) | Ends the exemption and sets `ProtectedUntilUtc = UtcNow + ImportGrace` |
| `/channel posting` | `channel` (channel, required); `setting` (`open` \| `closed`, required) | Changes the posting option |
| `/transcript link` | `channel-id` (text: the deleted channel's ID, required) | Sends a SAS link straight away while the transcript is still in Cold; otherwise starts rehydration and sends it when ready. Valid for `TranscriptLinkLifetime` |

| Command | Parameters | Effect |
| --- | --- | --- |
| `/storage set-limit` | `channel` (channel, required); `limit-gb` (number, required) | Sets that channel's image storage limit permanently |
| `/storage usage` | `channel` (channel, optional; omit for the top 20 channels) | Shows storage used against each limit |

Ownership can't be transferred. A new owner requests a new channel.

**Restrictions (mods)**

| Command | Parameters | Effect |
| --- | --- | --- |
| `/restriction add` | Exactly one of `name` (text) or `category` (category) | With `name`, adds a restriction and creates its first category. With `category`, adopts that category and its derivatives as a restriction named after it, and stages their channels for import (section 3, Managed categories) |
| `/restriction remove` | `restriction` (choice, required) | Removes it and its categories. Refused while it has channels |
| `/restriction rename` | `restriction` (choice, required); `name` (text, required) | Renames it and its categories |
| `/restriction merge` | `from` (choice, required); `into` (choice, required) | Moves every channel of `from` into `into`, then removes `from` |

**Layout (mods)**

| Command | Parameters | Effect |
| --- | --- | --- |
| `/layout anchor set` | `category` (category, required) | Starts the restriction categories directly after it. Refused for bot-managed categories |
| `/layout anchor clear` | none | Moves the restriction categories to the bottom |
| `/layout anchor show` | none | Shows the current anchor |
| `/reconcile` | `restriction` (choice, optional; all if omitted) | Forces a re-layout |
| `/audit` | none | Shows capacity, how full each category is, mismatches, pending warnings and pending rehydrations |

**Import (mods, section 11)**

| Command | Parameters | Effect |
| --- | --- | --- |
| `/import category` | `category` (category, required); `restriction` (choice, required) | Stages every channel in the category |
| `/import channel` | `channel` (channel, required); `restriction` (choice, required); `owner` (member, optional); `account` (text, optional, default the channel name); `posting` (`open` \| `closed`, optional, default detected) | Stages or corrects one channel |
| `/import skip` | `channel` (channel, required) | Removes a channel from the staged import |
| `/import review` | none | Shows the report, with no changes |
| `/import apply` | `skip-unresolved` (true/false, optional, default false) | Imports the staged channels |
| `/import cancel` | none | Discards everything staged |

Mod commands require one of `ModeratorRoleIds`.

Section 11 explains how importing works.

- **Manual changes:** when a mod deletes a managed channel, mark it Deleted with no transcript and log it. When a mod moves or renames one, update the record and reconcile the restriction.
- **Capacity:** when the server reaches `CapacityAlertThreshold` × 500 channels, alert in `AuditLogChannelId`. Show the current count in `/audit`.
- **Audit log:** post every change the bot makes to `AuditLogChannelId` and save it as an `AuditEntry`.

## 11. Importing existing channels

Mods bring existing channels under the bot with `/import` commands. Imports are staged first and change nothing in Discord until `/import apply`. Every import command is for mods only.

The import commands and their parameters are in section 10, Command reference.

**Adopted categories:** `/restriction add category:` stages every channel in the adopted category and its derivatives, as if `/import category` had been run on each one. Until every one of those channels has been imported, or moved out by a mod, the bot doesn't re-sort that restriction, and `/audit` lists the channels still waiting.

### Staging rules

- **Owner:** taken from the channel's only per-member permission override. If there is none, or there are several, the channel is unresolved until a mod sets `owner`.
- **Account name:** defaults to the channel name, and a mod can override it. The posting option is set to closed if other members can't post in the channel today, and open otherwise.
- **State:** Archived if @everyone can't see the channel but the owner can, otherwise Active.
- **Conflicts flagged in the report:** a duplicate account name (unresolved until fixed); an owner over `MaxChannelsPerUser` (allowed and kept, but they can't request more channels); other per-member or role overrides beyond the owner (kept, and listed).

### `/import review` report

One row per staged channel: owner, account name, restriction, posting option, state, last owner post, the date it would be archived or deleted, the category and position it would move to, and any flags. It ends with totals and the server's channel count after import.

### Apply

1. Scan each channel's history to fill in `LastOwnerPostUtc`. If the owner has never posted, use the channel's creation time.
2. Insert the `AccountChannel` rows with `ImportedUtc = UtcNow` and `ProtectedUntilUtc = UtcNow + ImportGrace`.
3. Apply the Active or archive permissions, keeping any extra overrides the report listed.
4. Reconcile every affected restriction. Channels move into the restriction's pages in natural order. A source category that matches a restriction's naming pattern is kept as one of that restriction's categories; any other source category is deleted once it's empty.
5. Post a summary to the audit log.

**Protection for long-idle channels:** an imported channel is never archived or deleted before `ProtectedUntilUtc`. Its archive and delete dates become the later of the normal date and `ProtectedUntilUtc`. Warnings count back from those dates, so even a channel that has been idle for years gets its full set of warnings, and the chance to request its transcript, before anything happens to it.

## 12. Phases

Each phase can be shipped on its own. Nothing changes in Discord until phase 3.

1. **Read-only:** config, data model, migration import, `/audit`.
2. **Tracking:** activity tracking and catch-up after restart.
3. **Layout:** the comparer, the reconciler, the managed block, `/reconcile`.
4. **Requests:** `/request`, the posting option, the capacity guard.
5. **Lifecycle:** warnings, archive, restore. Run without applying changes first, then apply.
6. **Delete:** transcript export, then deletion.
7. **Mod tools:** the remaining mod commands and capacity alerts.

## 13. Verification checklist

**Sorting**

- [ ] `acct2` < `acct10` < `acct10b` < `acct11`, and `iron-7` < `iron-07`
- [ ] Ties are broken by channel ID, so the order is stable

**Layout**

- [ ] 51 channels give 50 + 1, and the single channel in "B (2)" is the last in natural order
- [ ] A channel that sorts early pushes the old #50 into "B (2)"
- [ ] With 3 pages, one insert shifts the overflow across both page boundaries
- [ ] Archiving a channel from page 1 pulls the first channel of page 2 back into page 1, and an empty last category is deleted
- [ ] Archive categories follow the same rules
- [ ] The owner has all six owner permissions (section 7) in both Active and Archived channels, and keeps them after every move and import
- [ ] If Discord rejects the bulk update, the step-by-step fallback works and no category ever exceeds 50
- [ ] Two concurrent requests for the same restriction produce the correct final layout
- [ ] Running the reconciler twice changes nothing the second time

**Posting option**

- [ ] A request without `posting` creates an open channel where other members can post
- [ ] With `posting:closed`, other members can read but can't post or start threads, while the owner and mods can
- [ ] The setting survives archive, restore, move and import
- [ ] Changing the setting takes effect immediately

**Managed categories**

- [ ] Unmanaged categories and their channels are unchanged after every reconcile, including their order relative to each other
- [ ] A message in an unmanaged category is never tracked
- [ ] `/restriction add category:` records that category and its existing `(n)` and ` Archive -  ` derivatives, and stages their channels for import
- [ ] A category whose name only nearly matches (for example `Skill Restricted 2` with no brackets) isn't adopted
- [ ] A category with a matching name that a mod creates after adoption stays unmanaged
- [ ] Overflow and archive categories the bot creates are recorded and managed
- [ ] With no anchor set, the managed block sits at the bottom of the list
- [ ] `/layout anchor set` puts the first restriction category directly after the chosen category, and unmanaged categories below the anchor stay below the block
- [ ] `/layout anchor set` with a managed category is refused
- [ ] Deleting the anchor category moves the block to the bottom and alerts mods
- [ ] Restrictions always appear in the order Activity, Area, Item, Other, Skill

**Lookalike categories**

- [ ] A mod-created `Skill Restricted (3)` or `Archive - Item Restricted` triggers a warning that mentions the moderator roles
- [ ] Categories the bot creates itself never trigger a warning
- [ ] Renaming an existing category into the naming scheme triggers a warning
- [ ] An empty lookalike gets the warning only. A lookalike with channels also gets Approve and Decline buttons that only mods can use
- [ ] Approve adopts the category, stages its channels and posts the import report. Nothing moves until `/import apply`
- [ ] Decline leaves the category untouched
- [ ] Unresolved lookalikes are reminded daily until they're deleted, renamed or approved

**Lifecycle**

- [ ] Each warning fires exactly once at each threshold
- [ ] An owner post clears pending warnings
- [ ] A post by someone other than the owner doesn't reset the idle clock
- [ ] Messages posted while the bot was down are picked up after restart
- [ ] Archive categories are named `Archive - {Restriction Name}` with a plain hyphen
- [ ] A member with no archived channel sees no archive category
- [ ] An owner sees `Archive - {Restriction Name}` holding only their own channel, even when it contains others
- [ ] Moderators see every archive category and channel
- [ ] An owner post in an archived channel restores it, re-sorts and deletes any exported transcript
- [ ] A delete warning reaches the owner inside the archived channel
- [ ] 7 days before deletion, the owner is told in the channel and by DM how to request the transcript, and no link is sent
- [ ] /transcript request works until 30 days after deletion. Mods can approve or deny within 7 days, an undecided request is approved automatically, and the owner then gets a 7-day link by DM
- [ ] A channel is deleted at the `DeleteAfter` threshold measured from the owner's last post
- [ ] The owner's images are stored and shown from storage; everyone else's images and all other attachments appear as links
- [ ] Each channel has exactly one copy, uploaded to Cold, and every blob's properties match the manifest before deletion; a failed check blocks deletion
- [ ] A message posted after the owner export causes the bundle to be rebuilt in place
- [ ] Lifecycle rules move transcripts to Archive at 90 days and delete them at 372 days, and delete temporary mod copies after 7 days
- [ ] `/transcript link` gives an immediate link in the first 90 days, and after that a link once rehydration finishes, leaving the archived original untouched

**Storage limits and cost alerts**

- [ ] Only the owner's images are counted and saved; images from other members or mods appear in the transcript as links. Sizes are added when the owner posts and removed when the message is deleted, including after downtime
- [ ] The owner is pinged once at 80%, once at 95%, and once at 100%
- [ ] Over the limit, the transcript keeps the oldest images up to the limit and lists the rest as links
- [ ] `/storage increase` reaches mods with Approve and Deny buttons. An approved limit is permanent and survives archiving and restoring
- [ ] An undecided increase request is re-posted daily after 7 days and is never approved automatically
- [ ] The daily cost estimate matches a hand calculation from `CostSnapshot`, and the alert fires once the estimate passes $2
- [ ] The Azure budget emails at 50%, 80% and 100% of actual spend, and at 100% of forecast

**Capacity and operations**

- [ ] A request that would exceed 500 channels is refused, and the alert fires at the threshold
- [ ] A channel deleted by hand is reconciled without the bot crashing
- [ ] A burst of 50 requests finishes without rate-limit errors

**Import**

- [ ] `/import category` stages every channel in the category and finds the owner where there is exactly one per-member override
- [ ] Channels with no owner, several possible owners or a duplicate account name show as unresolved, and block `/import apply`
- [ ] `/import review` changes nothing in Discord
- [ ] After apply, imported channels sit in natural order across the restriction's pages, and empty source categories are deleted
- [ ] Hidden channels are imported as Archived and land in `Archive - {Restriction Name}`
- [ ] A channel idle for over a year isn't archived or deleted before `ProtectedUntilUtc`, and gets every warning and the chance to request its transcript first
- [ ] Channels in adopted categories are staged automatically, and the restriction isn't re-sorted until all of them are imported or moved out

## 14. Open questions

None at the moment.
