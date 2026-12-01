using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using OsrsChannelBot.Core;

namespace OsrsChannelBot.DiscordApi;

public sealed class DiscordRestException(HttpStatusCode status, string body)
    : Exception($"Discord returned {(int)status}: {body}")
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// Minimal Discord REST client for structural changes. Used instead of Discord.Net for these calls
/// because the bulk position endpoint needs parent_id / lock_permissions, and overwrites need the
/// raw 64-bit permission values (Pin Messages, Bypass Slowmode).
/// </summary>
public sealed class DiscordRest
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly ulong _guildId;
    private readonly ILogger<DiscordRest> _log;
    private readonly ConcurrentDictionary<string, DateTime> _bucketResetAt = new();

    public DiscordRest(HttpClient http, IOptions<BotOptions> options, ILogger<DiscordRest> log)
    {
        _http = http;
        _http.BaseAddress = new Uri("https://discord.com/api/v10/");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", options.Value.Token);
        _guildId = options.Value.GuildId;
        _log = log;
    }

    public async Task<List<GuildChannel>> GetGuildChannelsAsync(CancellationToken ct = default)
    {
        var dtos = await SendAsync<List<ChannelDto>>(HttpMethod.Get, $"guilds/{_guildId}/channels", null, $"GET guilds/channels", ct);
        return dtos!.Select(ToModel).ToList();
    }

    public async Task<GuildChannel> CreateChannelAsync(
        string name, int type, ulong? parentId, IEnumerable<OverwriteSpec> overwrites, CancellationToken ct = default)
    {
        var body = new
        {
            name,
            type,
            parent_id = parentId?.ToString(CultureInfo.InvariantCulture),
            permission_overwrites = overwrites.Select(ToDto).ToList(),
        };
        var dto = await SendAsync<ChannelDto>(HttpMethod.Post, $"guilds/{_guildId}/channels", body, "POST guilds/channels", ct);
        return ToModel(dto!);
    }

    public async Task ModifyChannelAsync(
        ulong channelId, string? name = null, IEnumerable<OverwriteSpec>? overwrites = null, CancellationToken ct = default)
    {
        var body = new Dictionary<string, object>();
        if (name is not null) body["name"] = name;
        if (overwrites is not null) body["permission_overwrites"] = overwrites.Select(ToDto).ToList();
        if (body.Count == 0) return;
        await SendAsync<JsonElement>(HttpMethod.Patch, $"channels/{channelId}", body, $"PATCH channels/{channelId}", ct);
    }

    public record PositionUpdate(ulong Id, int? Position, ulong? ParentId, bool? LockPermissions);

    /// <summary>One bulk call (PATCH /guilds/{id}/channels). Throws <see cref="DiscordRestException"/> on rejection.</summary>
    public async Task UpdatePositionsAsync(IEnumerable<PositionUpdate> updates, CancellationToken ct = default)
    {
        var body = updates.Select(u => new
        {
            id = u.Id.ToString(CultureInfo.InvariantCulture),
            position = u.Position,
            parent_id = u.ParentId?.ToString(CultureInfo.InvariantCulture),
            lock_permissions = u.LockPermissions,
        }).ToList();
        if (body.Count == 0) return;
        await SendAsync<JsonElement>(HttpMethod.Patch, $"guilds/{_guildId}/channels", body, "PATCH guilds/channels", ct);
    }

    public async Task DeleteChannelAsync(ulong channelId, CancellationToken ct = default)
    {
        try
        {
            await SendAsync<JsonElement>(HttpMethod.Delete, $"channels/{channelId}", null, $"DELETE channels/{channelId}", ct);
        }
        catch (DiscordRestException e) when (e.Status is HttpStatusCode.NotFound)
        {
            // Already gone.
        }
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, string bucket, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (_bucketResetAt.TryGetValue(bucket, out var resetAt) && resetAt > DateTime.UtcNow)
                await Task.Delay(resetAt - DateTime.UtcNow, ct);

            using var req = new HttpRequestMessage(method, path);
            if (body is not null) req.Content = JsonContent.Create(body, options: Json);
            using var res = await _http.SendAsync(req, ct);

            if (res.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) && rem.First() == "0"
                && res.Headers.TryGetValues("X-RateLimit-Reset-After", out var after)
                && double.TryParse(after.First(), CultureInfo.InvariantCulture, out var secs))
                _bucketResetAt[bucket] = DateTime.UtcNow.AddSeconds(secs);

            if (res.StatusCode is HttpStatusCode.TooManyRequests && attempt < 8)
            {
                var retry = 1.0;
                try
                {
                    var payload = await res.Content.ReadFromJsonAsync<JsonElement>(ct);
                    if (payload.TryGetProperty("retry_after", out var ra)) retry = ra.GetDouble();
                }
                catch (JsonException) { }
                _log.LogWarning("Rate limited on {Bucket}; retrying in {Seconds}s", bucket, retry);
                await Task.Delay(TimeSpan.FromSeconds(retry + 0.05), ct);
                continue;
            }
            if ((int)res.StatusCode >= 500 && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), ct);
                continue;
            }
            if (!res.IsSuccessStatusCode)
                throw new DiscordRestException(res.StatusCode, await res.Content.ReadAsStringAsync(ct));
            if (res.StatusCode is HttpStatusCode.NoContent || typeof(T) == typeof(JsonElement)) return default;
            return await res.Content.ReadFromJsonAsync<T>(Json, ct);
        }
    }

    private static GuildChannel ToModel(ChannelDto d) => new(
        ulong.Parse(d.Id, CultureInfo.InvariantCulture),
        d.Type,
        d.Name ?? "",
        d.Position,
        d.ParentId is { } p ? ulong.Parse(p, CultureInfo.InvariantCulture) : null,
        (d.PermissionOverwrites ?? []).Select(o => new OverwriteSpec(
            ulong.Parse(o.Id, CultureInfo.InvariantCulture),
            (OverwriteType)o.Type,
            ulong.Parse(o.Allow, CultureInfo.InvariantCulture),
            ulong.Parse(o.Deny, CultureInfo.InvariantCulture))).ToList());

    private static OverwriteDto ToDto(OverwriteSpec o) => new()
    {
        Id = o.Id.ToString(CultureInfo.InvariantCulture),
        Type = (int)o.Type,
        Allow = o.Allow.ToString(CultureInfo.InvariantCulture),
        Deny = o.Deny.ToString(CultureInfo.InvariantCulture),
    };

    private sealed class ChannelDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("type")] public int Type { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("position")] public int Position { get; set; }
        [JsonPropertyName("parent_id")] public string? ParentId { get; set; }
        [JsonPropertyName("permission_overwrites")] public List<OverwriteDto>? PermissionOverwrites { get; set; }
    }

    private sealed class OverwriteDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("type")] public int Type { get; set; }
        [JsonPropertyName("allow")] public string Allow { get; set; } = "0";
        [JsonPropertyName("deny")] public string Deny { get; set; } = "0";
    }
}
