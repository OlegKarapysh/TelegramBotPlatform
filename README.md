# TelegramBotPlatform

A **.NET 10 platform that hosts many Telegram bots at once**, and lets an operator **add, remove, and
re-credential bots — and even add entirely new bot *behaviors* — while the platform is running**. No restart,
no redeploy, and no disruption to the bots already serving users.

Each hosted bot is assigned a **behavior** that determines what it does. Behaviors are either **built-in**
(compiled into the host) or **operator-supplied extensions** (compiled plugin assemblies uploaded at runtime).
The platform ships with a trivial built-in **`echo`** behavior and a sample **`reverse`** plugin so you can see
both paths end to end.

> This is the reusable multi-bot hosting kernel only — it deliberately contains no product-specific bot. Add
> your own behaviors (built-in or as plugins) to build a real bot on top of it.

## What it does

- **Host many bots from one deployment** — each identified by its own BotFather credential, each replying from
  its own client.
- **Runtime fleet management** over an authenticated admin API — register, list, disable/enable, rotate
  credential, and remove bots without touching config or restarting.
- **Runtime behavior extensions** — upload a compiled plugin (`IBotBehavior`) and assign it to bots without a
  redeploy. A faulty extension is contained, never crashing the platform or other bots.
- **Per-bot isolation** — every update is tagged with its owning bot and routed to that bot's behavior; a
  failure in one bot never stalls the others.
- **LLM-backed bots** — a behavior asks for a completion through the SDK and the platform supplies the model,
  the generation settings, the credential, the rate limits, the deadlines and the retry loop, all resolved
  from the bot the update arrived for. The behavior names no provider and holds no key.
- **Bots that remember things** — a behavior ships the scripts that define its data and issues parameterized
  statements through the SDK; the platform owns the database, the connection, the credential, the per-bot
  isolation boundary, the schema lifecycle and the limits. Every bot gets its own store, and no behavior can
  reach another bot's data or the platform's own tables.
- **Durable & secure** — the bot registry survives restarts (bots auto-restore on startup); bot tokens **and
  provider credentials** are **encrypted at rest** (ASP.NET Core Data Protection) and never logged.

## Architecture

A modular monolith: an ASP.NET Core host (`WebApi`) composes the layers over an **in-memory MassTransit bus**.

```
Telegram → PollingBotReceiver | WebhookBotReceiver     // one receiver per bot (Infrastructure)
        → publish BotUpdate(botId, update)             // every message is tagged with its owning bot
        → BotUpdateRouter (IConsumer<BotUpdate>)       // resolves the bot's behavior via IBehaviorCatalog
        → IBotBehavior.HandleUpdateAsync(context)      // the built-in echo behavior, or a loaded extension
                                                        // context.Client is THIS bot's Telegram client
```

A MassTransit consume filter (`BotScopeFilter<T>`, applied to every `IBotScopedMessage`) sets the current bot in
a scoped `IBotContext` **before** the consumer is constructed, so a constructor-injected `ITelegramBotClient`
resolves to *that* bot's client automatically.

`BotSupervisor` starts/stops each bot's receiver — **long-polling** in `Development`, a per-bot **webhook**
(`/telegram-bot/webhook/{botId}`, secret token deterministically derived, no extra storage) otherwise.
`BotHealthTracker` flips a repeatedly-failing bot's status to `Failing` (kept running at normal cadence — the
operator decides whether to disable/rotate/remove) and clears it back to `Active` on the next success.

### Projects

