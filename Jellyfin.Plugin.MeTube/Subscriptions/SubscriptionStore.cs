using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MeTube.Subscriptions;

/// <summary>A user subscribed to a channel.</summary>
public sealed class Subscriber
{
    /// <summary>Gets or sets the Jellyfin user.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the user name, for the admin view.</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets when the user subscribed.</summary>
    public DateTimeOffset Since { get; set; }
}

/// <summary>A new video that could not be added yet (a premiere, or a passing error).</summary>
public sealed class PendingVideo
{
    /// <summary>Gets or sets the video id.</summary>
    public string VideoId { get; set; } = string.Empty;

    /// <summary>Gets or sets when the video first showed up in the feed.</summary>
    public DateTimeOffset FirstSeen { get; set; }
}

/// <summary>One subscribed channel, shared by everyone who subscribed to it.</summary>
public sealed class ChannelSubscription
{
    /// <summary>Gets or sets the channel id (UC...).</summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>Gets or sets the channel name.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets who subscribed, oldest first.</summary>
    public List<Subscriber> Subscribers { get; set; } = new();

    /// <summary>Gets or sets the videos already handled, newest first.</summary>
    public List<string> SeenIds { get; set; } = new();

    /// <summary>Gets or sets new videos to try again on the next check.</summary>
    public List<PendingVideo> Pending { get; set; } = new();

    /// <summary>Gets or sets when the channel is checked next.</summary>
    public DateTimeOffset NextCheckUtc { get; set; }

    /// <summary>Gets or sets when the channel was last checked.</summary>
    public DateTimeOffset? LastCheckUtc { get; set; }

    /// <summary>Gets or sets when a new video of this channel was last added.</summary>
    public DateTimeOffset? LastNewVideoUtc { get; set; }

    /// <summary>Gets or sets how many checks in a row failed.</summary>
    public int Failures { get; set; }

    /// <summary>Gets or sets the last check's error, if it failed.</summary>
    public string? LastError { get; set; }

    /// <summary>Gets or sets when the first user subscribed.</summary>
    public DateTimeOffset CreatedUtc { get; set; }

    /// <summary>Creates a copy that callers can read without racing the store.</summary>
    public ChannelSubscription Clone()
    {
        var copy = (ChannelSubscription)MemberwiseClone();
        copy.Subscribers = (Subscribers ?? new()).Select(s => new Subscriber { UserId = s.UserId, UserName = s.UserName, Since = s.Since }).ToList();
        copy.SeenIds = new List<string>(SeenIds ?? new());
        copy.Pending = (Pending ?? new()).Select(p => new PendingVideo { VideoId = p.VideoId, FirstSeen = p.FirstSeen }).ToList();
        return copy;
    }
}

/// <summary>Outcome of a subscribe request.</summary>
public enum SubscribeOutcome
{
    /// <summary>The user is now subscribed.</summary>
    Subscribed,

    /// <summary>The user was already subscribed.</summary>
    AlreadySubscribed,

    /// <summary>The user reached their subscription limit.</summary>
    LimitReached
}

/// <summary>
/// JSON-backed list of subscribed channels, in DataPath/metube/subscriptions.json. One
/// lock guards every read-modify-write, as in the job store.
/// </summary>
public sealed class SubscriptionStore
{
    /// <summary>The most handled video ids remembered per channel. The feed holds 15.</summary>
    public const int MaxSeenIds = 200;

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _directory;
    private readonly string _path;
    private readonly ILogger<SubscriptionStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<ChannelSubscription>? _channels;

    /// <summary>Initializes a new instance of the <see cref="SubscriptionStore"/> class.</summary>
    public SubscriptionStore(IApplicationPaths applicationPaths, ILogger<SubscriptionStore> logger)
        : this(Path.Combine(applicationPaths.DataPath, "metube"), logger)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="SubscriptionStore"/> class at an explicit folder (tests).</summary>
    public SubscriptionStore(string directory, ILogger<SubscriptionStore> logger)
    {
        _directory = directory;
        _path = Path.Combine(directory, "subscriptions.json");
        _logger = logger;
    }

