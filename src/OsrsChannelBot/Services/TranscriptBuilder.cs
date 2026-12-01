using System.IO.Compression;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Discord;
using Microsoft.Extensions.Options;
using OsrsChannelBot.Data;

namespace OsrsChannelBot.Services;

public sealed record OwnerImage(ulong AttachmentId, long Bytes, string Url, string FileName);

public static class MessageHistory
{
    /// <summary>Messages after <paramref name="afterId"/>, oldest first.</summary>
    public static async IAsyncEnumerable<IMessage> ReadAfterAsync(
        IMessageChannel channel, ulong afterId, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var cursor = afterId;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = (await channel.GetMessagesAsync(cursor, Direction.After, 100, CacheMode.AllowDownload).FlattenAsync())
                .OrderBy(m => m.Id).ToList();
            foreach (var m in batch) yield return m;
            if (batch.Count < 100) yield break;
            cursor = batch[^1].Id;
        }
    }

    public static bool IsImage(string? contentType, string? fileName) =>
        contentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
        || (contentType is null && fileName is not null &&
            Path.GetExtension(fileName).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp");

    /// <summary>
    /// Images in a message that count toward storage: image attachments (at the size Discord reports)
    /// and embedded images. Embed images have no reported size, so they're tracked at 0 bytes and
    /// their real size is only known at export. Embed entries use their index as the attachment ID.
    /// </summary>
    public static IEnumerable<OwnerImage> Images(IMessage m)
    {
        foreach (var a in m.Attachments)
            if (IsImage(a.ContentType, a.Filename))
                yield return new OwnerImage(a.Id, a.Size, a.Url, a.Filename);
        int i = 0;
        foreach (var e in m.Embeds)
        {
            var url = e.Image?.ProxyUrl ?? e.Image?.Url
                      ?? (e.Type is EmbedType.Image ? e.Thumbnail?.ProxyUrl ?? e.Thumbnail?.Url : null);
            if (url is not null)
                yield return new OwnerImage((ulong)i, 0, url, Path.GetFileName(new Uri(url).AbsolutePath));
            i++;
        }
    }
}

public sealed record Bundle(string WorkDir, List<BundleFile> Files, ulong LastMessageId, int ImagesOverLimit, long TotalBytes);

