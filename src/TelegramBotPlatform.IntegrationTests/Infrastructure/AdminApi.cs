using System.Net.Http.Headers;
using System.Text;

namespace TelegramBotPlatform.IntegrationTests.Infrastructure;

/// <summary>A bot as the admin API reports it. Mirrors the endpoint's response shape, nothing more.</summary>
public sealed record BotResponse(
    long BotId,
    long TelegramBotId,
    string? Username,
    string Label,
    string BehaviorKey,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt);

/// <summary>The result of uploading or replacing a behavior extension.</summary>
/// <summary>
/// What an upload or replacement reported. The three storage fields are zero for an upload — which creates no
/// store — and carry the fleet outcome for a replacement (FR-019).
/// </summary>
public sealed record ExtensionResponse(
    IReadOnlyList<string> Loaded,
    string Assembly,
    int StoresUpgraded = 0,
    int StoresCreated = 0,
    int Version = 0);

/// <summary>One row of <c>GET /admin/stores</c>. No field here could carry a credential or a stored value.</summary>
public sealed record StoreResponse(
    long? BotId,
    long TelegramBotId,
    string BehaviorKey,
    int Version,
    long? Bytes,
    DateTime? MeasuredAt,
    bool Orphaned);

public sealed record StoresResponse(IReadOnlyList<StoreResponse> Stores);

/// <summary>The confirmation <c>DELETE /admin/stores/{botId}</c> returns — the last sight of that footprint.</summary>
public sealed record DestroyedStoreResponse(
    bool Destroyed, long? BotId, long TelegramBotId, string BehaviorKey, long? Bytes);

/// <summary><c>GET /admin/behaviors</c>: what is assignable, and what is stored.</summary>
public sealed record BehaviorsResponse(
    IReadOnlyList<BehaviorDescriptor> Behaviors,
    IReadOnlyList<ExtensionPackageStatus> Packages);

/// <summary>A refusal. <c>Bots</c> is set only when the refusal was "a bot is still using this".</summary>
public sealed record ApiError(string Error, IReadOnlyList<long>? Bots);

/// <summary>
/// A credential read-back: whether one is configured, which rung would answer, and when it last changed.
/// There is deliberately no field for the key — mirroring the endpoint, which has no shape that could
/// carry one.
/// </summary>
public sealed record CredentialResponse(bool Configured, string? Scope, DateTime? UpdatedAt);

/// <summary>What an operator submits for a bot's model. Only <c>Model</c> is required; null means "platform default".</summary>
public sealed record ModelRequestBody(
    string Model,
    string? SystemPrompt = null,
    float? Temperature = null,
    float? TopP = null,
    int? RequestsPerMinute = null,
    int? ContextCharacterLimit = null,
    int? AnswerCharacterLimit = null,
    TimeSpan? AttemptTimeout = null,
    TimeSpan? TotalBudget = null,
    int? MaxRetries = null);

/// <summary>The limits the platform will actually use — the bot's overrides resolved over the defaults.</summary>
public sealed record EffectiveModelSettings(
    int RequestsPerMinute,
    int ContextCharacterLimit,
    int AnswerCharacterLimit,
    TimeSpan AttemptTimeout,
    TimeSpan TotalBudget,
    int MaxRetries);

/// <summary><c>GET /admin/bots/{id}/model</c>: what was set, who owns the prompt, and what resolves.</summary>
public sealed record ModelResponse(
    long BotId,
    string Model,
    string? SystemPrompt,
    string PromptSource,
    string PromptSourceNote,
    float? Temperature,
    float? TopP,
    EffectiveModelSettings Effective,
    DateTime UpdatedAt);

/// <summary>
/// One bot's consumption this month. <c>Note</c> is part of the shape rather than decoration: the request
/// count measures attempts and the token figures measure what was billed, and an operator reading them as one
/// number would draw the opposite conclusion from a bot that has been failing all month.
/// </summary>
public sealed record UsageResponse(
    long BotId,
    string Label,
    DateTime PeriodStart,
    long RequestCount,
    long InputTokens,
    long OutputTokens,
    bool Removed,
    string Note);

