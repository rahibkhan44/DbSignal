namespace DbSignal;

/// <summary>
/// A feed that can say where "now" is, as a checkpoint that can be stored and resumed from.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Checkpoint.Now"/> is a request, not a position: every time it is read it means
/// a later moment. Storing it saves nothing. This turns it into a real position, so a caller
/// can store its starting point <em>before</em> reading, and a restart that happens before the
/// first batch is handled returns to the same place instead of skipping what came between.
/// </para>
/// <para>
/// Separate from <see cref="IChangeFeed"/> so that existing implementations keep compiling.
/// Any feed that reports <see cref="FeedCapabilities.DurableAcrossRestart"/> should implement
/// it. Without it, the hosting package cannot protect changes made before the first batch.
/// </para>
/// </remarks>
public interface IPositionedChangeFeed : IChangeFeed
{
    /// <summary>
    /// Reads the current position. Passing it to <see cref="IChangeFeed.ReadAsync"/>, now or
    /// after a restart, delivers every change made after this call.
    /// </summary>
    /// <param name="ct">Cancels the read.</param>
    /// <exception cref="ProvisioningRequiredException">The database is missing one-time setup.</exception>
    Task<Checkpoint> GetCurrentPositionAsync(CancellationToken ct = default);
}