    /// <summary>Returns copies of all channels, by name.</summary>
    public async Task<IReadOnlyList<ChannelSubscription>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Load().OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).Select(c => c.Clone()).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Returns a copy of one channel, or null.</summary>
    public async Task<ChannelSubscription?> GetAsync(string channelId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Load().FirstOrDefault(c => c.ChannelId == channelId)?.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Subscribes a user. A channel nobody followed yet is created with
    /// <paramref name="baseline"/> as its handled videos, so only videos published after
    /// now are downloaded; for a channel someone already follows, the user just joins.
    /// </summary>
    public async Task<(SubscribeOutcome Outcome, ChannelSubscription? Channel)> SubscribeAsync(
        string channelId,
        string title,
        Guid userId,
        string? userName,
        IEnumerable<string>? baseline,
        DateTimeOffset firstCheck,
        int limit,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var channels = Load();
            var channel = channels.FirstOrDefault(c => c.ChannelId == channelId);
            if (channel is not null && channel.Subscribers.Any(s => s.UserId == userId))
            {
                return (SubscribeOutcome.AlreadySubscribed, channel.Clone());
            }

            if (limit > 0 && channels.Count(c => c.Subscribers.Any(s => s.UserId == userId)) >= limit)
            {
                return (SubscribeOutcome.LimitReached, null);
            }

            if (channel is null)
            {
                if (baseline is null)
                {
                    throw new InvalidOperationException("A new channel needs its current videos as the baseline.");
                }

                channel = new ChannelSubscription
                {
                    ChannelId = channelId,
                    Title = title,
                    SeenIds = baseline.Distinct(StringComparer.Ordinal).Take(MaxSeenIds).ToList(),
                    NextCheckUtc = firstCheck,
                    CreatedUtc = now
                };
                channels.Add(channel);
            }

            channel.Subscribers.Add(new Subscriber { UserId = userId, UserName = userName, Since = now });
            await SaveAsync(channels).ConfigureAwait(false);
            return (SubscribeOutcome.Subscribed, channel.Clone());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Removes a user from a channel, or everyone when <paramref name="userId"/> is null.
    /// A channel without subscribers is removed, which stops its checks. Returns false
    /// when there was nothing to remove.
    /// </summary>
    public async Task<bool> UnsubscribeAsync(string channelId, Guid? userId, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var channels = Load();
            var channel = channels.FirstOrDefault(c => c.ChannelId == channelId);
            if (channel is null)
            {
                return false;
            }

            var removed = userId is { } id ? channel.Subscribers.RemoveAll(s => s.UserId == id) : channel.Subscribers.Count;
            if (userId is null || channel.Subscribers.Count == 0)
            {
                channels.Remove(channel);
                removed = Math.Max(removed, 1);
            }

            if (removed == 0)
            {
                return false;
            }

            await SaveAsync(channels).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Changes a channel; returns the updated copy, or null when it is gone (unsubscribed meanwhile).</summary>
    public async Task<ChannelSubscription?> UpdateAsync(string channelId, Action<ChannelSubscription> change, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var channels = Load();
            var channel = channels.FirstOrDefault(c => c.ChannelId == channelId);
            if (channel is null)
            {
                return null;
            }

            change(channel);
            if (channel.SeenIds.Count > MaxSeenIds)
            {
                channel.SeenIds.RemoveRange(MaxSeenIds, channel.SeenIds.Count - MaxSeenIds);
            }

            await SaveAsync(channels).ConfigureAwait(false);
            return channel.Clone();
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<ChannelSubscription> Load()
    {
        if (_channels is not null)
        {
            return _channels;
        }

        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<List<ChannelSubscription>>(File.ReadAllText(_path), JsonOptions) ?? new();
                _channels = loaded
                    .Where(c => c is not null && ChannelIds.IsValid(c.ChannelId))
                    .GroupBy(c => c.ChannelId, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToList();
                foreach (var channel in _channels)
                {
                    channel.Subscribers ??= new();
                    channel.SeenIds ??= new();
                    channel.Pending ??= new();
                    channel.Title ??= channel.ChannelId;
                }

                return _channels;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Keep the broken file for inspection instead of overwriting it with an empty list.
            _logger.LogError(ex, "MeTube: could not read {Path}; subscriptions are paused until it is fixed.", _path);
            throw new InvalidOperationException("The subscriptions file could not be read.", ex);
        }

        _channels = new List<ChannelSubscription>();
        return _channels;
    }

    private async Task SaveAsync(List<ChannelSubscription> channels)
    {
        Directory.CreateDirectory(_directory);
        var temp = _path + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(channels, JsonOptions)).ConfigureAwait(false);
        File.Move(temp, _path, overwrite: true);
    }
}
