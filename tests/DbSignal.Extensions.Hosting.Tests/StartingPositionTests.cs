using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace DbSignal.Hosting.Tests;

/// <summary>
/// The time before the first batch is handled. "Now" means a later moment each time it is
/// read, so a service that restarts from it skips whatever happened in between.
/// </summary>
public sealed class StartingPositionTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly FakeHistory _history = new();

    // Stands in for a durable store: it is shared by the hosts, so it survives a "restart".
    private readonly InMemoryCheckpointStore _store = new();

    [Fact]
    public async Task A_first_batch_that_never_succeeded_comes_back_after_a_restart()
    {
        var failed = Signal();
        var feed = new HistoryFeed(_history);

        using (var first = BuildHost(feed, _ =>
        {
            failed.TrySetResult(true);
            throw new InvalidOperationException("handler failed");
        }))
        {
            await first.StartAsync();
            await Within(feed.Reading, "the feed should start reading");
            _history.Write();
            await Within(failed.Task, "the handler should be given the batch");
            await first.StopAsync();
        }

        (await PositionsHandledAfterRestartAsync()).Should().Equal("1");
    }

    [Fact]
    public async Task A_change_made_while_stopped_is_delivered_even_if_no_batch_was_ever_handled()
    {
        var feed = new HistoryFeed(_history);

        using (var first = BuildHost(feed, _ => { }))
        {
            await first.StartAsync();
            await Within(feed.Reading, "the feed should start reading");
            await first.StopAsync();
        }

        _history.Write();

        (await PositionsHandledAfterRestartAsync()).Should().Equal("1");
    }

    [Fact]
    public async Task A_change_made_while_a_faulted_feed_waits_to_retry_is_delivered()
    {
        var handled = Signal();
        var feed = new HistoryFeed(_history)
        {
            OnRead = (read, _) =>
            {
                if (read == 1)
                {
                    // The connection drops, and another application writes before we are back.
                    _history.Write();
                    throw new InvalidOperationException("connection dropped");
                }
            },
        };

        using var host = BuildHost(feed, _ => handled.TrySetResult(true));

        await host.StartAsync();
        await Within(handled.Task, "the write made during the outage must not be skipped");
        await host.StopAsync();
    }

    [Fact]
    public async Task A_change_made_after_a_resync_is_delivered_after_a_restart()
    {
        var expired = new FakeHistory { OldestReadable = 3 };
        for (var i = 0; i < 5; i++)
        {
            expired.Write();
        }

        await _store.SaveAsync("default", new Checkpoint("1"));

        var feed = new HistoryFeed(expired);
        using (var first = BuildHost(feed, _ => { }))
        {
            await first.StartAsync();
            await Within(feed.Reading, "the feed should resume after the resync");
            await first.StopAsync();
        }

        expired.Write();

        (await PositionsHandledAfterRestartAsync(expired)).Should().Equal("6");
    }

    [Fact]
    public async Task A_stored_now_from_an_older_version_is_replaced_by_a_real_position()
    {
        // 1.0.2 and earlier stored the word "now" after a resync.
        await _store.SaveAsync("default", Checkpoint.Now);
        var feed = new HistoryFeed(_history);

        using var host = BuildHost(feed, _ => { });
        await host.StartAsync();
        await Within(feed.Reading, "the feed should start reading");
        await host.StopAsync();

        (await _store.LoadAsync("default")).Should().Be(new Checkpoint("0"));
    }

    [Fact]
    public async Task The_starting_position_is_saved_before_the_first_read()
    {
        Checkpoint? savedAtRead = null;
        Checkpoint? requested = null;
        var feed = new HistoryFeed(_history)
        {
            OnRead = (_, from) =>
            {
                requested = from;
                savedAtRead = _store.LoadAsync("default").GetAwaiter().GetResult();
            },
        };

        using var host = BuildHost(feed, _ => { });
        await host.StartAsync();
        await Within(feed.Reading, "the feed should start reading");
        await host.StopAsync();

        savedAtRead.Should().Be(new Checkpoint("0"));
        requested.Should().Be(new Checkpoint("0"), "the read must begin exactly where the store says");
    }

    [Fact]
    public async Task A_failing_position_lookup_is_retried()
    {
        var feed = new HistoryFeed(_history)
        {
            OnPosition = lookup =>
            {
                if (lookup == 1)
                {
                    throw new InvalidOperationException("database is starting");
                }
            },
        };

        using var host = BuildHost(feed, _ => { });
        await host.StartAsync();
        await Within(feed.Reading, "one failed lookup must not stop the service");
        await host.StopAsync();

        feed.PositionLookups.Should().Be(2);
    }

    [Fact]
    public async Task A_failing_position_lookup_during_a_resync_does_not_stop_the_service()
    {
        var expired = new FakeHistory { OldestReadable = 1 };
        expired.Write();
        await _store.SaveAsync("default", new Checkpoint("0"));

        var feed = new HistoryFeed(expired)
        {
            OnPosition = lookup =>
            {
                if (lookup == 1)
                {
                    throw new InvalidOperationException("connection dropped");
                }
            },
        };

        using var host = BuildHost(feed, _ => { });
        await host.StartAsync();
        await Within(feed.Reading, "the resync should be tried again");
        await host.StopAsync();

        (await _store.LoadAsync("default")).Should().Be(new Checkpoint("1"));
    }

    [Fact]
    public async Task A_feed_that_cannot_resume_stores_nothing_and_starts_from_now()
    {
        Checkpoint? requested = null;
        var feed = new HistoryFeed(_history)
        {
            Capabilities = FakeFeed.Caps(ChangeDetail.DatabaseChanged, durable: false),
            OnRead = (_, from) => requested = from,
        };

        using var host = BuildHost(feed, _ => { });
        await host.StartAsync();
        await Within(feed.Reading, "the feed should start reading");
        await host.StopAsync();

        requested.Should().Be(Checkpoint.Now);
        feed.PositionLookups.Should().Be(0);
        (await _store.LoadAsync("default")).Should().BeNull();
    }

    /// <summary>Starts a second host on the same store and history, and waits for one batch.</summary>
    private async Task<List<string>> PositionsHandledAfterRestartAsync(FakeHistory? history = null)
    {
        var seen = new List<string>();
        var handled = Signal();

        using var second = BuildHost(new HistoryFeed(history ?? _history), batch =>
        {
            seen.Add(batch.Position.Value);
            handled.TrySetResult(true);
        });

        await second.StartAsync();
        await CompletesAsync(handled.Task, TimeSpan.FromSeconds(2));
        await second.StopAsync();
        return seen;
    }

    private IHost BuildHost(HistoryFeed feed, Action<ChangeBatch> handle)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDbSignal(o =>
        {
            o.InitialRetryDelay = TimeSpan.FromMilliseconds(10);
            o.MaxRetryDelay = TimeSpan.FromMilliseconds(50);
            o.UseFeed(_ => feed);
        })
        .UseCheckpointStore(_store)
        .AddHandler((batch, _) =>
        {
            handle(batch);
            return Task.CompletedTask;
        });
        return builder.Build();
    }

    private static TaskCompletionSource<bool> Signal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Within(Task task, string because) =>
        (await CompletesAsync(task, Patience)).Should().BeTrue(because);

    private static async Task<bool> CompletesAsync(Task task, TimeSpan patience)
    {
        try
        {
            await task.WaitAsync(patience);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }
}
