using System.Globalization;
using System.Runtime.CompilerServices;

namespace DbSignal.Hosting.Tests;

/// <summary>
/// A stand-in for a database that keeps its change history. It outlives any one feed, so a
/// test can stop one host, write while nothing is reading, and start another host.
/// </summary>
internal sealed class FakeHistory
{
    private int _version;

    /// <summary>The version of the latest change.</summary>
    public int Version => Volatile.Read(ref _version);

    /// <summary>The oldest position still readable. Older ones need a resync.</summary>
    public int OldestReadable { get; init; }

    /// <summary>One change made by another application.</summary>
    public void Write() => Interlocked.Increment(ref _version);
}

/// <summary>
/// A durable feed over a <see cref="FakeHistory"/>. Like the real providers, it advances its
/// own cursor before it yields and never offers a batch twice.
/// </summary>
internal sealed class HistoryFeed : IPositionedChangeFeed
{
    private readonly FakeHistory _history;
    private readonly TaskCompletionSource<bool> _reading =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public HistoryFeed(FakeHistory history) => _history = history;

    public FeedCapabilities Capabilities { get; init; } = FakeFeed.Caps(ChangeDetail.KeysChanged);

    public string ProviderName => "Fake history";

    /// <summary>Completes once a read has fixed its starting point.</summary>
    public Task Reading => _reading.Task;

    /// <summary>Runs as each read begins, with the read's number. Throw to fault that read.</summary>
    public Action<int, Checkpoint>? OnRead { get; init; }

    /// <summary>Runs before each position lookup, with its number. Throw to fault it.</summary>
    public Action<int>? OnPosition { get; init; }

    public int Reads { get; private set; }

    public int PositionLookups { get; private set; }

    public Task<Checkpoint> GetCurrentPositionAsync(CancellationToken ct = default)
    {
        OnPosition?.Invoke(++PositionLookups);
        return Task.FromResult(At(_history.Version));
    }

    public async IAsyncEnumerable<ChangeBatch> ReadAsync(
        Checkpoint from, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();

        var lastSeen = from.IsNow ? _history.Version : int.Parse(from.Value, CultureInfo.InvariantCulture);
        OnRead?.Invoke(++Reads, from);

        if (lastSeen < _history.OldestReadable)
        {
            throw new ResyncRequiredException("history expired");
        }

        _reading.TrySetResult(true);

        while (true)
        {
            var current = _history.Version;
            if (current > lastSeen)
            {
                lastSeen = current;
                yield return FakeFeed.Batch(At(current).Value);
            }

            await Task.Delay(5, ct).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => default;

    private static Checkpoint At(int version) => new(version.ToString(CultureInfo.InvariantCulture));
}
