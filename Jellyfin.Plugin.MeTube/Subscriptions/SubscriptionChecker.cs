using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.MeTube.Api;
using Jellyfin.Plugin.MeTube.Jobs;
using Jellyfin.Plugin.MeTube.Models;
using Jellyfin.Plugin.MeTube.Search;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.MeTube.Subscriptions;

/// <summary>Adds a video for a subscriber.</summary>
public interface ISubscriptionAdder
{
    /// <summary>
    /// Adds the video for the user, as a subscription download. Returns null when the
    /// user no longer exists or may no longer use the plugin.
    /// </summary>
    Task<AddOutcome?> AddForAsync(Guid userId, string videoId, CancellationToken cancellationToken);
}

/// <summary>Adds subscription videos through the normal Add path.</summary>
public sealed class SubscriptionAdder : ISubscriptionAdder
{
    private readonly JobService _jobs;
    private readonly UserAccess _access;

    /// <summary>Initializes a new instance of the <see cref="SubscriptionAdder"/> class.</summary>
    public SubscriptionAdder(JobService jobs, UserAccess access)
    {
        _jobs = jobs;
        _access = access;
    }

    /// <inheritdoc />
    public async Task<AddOutcome?> AddForAsync(Guid userId, string videoId, CancellationToken cancellationToken)
    {
        var userName = _access.GetUserName(userId);
        if (userName is null)
        {
            return null;
        }

        var isAdmin = _access.IsAdministrator(userId);
        if (!UserAccess.IsAllowed(userId, isAdmin, Plugin.Config.AllowedUserIds))
        {
            return null;
        }

        return await _jobs.AddAsync(userId, userName, isAdmin, videoId, null, JobSource.Subscription, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Checks subscribed channels for new videos and adds them. Each channel is checked
/// every <see cref="Configuration.PluginConfiguration.SubscriptionCheckMinutes"/> (at
/// least 15: YouTube caches the feed that long), at its own moment within that
/// interval, and one channel at a time, so YouTube never sees a burst.
/// </summary>
public sealed class SubscriptionChecker : BackgroundService
{
    /// <summary>The shortest interval between two checks of one channel.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(15);

    /// <summary>The longest wait after failed checks.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(2);

    /// <summary>How long a premiere or a passing failure is retried.</summary>
    public static readonly TimeSpan PendingFor = TimeSpan.FromHours(48);

    /// <summary>The most new videos one check of a channel adds.</summary>
    public const int MaxNewPerCheck = 5;

    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(1);

    private readonly SubscriptionStore _store;
    private readonly IChannelFeedSource _feeds;
    private readonly ISubscriptionAdder _adder;
    private readonly YouTubeGuard _guard;
    private readonly ILogger<SubscriptionChecker> _logger;

    /// <summary>Initializes a new instance of the <see cref="SubscriptionChecker"/> class.</summary>
    public SubscriptionChecker(
        SubscriptionStore store,
        IChannelFeedSource feeds,
        ISubscriptionAdder adder,
        YouTubeGuard guard,
        ILogger<SubscriptionChecker> logger)
    {
        _store = store;
        _feeds = feeds;
        _adder = adder;
        _guard = guard;
        _logger = logger;
    }

    /// <summary>Gets or sets the pause between two channel checks (zero in tests).</summary>
    public TimeSpan Gap { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Returns the configured check interval, never below <see cref="MinInterval"/>.</summary>
    public static TimeSpan Interval(int minutes) => TimeSpan.FromMinutes(Math.Max(minutes, (int)MinInterval.TotalMinutes));

    /// <summary>A random moment within the interval, so channels added together are not checked together.</summary>
    public static DateTimeOffset FirstCheck(DateTimeOffset now, TimeSpan interval) =>
        now + TimeSpan.FromSeconds(Random.Shared.NextDouble() * interval.TotalSeconds);

    /// <summary>The wait after <paramref name="failures"/> failed checks in a row: doubling, up to two hours.</summary>
    public static TimeSpan Backoff(TimeSpan interval, int failures)
    {
        var wait = interval;
        for (var i = 1; i < failures && wait < MaxBackoff; i++)
        {
            wait += wait;
        }

        return wait < MaxBackoff ? wait : (interval > MaxBackoff ? interval : MaxBackoff);
    }

    /// <summary>Checks every channel that is due. Stops early when YouTube starts throttling.</summary>
    public async Task CheckDueAsync(DateTimeOffset now, TimeSpan interval, CancellationToken cancellationToken)
    {
        var due = (await _store.ListAsync(cancellationToken).ConfigureAwait(false))
            .Where(c => c.NextCheckUtc <= now && c.Subscribers.Count > 0)
            .OrderBy(c => c.NextCheckUtc)
            .ToList();
        for (var i = 0; i < due.Count; i++)
        {
            if (_guard.IsPaused(DateTimeOffset.UtcNow))
            {
                return;
            }

            if (i > 0 && Gap > TimeSpan.Zero)
            {
                await Task.Delay(Gap, cancellationToken).ConfigureAwait(false);
            }

            if (!await CheckChannelAsync(due[i], interval, cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }
    }

    /// <summary>Checks one channel. Returns false when YouTube is throttling and the pass should stop.</summary>
    public async Task<bool> CheckChannelAsync(ChannelSubscription channel, TimeSpan interval, CancellationToken cancellationToken)
    {
        ChannelFeed feed;
        try
        {
            feed = await _feeds.GetUploadsAsync(channel.ChannelId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is YouTubeHttpException or HttpRequestException or XmlException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            var throttled = ex is YouTubeHttpException { IsThrottled: true };
            if (throttled)
            {
                _guard.Pause(DateTimeOffset.UtcNow);
            }

            var error = ex switch
            {
                YouTubeHttpException { StatusCode: 404 } => "YouTube does not know this channel (any more).",
                YouTubeHttpException { IsThrottled: true } => "YouTube is limiting requests from this server.",
                OperationCanceledException => "YouTube did not answer in time.",
                _ => ex.Message
            };
            var now = DateTimeOffset.UtcNow;
            await _store.UpdateAsync(
                channel.ChannelId,
                c =>
                {
                    c.Failures++;
                    c.LastError = error;
                    c.LastCheckUtc = now;
                    c.NextCheckUtc = now + Backoff(interval, c.Failures);
                },
                cancellationToken).ConfigureAwait(false);
            _logger.LogWarning("MeTube: checking channel {Channel} failed: {Error}", channel.Title, error);
            return !throttled;
        }

        var seen = new HashSet<string>(channel.SeenIds, StringComparer.Ordinal);
        var pending = channel.Pending.ToDictionary(p => p.VideoId, p => p.FirstSeen, StringComparer.Ordinal);

        // The feed is newest first. More than a handful of new videos at once is not a
        // normal upload: take the newest few and treat the rest as handled.
        var fresh = feed.Entries.Where(e => !seen.Contains(e.VideoId) && !pending.ContainsKey(e.VideoId)).ToList();
        var skipped = fresh.Skip(MaxNewPerCheck).Select(e => e.VideoId).ToList();
        if (skipped.Count > 0)
        {
            _logger.LogWarning("MeTube: channel {Channel} has {Count} new videos at once; only the newest {Max} are added.", channel.Title, fresh.Count, MaxNewPerCheck);
        }

        // Oldest first, so the library fills in publishing order.
        var work = pending.Keys
            .Concat(fresh.Take(MaxNewPerCheck).Reverse().Select(e => e.VideoId))
            .ToList();

        var handled = new List<string>(skipped);
        var stillPending = new List<PendingVideo>();
        var added = false;
        var throttledNow = false;
        foreach (var videoId in work)
        {
            if (throttledNow || _guard.IsPaused(DateTimeOffset.UtcNow))
            {
                throttledNow = true;
                Keep(videoId);
                continue;
            }

            var result = await AddForSubscribersAsync(channel, videoId, cancellationToken).ConfigureAwait(false);
            switch (result)
            {
                case AddResult.Added:
                    added = true;
                    handled.Add(videoId);
                    break;
                case AddResult.Refused:
                    handled.Add(videoId);
                    break;
                default:
                    Keep(videoId);
                    break;
            }
        }

        var checkedAt = DateTimeOffset.UtcNow;
        await _store.UpdateAsync(
            channel.ChannelId,
            c =>
            {
                c.SeenIds = handled.AsEnumerable().Reverse().Concat(c.SeenIds).Distinct(StringComparer.Ordinal).ToList();
                c.Pending = stillPending;
                c.LastCheckUtc = checkedAt;
                c.Failures = 0;
                c.LastError = null;
                c.NextCheckUtc = checkedAt + interval;
                if (added)
                {
                    c.LastNewVideoUtc = checkedAt;
                }

                if (!string.IsNullOrWhiteSpace(feed.ChannelTitle))
                {
                    c.Title = feed.ChannelTitle;
                }
            },
            cancellationToken).ConfigureAwait(false);
        return !throttledNow;

        void Keep(string videoId)
        {
            var firstSeen = pending.TryGetValue(videoId, out var since) ? since : DateTimeOffset.UtcNow;
            if (DateTimeOffset.UtcNow - firstSeen > PendingFor)
            {
                _logger.LogInformation("MeTube: gave up on {VideoId} of {Channel} after {Hours} hours.", videoId, channel.Title, PendingFor.TotalHours);
                handled.Add(videoId);
            }
            else
            {
                stillPending.Add(new PendingVideo { VideoId = videoId, FirstSeen = firstSeen });
            }
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var config = Plugin.Config;
            if (config.SubscriptionsEnabled && !string.IsNullOrWhiteSpace(config.MeTubeUrl) && !_guard.IsPaused(DateTimeOffset.UtcNow))
            {
                try
                {
                    await CheckDueAsync(DateTimeOffset.UtcNow, Interval(config.SubscriptionCheckMinutes), stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Never let the checker die: a BackgroundService that throws stops for good.
                    _logger.LogWarning(ex, "MeTube: subscription check failed.");
                }
            }

            try
            {
                await Task.Delay(Tick, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<AddResult> AddForSubscribersAsync(ChannelSubscription channel, string videoId, CancellationToken cancellationToken)
    {
        // The first subscriber's Add downloads the video; the others join that job.
        var answered = false;
        var anyAdded = false;
        var allPermanent = true;
        foreach (var subscriber in channel.Subscribers.OrderBy(s => s.Since))
        {
            var outcome = await _adder.AddForAsync(subscriber.UserId, videoId, cancellationToken).ConfigureAwait(false);
            if (outcome is null)
            {
                continue;
            }

            answered = true;
            if (outcome.Error is null)
            {
                anyAdded = true;
            }
            else if (!outcome.Permanent)
            {
                allPermanent = false;
                _logger.LogInformation("MeTube: {VideoId} of {Channel} not added yet: {Error}", videoId, channel.Title, outcome.Error);
                if (outcome.StatusCode == 503)
                {
                    // Paused or MeTube unreachable: the other subscribers would hit the same.
                    break;
                }
            }
            else
            {
                _logger.LogInformation("MeTube: {VideoId} of {Channel} skipped: {Error}", videoId, channel.Title, outcome.Error);
            }
        }

        if (anyAdded)
        {
            return AddResult.Added;
        }

        // Nobody may still receive it, or every answer was a final no.
        return !answered || allPermanent ? AddResult.Refused : AddResult.Retry;
    }

    private enum AddResult
    {
        Added,
        Refused,
        Retry
    }
}
