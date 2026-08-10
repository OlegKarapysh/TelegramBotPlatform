namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// A clock a test moves by hand, so a rolling window can be driven across its boundary without waiting for
/// one. Hand-written rather than taken from a package, for the same reason every other collaborator here is.
/// <para>
/// Only <see cref="GetUtcNow"/> is overridden, because that is the whole of what the rate limiter asks a
/// clock for. Anything reaching for a timer through this provider would get the base class's real one, which
/// would be a silent surprise — hence this note rather than a partial implementation of one.
/// </para>
/// </summary>
public sealed class TestTimeProvider(DateTimeOffset? start = null) : TimeProvider
{
    private DateTimeOffset _now = start ?? new DateTimeOffset(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}