using System.Globalization;
using Discord;
using Discord.Interactions;
using OsrsChannelBot.Services;

namespace OsrsChannelBot.Modules;

public sealed class ReasonModal : IModal
{
    public string Title => "Reason";

    [InputLabel("Reason")]
    [ModalTextInput("reason", TextInputStyle.Paragraph, maxLength: 500)]
    public string Reason { get; set; } = "";
}

public sealed class LimitModal : IModal
{
    public string Title => "New storage limit";

    [InputLabel("New limit in GB")]
    [ModalTextInput("limit", maxLength: 10)]
    public string LimitGb { get; set; } = "";
}

/// <summary>Approve / Deny buttons on mod request posts. Only mods can use them.</summary>
[RequireMod]
public sealed class ComponentModule(
    TranscriptRequests transcripts, StorageRequests storage, LookalikeService lookalikes) : BotModule
{
    [ComponentInteraction("tr-approve:*")]
    public async Task TranscriptApprove(string id)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await transcripts.DecideAsync(int.Parse(id, CultureInfo.InvariantCulture), Context.User.Id, true, null));
    }

    [ComponentInteraction("tr-deny:*")]
    public Task TranscriptDeny(string id) => RespondWithModalAsync<ReasonModal>($"tr-deny-modal:{id}");

    [ModalInteraction("tr-deny-modal:*")]
    public async Task TranscriptDenyModal(string id, ReasonModal modal)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await transcripts.DecideAsync(int.Parse(id, CultureInfo.InvariantCulture), Context.User.Id, false, modal.Reason));
    }

    [ComponentInteraction("si-approve:*")]
    public async Task StorageApprove(string id)
    {
        var suggested = await storage.SuggestedLimitAsync(int.Parse(id, CultureInfo.InvariantCulture));
        if (suggested is null) { await ReplyAsync("Unknown request."); return; }
        var gb = (suggested.Value / (double)(1L << 30)).ToString("0.##", CultureInfo.InvariantCulture);
        var modal = new ModalBuilder()
            .WithTitle("New storage limit")
            .WithCustomId($"si-approve-modal:{id}")
            .AddTextInput("New limit in GB", "limit", maxLength: 10, value: gb);
        await RespondWithModalAsync(modal.Build());
    }

    [ModalInteraction("si-approve-modal:*")]
    public async Task StorageApproveModal(string id, LimitModal modal)
    {
        if (!double.TryParse(modal.LimitGb, CultureInfo.InvariantCulture, out var gb) || gb <= 0)
        {
            await ReplyAsync("⚠ Enter a positive number of GB.");
            return;
        }
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await storage.DecideAsync(int.Parse(id, CultureInfo.InvariantCulture), Context.User.Id,
            (long)(gb * (1L << 30)), null));
    }

    [ComponentInteraction("si-deny:*")]
    public Task StorageDeny(string id) => RespondWithModalAsync<ReasonModal>($"si-deny-modal:{id}");

    [ModalInteraction("si-deny-modal:*")]
    public async Task StorageDenyModal(string id, ReasonModal modal)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await storage.DecideAsync(int.Parse(id, CultureInfo.InvariantCulture), Context.User.Id, null, modal.Reason));
    }

    [ComponentInteraction("la-approve:*")]
    public async Task LookalikeApprove(string id)
    {
        await DeferAsync(ephemeral: true);
        await ReplyAsync(await lookalikes.ApproveAsync(ulong.Parse(id, CultureInfo.InvariantCulture), Context.User.Id));
    }

    [ComponentInteraction("la-decline:*")]
    public async Task LookalikeDecline(string id) =>
        await ReplyAsync(await lookalikes.DeclineAsync(ulong.Parse(id, CultureInfo.InvariantCulture), Context.User.Id));
}