| Project | Responsibility |
|---------|----------------|
| [`TelegramBotPlatform.Public`](src/TelegramBotPlatform.Public) | The plugin SDK & shared contracts (`IBotBehavior`, `IBotUpdateContext`, `IBotRegistry`, `BotUpdate`, …). **Plugin authors reference only this.** |
| [`TelegramBotPlatform.Application`](src/TelegramBotPlatform.Application) | Logic: `BehaviorCatalog`, `BotRegistrationService`, `BotUpdateRouter`, `BotHealthTracker`, and the model orchestrator (`ModelCompletionService`, `ModelRateLimiter`, `ModelUsageService`, `ModelCredentialService`). |
| [`TelegramBotPlatform.Infrastructure`](src/TelegramBotPlatform.Infrastructure) | Receivers, `BotSupervisor`, per-bot clients, admin API, security (admin-key auth, token encryption, Telegram validation), plugin loader/store, the OpenAI adapter, MassTransit bot-scope filter, DI (`AddPlatformModule`). |
| [`TelegramBotPlatform.Persistence`](src/TelegramBotPlatform.Persistence) | The `platform` Postgres schema: `PlatformDbContext`, the encrypted bot registry, model configuration and usage, migrations. |
| [`TelegramBotPlatform.WebApi`](src/TelegramBotPlatform.WebApi) | The host: composes everything, wires MassTransit, registers the built-in `echo` behavior + reloads saved extensions, maps the admin API and per-bot webhook, applies migrations on `migrate`. |
| [`samples/ReverseBehavior`](samples/ReverseBehavior) | A sample behavior extension (`reverse`) for trying the runtime plugin-upload flow. |
| [`samples/AiChatBehavior`](samples/AiChatBehavior) | A sample LLM-backed extension (`ai-chat`) — a conversation bot with no provider package, no HTTP client and no API key of its own. |

## Running locally

Requires the **.NET 10 SDK** and Docker (for local Postgres).

1. **Start Postgres.** Put a password in a `.env` file at the repo root (see [.env.example](.env.example)), then:
   ```bash
   docker compose up -d
   ```
2. **Set dev secrets** (never commit them) — an admin API key and the matching connection string:
   ```bash
   dotnet user-secrets set "Platform:AdminApiKey" "dev-admin-key" --project src/TelegramBotPlatform.WebApi
   dotnet user-secrets set "Persistence:ConnectionString" "Host=localhost;Port=5432;Database=telegrambotplatform;Username=telegrambotplatform;Password=<your .env password>" --project src/TelegramBotPlatform.WebApi
   ```
3. **Apply migrations:**
   ```bash
   dotnet run --project src/TelegramBotPlatform.WebApi -- migrate
   ```
4. **Run the host** (long-polls each bot in `Development`):
   ```bash
   dotnet run --project src/TelegramBotPlatform.WebApi
   ```
