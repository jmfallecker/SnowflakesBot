# Setup guide

Everything that has to be done by hand to run the OSRS Account Channel Bot: the Discord application,
the server, Azure storage, secrets, configuration, hosting and backups. There's a separate section on
setting up a throwaway test server.

Work through the sections in order the first time. Each one says what the bot needs from it.

- [1. Discord application](#1-discord-application)
- [2. Discord server](#2-discord-server)
- [3. Azure storage](#3-azure-storage)
- [4. Azure budget](#4-azure-budget)
- [5. Secrets](#5-secrets)
- [6. Configuration](#6-configuration)
- [7. Hosting](#7-hosting)
- [8. Backups](#8-backups)
- [9. Going live](#9-going-live)
- [10. Test server](#10-test-server)
- [11. Updating, rotating and troubleshooting](#11-updating-rotating-and-troubleshooting)

---

## 1. Discord application

Done once, in the [Discord Developer Portal](https://discord.com/developers/applications).

1. **New Application.** Give it a name. Note the **Application ID** on the General Information page.
2. **Bot tab:**
   - Click **Reset Token** and copy the token. It's shown once. Treat it like a password (see [Secrets](#5-secrets)).
   - Turn **Public Bot** off, so only you can invite it.
   - Under **Privileged Gateway Intents**, turn **Message Content Intent** on. The bot needs it to put message
     text into transcripts. Leave Presence and Server Members off; they aren't used.
3. **Invite the bot** with this URL, putting your Application ID in place of `APP_ID`:

   ```
   https://discord.com/oauth2/authorize?client_id=APP_ID&scope=bot%20applications.commands&permissions=6755399709600784
   ```

   `6755399709600784` grants exactly the permissions the spec requires (§2):

   | Permission | Why |
   | --- | --- |
   | Manage Channels | Create, move, rename and delete account channels and categories |
   | Manage Roles | Set permission overrides on channels |
   | View Channels, Read Message History | Track owner activity and build transcripts |
   | Send Messages, Attach Files | Warnings, alerts, reports |
   | Manage Messages, Pin Messages, Bypass Slowmode | The bot can only grant owners permissions it holds itself |

   The `applications.commands` scope lets the bot register its slash commands.

## 2. Discord server

Turn on **Developer Mode** in Discord (User Settings → Advanced) so you can right-click anything and
**Copy ID**. Every value the bot is configured with is an ID, never a name, so renaming things later is safe.

### Roles

1. **Moderator role(s).** Anyone with one of these can use the mod commands, use the Approve/Deny buttons,
   and see every archive category. Note each role's ID.
2. **Role order.** In Server Settings → Roles, drag the bot's role **above** the moderator roles and every
   role it will override on channels.
3. Check the bot's role has all the permissions from the invite. If someone edited it, Pin Messages and
   Bypass Slowmode are the easiest to miss.

### Channels

Create these in an **ordinary (unmanaged) category**, never one the bot manages:

| Channel | Who can see it | Config key |
| --- | --- | --- |
| Request channel, where members run `/request` | Members | `RequestChannelId` |
| Audit log, for every change the bot makes plus alerts that ping mods | Mods only | `AuditLogChannelId` |
| Transcript log, with a summary of each verified transcript before deletion | Mods only | `TranscriptLogChannelId` |
| Mod requests, for transcript and storage requests with Approve/Deny buttons | Mods only | `ModRequestChannelId` |

The bot needs View, Send Messages and Attach Files in all four. Members need **Use Application Commands**
in the request channel.

### Anchor (optional)

The bot keeps all its categories in one block. By default the block sits at the bottom of the channel list.
To put it somewhere else, pick an existing category to sit just **above** the block. After the bot is running,
run `/layout anchor set category:<it>`. You can also set `ManagedBlockAnchorCategoryId` in config before the first start.

### Existing account categories

If the server already has categories like "Skill Restricted" or "Skill Restricted (2)", leave them alone
for now. They're adopted after the bot starts (see [Going live](#9-going-live)). Until then the bot reports
them as "lookalikes" in the audit log, which is expected.

## 3. Azure storage

Transcripts are kept in Azure Blob Storage. Without it the bot runs, but it **won't delete any channel**,
because deletion needs a verified transcript.

Every setting below is chosen for the lowest storage cost (spec §9, "Lowest-cost storage settings").

### Create the account

Using the [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli). Pick a globally unique
account name (lowercase letters and digits, 3–24 characters).

```sh
az login
az group create --name rg-osrs-bot --location eastus

az storage account create \
  --name <account> --resource-group rg-osrs-bot --location eastus \
  --kind StorageV2 --sku Standard_LRS --access-tier Hot \
  --min-tls-version TLS1_2 --allow-blob-public-access false
```

- **Region:** East US or West US 2, ideally the same region as the bot's host. East US 2 charges about
  double for the Archive tier.
- **LRS** is the cheapest redundancy. Losing a rarely-read transcript to a datacenter failure is an accepted risk.
- Don't disable **storage account key access**. The bot signs its time-limited transcript links (SAS links) with the account key.

### Turn off features that keep extra copies

```sh
az storage account blob-service-properties update \
  --account-name <account> --resource-group rg-osrs-bot \
  --enable-versioning false --enable-change-feed false --enable-restore-policy false \
  --enable-delete-retention false --enable-container-delete-retention false
```

### Lifecycle rules

These move transcripts to the Archive tier at 90 days, delete them at 372 days, and delete temporary
readable copies after 7 days. The bot has no code for any of this; Azure does it.

```sh
az storage account management-policy create \
  --account-name <account> --resource-group rg-osrs-bot \
  --policy @deploy/azure-lifecycle-policy.json
```

### Containers

You don't need to create them. On startup the bot creates two **private** containers if they're missing:
`transcripts` and `transcript-rehydrated`.

### Connection string

```sh
az storage account show-connection-string --name <account> --resource-group rg-osrs-bot -o tsv
```

This is a secret. It goes in `Bot:BlobConnectionString` (see [Secrets](#5-secrets)).

## 4. Azure budget

A backstop alert in case costs run away. Budgets only email you; they never stop spending.

In the Azure Portal: **Cost Management → Budgets → Add**.

- Scope: the `rg-osrs-bot` resource group
- Amount: **$5**, reset monthly
- Alerts: **50%, 80% and 100% of actual** cost, and **100% of forecasted** cost, emailed to you

The bot also posts its own cost estimate to the audit log once it passes `CostAlertUsd` ($2), and again
each time it doubles. `/audit` shows the current figure.

## 5. Secrets

There are two secrets. Never commit them or paste them into chat.

| Secret | Config key | Where it comes from |
| --- | --- | --- |
| Bot token | `Bot:Token` | Developer Portal → Bot → Reset Token |
| Storage connection string | `Bot:BlobConnectionString` | `az storage account show-connection-string` |

`appsettings.json` keeps both empty on purpose. Supply them one of these ways:

**Local development (`dotnet run`)** uses .NET user-secrets, stored in your user profile outside the repo.
They're only loaded in the Development environment, which `dotnet run` uses.

```sh
dotnet user-secrets set Bot:Token "<token>" --project src/OsrsChannelBot
dotnet user-secrets set Bot:BlobConnectionString "<connection string>" --project src/OsrsChannelBot
```

**Docker** uses an env file kept outside the repo and readable only by you:

```sh
# /srv/osrs-bot/bot.env   (chmod 600)
Bot__Token=<token>
Bot__BlobConnectionString=<connection string>
```

In environment variables a double underscore `__` stands for the `:` in a config key. `.env` and
`appsettings.Local.json` are already in `.gitignore` in case you keep one in the repo folder by mistake.

If a secret leaks, see [Rotating secrets](#rotating-secrets).

## 6. Configuration

Settings that aren't secret can go in `src/OsrsChannelBot/appsettings.json` or in environment variables.
Environment variables win. All keys sit under `Bot`.

### Required

| Key | Example (env var form) |
| --- | --- |
| `GuildId` | `Bot__GuildId=123456789012345678` |
| `ModeratorRoleIds` | `Bot__ModeratorRoleIds__0=…`, `Bot__ModeratorRoleIds__1=…` |
| `RequestChannelId` | `Bot__RequestChannelId=…` |
| `AuditLogChannelId` | `Bot__AuditLogChannelId=…` |
| `TranscriptLogChannelId` | `Bot__TranscriptLogChannelId=…` |
| `ModRequestChannelId` | `Bot__ModRequestChannelId=…` |

### Worth knowing

| Key | Default | Notes |
| --- | --- | --- |
| `LifecycleDryRun` | `true` | While true, the daily job only logs what it *would* warn, archive, export or delete. Set to `false` when you go live |
| `DailyRunAtUtc` | `04:00:00` | Time of day (UTC) the daily job runs |
| `ModTimeZone` | `UTC` | Time zone for dates mods type into `/channel exempt until:`. Use an IANA name such as `America/New_York` (the Docker image runs Linux) |
| `DatabasePath` | `data/bot.db` | SQLite file. In Docker this is `/app/data/bot.db` |
| `WorkDirectory` | `data/work` | Scratch space for building transcripts. Needs room for one channel's images (up to its storage limit) |
| `MaxServerChannels` | `500` | Discord's cap. Only lower it for testing |

Durations use the `days.hours:minutes:seconds` format, for example `60.00:00:00` for 60 days or
`00:10:00` for 10 minutes. Every other setting from spec §3 is in `appsettings.json` with its default.

Settings are read at startup. **Restart the bot after changing any of them.**

## 7. Hosting

The bot is one always-on process with a persistent local disk for SQLite. It only makes outbound
connections (Discord's gateway and REST API, plus Azure), so **no inbound ports** are needed.

| Option | Approx. cost | Verdict |
| --- | --- | --- |
| A Docker host you already run | ~$0 | Fine. Messages posted while it's down are caught up after a restart |
| **Azure B1s VM** (1 vCPU, 1 GB), Linux | ~$9–14/month | **Recommended on Azure** |
| Azure B1ls VM (0.5 GB) | ~$5–10/month | Tight on memory for .NET + Docker |
| Azure Container Apps | ~$5–16/month | **Avoid.** SQLite locking over Azure Files (SMB) is unreliable |

Whatever the host, keep `/app/data` on a **local disk**, never a network share.

### Azure VM

1. Create an **Ubuntu 24.04 LTS** VM, size **B1s**, in the same region as the storage account.
   Use SSH key authentication. In the network security group, allow inbound **SSH from your IP only**
   and nothing else.
2. Install Docker and Git:
   ```sh
   sudo apt update && sudo apt install -y docker.io git
   sudo usermod -aG docker $USER   # log out and back in
   ```
3. Get the code and build the image:
   ```sh
   sudo mkdir -p /srv/osrs-bot/data && sudo chown -R $USER /srv/osrs-bot
   git clone https://github.com/jmfallecker/SnowflakesBot.git /srv/osrs-bot/src
   cd /srv/osrs-bot/src && docker build -t osrs-channel-bot .
   ```
4. Create `/srv/osrs-bot/bot.env` with the secrets **and** the required config
   (`chmod 600 /srv/osrs-bot/bot.env`):
   ```sh
   Bot__Token=…
   Bot__BlobConnectionString=…
   Bot__GuildId=…
   Bot__ModeratorRoleIds__0=…
   Bot__RequestChannelId=…
   Bot__AuditLogChannelId=…
   Bot__TranscriptLogChannelId=…
   Bot__ModRequestChannelId=…
   ```
5. Run it:
   ```sh
   docker run -d --name osrs-bot --restart unless-stopped \
     --env-file /srv/osrs-bot/bot.env \
     -v /srv/osrs-bot/data:/app/data \
     osrs-channel-bot
   docker logs -f osrs-bot     # look for "Bot ready in guild …"
   ```

The container image itself must be built for Linux. The steps above already do that.

### Existing Docker host

Same as steps 3–5. Point the `-v` mount at a local folder that gets backed up.

## 8. Backups

The SQLite database is the **only** record of who owns which channel, idle clocks, warnings, requests and
storage limits. Discord doesn't hold that information, so losing the file means losing ownership.

Back it up daily. `sqlite3 .backup` is safe while the bot is running:

```sh
sudo apt install -y sqlite3
# /etc/cron.daily/osrs-bot-backup   (chmod +x)
#!/bin/sh
sqlite3 /srv/osrs-bot/data/bot.db ".backup /srv/osrs-bot/backup-$(date +%F).db"
find /srv/osrs-bot -name 'backup-*.db' -mtime +14 -delete
```

For an off-machine copy, upload the backup to a separate private container in the same storage account
(for example `backups`, Cool tier), or copy it to another machine you control.

## 9. Going live

1. **Start with the dry run on** (`LifecycleDryRun=true`, the default) and check the logs for
   `Bot ready in guild …`. The slash commands appear in the server within a minute.
2. **Adopt existing categories.** For each restriction category that already exists, run
   `/restriction add category:<Skill Restricted>`. This also adopts its `(2)`, `(3)` and `Archive - …` pages and
   stages their channels for import.
3. **Review the import** with `/import review`. Fix any channel flagged as unresolved (no owner, several
   possible owners, duplicate account name) with
   `/import channel channel:<c> restriction:<r> owner:<member>`, or skip it with `/import skip`.
4. **Apply** with `/import apply`. Channels sort into place, and imported channels are protected from
   archiving or deletion for 30 days (`ImportGrace`).
5. **Check** with `/audit`: capacity, category fill, mismatches and anything due soon.
6. **Watch the dry run** for a few days. Each day the audit log shows `Dry run: would …` entries. When they
   look right, set `LifecycleDryRun=false` and restart.

## 10. Test server

Use a throwaway server and, ideally, a **separate bot application** with its own token, so a test can
never touch the real server.

### What's needed

- **A test bot.** Repeat [section 1](#1-discord-application) with a second application, invited only to the test server.
- **The test server:** a Moderator role, the four channels from [section 2](#channels), and optionally a
  few pre-made categories like `Skill Restricted` and `Archive - Skill Restricted` with channels in them. Give
  each channel one member permission override for the person who owns it, to test adoption and import.
- **At least two human Discord accounts** besides the bot: one channel owner and one other member,
  with one of them holding the Moderator role. Slash commands and buttons only work from real user accounts,
  so a person has to run them.
- **Storage**, one of:
  - A throwaway Azure storage account, set up as in [section 3](#3-azure-storage). This is the only way to test
    the Archive tier and rehydration.
  - **Azurite**, Microsoft's local storage emulator. It's enough for export, verify and links, and needs no Azure account:
    ```sh
    docker run -d -p 10000:10000 mcr.microsoft.com/azure-storage/azurite \
      azurite-blob --blobHost 0.0.0.0 --skipApiVersionCheck
    dotnet user-secrets set Bot:BlobConnectionString "UseDevelopmentStorage=true" --project src/OsrsChannelBot
    ```
    If Azurite rejects the Cold tier, also set `TranscriptInitialTier` to `Hot` for the test.

### Test configuration

Put these settings in `src/OsrsChannelBot/appsettings.Development.json`, which `dotnet run` loads. They shrink
months into minutes and pages into a few channels:

```json
{
  "Bot": {
    "GuildId": 0,
    "ModeratorRoleIds": [ 0 ],
    "RequestChannelId": 0,
    "AuditLogChannelId": 0,
    "TranscriptLogChannelId": 0,
    "ModRequestChannelId": 0,

    "LifecycleDryRun": false,
    "PageSize": 3,
    "MaxServerChannels": 40,
    "ArchiveAfter": "00:10:00",
    "ArchiveWarnings": [ "00:05:00", "00:02:00" ],
    "DeleteAfter": "00:40:00",
    "DeleteWarnings": [ "00:10:00", "00:05:00" ],
    "TranscriptPreviewLead": "00:05:00",
    "ImportGrace": "00:05:00",
    "OwnerRequestWindow": "00:30:00",
    "TranscriptRequestReviewWindow": "00:05:00",
    "StorageDefaultLimitBytes": 5242880
  }
}
```

- `PageSize: 3` exercises paging, overflow pages and the reordering behaviour with a handful of channels
  instead of 51.
- `MaxServerChannels: 40` makes the capacity alert and the "server is full" refusal reachable.
- `StorageDefaultLimitBytes` of 5 MB makes the 80%, 95% and 100% storage warnings reachable with a few screenshots.

Then run it locally with the test bot's token in user-secrets:

```sh
dotnet run --project src/OsrsChannelBot
```

### Known gap: the daily job

Archive, warnings, export and delete only run in the **daily job**, once a day at `DailyRunAtUtc`. There's
no command to trigger it yet. Until there is, set `DailyRunAtUtc` a few minutes ahead of the current
UTC time and restart the bot to get one run. A mod-only trigger for test servers is a planned addition.
The hourly job (auto-approving transcript requests, rehydration checks) runs within 10 minutes of startup
and every hour after that.

### What to check

The verification checklist in the spec (§13) is the test plan. The unit tests already cover sorting,
paging, the one-at-a-time fallback, naming, permissions and lifecycle dates. On the test server, focus on
what only real Discord and Azure can show: permission overrides as members actually see them, the bulk
position update, gateway events for manual changes, catch-up after a restart, and transcript upload,
verify and links.

## 11. Updating, rotating and troubleshooting

### Updating the bot

```sh
cd /srv/osrs-bot/src && git pull
docker build -t osrs-channel-bot .
docker stop osrs-bot && docker rm osrs-bot
# same docker run command as in section 7
```

The bot creates its database tables on first start. It **doesn't migrate an existing database**:
if an update changes the data model, the release has to include migration steps. Back up `bot.db` before
every update.

### Rotating secrets

- **Bot token:** Developer Portal → Bot → Reset Token. Update `bot.env` (or user-secrets) and restart.
  The old token stops working immediately.
- **Storage key:** the account has two keys. Regenerate the one you're **not** using
  (`az storage account keys renew --key key2 …`), put the new connection string in `bot.env`, restart, then
  regenerate the other key. Transcript links already sent stop working once the key that signed them is
  regenerated.

### Troubleshooting

| Symptom | Likely cause |
| --- | --- |
| Logs show `401: Unauthorized` at startup | Wrong or reset bot token |
| Startup fails with `Bot:GuildId is required.` or `Bot:Token is required.` | Required config missing. With Docker, check the env file name and the `__` separators |
| Slash commands don't appear | The bot wasn't invited with the `applications.commands` scope, or `GuildId` is wrong |
| Transcripts have no message text | Message Content intent is off in the Developer Portal |
| `Missing Permissions` errors when moving channels or setting overrides | The bot's role is too low in the role list, or lacks Manage Roles, Pin Messages or Bypass Slowmode |
| Deletions never happen; audit log says export or verification failed | `BlobConnectionString` missing or wrong, or storage account key access is disabled |
| Existing categories reported as "lookalikes" | Expected until they're adopted with `/restriction add category:` |
| Nothing is archived or deleted | `LifecycleDryRun` is still `true` |