/// <summary>
/// Thin, intention-revealing wrappers over the admin HTTP surface. They compose the request and read the
/// response — no assertions and no retries, so a test still states its own expectations, and a status code
/// that changes is a test failure rather than something a helper quietly swallows.
/// </summary>
public static class AdminApi
{
    extension(HttpClient client)
    {
        public Task<HttpResponseMessage> RegisterBot(string label, string behaviorKey, string token) =>
            client.PostAsJsonAsync("/admin/bots", new { label, behaviorKey, token });

        /// <summary>Registers a bot and returns it, failing the test if the platform refused.</summary>
        public async Task<BotResponse> RegisterBotOk(string label, string behaviorKey, string token)
        {
            var response = await client.RegisterBot(label, behaviorKey, token);
            await AssertStatus(response, HttpStatusCode.Created);

            return await response.Read<BotResponse>();
        }

        public Task<HttpResponseMessage> GetBot(long botId) => client.GetAsync($"/admin/bots/{botId}");

        public async Task<IReadOnlyList<BotResponse>> ListBots()
        {
            var response = await client.GetAsync("/admin/bots");
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<IReadOnlyList<BotResponse>>();
        }

        /// <summary>The bot's current server-side state — the status a health or lifecycle change must show up in.</summary>
        public async Task<BotResponse> GetBotOk(long botId)
        {
            var response = await client.GetBot(botId);
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<BotResponse>();
        }

        public Task<HttpResponseMessage> DisableBot(long botId) =>
            client.PostAsync($"/admin/bots/{botId}/disable", content: null);

        public Task<HttpResponseMessage> EnableBot(long botId) =>
            client.PostAsync($"/admin/bots/{botId}/enable", content: null);

        public Task<HttpResponseMessage> RotateToken(long botId, string token) =>
            client.PutAsJsonAsync($"/admin/bots/{botId}/token", new { token });

        public Task<HttpResponseMessage> RemoveBot(long botId) => client.DeleteAsync($"/admin/bots/{botId}");

        // The "Ok" pair of each call above, for the tests that need the change to have happened rather
        // than to inspect how it was reported — arranging a disabled bot, say. Keeping the two apart is
        // what lets a test's assertions all live in one block: setup that must not fail says so here.

        public Task DisableBotOk(long botId) => AssertStatus(client.DisableBot(botId), HttpStatusCode.OK);

        public Task EnableBotOk(long botId) => AssertStatus(client.EnableBot(botId), HttpStatusCode.OK);

        public Task RotateTokenOk(long botId, string token) =>
            AssertStatus(client.RotateToken(botId, token), HttpStatusCode.OK);

        public Task RemoveBotOk(long botId) => AssertStatus(client.RemoveBot(botId), HttpStatusCode.NoContent);

        public Task RemoveBehaviorOk(string packageName) =>
            AssertStatus(client.RemoveBehavior(packageName), HttpStatusCode.NoContent);

        // Model configuration.

        public Task<HttpResponseMessage> RegisterBotWithModel(
            string label, string behaviorKey, string token, ModelRequestBody? model) =>
            client.PostAsJsonAsync("/admin/bots", new { label, behaviorKey, token, model });

        /// <summary>Registers a model-backed bot in one call, failing the test if the platform refused.</summary>
        public async Task<BotResponse> RegisterBotWithModelOk(
            string label, string behaviorKey, string token, ModelRequestBody model)
        {
            var response = await client.RegisterBotWithModel(label, behaviorKey, token, model);
            await AssertStatus(response, HttpStatusCode.Created);

            return await response.Read<BotResponse>();
        }

        public Task<HttpResponseMessage> SetModel(long botId, ModelRequestBody model) =>
            client.PutAsJsonAsync($"/admin/bots/{botId}/model", model);

        public Task<HttpResponseMessage> GetModel(long botId) => client.GetAsync($"/admin/bots/{botId}/model");

