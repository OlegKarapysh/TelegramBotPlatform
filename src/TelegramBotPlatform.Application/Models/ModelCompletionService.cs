namespace TelegramBotPlatform.Application.Models;

/// <summary>
/// The orchestrator behind <see cref="IModelCompletion"/>: it resolves what the bot is configured with,
/// reduces the submission to fit, attempts it under two deadlines and the bot's rate limit, meters every
/// attempt, and maps the outcome back into the seam's vocabulary.
/// <para>
/// The bot is a <b>parameter</b> rather than ambient state, so this service is a plain unit testable against
/// fakes. Binding it to the update's bot is <c>BotModelCompletion</c>'s job.
/// </para>
/// </summary>
public sealed class ModelCompletionService(
    IModelConfigurationStore configurationStore,
    ModelCredentialService credentials,
    IModelProvider provider,
    ModelRateLimiter rateLimiter,
    ModelUsageService usage,
    ModelHealthSignal health,
    ModelDefaults defaults)
{
    /// <summary>The interval the first retry is drawn from; doubled for each retry after it.</summary>
    private static readonly TimeSpan _baseBackoff = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The longest any single backoff may grow to. The total budget bounds the operation in any case; this
    /// stops one retry from swallowing all of it and leaving no room for the attempt it was waiting for.
    /// </summary>
    private static readonly TimeSpan _maxBackoff = TimeSpan.FromSeconds(8);

    public async Task<Result<ModelAnswer>> Complete(
        long botId, ModelRequest request, CancellationToken cancellationToken)
    {
        var configuration = await configurationStore.Get(botId, cancellationToken);
        if (configuration is null)
        {
            // Unconditional, whether or not the behavior declared it needs a model: there is no model name
            // to call with. Declaring a requirement gates REGISTRATION, not this seam — a behavior that
            // never declared one and reaches for a model on an unconfigured bot gets the same answer.
            return Failed(new NotConfiguredError(
                $"Bot {botId} has no model configured. Set one with PUT /admin/bots/{botId}/model."));
        }

        var credential = await credentials.Resolve(botId, cancellationToken);
        if (credential.IsFailed)
        {
            return credential.Errors.OfType<ModelError>().FirstOrDefault() is { } unresolved
                ? Failed(unresolved)
                : credential.ToResult<ModelAnswer>();
        }

        var settings = configuration.Settings;
        var (prompt, promptSource) = ResolveSystemPrompt(settings.SystemPrompt, request.SystemPrompt);

        var submission = Reduce(
            prompt, promptSource, request.Turns, settings.ContextCharacterLimit ?? defaults.ContextCharacterLimit);
        if (submission.IsFailed)
        {
            return Failed(submission.Errors.OfType<ModelError>().First());
        }

        var providerRequest = new ProviderRequest(
            settings.Model,
            prompt,
            submission.Value.Turns,
            // From the bot's configuration, never from the request: generation settings are the operator's,
            // and there is deliberately nothing a behavior can put in a ModelRequest that reaches either.
            settings.Temperature,
            settings.TopP);

        // The scope travels with the key rather than being looked up again, so a provider rejecting it can
        // name the rung that was actually used — the only way an operator learns which of the two to fix,
        // since nothing verifies a credential when it is set.
        var providerCredential = new ProviderCredential(credential.Value.ApiKey, credential.Value.Scope);

        return await Attempt(
            botId, providerRequest, providerCredential, settings, submission.Value.Reduced, cancellationToken);
    }

    /// <summary>
    /// The attempt loop: at most <c>1 + MaxRetries</c> provider calls, each preceded by a rate-limit check,
    /// each bounded by its own deadline, and all of them together bounded by the operation's budget.
    /// <para>
    /// The two deadlines are nested rather than alternative. A single hung call is cut off by the attempt
    /// deadline and may be worth another try; a request that keeps almost-working is cut off by the budget,
    /// which bounds the <em>wait</em> — and therefore bounds backoff as well as work, since a retry that
    /// could not finish inside what is left is not worth sleeping for.
    /// </para>
    /// </summary>
    private async Task<Result<ModelAnswer>> Attempt(
        long botId,
        ProviderRequest request,
        ProviderCredential credential,
        BotModelSettings settings,
        bool submissionReduced,
        CancellationToken cancellationToken)
    {
        var attemptTimeout = settings.AttemptTimeout ?? defaults.AttemptTimeout;
        var totalBudget = settings.TotalBudget ?? defaults.TotalBudget;
        var maxRetries = settings.MaxRetries ?? defaults.MaxRetries;
        var answerLimit = settings.AnswerCharacterLimit ?? defaults.AnswerCharacterLimit;
        var requestsPerMinute = settings.RequestsPerMinute ?? defaults.RequestsPerMinute;

        var elapsed = Stopwatch.StartNew();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        operation.CancelAfter(totalBudget);

        for (var attempt = 0; ; attempt++)
        {
            // Inside the loop and before the call, so a retry is charged and checked exactly like a first
            // attempt (FR-046) — and so a refusal returns without the port being touched at all, which is
            // what makes "zero provider calls for the excess" structural rather than a timing hope.
            var permit = rateLimiter.TryAcquire(botId, requestsPerMinute);
            if (permit.IsFailed)
            {
                // Returned rather than retried, whichever ceiling was binding: asking the same limiter the
                // same question again cannot answer differently, and a bot near its limit spending its
                // remaining budget on attempts that will also be refused helps nobody.
                return Failed(permit.Errors.OfType<ModelError>().First());
            }

            Result<ProviderCompletion> completion;
            var budgetElapsed = false;

            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(operation.Token))
            {
                deadline.CancelAfter(attemptTimeout);

                try
                {
                    completion = await provider.Complete(request, credential, deadline.Token);
                }
                catch (OperationCanceledException)
                {
                    // Three causes arrive wearing the same exception, and they are three different outcomes.
                    // The order matters: the outer one is checked first because it is the only one with
                    // nobody left to report to.
                    cancellationToken.ThrowIfCancellationRequested();

                    budgetElapsed = operation.IsCancellationRequested;
                    completion = budgetElapsed ? BudgetElapsed(totalBudget) : AttemptElapsed(attemptTimeout);
                }
            }

            // One write per provider attempt, retries and failures alike — which is what makes the request
            // count a measure of what the platform attempted rather than of what the provider billed.
            await usage.RecordAttempt(botId, completion.ValueOrDefault?.Usage, cancellationToken);

            if (completion.IsSuccess)
            {
                health.RecordSuccess();

                return Bound(completion.Value, submissionReduced, answerLimit);
            }

            if (completion.Errors.OfType<ModelError>().FirstOrDefault() is not { } error)
            {
                // The port's contract says this cannot happen: every provider failure is a ModelError. If an
                // adapter ever breaks it, pass the error through untouched rather than inventing a category
                // for it — three separate consumers act on the category, and a wrong one misleads all three.
                return completion.ToResult<ModelAnswer>();
            }

            if (budgetElapsed || attempt >= maxRetries || !ModelFailureClassifier.IsRetryable(error))
            {
                return Failed(error);
            }

            var remaining = totalBudget - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return Failed(BudgetElapsed(totalBudget));
            }

            try
            {
                await Task.Delay(Backoff(attempt, remaining), operation.Token);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();

                return Failed(BudgetElapsed(totalBudget));
            }
        }
    }

    /// <summary>
    /// Fits the submission inside the bot's character bound by dropping <b>whole oldest turns</b>, never by
    /// cutting one mid-content: a turn that reached the model truncated would say something its author did
    /// not, which is worse than not sending it.
    /// <para>
    /// The bound covers the effective system prompt as well as the turns, because an operator who cannot see
    /// the prompt in the number cannot set the number. Two cases therefore end locally, with no provider call
    /// and nothing to retry: the prompt alone over the bound, which names <em>whose</em> prompt it was so the
    /// operator knows whether it is theirs to shorten; and a newest turn that will not fit beside a prompt
    /// that does, which names no prompt because the conversation is what to look at.
    /// </para>
    /// </summary>
    private static Result<ReducedSubmission> Reduce(
        string? prompt, PromptSource? promptSource, IReadOnlyList<ModelTurn> turns, int contextCharacterLimit)
    {
        var promptLength = prompt?.Length ?? 0;
        if (promptLength > contextCharacterLimit)
        {
            return new InputTooLongError(
                $"The {Describe(promptSource)} system prompt is {promptLength} characters, over this bot's "
                + $"{contextCharacterLimit}-character context limit.",
                promptSource);
        }

        var total = promptLength + turns.Sum(turn => turn.Content.Length);
        var dropped = 0;

        while (dropped < turns.Count && total > contextCharacterLimit)
        {
            total -= turns[dropped].Content.Length;
            dropped++;
        }

        if (dropped == turns.Count && turns.Count > 0)
        {
            return new InputTooLongError(
                $"The most recent turn does not fit within this bot's {contextCharacterLimit}-character "
                + "context limit alongside its system prompt.");
        }

        return new ReducedSubmission(dropped == 0 ? turns : turns.Skip(dropped).ToArray(), dropped > 0);
    }

    /// <summary>
    /// Truncates the answer to the bot's character bound and says so, so a behavior can tell a cut-off answer
    /// from a complete one rather than passing half a sentence off as the whole of it.
    /// <para>
    /// No derived provider-side output ceiling is sent. Turning a character limit into a token one needs a
    /// chars-per-token ratio that varies by language and content — the token arithmetic this feature's
    /// "characters, for both" choice exists to avoid. The cost is paying for text that is then discarded,
    /// bounded by the limit being the operator's own setting.
    /// </para>
    /// </summary>
    private static ModelAnswer Bound(ProviderCompletion completion, bool submissionReduced, int answerCharacterLimit)
    {
        var bounded = completion.Text.Length > answerCharacterLimit;

        return new ModelAnswer(
            bounded ? completion.Text[..answerCharacterLimit] : completion.Text,
            submissionReduced,
            bounded,
            completion.Usage);
    }

    /// <summary>
    /// Exponential backoff with <b>full jitter</b> — the interval doubles, and the wait is drawn uniformly
    /// from all of it rather than from its end. A fleet that failed together would otherwise retry together,
    /// arriving as one synchronised burst at a provider that is already struggling.
    /// <para>
    /// Clamped to what is left of the budget so the sleep can never outlive the operation it is part of.
    /// </para>
    /// </summary>
    private static TimeSpan Backoff(int attempt, TimeSpan remaining)
    {
        var interval = _baseBackoff * Math.Pow(2, attempt);
        var ceiling = new[] { interval, _maxBackoff, remaining }.Min();

        return TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * ceiling.TotalMilliseconds);
    }

    /// <summary>
    /// Records the failure's health classification and reports it. <b>Only the outcome the caller is given
    /// is recorded</b> — a transient failure that a retry went on to fix says nothing about the bot, and
    /// counting it would flag bots that recovered inside the very mechanism built to recover them.
    /// </summary>
    private Result<ModelAnswer> Failed(ModelError error)
    {
        health.RecordFailure(error);

        return error;
    }

    private static TimedOutError AttemptElapsed(TimeSpan attemptTimeout) =>
        new($"The model provider did not answer within {attemptTimeout.TotalSeconds:0.#}s.");

    private static TimedOutError BudgetElapsed(TimeSpan totalBudget) =>
        new($"The request was abandoned after its {totalBudget.TotalSeconds:0.#}s budget elapsed.");

    private static string Describe(PromptSource? source) =>
        source == PromptSource.Operator ? "operator-configured" : "behavior-supplied";

    /// <summary>
    /// Prompt resolution, in full: the operator's when the bot has one, the behavior's otherwise, together
    /// with which of the two won — the only thing that answer is used for is naming the owner if it turns out
    /// not to fit.
    /// <para>
    /// A <b>binary, never a blend</b>. The tempting later edit — appending the operator's to the behavior's,
    /// or ordering one before the other — would satisfy most scenarios while quietly breaking the one rule
    /// that matters: exactly one prompt reaches the provider, and the losing one is discarded in full.
    /// </para>
    /// <para>
    /// A plain null check is enough because a whitespace-only operator prompt is normalised to null when it
    /// is written, so "cleared" and "never set" are one state here rather than two. The behavior is told
    /// nothing about which won — being told would only invite re-injecting its instructions as a
    /// conversation turn.
    /// </para>
    /// </summary>
    private static (string? Prompt, PromptSource? Source) ResolveSystemPrompt(
        string? operatorPrompt, string? behaviorPrompt) =>
        operatorPrompt is not null
            ? (operatorPrompt, PromptSource.Operator)
            : behaviorPrompt is not null
                ? (behaviorPrompt, PromptSource.Behavior)
                : (null, null);

    /// <summary>What actually goes to the provider, and whether anything was left behind to make it fit.</summary>
    private sealed record ReducedSubmission(IReadOnlyList<ModelTurn> Turns, bool Reduced);
}