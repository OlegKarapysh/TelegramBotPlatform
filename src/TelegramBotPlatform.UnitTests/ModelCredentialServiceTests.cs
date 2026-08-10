using System.Text;
using FluentResults;
using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Public;
using TelegramBotPlatform.Public.Bots;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// The credential resolution ladder — the bot's own, then the platform default, then nothing — and the two
/// things that must stay true of every rung: what is stored is ciphertext, and what is read back is never
/// the key.
/// </summary>
public sealed class ModelCredentialServiceTests
{
    private const long BotId = 7;

    [Fact]
    public async Task Resolve_PrefersTheBotsOwnCredential()
    {
        var service = CreateService(out _);
        await service.SetPlatform("sk-platform", TestContext.Current.CancellationToken);
        await service.SetForBot(BotId, "sk-this-bot", TestContext.Current.CancellationToken);

        var result = await service.Resolve(BotId, TestContext.Current.CancellationToken);

        Assert.Equal(new ResolvedCredential("sk-this-bot", CredentialScope.Bot), result.Value);
    }

    [Fact]
    public async Task Resolve_FallsBackToThePlatformDefault_WhenTheBotHasNone()
    {
        var service = CreateService(out _);
        await service.SetPlatform("sk-platform", TestContext.Current.CancellationToken);

        var result = await service.Resolve(BotId, TestContext.Current.CancellationToken);

        Assert.Equal(new ResolvedCredential("sk-platform", CredentialScope.Platform), result.Value);
    }

    [Fact]
    public async Task Resolve_ReportsNotConfigured_WhenNeitherScopeHasOne()
    {
        var service = CreateService(out _);

        var result = await service.Resolve(BotId, TestContext.Current.CancellationToken);

        Assert.IsType<NotConfiguredError>(result.Errors.Single());
    }

    [Fact]
    public async Task SetPlatform_Replaces_RatherThanAddingASecondCredential()
    {
        var service = CreateService(out _);
        await service.SetPlatform("sk-first", TestContext.Current.CancellationToken);

        await service.SetPlatform("sk-second", TestContext.Current.CancellationToken);

        // The replacement is live immediately — no restart — and the superseded key is gone rather than
        // sitting behind it. ("Exactly one platform row" is the database's job, via the unique index that
        // treats the platform row's null bot id as a value; here what is pinned is that the later write is
        // the one that answers.)
        var resolved = await service.Resolve(BotId, TestContext.Current.CancellationToken);
        Assert.Equal("sk-second", resolved.Value.ApiKey);
        var status = await service.PlatformStatus(TestContext.Current.CancellationToken);
        Assert.Equal(CredentialScope.Platform, status.Scope);
    }

    [Fact]
    public async Task RemoveForBot_FallsTheBotBack_ToThePlatformDefault()
    {
        var service = CreateService(out _);
        await service.SetPlatform("sk-platform", TestContext.Current.CancellationToken);
        await service.SetForBot(BotId, "sk-this-bot", TestContext.Current.CancellationToken);

        await service.RemoveForBot(BotId, TestContext.Current.CancellationToken);

        var resolved = await service.Resolve(BotId, TestContext.Current.CancellationToken);
        Assert.Equal(new ResolvedCredential("sk-platform", CredentialScope.Platform), resolved.Value);
    }

    [Fact]
    public async Task RemovePlatform_LeavesABotWithItsOwnCredential_Working()
    {
        // The edge an operator hits when retiring a shared key: the bots that were carried by the default
        // stop, and the ones that brought their own are untouched.
        var service = CreateService(out _);
        await service.SetPlatform("sk-platform", TestContext.Current.CancellationToken);
        await service.SetForBot(BotId, "sk-this-bot", TestContext.Current.CancellationToken);

        await service.RemovePlatform(TestContext.Current.CancellationToken);

        Assert.Equal("sk-this-bot", (await service.Resolve(BotId, TestContext.Current.CancellationToken)).Value.ApiKey);
        Assert.True((await service.Resolve(999, TestContext.Current.CancellationToken)).IsFailed);
    }

    [Fact]
    public async Task Remove_Succeeds_WhenThereWasNothingToRemove()
    {
        var service = CreateService(out _);

        var exception = await Record.ExceptionAsync(async () =>
        {
            await service.RemovePlatform(TestContext.Current.CancellationToken);
            await service.RemoveForBot(BotId, TestContext.Current.CancellationToken);
        });

        Assert.Null(exception);
    }

