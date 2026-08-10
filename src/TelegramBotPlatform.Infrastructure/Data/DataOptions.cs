namespace TelegramBotPlatform.Infrastructure.Data;

/// <summary>
/// Everything that bounds bot storage. Every value has a default that needs no configuration, so a platform
/// runs correctly with no <c>Data</c> section at all; an operator tightens or loosens them through the usual
/// options pattern.
/// <para>
/// The first four bound <b>one bot's use</b>, so exhausting any of them affects only that bot. The last three
/// bound <b>platform operations</b> — a sweep and two lifecycle steps — and are not per bot.
/// </para>
/// </summary>
public sealed record DataOptions
{
    public const string SectionName = "Data";

    /// <summary>How long one statement may run before it is abandoned and reported as a failure.</summary>
    public TimeSpan StatementTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The most rows one statement may return. Enforced <em>while</em> reading, so an oversized result fails
    /// within the budget rather than after the host has already materialised it.
    /// </summary>
    [Range(1, 1_000_000)]
    public int MaxRows { get; init; } = 1_000;

    /// <summary>Concurrent storage connections one bot may hold, so it cannot exhaust the pool others need.</summary>
    [Range(1, 64)]
    public int MaxConnectionsPerBot { get; init; } = 4;

    /// <summary>
    /// The size one bot's store may reach before writes are refused. Reads keep working: a bot that has
    /// stored too much should stop growing, not go silent.
    /// </summary>
    [Range(1_048_576, long.MaxValue)]
    public long MaxStoreBytes { get; init; } = 268_435_456;

    /// <summary>
    /// How often every store's size is measured. Also the bound on how far a store can overshoot
    /// <see cref="MaxStoreBytes"/> before writes start failing — one interval's worth of writing.
    /// </summary>
    public TimeSpan FootprintInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The whole-fleet budget for a replacement that upgrades stores. Exceeding it rolls every store back and
    /// refuses the replacement, leaving the previous package serving.
    /// </summary>
    public TimeSpan UpgradeBudget { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long creating or reattaching one store may take during bot registration. Exceeding it fails the
    /// registration, which then unwinds its own registry write rather than leaving a bot with no store.
    /// </summary>
    public TimeSpan RegistrationTimeout { get; init; } = TimeSpan.FromSeconds(30);
}