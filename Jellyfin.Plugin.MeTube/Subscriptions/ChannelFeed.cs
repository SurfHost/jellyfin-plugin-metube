using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.MeTube.Search;

namespace Jellyfin.Plugin.MeTube.Subscriptions;

/// <summary>One video in a channel feed.</summary>
public sealed record FeedEntry(string VideoId, string Title, DateTimeOffset? Published);

/// <summary>A channel's newest regular uploads, newest first.</summary>
public sealed record ChannelFeed(string ChannelId, string? ChannelTitle, IReadOnlyList<FeedEntry> Entries);

/// <summary>Reads a channel's newest uploads.</summary>
public interface IChannelFeedSource
{
    /// <summary>
    /// Loads the channel's newest regular uploads (no Shorts, no livestreams). Throws
    /// <see cref="YouTubeHttpException"/> when YouTube answers with an error status.
    /// </summary>
    Task<ChannelFeed> GetUploadsAsync(string channelId, CancellationToken cancellationToken);
}

/// <summary>YouTube channel ids ("UC" + 22 characters).</summary>
public static partial class ChannelIds
{
    /// <summary>Returns true for a well-formed channel id.</summary>
    public static bool IsValid([NotNullWhen(true)] string? channelId) => channelId is not null && IdRegex().IsMatch(channelId);

    /// <summary>
    /// The playlist of a channel's regular uploads. YouTube keeps one per channel: "UULF"
    /// plus the channel id without its "UC". Shorts (UUSH) and livestreams (UULV) have
    /// their own lists and stay out.
    /// </summary>
    public static string UploadsPlaylist(string channelId) => "UULF" + channelId[2..];

    [GeneratedRegex("^UC[A-Za-z0-9_-]{22}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdRegex();
}

/// <summary>Parses YouTube's Atom feed of a playlist.</summary>
public static class ChannelFeedParser
{
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace Yt = "http://www.youtube.com/xml/schemas/2015";

    private static readonly XmlReaderSettings ReaderSettings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    /// <summary>Parses the feed. Throws <see cref="XmlException"/> on anything that isn't one.</summary>
    public static ChannelFeed Parse(string xml, string channelId)
    {
        using var reader = XmlReader.Create(new StringReader(xml), ReaderSettings);
        return Parse(XDocument.Load(reader), channelId);
    }

    /// <summary>Parses the feed from its bytes, honouring the encoding it declares.</summary>
    public static ChannelFeed Parse(Stream xml, string channelId)
    {
        using var reader = XmlReader.Create(xml, ReaderSettings);
        return Parse(XDocument.Load(reader), channelId);
    }

    private static ChannelFeed Parse(XDocument document, string channelId)
    {
        var root = document.Root;
        if (root is null || root.Name != Atom + "feed")
        {
            throw new XmlException("Not a YouTube feed.");
        }

        var title = root.Element(Atom + "author")?.Element(Atom + "name")?.Value?.Trim();
        var entries = new List<FeedEntry>();
        foreach (var entry in root.Elements(Atom + "entry"))
        {
            var id = entry.Element(Yt + "videoId")?.Value?.Trim();
            if (!VideoIdParser.IsValidId(id) || entries.Any(e => e.VideoId == id))
            {
                continue;
            }

            DateTimeOffset? published = DateTimeOffset.TryParse(
                entry.Element(Atom + "published")?.Value,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var p) ? p : null;
            title ??= entry.Element(Atom + "author")?.Element(Atom + "name")?.Value?.Trim();
            entries.Add(new FeedEntry(id, entry.Element(Atom + "title")?.Value?.Trim() ?? id, published));
        }

        // Newest first, whatever order YouTube used.
        entries = entries.OrderByDescending(e => e.Published ?? DateTimeOffset.MinValue).ToList();
        return new ChannelFeed(channelId, string.IsNullOrWhiteSpace(title) ? null : title, entries);
    }
}

/// <summary>
/// Loads YouTube's public feed of a channel's regular uploads: one small request, no
/// API key. YouTube caches it for 15 minutes, which is why channels are not checked
/// more often than that.
/// </summary>
public sealed class ChannelFeedClient : IChannelFeedSource
{
    private const string FeedUrl = "https://www.youtube.com/feeds/videos.xml?playlist_id=";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/141.0.0.0 Safari/537.36";
    private const int MaxBytes = 2 * 1024 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>Initializes a new instance of the <see cref="ChannelFeedClient"/> class.</summary>
    public ChannelFeedClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    /// <inheritdoc />
    public async Task<ChannelFeed> GetUploadsAsync(string channelId, CancellationToken cancellationToken)
    {
        if (!ChannelIds.IsValid(channelId))
        {
            throw new ArgumentException("Not a channel id.", nameof(channelId));
        }

        var client = _httpClientFactory.CreateClient(InnerTubeClient.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, FeedUrl + ChannelIds.UploadsPlaylist(channelId));
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Cookie", "SOCS=CAE=");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new YouTubeHttpException((int)response.StatusCode);
        }

        var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaxBytes)
                {
                    throw new XmlException("The feed is unexpectedly large.");
                }

                buffer.Write(chunk, 0, read);
            }

            buffer.Position = 0;
            return ChannelFeedParser.Parse(buffer, channelId);
        }
    }
}