5. **Register a bot** with the built-in `echo` behavior (get a token from [@BotFather](https://t.me/BotFather)):
   ```bash
   curl -X POST http://localhost:8080/admin/bots \
     -H "Authorization: Bearer dev-admin-key" -H "Content-Type: application/json" \
     -d '{"label":"My Echo Bot","behaviorKey":"echo","token":"123456:your-botfather-token"}'
   ```
   Message the bot on Telegram — it echoes your text back. See
   [TelegramBotPlatform.WebApi.http](src/TelegramBotPlatform.WebApi/TelegramBotPlatform.WebApi.http) for every
   admin call.

## Admin API

All `/admin/*` requests require the configured admin key via `Authorization: Bearer <key>` or `X-Admin-Api-Key: <key>`.

| Method & path | Description |
|---------------|-------------|
| `POST /admin/bots` | Register a bot `{ label, behaviorKey, token }`. Validates the token with Telegram and the behavior against the catalog before persisting. |
| `GET /admin/bots` | List all bots with status. |
| `GET /admin/bots/{id}` | Get one bot. |
| `POST /admin/bots/{id}/disable` | Stop serving a bot (keeps its data). |
| `POST /admin/bots/{id}/enable` | Resume a disabled bot. |
| `PUT /admin/bots/{id}/token` | Rotate a bot's credential `{ token }` (must be the same Telegram bot). |
| `DELETE /admin/bots/{id}` | Remove a bot. |
| `GET /admin/behaviors` | List available behaviors **and** every stored extension package with its load status — `{ behaviors: [...], packages: [...] }`. |
| `POST /admin/behaviors` | Upload a **new** behavior-extension assembly (multipart field `package`). A name already in the store is a `409`. |
| `PUT /admin/behaviors/{packageName}` | Replace a stored extension with a new build (multipart field `package`); its behaviors hot-swap for bots already running. |
| `DELETE /admin/behaviors/{packageName}` | Remove a stored extension. Refused with `409` while a registered bot is still assigned to one of its behaviors. |
| `PUT /admin/model/credential` | Set or replace the platform-default provider credential `{ apiKey }`. Encrypted at rest; takes effect on the next request. |
| `GET /admin/model/credential` | Whether a default is configured, and when it last changed — **never its value**. |
| `DELETE /admin/model/credential` | Remove the platform default. |
| `PUT /admin/bots/{id}/model/credential` | Give one bot its own credential, taking precedence over the default for that bot only. |
| `GET /admin/bots/{id}/model/credential` | Whether this bot would find a credential and **which rung would answer** (`Bot` or `Platform`). |
| `DELETE /admin/bots/{id}/model/credential` | Remove a bot's own credential; it falls back to the platform default. |
| `PUT /admin/bots/{id}/model` | Set or replace a bot's model `{ model, systemPrompt?, temperature?, topP?, requestsPerMinute?, contextCharacterLimit?, answerCharacterLimit?, attemptTimeout?, totalBudget?, maxRetries? }`. Only `model` is required; every limit left out falls back to the platform default. |
| `GET /admin/bots/{id}/model` | The configuration plus an `effective` block (overrides resolved over the defaults) and `promptSource` — `Operator` or `Behavior`. |
| `DELETE /admin/bots/{id}/model` | Remove it. Refused with `409` while the bot's behavior declares it cannot function without one. |
| `GET /admin/bots/{id}/model/usage` | This bot's consumption for the current UTC month. |
| `GET /admin/model/usage` | Every bot's usage this month, **including bots removed part-way through it**. A list of per-bot records with no total — an operator sums them. |
| `GET /admin/stores` | Every bot store: which bot owns it, the storage version it is on, and its footprint as of the last measurement. Reads only the index, so its cost is flat in the number of stores. |
| `DELETE /admin/stores/{botId}` | **Irreversibly destroy** a bot's stored data, confirming the footprint destroyed. Refused with `409` while the bot is enabled — disable it first. An orphaned store (its bot was removed) is addressed by that bot's *Telegram* id. |

`GET /health` is an unauthenticated liveness probe.

Extension packages are stored **durably** — in the local plugins directory by default, or in an S3 bucket
when `Platform:PluginsBucket` is set — so an uploaded behavior survives a restart or a redeploy. A package
that fails to load does not block startup; it shows up in `packages` with a reason, and can be repaired
with `PUT` or retired with `DELETE` using nothing but the admin API.

`PUT /admin/behaviors/{packageName}` also carries the fleet's **stores** with it when the new build ships new
storage scripts, and does not return until that has finished — so its response says which outcome occurred:

```json
{ "loaded": ["counter"], "assembly": "Counter.dll", "storesUpgraded": 20, "storesCreated": 2, "version": 4 }
```

Either every affected store reaches the new version or none does and the previous package keeps serving. A
replacement is refused with `409` if it changed a script some store already applied, if its highest version is
below one a store has recorded, if a script fails, or if the whole upgrade misses its budget; `400` if the
sequence itself is invalid. `storesCreated` counts bots that had no store yet — a behavior whose earlier
version shipped none becoming stateful.

## Writing a behavior extension

A behavior is a class implementing `IBotBehavior` from `TelegramBotPlatform.Public` — reference **only** that
assembly. See [samples/ReverseBehavior](samples/ReverseBehavior):

```csharp
public sealed class ReverseBotBehavior : IBotBehavior
{
    public string Key => "reverse";
    public string DisplayName => "Reverse";
    public string ContractVersion => BehaviorContractVersion.Current;

    public async Task HandleUpdateAsync(IBotUpdateContext context, CancellationToken cancellationToken)
    {
        var message = context.Update.Message;
        if (message?.Text is not { } text) return;
        await context.Client.SendMessage(message.Chat.Id, new string(text.Reverse().ToArray()), cancellationToken: cancellationToken);
    }
}
```

Build it, then upload and use it on a **running** platform (no redeploy):
```bash
dotnet build samples/ReverseBehavior -c Release
curl -X POST http://localhost:8080/admin/behaviors \
  -H "Authorization: Bearer dev-admin-key" \
  -F "package=@samples/ReverseBehavior/bin/Release/net10.0/ReverseBehavior.dll"
# now register a bot with "behaviorKey":"reverse"
```

Extensions are operator-supplied **trusted** code: the platform loads each into its own collectible
`AssemblyLoadContext` and *contains* a faulty one, but does not sandbox it. Vetting an extension is the
operator's job.

## LLM-backed bots

A behavior asks for a completion through `context.Model`, and that is the whole of its involvement with the
provider:

```csharp
var request = new ModelRequest([new ModelTurn(ModelTurnRole.User, text)], "You are a concise assistant.");
var result = await context.Model.Complete(request, cancellationToken);

var reply = result.IsSuccess ? result.Value.Text : Explain(result.Errors[0]);
```

The **platform** supplies everything else, resolved from the bot the update arrived for: which model, the
generation settings, the credential, the per-minute limits, the two deadlines, the retry loop with its
backoff, the usage metering, and a failure classified into one of nine provider-neutral categories. The
behavior references only `TelegramBotPlatform.Public` — no provider package, no HTTP client, no key. See
[samples/AiChatBehavior](samples/AiChatBehavior) for a worked example.

Running one end to end on a platform that is already up:

```bash
dotnet build samples/AiChatBehavior -c Release
```

```bash
# 1. upload the behavior
curl -X POST http://localhost:8080/admin/behaviors -H "Authorization: Bearer dev-admin-key" \
  -F "package=@samples/AiChatBehavior/bin/Release/net10.0/AiChatBehavior.dll"
```

```bash
# 2. set the platform-default provider credential (encrypted at rest; no route reads it back)
curl -X PUT http://localhost:8080/admin/model/credential -H "Authorization: Bearer dev-admin-key" \
  -H "Content-Type: application/json" -d '{"apiKey":"sk-..."}'
```

```bash
# 3. register a bot against it, with its model
curl -X POST http://localhost:8080/admin/bots -H "Authorization: Bearer dev-admin-key" \
  -H "Content-Type: application/json" \
  -d '{"label":"Plant helper","behaviorKey":"ai-chat","token":"123456:AA...","model":{"model":"gpt-4o-mini"}}'
```

Message the bot and it answers. Nothing was restarted, and no credential is in any config file.

**The prompt belongs to the behavior until an operator takes it over.** A behavior supplies a system prompt
with every request, and it is used unless the bot has one set through `PUT /admin/bots/{id}/model`. When it
does, the operator's is used and the behavior's is discarded **in full** — never merged, never appended, and
the behavior is not told. Clearing it (`"systemPrompt": null`) hands the prompt straight back, again with no
restart and no re-upload. `GET /admin/bots/{id}/model` reports `promptSource` so you can always see who owns
it; when the behavior owns it there is no text to show, because it is composed while an update is being
handled.

Two other things worth knowing before pointing this at a billed account:

- **`requestCount` counts provider attempts**, retries and failures included, while the token figures are
  exactly what the provider reported. A high request count against near-zero tokens is a failing bot, not a
  busy one.
- **The rate counters are per process.** A platform ceiling of *N* becomes *N* per running task, so scaling
  out multiplies it.

## Bots that remember things

A behavior that needs to store data asks for it through `context.Data`, and ships the scripts that define its
shape. It never sees a connection string, a credential, a host name or a driver:

```csharp
public IReadOnlyList<StorageScript> StorageScripts =>
[
    new(1, "create-counters", """
        CREATE TABLE IF NOT EXISTS counters (
            user_id BIGINT PRIMARY KEY,
            hits    BIGINT NOT NULL DEFAULT 0
        );
        """)
];

// Inside HandleUpdate — the user id travels as a VALUE, never spliced into the text.
await context.Data.Execute(
    """
    INSERT INTO counters (user_id, hits) VALUES (@userId, 1)
    ON CONFLICT (user_id) DO UPDATE SET hits = counters.hits + 1;
    """,
    new Dictionary<string, object?> { ["userId"] = user.Id },
    cancellationToken);

var read = await context.Data.Query(
    "SELECT hits FROM counters WHERE user_id = @userId;",
    new Dictionary<string, object?> { ["userId"] = user.Id },
    cancellationToken);
```

See [samples/CounterBehavior](samples/CounterBehavior) for the whole thing. Running it on a platform that is
already up:

```bash
dotnet build samples/CounterBehavior -c Release
curl -X POST http://localhost:8080/admin/behaviors -H "Authorization: Bearer dev-admin-key" \
  -F "package=@samples/CounterBehavior/bin/Release/net10.0/CounterBehavior.dll"
# then register a bot with "behaviorKey":"counter" — its store is created before it serves.
```

**No database step of your own, at any point.** Registering a bot creates its store and runs the behavior's
scripts before the bot serves its first update; the same happens locally, against your own Postgres, with no
migration to apply by hand.

What the platform owns, and what it will not let a behavior do:

- **Every registered bot gets its own store**, even two bots running the same behavior — enforced by what the
  connection is permitted to reach, so it holds for any statement whatsoever. No behavior can reach another
  bot's data, or the platform's own tables.
- **Values always travel separately from statement text.** There is no overload that would let them not, which
  is why text from a Telegram message cannot change what a statement does.
- **Statements may read and write, never change shape.** Shape is the script sequence's business alone.
- **Limits are the platform's**: a per-statement deadline, a result-size cap, a per-bot connection cap, and a
  stored-footprint ceiling that refuses *writes* while reads keep working. Exceeding one is a distinguishable
  failure, and none of them count against the bot's health — a bot refused a write it is not allowed to make
  has neither served nor failed.
- **Failures arrive as a `Result`, never an exception**, and repeated real ones mark just that bot `Failing`
  until its next success. Other bots are unaffected.
- **Nothing is discarded on the platform's initiative.** Removing a bot leaves its store orphaned and
  reattachable; removing a behavior destroys nothing. `DELETE /admin/stores/{botId}` is the only thing that
  deletes data.

> **The statement dialect is PostgreSQL, and it is part of the SDK contract.** Behaviors are written against
> the platform's engine; changing the engine would break them, so it would be a contract-version change, not a
> deployment detail. Two consequences worth knowing before you write scripts: a released script is **never
> edited** — an upload that changed one some store already applied is refused, so evolve the shape by adding
> version 2 — and there are **no down-migrations**, so undoing a released change means shipping a further
> script that reverses it.

Evolving a behavior's storage is `PUT /admin/behaviors/{packageName}` with a build carrying a further script;
see the note under [Admin API](#admin-api) for what the response tells you. A **built-in** behavior has no
package, so its scripts advance when a new image is deployed — the host reconciles every affected store before
it serves, and refuses to start if it cannot.

## Configuration

Binds from `appsettings.json` + environment files + user secrets (dev) + environment variables (prod,
double-underscore form, e.g. `Platform__AdminApiKey`).

| Section | Keys |
|---------|------|
| `Platform` | `AdminApiKey` (**required** — authenticates `/admin/*`), `PluginsDirectory` (default `plugins` — the extension store locally, the staging directory when a bucket is set), `PluginsBucket` (optional; setting it stores extensions in S3 instead), `PluginsPrefix` (default `behaviors/`), `MaxExtensionPackageBytes` (default 25 MB — the upload endpoints raise the server's request-body limit to match, so this alone is the ceiling), `ExtensionStoreStartupTimeout` (default `00:00:30` — a single budget shared by the startup listing and every package read, after which startup aborts), `WebhookBaseUrl` (**required outside `Development`**; each bot's webhook is `{WebhookBaseUrl}/{botId}`) |
| `Persistence` | `ConnectionString` (Postgres; keep the password in user secrets / env, never committed) |
| `Data` | **Entirely optional** — every bot store budget has a working default. `StatementTimeout` (`00:00:05`), `MaxRows` (1000 per result), `MaxConnectionsPerBot` (4), `MaxStoreBytes` (256 MB — compared against a periodically refreshed measurement, not per write), `FootprintInterval` (`00:05:00` — how often that measurement is taken, and so the most a store can overshoot by), `UpgradeBudget` (`00:02:00` — the whole fleet upgrade a replacement performs), `RegistrationTimeout` (`00:00:30` — creating one store during registration). Bot stores live on the same server as `Persistence:ConnectionString`, in their own schemas alongside `platform`. |
| `Model` | **Entirely optional, and holds no secret** — the host starts normally without the section and every non-LLM bot works. `Provider` (default `openai`), `BaseAddress` (optional OpenAI-compatible endpoint for a gateway), `PlatformRequestsPerMinute` (default 600 — the ceiling covering every bot, **per process**), `DefaultRequestsPerMinute` (20), `DefaultContextCharacterLimit` (8000), `DefaultAnswerCharacterLimit` (2000), `DefaultAttemptTimeout` (`00:01:00`), `DefaultTotalBudget` (`00:02:00`), `DefaultMaxRetries` (3), `UsagePurgeInterval` (`1.00:00:00`). Every `Default*` is a fallback a bot's own row overrides, not a cap. There is deliberately **no `Model:ApiKey`**: credentials are set through the admin API and stored encrypted. |

## Build & test

| Task | Command |
|------|---------|
| Build (Debug) | `dotnet build TelegramBotPlatform.slnx` |
| Build (Release, as CI) | `dotnet build TelegramBotPlatform.slnx -c Release` |
| Run all tests | `dotnet test --solution TelegramBotPlatform.slnx` |
| Run only the unit tests | `dotnet test --project src/TelegramBotPlatform.UnitTests/TelegramBotPlatform.UnitTests.csproj` |
| Run only the integration tests | `dotnet test --project src/TelegramBotPlatform.IntegrationTests/TelegramBotPlatform.IntegrationTests.csproj` |
| Format | `dotnet format TelegramBotPlatform.slnx` |
| Add a migration | `dotnet ef migrations add <Name> --project src/TelegramBotPlatform.Persistence --startup-project src/TelegramBotPlatform.Persistence --context PlatformDbContext` |

The build uses **`TreatWarningsAsErrors`** and **Central Package Management** (versions in
[Directory.Packages.props](Directory.Packages.props)). Everything is xUnit v3 on Microsoft.Testing.Platform,
with hand-written fakes rather than a mocking library, and needs no Docker, cloud credentials or network:

- **Unit tests** are pure — one component at a time, against fakes (plus the EF Core in-memory provider for
  the registry).
- **Integration tests** boot the real host in-process (`WebApplicationFactory<Program>`) and drive it over
  HTTP: registering bots, delivering Telegram webhooks end to end, and uploading a real behavior extension
  onto a running platform. Only five things are substituted, all at the edges — Telegram's API, the token
  check, Postgres, the model provider (at the provider *port*, so credential resolution, limits, retry
  and metering all stay production code), and the bot store engine, which becomes **SQLite in memory**: a real
  SQL engine rather than a stand-in, because a store defined by running scripts cannot exist on the EF
  in-memory provider at all.

Four of the storage guarantees are PostgreSQL's own and cannot be observed on any in-process engine —
permission-based isolation, the platform schema being revoked, runtime DDL refused by privilege, and a fleet
upgrade being genuinely one transaction. The tests that prove them live in `IntegrationTests/Postgres/` and
**skip themselves** unless you point them at a database:

```bash
TBP_TEST_POSTGRES="Host=localhost;Database=tbp_test;Username=postgres;Password=postgres" dotnet test --solution TelegramBotPlatform.slnx
```

`docker compose up -d` is enough to provide one. Running them is worth doing before a release: without them,
the feature's central safety claim — one bot cannot reach another's data — is verified only by proxy.

## Deployment

A production [Dockerfile](src/TelegramBotPlatform.WebApi/Dockerfile) and a
[docker-compose.prod.yml](docker-compose.prod.yml) (Postgres + a one-off `migrate` runner + the app) are
included. `depends_on` ordering guarantees Postgres → migrate → app. Provide the secret env files it references
(`db.env`, `conn.env`, `app.env`) and set `Platform__WebhookBaseUrl` so each bot's webhook can be registered.
