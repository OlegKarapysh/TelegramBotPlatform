using System.Collections.Concurrent;
using FluentResults;
using TelegramBotPlatform.Application.Models;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.UnitTests;

/// <summary>
/// A model provider that answers from a script and records what it was asked, instead of calling one.
/// <para>
/// This is the seam the whole feature is designed around: everything <em>above</em> the provider port —
/// prompt resolution, limits, reduction, retry, metering, classification — stays production code, so a test
/// asserting on <see cref="Calls"/> is asserting on the request the platform really built.
/// </para>
/// <para>
/// A recorded call carries the credential's <b>scope</b> and never its value. The suite has to be as
/// credential-free as the platform, and the scope is the part a test needs anyway: it is how "this bot used
/// its own key and that one used the platform default" is proved.
/// </para>
/// </summary>
public sealed class ScriptedModelProvider : IModelProvider
{
    private readonly ConcurrentQueue<RecordedProviderCall> _calls = new();
    private readonly ConcurrentQueue<ModelError> _failures = new();
    private readonly ConcurrentDictionary<long, string> _answersByBot = new();

    private string _answer = "scripted answer";
    private ModelUsage _usage = new(0, 0);
    private TimeSpan _delay = TimeSpan.Zero;

    /// <summary>Every call the platform made, oldest first.</summary>
    public IReadOnlyList<RecordedProviderCall> Calls => _calls.ToArray();

    /// <summary>What every bot without its own scripted answer gets back.</summary>
    public void Answer(string text, ModelUsage? usage = null)
    {
        _answer = text;
        _usage = usage ?? _usage;
    }

    /// <summary>An answer for one bot only — how a test tells two bots' traffic apart.</summary>
    public void AnswerFor(long botId, string text) => _answersByBot[botId] = text;

    /// <summary>Fails the next <paramref name="times"/> calls with this category, then answers normally again.</summary>
    public void Fail(ModelError error, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            _failures.Enqueue(error);
        }
    }

    /// <summary>Makes every call take this long — for the deadlines, which are the one thing a clock cannot fake.</summary>
    public void Delay(TimeSpan delay) => _delay = delay;

    /// <summary>The provider as one bot's update scope sees it, so recorded calls carry that bot's id.</summary>
    public IModelProvider ForBot(Func<long> currentBotId) => new BotScoped(this, currentBotId);

    public Task<Result<ProviderCompletion>> Complete(
        ProviderRequest request, ProviderCredential credential, CancellationToken cancellationToken) =>
        Complete(botId: null, request, credential, cancellationToken);

    private async Task<Result<ProviderCompletion>> Complete(
        long? botId, ProviderRequest request, ProviderCredential credential, CancellationToken cancellationToken)
    {
        // Recorded before it is delayed or failed: "the platform asked" and "the provider refused" are
        // different facts, and a test about the second still needs the first.
        _calls.Enqueue(new RecordedProviderCall(
            botId,
            request.Model,
            request.SystemPrompt,
            request.Turns,
            request.Temperature,
            request.TopP,
            credential.Scope));

        if (_delay > TimeSpan.Zero)
        {
            await Task.Delay(_delay, cancellationToken);
        }

        if (_failures.TryDequeue(out var failure))
        {
            return failure;
        }

        var text = botId is { } id && _answersByBot.TryGetValue(id, out var forBot) ? forBot : _answer;

        return new ProviderCompletion(text, _usage);
    }

    private sealed class BotScoped(ScriptedModelProvider provider, Func<long> currentBotId) : IModelProvider
    {
        public Task<Result<ProviderCompletion>> Complete(
            ProviderRequest request, ProviderCredential credential, CancellationToken cancellationToken) =>
            // Read at call time, not at construction: the bot is ambient to the update being handled.
            provider.Complete(currentBotId(), request, credential, cancellationToken);
    }
}

/// <summary>
/// One request as the provider received it. Carries the credential's <b>scope</b> and never its value —
/// see <see cref="ScriptedModelProvider"/>.
/// </summary>
public sealed record RecordedProviderCall(
    long? BotId,
    string Model,
    string? SystemPrompt,
    IReadOnlyList<ModelTurn> Turns,
    float? Temperature,
    float? TopP,
    CredentialScope CredentialScope);