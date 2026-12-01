using System.IO.Compression;
using System.Text;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using Microsoft.Extensions.Options;

namespace OsrsChannelBot.Services;

public sealed record BundleFile(string Path, string LocalPath, string ContentType, string? ContentEncoding, long Bytes, byte[] Md5);

/// <summary>
/// Azure Blob storage for transcripts (spec §9 Transcript export, Lowest-cost storage settings).
/// One copy per channel in <c>transcripts/{guildId}/{channelId}/</c>, uploaded straight to Cold.
/// Tiering to Archive and deletion are Azure lifecycle rules, not bot code.
/// </summary>
public sealed class TranscriptStore
{
    private readonly BotOptions _o;
    private readonly BlobServiceClient? _service;
    private readonly ILogger<TranscriptStore> _log;

    public TranscriptStore(IOptions<BotOptions> options, ILogger<TranscriptStore> log)
    {
        _o = options.Value;
        _log = log;
        if (!string.IsNullOrWhiteSpace(_o.BlobConnectionString))
            _service = new BlobServiceClient(_o.BlobConnectionString);
    }

    public bool Enabled => _service is not null;

    private BlobServiceClient Service => _service
        ?? throw new InvalidOperationException("Bot:BlobConnectionString is not configured; transcripts can't be stored.");

    private BlobContainerClient Transcripts => Service.GetBlobContainerClient(_o.TranscriptContainer);
    private BlobContainerClient Rehydrated => Service.GetBlobContainerClient(_o.RehydratedContainer);

    public string PrefixFor(ulong channelId) => $"{_o.GuildId}/{channelId}/";

    public string UriFor(ulong channelId) => $"{Transcripts.Uri}/{PrefixFor(channelId)}";

    public async Task EnsureContainersAsync(CancellationToken ct)
    {
        if (!Enabled) return;
        await Transcripts.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        await Rehydrated.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
    }

