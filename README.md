# OSRS Account Channel Bot

Implements `OSRS Account Channel Bot — Spec.md`: per-account channels paged across restriction
categories, natural-order layout, archive/delete lifecycle with verified transcripts in Azure Blob,
imports, lookalike detection and mod tooling.

## Layout

| Path | What |
| --- | --- |
| `src/OsrsChannelBot/Core` | Pure logic: natural comparer, category naming, permission sets, layout planner, safe move order, lifecycle dates |
| `src/OsrsChannelBot/Services` | Queue, reconciler, channel ops, activity tracking, lifecycle, transcripts, requests, import, lookalikes, cost |
| `src/OsrsChannelBot/DiscordApi` | Raw REST client for structural calls (bulk positions with `parent_id`/`lock_permissions`, 64-bit overwrites) |
| `src/OsrsChannelBot/Modules` | Slash commands, buttons, modals |
| `tests/OsrsChannelBot.Tests` | Sorting, layout (simulated guild), fallback capacity, naming, permissions, lifecycle, schema, command surface |
| `deploy/azure-lifecycle-policy.json` | Blob lifecycle rules (Archive at 90 days, delete at 372, rehydrated copies after 7) |

## Setup

**Full manual setup guide: [docs/SETUP.md](docs/SETUP.md)** covers the Discord app and server, Azure storage
and budget, secrets, configuration, hosting, backups, going live and the test server. The summary below
is a quick reference.

1. **Discord app:** enable the Message Content intent. Invite with Manage Channels, Manage Roles, View Channels,
   Read Message History, Send Messages, Attach Files, Manage Messages, Pin Messages, Bypass Slowmode, and the
   `applications.commands` scope. Put the bot's role above every role it overrides.
2. **Azure Storage:** StorageV2, LRS, East US (or West US 2); versioning, soft delete, change feed and
   point-in-time restore off. Apply the lifecycle policy:
   `az storage account management-policy create --account-name <acct> -g <rg> --policy @deploy/azure-lifecycle-policy.json`.
   Create the $5 Cost Management budget (50/80/100% actual, 100% forecast) on the resource group.
3. **Config:** set `Bot:*` in `appsettings.json` or environment variables (`Bot__Token`, `Bot__GuildId`,
   `Bot__BlobConnectionString`, `Bot__ModeratorRoleIds__0`, …). Channel and role values are IDs.
4. **Run:**
   ```sh
   docker build -t osrs-channel-bot .
   docker run -d --restart unless-stopped -v osrs-bot-data:/app/data \
     -e Bot__Token=... -e Bot__GuildId=... -e Bot__BlobConnectionString=... osrs-channel-bot
   ```
   Keep `/app/data` on a local disk (not an SMB/Azure Files share): it holds the SQLite database.

## Rollout (spec §12)

- `LifecycleDryRun` defaults to **true**: the daily job posts "Dry run: would archive/warn/delete" audit entries
  instead of acting. Turn it off once the output looks right.
- On first start the five restrictions are seeded with no categories. Adopt the existing categories with
  `/restriction add category:<Skill Restricted>` (repeat per restriction), check `/import review`, then `/import apply`.
  Until then, existing categories show up as lookalikes in the audit channel.
- The bot starts reconciling layout as soon as it's connected; restrictions with staged imports aren't re-sorted
  until the import is applied.

## Where this goes beyond the spec

- **Delete date floor:** an archived channel is never deleted sooner than the longest delete lead (30 days) after
  it was archived. Without it, a long-idle import would be archived and deleted on the same day, missing the
  delete warnings and transcript window §11 promises.
- **Bot overwrite:** every account channel and archive category gets a member overwrite for the bot
  (View/Send/Read History), so hidden archived channels and closed channels stay readable and postable for it.
- **Transcript links** point to a small viewer page written to `transcript-rehydrated/links/` whose images use
  per-blob SAS URLs. A single SAS on `transcript.html` wouldn't authorise its relative image paths. The viewer is
  removed by the 7-day lifecycle rule.
- **Embedded images** (link previews) have no size reported by Discord, so they're tracked at 0 bytes and only
  counted against the limit at export.
- **Owner post while Deleting** restores the channel, like a post while Archived.
- `TranscriptRequest.LinkUrl`, `StorageIncreaseRequest.LastRepostedUtc`, `RehydrationRequest.DestinationPrefix`/
  `TranscriptRequestId`, `CostSnapshot.UploadedBytes`, `ImportItem.FlagDetail` and a `BotSetting` key/value table
  are added to the §4 model.
- Schema is created with `EnsureCreated`; there are no EF migrations yet.