        public Task<HttpResponseMessage> RemoveModel(long botId) => client.DeleteAsync($"/admin/bots/{botId}/model");

        public async Task<ModelResponse> SetModelOk(long botId, ModelRequestBody model)
        {
            var response = await client.SetModel(botId, model);
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<ModelResponse>();
        }

        public async Task<ModelResponse> GetModelOk(long botId)
        {
            var response = await client.GetModel(botId);
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<ModelResponse>();
        }

        public Task RemoveModelOk(long botId) =>
            AssertStatus(client.RemoveModel(botId), HttpStatusCode.NoContent);

        // Usage. Per bot, plus the listing that is the only way a removed bot's record can still be read.

        public Task<HttpResponseMessage> GetBotUsage(long botId) =>
            client.GetAsync($"/admin/bots/{botId}/model/usage");

        public async Task<UsageResponse> GetBotUsageOk(long botId)
        {
            var response = await client.GetBotUsage(botId);
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<UsageResponse>();
        }

        public async Task<IReadOnlyList<UsageResponse>> ListUsageOk()
        {
            var response = await client.GetAsync("/admin/model/usage");
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<IReadOnlyList<UsageResponse>>();
        }

        // Model credentials. The bare calls are for tests about the response; the "Ok" pair below is for
        // tests that need the credential to be in place before the thing they are actually about.

        public Task<HttpResponseMessage> SetPlatformCredential(string apiKey) =>
            client.PutAsJsonAsync("/admin/model/credential", new { apiKey });

        public Task<HttpResponseMessage> RemovePlatformCredential() =>
            client.DeleteAsync("/admin/model/credential");

        public Task<HttpResponseMessage> GetPlatformCredential() =>
            client.GetAsync("/admin/model/credential");

        public Task<HttpResponseMessage> SetBotCredential(long botId, string apiKey) =>
            client.PutAsJsonAsync($"/admin/bots/{botId}/model/credential", new { apiKey });

        public Task<HttpResponseMessage> RemoveBotCredential(long botId) =>
            client.DeleteAsync($"/admin/bots/{botId}/model/credential");

        public Task<HttpResponseMessage> GetBotCredential(long botId) =>
            client.GetAsync($"/admin/bots/{botId}/model/credential");

        public Task SetPlatformCredentialOk(string apiKey) =>
            AssertStatus(client.SetPlatformCredential(apiKey), HttpStatusCode.NoContent);

        public Task SetBotCredentialOk(long botId, string apiKey) =>
            AssertStatus(client.SetBotCredential(botId, apiKey), HttpStatusCode.NoContent);

        public Task RemovePlatformCredentialOk() =>
            AssertStatus(client.RemovePlatformCredential(), HttpStatusCode.NoContent);

        public Task RemoveBotCredentialOk(long botId) =>
            AssertStatus(client.RemoveBotCredential(botId), HttpStatusCode.NoContent);

        public async Task<CredentialResponse> GetPlatformCredentialOk()
        {
            var response = await client.GetPlatformCredential();
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<CredentialResponse>();
        }

        public async Task<CredentialResponse> GetBotCredentialOk(long botId)
        {
            var response = await client.GetBotCredential(botId);
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<CredentialResponse>();
        }

        public async Task<BehaviorsResponse> ListBehaviors()
        {
            var response = await client.GetAsync("/admin/behaviors");
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<BehaviorsResponse>();
        }

        public Task<HttpResponseMessage> UploadBehavior(string fileName, byte[] package) =>
            client.PostAsync("/admin/behaviors", Multipart(fileName, package));

        /// <summary>Uploads a package and returns what it contributed, failing the test if it was refused.</summary>
        public async Task<ExtensionResponse> UploadBehaviorOk(string fileName, byte[] package)
        {
            var response = await client.UploadBehavior(fileName, package);
            await AssertStatus(response, HttpStatusCode.Created);

            return await response.Read<ExtensionResponse>();
        }