    /// <summary>Uploads (or overwrites in place) every file, then removes blobs no longer in the bundle.</summary>
    public async Task UploadAsync(ulong channelId, IReadOnlyList<BundleFile> files, CancellationToken ct)
    {
        var prefix = PrefixFor(channelId);
        foreach (var f in files)
        {
            await using var stream = File.OpenRead(f.LocalPath);
            await Transcripts.GetBlobClient(prefix + f.Path).UploadAsync(stream, new BlobUploadOptions
            {
                AccessTier = new AccessTier(_o.TranscriptInitialTier),
                HttpHeaders = new BlobHttpHeaders
                {
                    ContentType = f.ContentType,
                    ContentEncoding = f.ContentEncoding,
                    ContentHash = f.Md5,
                },
            }, ct);
        }
        var keep = files.Select(f => prefix + f.Path).ToHashSet();
        await foreach (var blob in Transcripts.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, ct))
            if (!keep.Contains(blob.Name))
                await Transcripts.DeleteBlobIfExistsAsync(blob.Name, cancellationToken: ct);
    }

    /// <summary>
    /// Compares every blob's Content-Length and Content-MD5 with the stored manifest (spec §9 "Verify"),
    /// and the manifest blob with its own downloaded bytes.
    /// </summary>
    public async Task<(bool Ok, string Detail, long Bytes)> VerifyAsync(ulong channelId, CancellationToken ct)
    {
        var prefix = PrefixFor(channelId);
        try
        {
            var manifestBlob = Transcripts.GetBlobClient(prefix + "manifest.json");
            var manifest = (await manifestBlob.DownloadContentAsync(ct)).Value;
            var raw = manifest.Content.ToArray();
            if (manifest.Details.ContentHash is not { } mh || !mh.AsSpan().SequenceEqual(System.Security.Cryptography.MD5.HashData(raw)))
                return (false, "manifest.json: MD5 mismatch", 0);

            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            long total = raw.Length;
            int count = 1;
            foreach (var f in doc.RootElement.GetProperty("files").EnumerateArray())
            {
                var path = f.GetProperty("path").GetString()!;
                long bytes = f.GetProperty("bytes").GetInt64();
                var md5 = Convert.FromBase64String(f.GetProperty("md5").GetString()!);
                var props = (await Transcripts.GetBlobClient(prefix + path).GetPropertiesAsync(cancellationToken: ct)).Value;
                if (props.ContentLength != bytes) return (false, $"{path}: length {props.ContentLength} ≠ {bytes}", 0);
                if (props.ContentHash is null || !props.ContentHash.AsSpan().SequenceEqual(md5))
                    return (false, $"{path}: MD5 mismatch", 0);
                total += bytes;
                count++;
            }
            return (true, $"{count} blobs, {Fmt.Bytes(total)}", total);
        }
        catch (Azure.RequestFailedException e)
        {
            return (false, $"{e.Status} {e.ErrorCode}", 0);
        }
    }

    public async Task DeleteBundleAsync(ulong channelId, CancellationToken ct)
    {
        if (!Enabled) return;
        await foreach (var blob in Transcripts.GetBlobsAsync(BlobTraits.None, BlobStates.None, PrefixFor(channelId), ct))
            await Transcripts.DeleteBlobIfExistsAsync(blob.Name, cancellationToken: ct);
    }

    public async Task<bool> ExistsAsync(ulong channelId, CancellationToken ct) =>
        Enabled && await Transcripts.GetBlobClient(PrefixFor(channelId) + "manifest.json").ExistsAsync(ct);

    /// <summary>
    /// A read-only link valid until <paramref name="expires"/>, when the transcript is still readable
    /// (Cold). Returns null when it has moved to Archive and needs rehydrating first.
    /// </summary>
    public async Task<(Uri Link, long Bytes)?> TryCreateLinkAsync(ulong channelId, DateTimeOffset expires, CancellationToken ct)
    {
        var prefix = PrefixFor(channelId);
        var props = await Transcripts.GetBlobClient(prefix + "transcript.html").GetPropertiesAsync(cancellationToken: ct);
        if (props.Value.AccessTier == AccessTier.Archive) return null;
        return await CreateViewerAsync(Transcripts, prefix, expires, ct);
    }

    /// <summary>
    /// Copies the bundle into the rehydrated container in Hot, leaving the Archive original untouched.
    /// Returns the destination prefix to poll with <see cref="IsRehydratedAsync"/>.
    /// </summary>
    public async Task<string> StartRehydrationAsync(ulong channelId, int requestId, CancellationToken ct)
    {
        var src = PrefixFor(channelId);
        var dest = $"{_o.GuildId}/{channelId}/{requestId}/";
        var sourceSasExpiry = DateTimeOffset.UtcNow.AddDays(2);
        await foreach (var blob in Transcripts.GetBlobsAsync(BlobTraits.None, BlobStates.None, src, ct))
        {
            var source = Transcripts.GetBlobClient(blob.Name);
            var sourceUri = source.GenerateSasUri(BlobSasPermissions.Read, sourceSasExpiry);
            await Rehydrated.GetBlobClient(dest + blob.Name[src.Length..]).StartCopyFromUriAsync(sourceUri,
                new BlobCopyFromUriOptions
                {
                    AccessTier = AccessTier.Hot,
                    RehydratePriority = Enum.Parse<RehydratePriority>(_o.RehydratePriority, ignoreCase: true),
                }, ct);
        }
        return dest;
    }

    public async Task<bool> IsRehydratedAsync(string destPrefix, CancellationToken ct)
    {
        bool any = false;
        await foreach (var blob in Rehydrated.GetBlobsAsync(BlobTraits.None, BlobStates.None, destPrefix, ct))
        {
            any = true;
            var p = (await Rehydrated.GetBlobClient(blob.Name).GetPropertiesAsync(cancellationToken: ct)).Value;
            if (p.CopyStatus is CopyStatus.Pending || p.ArchiveStatus is not null || p.AccessTier == AccessTier.Archive)
                return false;
        }
        return any;
    }

    public Task<(Uri Link, long Bytes)> CreateRehydratedLinkAsync(string destPrefix, DateTimeOffset expires, CancellationToken ct) =>
        CreateViewerAsync(Rehydrated, destPrefix, expires, ct);

    /// <summary>Total bytes by tier in the transcripts container, for the daily cost estimate.</summary>
    public async Task<(long Cold, long Archive, long Other)> UsageAsync(CancellationToken ct)
    {
        long cold = 0, archive = 0, other = 0;
        await foreach (var b in Transcripts.GetBlobsAsync(BlobTraits.None, BlobStates.None, null, ct))
        {
            long len = b.Properties.ContentLength ?? 0;
            if (b.Properties.AccessTier == AccessTier.Archive) archive += len;
            else if (b.Properties.AccessTier == AccessTier.Cold) cold += len;
            else other += len;
        }
        return (cold, archive, other);
    }

    /// <summary>
    /// Writes a small viewer page into the rehydrated container (deleted after 7 days by lifecycle
    /// rule) whose image references are per-blob SAS URLs. A single blob SAS on transcript.html
    /// wouldn't authorize its relative image paths, so the stored page can't be linked directly.
    /// </summary>
    private async Task<(Uri Link, long Bytes)> CreateViewerAsync(
        BlobContainerClient container, string prefix, DateTimeOffset expires, CancellationToken ct)
    {
        var htmlBlob = container.GetBlobClient(prefix + "transcript.html");
        var content = (await htmlBlob.DownloadContentAsync(ct)).Value;
        long bytes = content.Details.ContentLength;
        string html;
        await using (var gz = new GZipStream(content.Content.ToStream(), CompressionMode.Decompress))
        using (var reader = new StreamReader(gz, Encoding.UTF8))
            html = await reader.ReadToEndAsync(ct);

        var sb = new StringBuilder(html);
        await foreach (var img in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix + "images/", ct))
        {
            bytes += img.Properties.ContentLength ?? 0;
            var rel = img.Name[prefix.Length..];
            var sas = container.GetBlobClient(img.Name).GenerateSasUri(BlobSasPermissions.Read, expires);
            sb.Replace($"\"{rel}\"", $"\"{sas}\"");
        }

        var viewer = Rehydrated.GetBlobClient($"links/{Guid.NewGuid():N}/transcript.html");
        using var ms = new MemoryStream();
        await using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            await gz.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
        ms.Position = 0;
        await viewer.UploadAsync(ms, new BlobUploadOptions
        {
            AccessTier = AccessTier.Hot,
            HttpHeaders = new BlobHttpHeaders { ContentType = "text/html; charset=utf-8", ContentEncoding = "gzip" },
        }, ct);
        _log.LogInformation("Created transcript link under {Prefix}", prefix);
        return (viewer.GenerateSasUri(BlobSasPermissions.Read, expires), bytes);
    }
}
