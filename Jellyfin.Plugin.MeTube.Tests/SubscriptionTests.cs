using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Plugin.MeTube.Jobs;
using Jellyfin.Plugin.MeTube.Models;
using Jellyfin.Plugin.MeTube.Search;
using Jellyfin.Plugin.MeTube.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.MeTube.Tests;

public sealed class SubscriptionTests : IDisposable
{
    private const string Channel = "UCXuqSBlHAE6Xw-yeJA0Tunw";
    private const string Other = "UCBJycsmduvYEL83R_U4JriQ";
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mtj-subs-" + Guid.NewGuid().ToString("N"));
    private readonly FakeFeeds _feeds = new();
    private readonly FakeAdder _adder = new();
    private readonly YouTubeGuard _guard = new();

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    private SubscriptionStore NewStore() => new(_dir, NullLogger<SubscriptionStore>.Instance);

    private SubscriptionChecker NewChecker(SubscriptionStore store) =>
        new(store, _feeds, _adder, _guard, NullLogger<SubscriptionChecker>.Instance) { Gap = TimeSpan.Zero };

    private static string Id(int n) => "vid" + n.ToString("D8", System.Globalization.CultureInfo.InvariantCulture);

    private static AddOutcome Ok() => new(202, null, null, false, null);

    private static AddOutcome NotYet() => new(409, null, null, false, "Not published yet.");

    private static AddOutcome Never() => new(400, null, null, false, "Too long.") { Permanent = true };

    // Newest first, like YouTube's feed.
    private void FeedHas(string channelId, params int[] ids) =>
        _feeds.Feeds[channelId] = new ChannelFeed(channelId, "Feed title", ids.Select(i => new FeedEntry(Id(i), "Video " + i, null)).ToList());

    private async Task<ChannelSubscription> SubscribeAsync(SubscriptionStore store, string channelId, Guid user, DateTimeOffset since, params int[] baseline)
    {
        var (outcome, channel) = await store.SubscribeAsync(channelId, "Title", user, "user", baseline.Select(Id), since, 0, since);
        Assert.Equal(SubscribeOutcome.Subscribed, outcome);
        return channel!;
    }

    private async Task CheckAsync(SubscriptionStore store, string channelId = Channel)
    {
        var channel = await store.GetAsync(channelId);
        await NewChecker(store).CheckChannelAsync(channel!, Interval, CancellationToken.None);
    }

    [Fact]
    public void ParsesTheUploadsFeed()
    {
        var feed = ChannelFeedParser.Parse(FixtureFile.Read("youtube_uploads_feed.xml"), Channel);

        Assert.Equal("Linus Tech Tips", feed.ChannelTitle);
        Assert.Equal(15, feed.Entries.Count);
        Assert.Equal("9Kz-qwby4Ew", feed.Entries[0].VideoId);
        Assert.Equal(15, feed.Entries.Select(e => e.VideoId).Distinct().Count());
        Assert.True(feed.Entries.Zip(feed.Entries.Skip(1)).All(p => p.First.Published >= p.Second.Published));
    }

    [Fact]
    public void RefusesAnythingButAnAtomFeed()
    {
        Assert.Throws<XmlException>(() => ChannelFeedParser.Parse("<html><body>consent</body></html>", Channel));
        Assert.ThrowsAny<XmlException>(() => ChannelFeedParser.Parse("<!DOCTYPE x [<!ENTITY a \"b\">]><feed xmlns=\"http://www.w3.org/2005/Atom\"/>", Channel));
    }

    [Theory]
    [InlineData("UCXuqSBlHAE6Xw-yeJA0Tunw", true)]
    [InlineData("UCXuqSBlHAE6Xw-yeJA0Tun", false)]
    [InlineData("UUXuqSBlHAE6Xw-yeJA0Tunw", false)]
    [InlineData("UCXuqSBlHAE6Xw-yeJA0Tun/", false)]
    [InlineData(null, false)]
    public void ValidatesChannelIds(string? id, bool valid) => Assert.Equal(valid, ChannelIds.IsValid(id));

    [Fact]
    public void UsesTheRegularUploadsPlaylist() => Assert.Equal("UULFXuqSBlHAE6Xw-yeJA0Tunw", ChannelIds.UploadsPlaylist(Channel));