        public Task<HttpResponseMessage> ReplaceBehavior(string packageName, byte[] package) =>
            client.PutAsync($"/admin/behaviors/{packageName}", Multipart(packageName, package));

        /// <summary>Replaces a package and returns what it did to the fleet, failing the test if it was refused.</summary>
        public async Task<ExtensionResponse> ReplaceBehaviorOk(string packageName, byte[] package)
        {
            var response = await client.ReplaceBehavior(packageName, package);
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<ExtensionResponse>();
        }

        public Task<HttpResponseMessage> RemoveBehavior(string packageName) =>
            client.DeleteAsync($"/admin/behaviors/{packageName}");

        // Bot stores: the operator's read of what exists, and the one call that destroys data.

        public Task<HttpResponseMessage> GetStores() => client.GetAsync("/admin/stores");

        public async Task<IReadOnlyList<StoreResponse>> ListStores()
        {
            var response = await client.GetStores();
            await AssertStatus(response, HttpStatusCode.OK);

            return (await response.Read<StoresResponse>()).Stores;
        }

        /// <summary>The store this bot is currently using, or null if it has none.</summary>
        public async Task<StoreResponse?> StoreFor(long botId) =>
            (await client.ListStores()).SingleOrDefault(store => store.BotId == botId);

        public Task<HttpResponseMessage> DestroyStore(long botId) =>
            client.DeleteAsync($"/admin/stores/{botId}");

        public async Task<DestroyedStoreResponse> DestroyStoreOk(long botId)
        {
            var response = await client.DestroyStore(botId);
            await AssertStatus(response, HttpStatusCode.OK);

            return await response.Read<DestroyedStoreResponse>();
        }

        /// <summary>
        /// Delivers one text message the way Telegram does: a POST of the raw webhook payload, carrying the
        /// bot's secret-token header. The body is Telegram's own snake_case wire shape rather than a
        /// re-serialised object, so the endpoint's model binding is exercised against what really arrives.
        /// </summary>
        public Task<HttpResponseMessage> PostWebhook(string path, string? secret, string text, long chatId = 4242) =>
            client.PostWebhookRaw(path, secret, TelegramPayload.TextMessage(text, chatId));

        public Task<HttpResponseMessage> PostWebhookRaw(string path, string? secret, string updateJson)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(updateJson, Encoding.UTF8, "application/json")
            };

            if (secret is not null)
            {
                request.Headers.Add("X-Telegram-Bot-Api-Secret-Token", secret);
            }

            return client.SendAsync(request);
        }
    }

    extension(HttpResponseMessage response)
    {
        public async Task<T> Read<T>()
        {
            var body = await response.Content.ReadFromJsonAsync<T>();
            Assert.NotNull(body);

            return body;
        }

        /// <summary>The <c>error</c> a refusal carries. Never contains a bot token — that is asserted where it matters.</summary>
        public Task<ApiError> ReadError() => response.Read<ApiError>();
    }

    private static async Task AssertStatus(Task<HttpResponseMessage> request, HttpStatusCode expected) =>
        await AssertStatus(await request, expected);

    /// <summary>Asserts the status, quoting the body when it does not match so a failure explains itself.</summary>
    public static async Task AssertStatus(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync();
        Assert.Fail(
            $"Expected {(int)expected} {expected} from {response.RequestMessage?.Method} "
            + $"{response.RequestMessage?.RequestUri?.PathAndQuery}, got {(int)response.StatusCode} "
            + $"{response.StatusCode}. Body: {body}");
    }

    /// <summary>
    /// The multipart body the admin API expects. The file name is sent exactly as given — including a name
    /// carrying a path, which is what a real client's <c>filename=</c> may contain and what the platform is
    /// required to reduce to a plain name before it becomes a file path.
    /// </summary>
    private static MultipartFormDataContent Multipart(string fileName, byte[] package)
    {
        var file = new ByteArrayContent(package);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        var content = new MultipartFormDataContent();
        content.Add(file, "package", fileName);

        return content;
    }
}