    [Fact]
    public async Task SetForBot_Fails_ForABotThatDoesNotExist()
    {
        var service = CreateService(out var store);

        var result = await service.SetForBot(999, "sk-orphan", TestContext.Current.CancellationToken);

        Assert.True(result.IsFailed);
        Assert.Contains("was not found", result.Errors.Single().Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(store.BotWrites);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SetPlatform_Fails_ForABlankKey(string apiKey)
    {
        var service = CreateService(out var store);

        var result = await service.SetPlatform(apiKey, TestContext.Current.CancellationToken);

        Assert.True(result.IsFailed);
        Assert.Equal(0, store.PlatformWrites);
    }

    [Fact]
    public async Task WhatIsStored_IsCiphertext_NotTheKey()
    {
        var service = CreateService(out var store);

        await service.SetPlatform("sk-plaintext-never-at-rest", TestContext.Current.CancellationToken);

        // The fake protector's "encryption" is reversible on purpose, so this is not a strength claim — it
        // pins that the service protects on the way in at all, which is what shares the bot-token key ring.
        Assert.DoesNotContain(
            "sk-plaintext-never-at-rest",
            Encoding.UTF8.GetString(store.Platform!),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_ReportsTheRungThatWouldAnswer_AndNeverTheKey()
    {
        var service = CreateService(out _);
        await service.SetPlatform("sk-platform", TestContext.Current.CancellationToken);
        await service.SetForBot(BotId, "sk-this-bot", TestContext.Current.CancellationToken);

        var status = await service.BotStatus(BotId, TestContext.Current.CancellationToken);

        Assert.True(status.Configured);
        Assert.Equal(CredentialScope.Bot, status.Scope);
        Assert.NotNull(status.UpdatedAt);
        Assert.DoesNotContain(
            typeof(CredentialStatus).GetProperties(),
            property => property.PropertyType == typeof(string) || property.PropertyType == typeof(byte[]));
    }

    [Fact]
    public async Task Status_ReportsNothingConfigured_WhenNeitherScopeHasOne()
    {
        var service = CreateService(out _);

        var status = await service.BotStatus(BotId, TestContext.Current.CancellationToken);

        Assert.False(status.Configured);
        Assert.Null(status.Scope);
        Assert.Null(status.UpdatedAt);
    }

    private static ModelCredentialService CreateService(out FakeCredentialStore store)
    {
        store = new FakeCredentialStore();
        var registry = new FakeBotRegistry();
        registry.Seed(BotId);

        return new ModelCredentialService(store, registry, new ReversingTokenProtector());
    }

    private sealed class FakeCredentialStore : IModelCredentialStore
    {
        private readonly Dictionary<long, byte[]> _byBot = new();

        public byte[]? Platform { get; private set; }

        /// <summary>Counts writes rather than rows, so "replace" can be told from "add a second one".</summary>
        public int PlatformWrites { get; private set; }

        public IReadOnlyDictionary<long, byte[]> BotWrites => _byBot;

        public Task SetPlatform(byte[] encryptedValue, CancellationToken cancellationToken = default)
        {
            Platform = encryptedValue;
            PlatformWrites++;

            return Task.CompletedTask;
        }

        public Task SetForBot(long botId, byte[] encryptedValue, CancellationToken cancellationToken = default)
        {
            _byBot[botId] = encryptedValue;

            return Task.CompletedTask;
        }

        public Task<bool> RemovePlatform(CancellationToken cancellationToken = default)
        {
            var had = Platform is not null;
            Platform = null;

            return Task.FromResult(had);
        }

        public Task<bool> RemoveForBot(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_byBot.Remove(botId));

        public Task<StoredModelCredential?> GetPlatform(CancellationToken cancellationToken = default) =>
            Task.FromResult(Platform is null
                ? null
                : new StoredModelCredential(CredentialScope.Platform, Platform, DateTime.UtcNow));

        public Task<StoredModelCredential?> Resolve(long botId, CancellationToken cancellationToken = default)
        {
            if (_byBot.TryGetValue(botId, out var own))
            {
                return Task.FromResult<StoredModelCredential?>(
                    new StoredModelCredential(CredentialScope.Bot, own, DateTime.UtcNow));
            }

            return GetPlatform(cancellationToken);
        }
    }

    /// <summary>Reverses rather than encrypts — enough to tell "protected on the way in" from "stored as typed".</summary>
    private sealed class ReversingTokenProtector : ITokenProtector
    {
        public byte[] Protect(string plaintextToken) =>
            Encoding.UTF8.GetBytes(new string(plaintextToken.Reverse().ToArray()));

        public string Unprotect(byte[] protectedToken) =>
            new(Encoding.UTF8.GetString(protectedToken).Reverse().ToArray());
    }

    private sealed class FakeBotRegistry : IBotRegistry
    {
        private readonly HashSet<long> _bots = [];

        public void Seed(long botId) => _bots.Add(botId);

        public Task<BotRegistration?> Get(long botId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_bots.Contains(botId)
                ? new BotRegistration(botId, botId, null, $"Bot {botId}", "echo", BotStatus.Active, DateTime.UtcNow, DateTime.UtcNow)
                : null);

        public Task<Result<BotRegistration>> Add(
            long telegramBotId, string? username, string label, string behaviorKey, byte[] encryptedToken,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<byte[]?> GetEncryptedToken(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<BotRegistration>> List(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> UpdateStatus(long botId, BotStatus status, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> UpdateToken(
            long botId, long telegramBotId, byte[] encryptedToken, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result> Remove(long botId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}