    [Fact]
    public void IntervalNeverGoesBelowFifteenMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), SubscriptionChecker.Interval(1));
        Assert.Equal(TimeSpan.FromMinutes(15), SubscriptionChecker.Interval(0));
        Assert.Equal(TimeSpan.FromMinutes(45), SubscriptionChecker.Interval(45));
    }

    [Fact]
    public void BackoffDoublesUpToTwoHours()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), SubscriptionChecker.Backoff(Interval, 1));
        Assert.Equal(TimeSpan.FromMinutes(30), SubscriptionChecker.Backoff(Interval, 2));
        Assert.Equal(TimeSpan.FromMinutes(60), SubscriptionChecker.Backoff(Interval, 3));
        Assert.Equal(TimeSpan.FromHours(2), SubscriptionChecker.Backoff(Interval, 4));
        Assert.Equal(TimeSpan.FromHours(2), SubscriptionChecker.Backoff(Interval, 20));
        Assert.Equal(TimeSpan.FromHours(3), SubscriptionChecker.Backoff(TimeSpan.FromHours(3), 5));
    }

    [Fact]
    public void FirstCheckFallsWithinTheInterval()
    {
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 50; i++)
        {
            var first = SubscriptionChecker.FirstCheck(now, Interval);
            Assert.InRange(first, now, now + Interval);
        }
    }

    [Fact]
    public async Task StorePersistsAndUnsubscribes()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1, 2);
        var (again, _) = await store.SubscribeAsync(Channel, "Title", Alice, "alice", null, DateTimeOffset.UtcNow, 0, DateTimeOffset.UtcNow);
        Assert.Equal(SubscribeOutcome.AlreadySubscribed, again);
        var (joined, channel) = await store.SubscribeAsync(Channel, "Title", Bob, "bob", null, DateTimeOffset.UtcNow, 0, DateTimeOffset.UtcNow);
        Assert.Equal(SubscribeOutcome.Subscribed, joined);
        Assert.Equal(2, channel!.Subscribers.Count);

        var reloaded = Assert.Single(await NewStore().ListAsync());
        Assert.Equal(new[] { Id(1), Id(2) }, reloaded.SeenIds);

        Assert.True(await store.UnsubscribeAsync(Channel, Alice));
        Assert.Single(Assert.Single(await NewStore().ListAsync()).Subscribers);
        Assert.False(await store.UnsubscribeAsync(Channel, Alice));
        Assert.True(await store.UnsubscribeAsync(Channel, Bob));
        Assert.Empty(await NewStore().ListAsync());
    }

    [Fact]
    public async Task StoreRemovesTheChannelForEveryone()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1);
        await store.SubscribeAsync(Channel, "Title", Bob, "bob", null, DateTimeOffset.UtcNow, 0, DateTimeOffset.UtcNow);

        Assert.True(await store.UnsubscribeAsync(Channel, null));
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task StoreEnforcesThePerUserLimit()
    {
        var store = NewStore();
        await store.SubscribeAsync(Channel, "A", Alice, "alice", Array.Empty<string>(), DateTimeOffset.UtcNow, 1, DateTimeOffset.UtcNow);
        var (outcome, channel) = await store.SubscribeAsync(Other, "B", Alice, "alice", Array.Empty<string>(), DateTimeOffset.UtcNow, 1, DateTimeOffset.UtcNow);

        Assert.Equal(SubscribeOutcome.LimitReached, outcome);
        Assert.Null(channel);
        Assert.Single(await store.ListAsync());
    }

    [Fact]
    public async Task StoreDoesNotOverwriteAnUnreadableFile()
    {
        Directory.CreateDirectory(_dir);
        var path = Directory.GetFiles(_dir).FirstOrDefault() ?? Path.Combine(_dir, "subscriptions.json");
        await File.WriteAllTextAsync(path, "{ not json");

        await Assert.ThrowsAsync<InvalidOperationException>(() => NewStore().ListAsync());
        Assert.Equal("{ not json", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task TheBaselineIsNotDownloaded()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 3, 2, 1);
        FeedHas(Channel, 3, 2, 1);

        await CheckAsync(store);

        Assert.Empty(_adder.Calls);
        var channel = await store.GetAsync(Channel);
        Assert.Null(channel!.LastNewVideoUtc);
        Assert.NotNull(channel.LastCheckUtc);
        Assert.True(channel.NextCheckUtc > DateTimeOffset.UtcNow + Interval - TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task OnlyNewVideosAreAddedOldestFirst()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 2, 1);
        FeedHas(Channel, 4, 3, 2, 1);

        await CheckAsync(store);

        Assert.Equal(new[] { Id(3), Id(4) }, _adder.Calls.Select(c => c.VideoId));
        var channel = await store.GetAsync(Channel);
        Assert.Contains(Id(4), channel!.SeenIds);
        Assert.NotNull(channel.LastNewVideoUtc);
        Assert.Equal("Feed title", channel.Title);

        _adder.Calls.Clear();
        await CheckAsync(store);
        Assert.Empty(_adder.Calls);
    }

    [Fact]
    public async Task APremiereWaitsInPendingAndIsRetried()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1);
        FeedHas(Channel, 2, 1);
        _adder.Answer = _ => NotYet();

        await CheckAsync(store);

        var channel = await store.GetAsync(Channel);
        Assert.Equal(Id(2), Assert.Single(channel!.Pending).VideoId);
        Assert.DoesNotContain(Id(2), channel.SeenIds);
        Assert.Null(channel.LastNewVideoUtc);

        _adder.Answer = _ => Ok();
        await CheckAsync(store);

        channel = await store.GetAsync(Channel);
        Assert.Empty(channel!.Pending);
        Assert.Contains(Id(2), channel.SeenIds);
        Assert.Equal(2, _adder.Calls.Count);
    }

    [Fact]
    public async Task APendingVideoIsDroppedAfterTwoDays()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1);
        await store.UpdateAsync(Channel, c => c.Pending = new List<PendingVideo> { new() { VideoId = Id(2), FirstSeen = DateTimeOffset.UtcNow - TimeSpan.FromHours(49) } });
        FeedHas(Channel, 1);
        _adder.Answer = _ => NotYet();

        await CheckAsync(store);

        var channel = await store.GetAsync(Channel);
        Assert.Empty(channel!.Pending);
        Assert.Contains(Id(2), channel.SeenIds);
    }

    [Fact]
    public async Task APermanentRefusalIsNotRetried()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1);
        FeedHas(Channel, 2, 1);
        _adder.Answer = _ => Never();

        await CheckAsync(store);

        var channel = await store.GetAsync(Channel);
        Assert.Empty(channel!.Pending);
        Assert.Contains(Id(2), channel.SeenIds);
        Assert.Null(channel.LastNewVideoUtc);
    }

    [Fact]
    public async Task AFloodOfNewVideosAddsOnlyTheNewestFive()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1);
        FeedHas(Channel, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);

        await CheckAsync(store);

        Assert.Equal(new[] { Id(8), Id(9), Id(10), Id(11), Id(12) }, _adder.Calls.Select(c => c.VideoId));
        var channel = await store.GetAsync(Channel);
        for (var i = 2; i <= 12; i++)
        {
            Assert.Contains(Id(i), channel!.SeenIds);
        }

        _adder.Calls.Clear();
        await CheckAsync(store);
        Assert.Empty(_adder.Calls);
    }

    [Fact]
    public async Task EverySubscriberGetsTheVideoInTheOrderTheySubscribed()
    {
        var store = NewStore();
        var start = DateTimeOffset.UtcNow;
        await SubscribeAsync(store, Channel, Bob, start, 1);
        await store.SubscribeAsync(Channel, "Title", Alice, "alice", null, start, 0, start + TimeSpan.FromMinutes(1));
        FeedHas(Channel, 2, 1);

        await CheckAsync(store);

        Assert.Equal(new[] { Bob, Alice }, _adder.Calls.Select(c => c.UserId));
        Assert.All(_adder.Calls, c => Assert.Equal(Id(2), c.VideoId));
    }

    [Fact]
    public async Task AUserWhoMayNoLongerAddIsSkipped()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1);
        FeedHas(Channel, 2, 1);
        _adder.Answer = _ => null;

        await CheckAsync(store);

        var channel = await store.GetAsync(Channel);
        Assert.Empty(channel!.Pending);
        Assert.Contains(Id(2), channel.SeenIds);
    }

    [Fact]
    public async Task ThrottlingPausesAndBacksOff()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow - TimeSpan.FromHours(1), 1);
        await SubscribeAsync(store, Other, Alice, DateTimeOffset.UtcNow - TimeSpan.FromHours(1), 1);
        _feeds.Error = new YouTubeHttpException(429);

        await NewChecker(store).CheckDueAsync(DateTimeOffset.UtcNow, Interval, CancellationToken.None);

        Assert.True(_guard.IsPaused(DateTimeOffset.UtcNow));
        Assert.Single(_feeds.Requests);
        var failed = await store.GetAsync(_feeds.Requests[0]);
        Assert.Equal(1, failed!.Failures);
        Assert.NotNull(failed.LastError);

        await store.UpdateAsync(failed.ChannelId, c => c.Failures = 2);
        var before = DateTimeOffset.UtcNow;
        Assert.False(await NewChecker(store).CheckChannelAsync((await store.GetAsync(failed.ChannelId))!, Interval, CancellationToken.None));
        Assert.True((await store.GetAsync(failed.ChannelId))!.NextCheckUtc >= before + TimeSpan.FromMinutes(60));
    }

    [Fact]
    public async Task OtherFeedErrorsDoNotStopThePass()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow - TimeSpan.FromHours(1), 1);
        await SubscribeAsync(store, Other, Alice, DateTimeOffset.UtcNow - TimeSpan.FromHours(1), 1);
        _feeds.Error = new YouTubeHttpException(404);

        await NewChecker(store).CheckDueAsync(DateTimeOffset.UtcNow, Interval, CancellationToken.None);

        Assert.Equal(2, _feeds.Requests.Count);
        Assert.False(_guard.IsPaused(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task ASuccessfulCheckClearsTheError()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow, 1);
        await store.UpdateAsync(Channel, c =>
        {
            c.Failures = 3;
            c.LastError = "old";
        });
        FeedHas(Channel, 1);

        await CheckAsync(store);

        var channel = await store.GetAsync(Channel);
        Assert.Equal(0, channel!.Failures);
        Assert.Null(channel.LastError);
    }

    [Fact]
    public async Task OnlyDueChannelsAreChecked()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1), 1);
        await SubscribeAsync(store, Other, Alice, DateTimeOffset.UtcNow + TimeSpan.FromMinutes(10), 1);
        FeedHas(Channel, 1);
        FeedHas(Other, 1);

        await NewChecker(store).CheckDueAsync(DateTimeOffset.UtcNow, Interval, CancellationToken.None);

        Assert.Equal(new[] { Channel }, _feeds.Requests);
    }

    [Fact]
    public async Task UnsubscribingStopsTheChecks()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1), 1);
        await store.UnsubscribeAsync(Channel, Alice);
        FeedHas(Channel, 2, 1);

        await NewChecker(store).CheckDueAsync(DateTimeOffset.UtcNow, Interval, CancellationToken.None);

        Assert.Empty(_feeds.Requests);
        Assert.Empty(_adder.Calls);
    }

    [Fact]
    public async Task NothingIsCheckedWhileYouTubeIsPaused()
    {
        var store = NewStore();
        await SubscribeAsync(store, Channel, Alice, DateTimeOffset.UtcNow - TimeSpan.FromMinutes(1), 1);
        _guard.Pause(DateTimeOffset.UtcNow);

        await NewChecker(store).CheckDueAsync(DateTimeOffset.UtcNow, Interval, CancellationToken.None);

        Assert.Empty(_feeds.Requests);
    }

    [Fact]
    public async Task SubscriptionJobsDoNotCountTowardTheDailyLimit()
    {
        var jobs = new JobStore(_dir, NullLogger<JobStore>.Instance);
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 3; i++)
        {
            var (auto, _) = await jobs.ReserveAsync(new JobRecord { VideoId = Id(i), UserId = Alice, Title = "x", State = JobState.Queued, Source = JobSource.Subscription }, 2, true, now);
            Assert.Equal(ReserveOutcome.Created, auto);
        }

        var (first, _) = await jobs.ReserveAsync(new JobRecord { VideoId = Id(10), UserId = Alice, Title = "x", State = JobState.Queued }, 2, false, now);
        var (second, _) = await jobs.ReserveAsync(new JobRecord { VideoId = Id(11), UserId = Alice, Title = "x", State = JobState.Queued }, 2, false, now);
        var (third, _) = await jobs.ReserveAsync(new JobRecord { VideoId = Id(12), UserId = Alice, Title = "x", State = JobState.Queued }, 2, false, now);

        Assert.Equal(ReserveOutcome.Created, first);
        Assert.Equal(ReserveOutcome.Created, second);
        Assert.Equal(ReserveOutcome.LimitReached, third);
        Assert.Equal(JobSource.Subscription, (await jobs.ListAsync()).First(j => j.VideoId == Id(0)).Source);
    }

    private sealed class FakeFeeds : IChannelFeedSource
    {
        public Dictionary<string, ChannelFeed> Feeds { get; } = new();

        public List<string> Requests { get; } = new();

        public Exception? Error { get; set; }

        public Task<ChannelFeed> GetUploadsAsync(string channelId, CancellationToken cancellationToken)
        {
            Requests.Add(channelId);
            if (Error is not null)
            {
                throw Error;
            }

            return Task.FromResult(Feeds[channelId]);
        }
    }

    private sealed class FakeAdder : ISubscriptionAdder
    {
        public List<(Guid UserId, string VideoId)> Calls { get; } = new();

        public Func<string, AddOutcome?> Answer { get; set; } = _ => Ok();

        public Task<AddOutcome?> AddForAsync(Guid userId, string videoId, CancellationToken cancellationToken)
        {
            Calls.Add((userId, videoId));
            return Task.FromResult(Answer(videoId));
        }
    }
}
