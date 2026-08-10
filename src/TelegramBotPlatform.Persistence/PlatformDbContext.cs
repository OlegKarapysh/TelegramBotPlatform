using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;

namespace TelegramBotPlatform.Persistence;

public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options)
    : DbContext(options), IDataProtectionKeyContext
{
    /// <summary>
    /// Postgres schema this platform owns. A dedicated schema (plus its own <c>__EFMigrationsHistory</c>
    /// table, which EF places here by default) keeps the platform tables cleanly namespaced and lets other
    /// bot data live in their own schemas on the same database.
    /// </summary>
    public const string Schema = "platform";

    public DbSet<BotRegistrationEntity> Bots => Set<BotRegistrationEntity>();

    /// <summary>Per-bot model configuration. Deleted with its bot.</summary>
    public DbSet<BotModelConfigurationEntity> BotModelConfigurations => Set<BotModelConfigurationEntity>();

    /// <summary>Provider credentials, encrypted. One platform default plus at most one override per bot.</summary>
    public DbSet<ModelCredentialEntity> ModelCredentials => Set<ModelCredentialEntity>();

    /// <summary>Per-bot model consumption for the current month. Outlives its bot — see the mapping below.</summary>
    public DbSet<BotModelUsageEntity> BotModelUsage => Set<BotModelUsageEntity>();

    /// <summary>Where each bot store lives and what state it is in. Outlives its bot — see the mapping below.</summary>
    public DbSet<BotStoreEntity> BotStores => Set<BotStoreEntity>();

    /// <summary>Data Protection key ring (see <c>ITokenProtector</c>), persisted here so bot tokens stay decryptable across restarts/redeploys.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<BotRegistrationEntity>(bot =>
        {
            bot.HasKey(b => b.Id);
            bot.HasIndex(b => b.TelegramBotId).IsUnique();
            bot.Property(b => b.Label).HasMaxLength(128);
            bot.Property(b => b.BehaviorKey).HasMaxLength(128);
            bot.Property(b => b.Status).HasConversion<string>().HasMaxLength(32);
        });

        modelBuilder.Entity<BotModelConfigurationEntity>(configuration =>
        {
            configuration.HasKey(c => c.BotId);
            // The key IS the bot's id, so it is never generated for us.
            configuration.Property(c => c.BotId).ValueGeneratedNever();
            configuration.Property(c => c.Model).HasMaxLength(128);

            configuration.HasOne<BotRegistrationEntity>()
                .WithOne()
                .HasForeignKey<BotModelConfigurationEntity>(c => c.BotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ModelCredentialEntity>(credential =>
        {
            credential.HasKey(c => c.Id);
            credential.Property(c => c.Scope).HasConversion<string>().HasMaxLength(16);
            // Exactly one platform credential and at most one per bot.
            //
            // AreNullsDistinct(false) is what actually makes the platform half of that true, and it is easy
            // to drop as noise. The platform row is the one with a NULL BotId, and under the SQL default two
            // NULLs are distinct — so a plain unique index would happily admit a second platform credential,
            // after which the resolve read finds two rows and throws. Postgres 15 added NULLS NOT DISTINCT
            // for exactly this; the deployment targets 17.
            credential.HasIndex(c => new { c.Scope, c.BotId }).IsUnique().AreNullsDistinct(false);

            credential.HasOne<BotRegistrationEntity>()
                .WithMany()
                .HasForeignKey(c => c.BotId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BotModelUsageEntity>(usage =>
        {
            usage.HasKey(u => u.BotId);
            usage.Property(u => u.BotId).ValueGeneratedNever();
            usage.Property(u => u.BotLabel).HasMaxLength(128);

            // The one accumulating row in the schema, so the one that needs a concurrency token: every other
            // store overwrites what it read, where a last-writer-wins race costs nothing, but an increment
            // that loses a race loses a provider attempt out of the month's total. See the entity.
            usage.Property(u => u.Version).IsConcurrencyToken();

            // DELIBERATELY NO FOREIGN KEY to Bots, and this is the point rather than an omission. Removing a
            // bot deletes its configuration and its credential through the two cascades above, but this row
            // has to SURVIVE that: the month still has to reconcile for a bot retired part-way through it,
            // so a cascade here would delete exactly the row that must be kept. BotRegistrationService
            // stamps it BotRemoved instead, and the month-boundary sweep is what eventually clears it.
        });

        modelBuilder.Entity<BotStoreEntity>(store =>
        {
            store.HasKey(s => s.Id);
            store.Property(s => s.BehaviorKey).HasMaxLength(128);
            // Postgres folds identifiers at 63 bytes, so a longer name would be silently truncated into a
            // different one than the row records.
            store.Property(s => s.SchemaName).HasMaxLength(63);
            store.Property(s => s.RoleName).HasMaxLength(63);

            // The natural key, and the lookup that makes re-registration reattach instead of starting empty.
            store.HasIndex(s => new { s.TelegramBotId, s.BehaviorKey }).IsUnique();

            // A registered bot has one behavior, so it has at most one store. Filtered, because every
            // orphaned row carries a NULL here and NULLs must not collide with each other.
            store.HasIndex(s => s.BotId).IsUnique().HasFilter("\"BotId\" IS NOT NULL");

            // DELIBERATELY NO FOREIGN KEY to Bots, for the opposite reason to the two cascades above rather
            // than the same one as BotModelUsage. A credential must never outlive its bot; a bot's DATA must,
            // because removal is recoverable and destroying data is an explicit, confirmed operator action.
            // A cascade here would turn "the operator removed a bot" into "the operator destroyed its data",
            // silently, which is the one thing FR-022 forbids. BotRegistrationService nulls BotId instead.
        });
    }
}