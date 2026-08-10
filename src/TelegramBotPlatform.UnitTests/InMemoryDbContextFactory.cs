using Microsoft.EntityFrameworkCore;
using TelegramBotPlatform.Persistence;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// Creates a <see cref="PlatformDbContext"/> backed by the EF Core in-memory provider,
/// so repository tests stay pure (no network, no filesystem, no real database).
/// </summary>
internal static class InMemoryDbContextFactory
{
    public static PlatformDbContext Create() => Create(Guid.NewGuid().ToString());

    /// <summary>
    /// A context over a <b>named</b> database, so several contexts can share one store. That is what makes a
    /// concurrency test possible: in the running host each request gets its own scoped context over the same
    /// database, and a race between two of them is invisible to a test where every context has its own.
    /// </summary>
    public static PlatformDbContext Create(string databaseName) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options);
}