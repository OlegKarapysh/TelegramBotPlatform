namespace TelegramBotPlatform.Persistence;

/// <summary>
/// Runs a read-modify-write until it lands, re-reading when another request moved the row underneath it.
/// <para>
/// Every model store does the same thing: read the row, apply the change, save. Between the read and the
/// save another request can delete or insert that row, and EF then fails the save — a concurrency conflict
/// when the row it meant to update is gone, a duplicate key when the row it meant to insert has appeared.
/// Neither is a programmer error and neither is worth a 500: the caller asked for an end state that is still
/// reachable, so the answer is to look again and apply the change to what is actually there now.
/// </para>
/// <para>
/// Only the entries the failed save was carrying are detached, never the whole change tracker — the same
/// scoped <see cref="DbContext"/> is shared with everything else handling this request, and clearing it
/// wholesale would strip tracking from entities that have nothing to do with this write. A failure that
/// names no entries cannot be re-read blind, so it is left to propagate.
/// </para>
/// </summary>
public static class ConcurrentWrite
{
    /// <summary>
    /// Enough to outlast a burst of writers racing for one row, and small enough that a genuine, permanent
    /// constraint violation still surfaces promptly rather than being retried at length first.
    /// </summary>
    private const int _maxAttempts = 4;

    /// <summary>
    /// Runs <paramref name="readModifyWrite"/>, retrying it from its own read when a concurrent writer makes
    /// the save fail. The delegate MUST re-read the row it changes on every invocation — a closure over an
    /// entity loaded outside it would re-apply the same stale view on each attempt.
    /// </summary>
    public static async Task<T> Run<T>(
        Func<CancellationToken, Task<T>> readModifyWrite, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await readModifyWrite(cancellationToken);
            }
            catch (DbUpdateException exception) when (attempt < _maxAttempts && exception.Entries.Count > 0)
            {
                foreach (var entry in exception.Entries)
                {
                    entry.State = EntityState.Detached;
                }
            }
        }
    }

    /// <inheritdoc cref="Run{T}"/>
    public static async Task Run(
        Func<CancellationToken, Task> readModifyWrite, CancellationToken cancellationToken) =>
        await Run<object?>(
            async token =>
            {
                await readModifyWrite(token);

                return null;
            },
            cancellationToken);
}