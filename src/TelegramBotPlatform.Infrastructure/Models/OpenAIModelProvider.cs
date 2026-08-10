using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using OpenAI;

namespace TelegramBotPlatform.Infrastructure.Models;

/// <summary>
/// The OpenAI adapter behind <see cref="IModelProvider"/> — one round trip, no policy.
/// <para>
/// This is the only file in the platform that references a provider SDK, which is what keeps swapping or
/// adding a provider a one-file change. Everything that decides <em>whether</em> to call — limits, retry,
/// the deadlines, metering, health — lives above the port, so this type does exactly one thing and reports
/// what happened in the platform's own vocabulary.
/// </para>
/// <para>
/// <b>Nothing here logs the credential, a turn, or an answer.</b> A provider SDK exception can carry request
/// detail, so only an exception's type and message are ever logged, never the exception object — the same
/// measure the Telegram token validator takes, for the same reason.
/// </para>
/// </summary>
public sealed class OpenAIModelProvider(
    IHttpClientFactory httpClientFactory,
    IOptions<ModelOptions> options,
    ILogger<OpenAIModelProvider> logger) : IModelProvider
{
    public async Task<Result<ProviderCompletion>> Complete(
        ProviderRequest request, ProviderCredential credential, CancellationToken cancellationToken)
    {
        try
        {
            var chat = CreateChatClient(request.Model, credential);
            var response = await chat.GetResponseAsync(BuildMessages(request), BuildOptions(request), cancellationToken);

            return ReadCompletion(response, request.Model);
        }
        catch (ClientResultException exception)
        {
            return Classify(exception, request, credential);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A transport fault: unreachable host, TLS failure, socket reset. Transient by nature, so the
            // caller's retry loop is the right place for it to be reconsidered.
            Log(exception, "unavailable");

            return new TemporarilyUnavailableError("The model provider could not be reached.");
        }

        // OperationCanceledException is deliberately NOT caught. Only the caller holds both the per-attempt
        // deadline and the update's own token, so only the caller can tell "this attempt ran long" from
        // "this update was abandoned" — and the second must not be reported as a failure to a behavior that
        // is no longer there to hear it.
    }

    private IChatClient CreateChatClient(string model, ProviderCredential credential)
    {
        var clientOptions = new OpenAIClientOptions
        {
            // The named client has the factory's default loggers removed; see AddModelHttpClient.
            Transport = new HttpClientPipelineTransport(httpClientFactory.CreateClient(nameof(OpenAIModelProvider))),
            // The SDK retries by default. It must not: retry, backoff and the total budget belong to
            // ModelCompletionService, and a hidden second attempt here would be metered as one request and
            // spend a bot's rate allowance without ever being counted against it.
            RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
            ClientLoggingOptions = new ClientLoggingOptions { EnableLogging = false }
        };

        if (!string.IsNullOrWhiteSpace(options.Value.BaseAddress))
        {
            // Validated as an absolute URI at startup, so a gateway misconfiguration fails the host rather
            // than the first user message.
            clientOptions.Endpoint = new Uri(options.Value.BaseAddress);
        }

        return new OpenAIClient(new ApiKeyCredential(credential.ApiKey), clientOptions)
            .GetChatClient(model)
            .AsIChatClient();
    }

    /// <summary>
    /// The effective system prompt as a <b>system message</b>, then the turns in order. Whichever prompt won
    /// resolution arrives as instruction and never as conversation, which is what keeps an end user's own
    /// turn from sitting beside it as an equal.
    /// </summary>
    private static List<ChatMessage> BuildMessages(ProviderRequest request)
    {
        var messages = new List<ChatMessage>(request.Turns.Count + 1);

        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new ChatMessage(ChatRole.System, request.SystemPrompt));
        }

        messages.AddRange(request.Turns.Select(turn => new ChatMessage(
            turn.Role == ModelTurnRole.User ? ChatRole.User : ChatRole.Assistant, turn.Content)));

        return messages;
    }

    private static ChatOptions BuildOptions(ProviderRequest request) =>
        new() { Temperature = request.Temperature, TopP = request.TopP };

    private static Result<ProviderCompletion> ReadCompletion(ChatResponse response, string model)
    {
        if (response.FinishReason == ChatFinishReason.ContentFilter)
        {
            return new RefusedError("The model declined to answer this request.");
        }

        if (response.FinishReason == ChatFinishReason.ToolCalls)
        {
            return new UnsupportedResponseError("The model asked to call a tool, which this platform does not support.");
        }

        var text = response.Text;
        if (string.IsNullOrEmpty(text))
        {
            // Reported rather than passed on as an empty string, so a behavior can never mistake "nothing
            // came back" for a real reply and send its user a blank message.
            return new UnsupportedResponseError($"The model \"{model}\" returned no text to answer with.");
        }

        return new ProviderCompletion(text, ReadUsage(response.Usage));
    }

    /// <summary>
    /// Tokens exactly as reported, and <b>zero when nothing was reported</b>. Estimating would put a number
    /// the provider never said into the one figure an operator reconciles against a bill.
    /// </summary>
    private static ModelUsage ReadUsage(UsageDetails? usage) =>
        new(usage?.InputTokenCount ?? 0, usage?.OutputTokenCount ?? 0);

    private Result<ProviderCompletion> Classify(
        ClientResultException exception, ProviderRequest request, ProviderCredential credential)
    {
        Log(exception, $"status {exception.Status}");

        return exception.Status switch
        {
            401 or 403 => new InvalidCredentialError(
                $"The model provider rejected the {credential.Scope} credential.", credential.Scope),
            404 => new UnknownModelError(
                $"The model \"{request.Model}\" is unknown or this account cannot access it.", request.Model),
            // No ceiling named, deliberately: the platform's own limits refuse before the port is reached,
            // so a 429 arriving here means the PROVIDER throttled us, and the absence of an attribution is
            // the only signal of that.
            429 => new RateLimitedError("The model provider is rate limiting this account."),
            400 when IsContextLength(exception) => new InputTooLongError(
                "The model provider rejected the submission as too long."),
            400 when IsModelNotFound(exception) => new UnknownModelError(
                $"The model \"{request.Model}\" is unknown or this account cannot access it.", request.Model),
            >= 500 => new TemporarilyUnavailableError("The model provider reported a server error."),
            _ => new TemporarilyUnavailableError($"The model provider refused the request (status {exception.Status}).")
        };
    }

    /// <summary>
    /// Matched on the message because the provider reports it as a <c>400</c> like any other bad request,
    /// and the distinction matters to the operator: too long is fixed by lowering the bot's context bound,
    /// not by waiting or by retrying.
    /// </summary>
    private static bool IsContextLength(ClientResultException exception) =>
        exception.Message.Contains("context length", StringComparison.OrdinalIgnoreCase)
        || exception.Message.Contains("context_length_exceeded", StringComparison.OrdinalIgnoreCase)
        || exception.Message.Contains("maximum context", StringComparison.OrdinalIgnoreCase);

    private static bool IsModelNotFound(ClientResultException exception) =>
        exception.Message.Contains("model_not_found", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Type and message only — never the exception object, and never anything from the request or the
    /// answer. An SDK exception's inner detail can carry the request that produced it.
    /// </summary>
    private void Log(Exception exception, string outcome) =>
        logger.LogWarning(
            "Model provider call failed ({Outcome}): {ExceptionType}: {Reason}",
            outcome, exception.GetType().Name, exception.Message);
}