namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>
/// A behavior that answers with whatever the model said — the shortest thing that exercises the seam end to
/// end, so a test's payoff assertion can be a bot's reply rather than an internal call.
/// <para>
/// It reaches the model only through <c>IBotUpdateContext.Model</c> and never names a provider, a credential
/// or a model id, which is the same position a real extension is in. Registered into the running catalog
/// rather than uploaded, because what is under test here is the seam and not the loader.
/// </para>
/// </summary>
public sealed class ModelCallingBehavior(string key = ModelCallingBehavior.DefaultKey) : IBotBehavior
{
    public const string DefaultKey = "test-model-caller";

    public string Key { get; } = key;

    public string DisplayName => $"Model caller ({Key})";

    public string ContractVersion => BehaviorContractVersion.Current;

    /// <summary>
    /// The prompt this behavior supplies with every request. Settable so a test can drive the "behavior
    /// supplies one" half of prompt resolution; null is a behavior that supplies none.
    /// </summary>
    public string? SystemPrompt { get; set; }

    /// <summary>The failures this behavior was handed, so a test can assert on the category a bot really saw.</summary>
    public IReadOnlyList<ModelError> Failures
    {
        get
        {
            lock (_failures)
            {
                return _failures.ToArray();
            }
        }
    }

    private readonly List<ModelError> _failures = [];

    public async Task HandleUpdate(IBotUpdateContext context, CancellationToken cancellationToken)
    {
        var message = context.Update.Message;
        if (message?.Text is not { } text)
        {
            return;
        }

        var request = new ModelRequest([new ModelTurn(ModelTurnRole.User, text)], SystemPrompt);
        var result = await context.Model.Complete(request, cancellationToken);

        // Answering even on failure is what a real behavior is required to do, and it is also what makes a
        // failure observable to a test: silence would be indistinguishable from an update that never landed.
        var reply = result.IsSuccess ? result.Value.Text : Explain(result.Errors[0]);

        await context.Client.SendMessage(message.Chat.Id, reply, cancellationToken: cancellationToken);
    }

    private string Explain(IError error)
    {
        if (error is ModelError modelError)
        {
            lock (_failures)
            {
                _failures.Add(modelError);
            }
        }

        // The scope is included because a real behavior reporting "your key was rejected" without saying
        // WHICH key would leave an operator with two candidates and no way to choose — and because it is
        // the per-bot, observable form of the platform having resolved the right one.
        return error switch
        {
            InvalidCredentialError invalid => $"failed: {nameof(InvalidCredentialError)}({invalid.Scope})",
            _ => $"failed: {error.GetType().Name}"
        };
    }
}