/// <summary>Builds the transcript bundle (spec §9 Transcript export steps 1-5).</summary>
public sealed class TranscriptBuilder(IHttpClientFactory httpFactory, IOptions<BotOptions> options, ILogger<TranscriptBuilder> log)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record TAttachment(string FileName, long Size, string? Path, string? Url);
    private sealed record TEmbed(string? Title, string? Description, string? Url, string? Image, bool ImageStored);

    public async Task<Bundle> BuildAsync(IMessageChannel channel, AccountChannel ac, CancellationToken ct)
    {
        var o = options.Value;
        var work = Path.GetFullPath(Path.Combine(o.WorkDirectory, ac.DiscordId.ToString()));
        if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(Path.Combine(work, "images"));

        var http = httpFactory.CreateClient("images");
        long limit = o.LimitFor(ac.StorageLimitBytes);
        long stored = 0;
        int overLimit = 0;
        ulong lastId = 0;
        var images = new Dictionary<string, (string Path, long Bytes, string OriginalName)>(); // by sha256
        var messages = new List<object>();
        var html = new StringBuilder();
        AppendHtmlHeader(html, channel.Name, ac);

        await foreach (var m in MessageHistory.ReadAfterAsync(channel, 0, ct))
        {
            lastId = m.Id;
            bool byOwner = m.Author.Id == ac.OwnerUserId;
            var ownerImages = byOwner ? MessageHistory.Images(m).ToList() : [];
            var attachments = new List<TAttachment>();

            foreach (var a in m.Attachments)
            {
                var img = ownerImages.FirstOrDefault(i => i.AttachmentId == a.Id);
                string? path = img is null ? null : await TryStoreAsync(img.Url, img.Bytes, img.FileName);
                attachments.Add(new TAttachment(a.Filename, a.Size, path, path is null ? a.Url : null));
            }
            var embeds = new List<TEmbed>();
            int idx = 0;
            foreach (var e in m.Embeds)
            {
                var img = ownerImages.FirstOrDefault(i => i.Bytes == 0 && i.AttachmentId == (ulong)idx++);
                string? path = img is null ? null : await TryStoreAsync(img.Url, null, img.FileName);
                embeds.Add(new TEmbed(e.Title, e.Description, e.Url, path ?? e.Image?.Url ?? e.Thumbnail?.Url, path is not null));
            }

            var reply = (m as IUserMessage)?.ReferencedMessage?.Id ?? m.Reference?.MessageId.GetValueOrDefault();
            messages.Add(new
            {
                id = m.Id.ToString(), authorId = m.Author.Id.ToString(), authorName = m.Author.Username,
                timeUtc = m.Timestamp.UtcDateTime, content = m.Content, replyTo = reply?.ToString(), embeds, attachments,
            });
            AppendHtmlMessage(html, m, reply, attachments, embeds);
        }

        if (overLimit > 0)
            html.Append($"<p class=note>{overLimit} images were over this channel's storage limit and are listed as links only.</p>");
        html.Append("</body></html>");

        var files = new List<BundleFile>();
        var jsonDoc = new
        {
            channelId = ac.DiscordId.ToString(), channelName = channel.Name, account = ac.AccountName,
            ownerId = ac.OwnerUserId.ToString(), exportedUtc = DateTime.UtcNow, imagesOverLimit = overLimit, messages,
        };
        files.Add(await WriteGzipAsync(work, "transcript.json", "application/json", JsonSerializer.Serialize(jsonDoc, Json)));
        files.Add(await WriteGzipAsync(work, "transcript.html", "text/html; charset=utf-8", html.ToString()));
        foreach (var (sha, img) in images)
            files.Add(await DescribeAsync(work, img.Path, ContentTypeFor(img.Path), null));

        var manifest = new
        {
            channelId = ac.DiscordId.ToString(), lastMessageId = lastId.ToString(), imagesOverLimit = overLimit,
            files = files.Select(f => new
            {
                path = f.Path, bytes = f.Bytes, md5 = Convert.ToBase64String(f.Md5),
                originalName = images.Values.FirstOrDefault(i => i.Path == f.Path).OriginalName,
                sha256 = images.FirstOrDefault(kv => kv.Value.Path == f.Path).Key,
            }),
        };
        var manifestPath = Path.Combine(work, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest, Json), ct);
        files.Add(await DescribeAsync(work, "manifest.json", "application/json", null));

        log.LogInformation("Built transcript for {Channel}: {Messages} messages, {Images} images ({Over} over limit)",
            ac.DiscordId, messages.Count, images.Count, overLimit);
        return new Bundle(work, files, lastId, overLimit, files.Sum(f => f.Bytes));

        // Downloads an image right away (Discord URLs expire), storing each unique image once by SHA-256.
        async Task<string?> TryStoreAsync(string url, long? reportedBytes, string fileName)
        {
            if (reportedBytes is { } rb && stored + rb > limit) { overLimit++; return null; }
            var tmp = Path.Combine(work, "images", Guid.NewGuid().ToString("N"));
            try
            {
                using var res = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!res.IsSuccessStatusCode) return null;
                await using (var src = await res.Content.ReadAsStreamAsync(ct))
                await using (var dst = File.Create(tmp))
                    await src.CopyToAsync(dst, ct);

                string sha;
                await using (var fs = File.OpenRead(tmp)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct));
                if (images.TryGetValue(sha, out var existing)) { File.Delete(tmp); return existing.Path; }

                long size = new FileInfo(tmp).Length;
                if (stored + size > limit) { File.Delete(tmp); overLimit++; return null; }
                var ext = Path.GetExtension(fileName).ToLowerInvariant();
                if (ext.Length is 0 or > 6) ext = ".bin";
                var rel = $"images/{sha}{ext}";
                File.Move(tmp, Path.Combine(work, rel), overwrite: true);
                images[sha] = (rel, size, fileName);
                stored += size;
                return rel;
            }
            catch (HttpRequestException e)
            {
                log.LogWarning(e, "Couldn't download image {Url}", url);
                if (File.Exists(tmp)) File.Delete(tmp);
                return null;
            }
        }
    }

    private static async Task<BundleFile> WriteGzipAsync(string work, string rel, string contentType, string text)
    {
        var path = Path.Combine(work, rel);
        await using (var fs = File.Create(path))
        await using (var gz = new GZipStream(fs, CompressionLevel.SmallestSize))
            await gz.WriteAsync(Encoding.UTF8.GetBytes(text));
        return await DescribeAsync(work, rel, contentType, "gzip");
    }

    private static async Task<BundleFile> DescribeAsync(string work, string rel, string contentType, string? encoding)
    {
        var path = Path.Combine(work, rel);
        await using var fs = File.OpenRead(path);
        var md5 = await MD5.HashDataAsync(fs);
        return new BundleFile(rel, path, contentType, encoding, fs.Length, md5);
    }

    private static string ContentTypeFor(string path) => Path.GetExtension(path) switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "application/octet-stream",
    };

    private static void AppendHtmlHeader(StringBuilder sb, string channelName, AccountChannel ac)
    {
        sb.Append("<!doctype html><html><head><meta charset=utf-8><meta name=viewport content=\"width=device-width\">");
        sb.Append($"<title>#{H(channelName)} transcript</title><style>");
        sb.Append("body{font:15px/1.45 system-ui,sans-serif;max-width:860px;margin:0 auto;padding:16px;background:#fff;color:#1d1d1f}");
        sb.Append("@media(prefers-color-scheme:dark){body{background:#1e1f22;color:#e3e5e8}a{color:#8ab4f8}}");
        sb.Append(".m{padding:6px 0;border-bottom:1px solid #8882}.a{font-weight:600}.t{opacity:.6;font-size:12px;margin-left:6px}");
        sb.Append(".c{white-space:pre-wrap;word-wrap:break-word}img{max-width:100%;height:auto;display:block;margin:6px 0;border-radius:4px}");
        sb.Append(".r,.note{opacity:.7;font-size:13px}.e{border-left:3px solid #8886;padding-left:8px;margin:4px 0}</style></head><body>");
        sb.Append($"<h1>#{H(channelName)}</h1><p>Account: {H(ac.AccountName)} · Exported {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC</p>");
    }

    private static void AppendHtmlMessage(StringBuilder sb, IMessage m, ulong? reply, List<TAttachment> attachments, List<TEmbed> embeds)
    {
        sb.Append($"<div class=m id=m{m.Id}><span class=a>{H(m.Author.Username)}</span>");
        sb.Append($"<span class=t>{m.Timestamp.UtcDateTime:yyyy-MM-dd HH:mm} UTC</span>");
        if (reply is { } r) sb.Append($"<div class=r>↪ reply to <a href=\"#m{r}\">message</a></div>");
        if (!string.IsNullOrEmpty(m.Content)) sb.Append($"<div class=c>{H(m.Content)}</div>");
        foreach (var e in embeds)
        {
            sb.Append("<div class=e>");
            if (e.Title is not null) sb.Append($"<b>{H(e.Title)}</b><br>");
            if (e.Description is not null) sb.Append($"<div class=c>{H(e.Description)}</div>");
            if (e.Image is not null)
                sb.Append(e.ImageStored ? $"<img loading=lazy src=\"{H(e.Image)}\">" : $"<a href=\"{H(e.Image)}\">image link</a>");
            if (e.Url is not null) sb.Append($"<a href=\"{H(e.Url)}\">{H(e.Url)}</a>");
            sb.Append("</div>");
        }
        foreach (var a in attachments)
        {
            if (a.Path is not null) sb.Append($"<img loading=lazy src=\"{H(a.Path)}\" alt=\"{H(a.FileName)}\">");
            else sb.Append($"<div class=r>📎 <a href=\"{H(a.Url)}\">{H(a.FileName)}</a> ({a.Size:N0} bytes)</div>");
        }
        sb.Append("</div>");
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");
}
