# CLAUDE.md

Guidance for Claude Code (and other AI agents) working in this repository.
Keep this file accurate — when you change a convention, build command, or layer boundary, update it here.

## What TelegramBotPlatform is

A **.NET 10 platform that hosts multiple Telegram bots**, added and managed at runtime through an operator-only
admin API — no restart or redeploy. Each hosted bot is assigned a **behavior** (`IBotBehavior`) that determines
what it does. Behaviors are **built-in** (compiled into the host and registered at startup) or **operator-supplied
extensions** (compiled plugin assemblies uploaded at runtime and loaded into a collectible `AssemblyLoadContext`).

This repo is the **reusable multi-bot hosting kernel only** — it contains no product-specific bot. The built-in
`echo` behavior ([WebApi/Behaviors/EchoBehavior.cs](src/TelegramBotPlatform.WebApi/Behaviors/EchoBehavior.cs)) and
the sample `reverse` plugin ([samples/ReverseBehavior](samples/ReverseBehavior)) exist to demonstrate the two
behavior paths; real bots are added the same way. See [README.md](README.md) for the product-facing overview and
admin API reference.

## Commands

All commands run from the repo root and require the **.NET 10 SDK**.

| Task | Command |
|------|---------|
| Restore | `dotnet restore TelegramBotPlatform.slnx` |
| Build (Debug) | `dotnet build TelegramBotPlatform.slnx` |
| Build (Release, as CI does) | `dotnet build TelegramBotPlatform.slnx -c Release` |
| Run all tests | `dotnet test --solution TelegramBotPlatform.slnx` |
| Run only the unit tests | `dotnet test --project src/TelegramBotPlatform.UnitTests/TelegramBotPlatform.UnitTests.csproj` |
| Run only the integration tests | `dotnet test --project src/TelegramBotPlatform.IntegrationTests/TelegramBotPlatform.IntegrationTests.csproj` |
| Format | `dotnet format TelegramBotPlatform.slnx` |
| Run the host | `dotnet run --project src/TelegramBotPlatform.WebApi` |
| Apply migrations | `dotnet run --project src/TelegramBotPlatform.WebApi -- migrate` |

> The build uses **`TreatWarningsAsErrors`** — a new warning fails the build. Fix it; don't suppress it unless
> it's a known false positive (see `NoWarn` in [Directory.Build.props](Directory.Build.props)).

Running locally needs `Platform:AdminApiKey` and `Persistence:ConnectionString` in user secrets and a Postgres
(`docker compose up -d`). In `Development` each bot long-polls; otherwise each registers its own webhook
(`/telegram-bot/webhook/{botId}`), which needs `Platform:WebhookBaseUrl`. Full walkthrough in the README.

## Architecture

The host (`WebApi`) composes the layers over an **in-memory MassTransit bus**. Every update is tagged with its
owning bot and routed to that bot's assigned behavior:

```
Telegram → PollingBotReceiver | WebhookBotReceiver     // one per bot; Infrastructure/Receivers
        → publish BotUpdate(botId, update)
        → BotUpdateRouter (IConsumer<BotUpdate>)        // resolves the bot's behavior via IBehaviorCatalog
        → IBotBehavior.HandleUpdateAsync(context)       // built-in echo, or a loaded extension
                                                         // context.Client == this bot's Telegram client
```

A MassTransit consume filter (`BotScopeFilter<T>`, applied to every `IBotScopedMessage`) sets the current bot in a
scoped `IBotContext` **before** the consumer is constructed, so a constructor-injected `ITelegramBotClient` resolves
to *that* bot's client. `BotSupervisor` owns each bot's receiver lifecycle (start/stop/rotate/remove) and is the
only thing `BotRegistrationService` touches to bring a bot up or down (via the `IBotLifecycle` seam, keeping
Application free of an Infrastructure reference). Starting a receiver is the one step that can fail *after* the
registry has been written — it is a live `setWebhook` — so `Register` and `Enable` undo their own registry write
when it does, and report a `Result` failure rather than letting the exception escape as a 500 with a
half-registered bot behind it. `RotateToken` deliberately does not roll back: the superseded token may already be
revoked, so the new one is kept and the refusal says the receiver still needs bringing up.

Each bot may also be given a **model** (`Models/` in every layer), which is what an LLM-backed behavior uses:

```
IBotUpdateContext.Model  → IModelCompletion            // Public/Models — the behavior-facing seam
        → ModelCompletionService                        // Application/Models — resolve, reduce, limit,
        │                                               //   retry, meter, classify
        → IModelProvider                                // Application/Models — NOT in Public, deliberately
        → OpenAIModelProvider                           // Infrastructure/Models — one round trip, no policy
```

The port sits in Application rather than Public so a plugin — which references only `Public` — **cannot name
it, or `IModelCredentialStore`**. That is what makes "no credential is reachable from behavior code"
structural. The two non-secret stores (`IModelConfigurationStore`, `IModelUsageStore`) do sit in `Public`,
following the `IBotRegistry` precedent, and are implemented in Persistence; the credential store is
implemented in `Infrastructure/Models` over `PlatformDbContext`, because Persistence does not reference
Application and adding that edge would break the layer rule.

`ModelCompletionService` is the whole of the policy: prompt resolution (`configuration.SystemPrompt ??
request.SystemPrompt` — a binary, never a merge), context reduction by dropping **whole oldest turns**, the
rate-limit check **inside** the attempt loop before every call, a per-attempt deadline nested inside a total
budget, exponential backoff with full jitter clamped to the remaining budget, one usage write per attempt, and
answer bounding. Adapters do none of it: `OpenAIModelProvider` sets `maxRetries: 0` on the SDK precisely so a
hidden second attempt cannot spend a bot's allowance uncounted.

**The health interaction is the one that would silently break.** The seam reports failures as `Result`, so a
behavior that handles one *returns normally* — and the router's old unconditional `RecordSuccess` would clear
a durable `Failing` flag on every update of a total outage. Instead `ModelCompletionService` records the
FR-030 classification into a **scoped** `ModelHealthSignal` and `BotUpdateRouter` consults it: a counted
failure ⇒ `RecordFailure`; only not-counted outcomes (a platform-issued rate limit, a refusal, an over-long
input) ⇒ **neither**; otherwise `RecordSuccess`. The middle state is not an edge case — a bot obeying its own
rate limit has neither served nor failed, and flagging the fleet during a ceiling saturation would turn a cost
control into a false outage signal.

`BotSupervisor` gives **every** running bot a `CancellationTokenSource` (all modes, not only Development),
exposed through `IBotLifecycle.TokenFor` and linked with the consume token in `BotUpdateRouter`, so disabling
or removing a bot abandons an update already in flight. Its CTS is cancelled but deliberately **not disposed**:
the token has been handed to in-flight updates that are linking it.

Each bot may also be given a **store** (`Data/` in every layer), which is where a behavior's own data lives:

```
IBotUpdateContext.Data   → IBotData                     // Public/Data — the behavior-facing seam
        → BotDataService                                 // Application/Data — limits, classification, health
        → IBotStoreProvider                              // Application/Data — NOT in Public, deliberately
        → PostgresBotStoreProvider                       // Infrastructure/Data — one schema + one role per store
```

The port sits in Application for the same reason `IModelProvider` does: a plugin references only `Public`, so
it **cannot name it** and therefore cannot reach a connection or a store that is not its own. The non-secret
`IBotStoreCatalog` does sit in `Public`, on the `IBotRegistry` precedent.

**A store is identified by `(TelegramBotId, BehaviorKey)`, never by the registry's `Id`.** Removal deletes the
registry row, so a re-registered bot gets a *new* internal id — keying on it would make "the same bot
reattaches to its existing store" impossible to honour. `Remove` therefore **detaches** (nulls `BotId`) rather
than deleting, which is the deliberate asymmetry with the model credential that goes *with* the bot: no
encrypted credential outlives its owner, but a bot's data must, so a mistaken removal is recoverable. The only
thing that deletes data is `DELETE /admin/stores/{botId}`, refused while the bot is enabled.

Isolation is enforced **beneath** the seam, by what the connection is permitted to reach, never by reading the
statement — there is no reliable reading of arbitrary SQL, and FR-012 says so. Each store gets a Postgres
schema plus a role that owns nothing, may only `USAGE` its own schema, is `REVOKE`d from `platform`, and has no
`CREATE`; the login role is a member of every such role and assumes one with `SET ROLE` for the update's
duration. That one mechanism answers four requirements at once, which is why it is worth the setup: another
bot's schema is unreachable, the platform's tables are unreachable, runtime DDL fails, and none of it depends
on inspecting anything.

**Creation and upgrade are one mechanism.** `StorageMigrator` runs a behavior's ordered `StorageScripts` — from
version 1 for a store that does not exist, from its unapplied tail for one that does — and a whole batch runs
in **one** `IStoreUpgradeSession`, under `pg_advisory_xact_lock`, inside `DataOptions.UpgradeBudget`. That is
what makes "every store reaches the new version, or none does" the database's guarantee rather than a
compensation routine. The catalog rows are the one part that cannot join that transaction (they are EF writes
against `platform`), so rows added by a failed batch are removed by hand — a row pointing at a schema the
rollback never left behind is the "partially applied store" FR-018 forbids. The lock is also why registration
takes no lock of its own: `EnsureStore` reaches `BeginUpgrade` too, so the two serialise already.

Applied history lives **inside each store** (`__platform_storage_history`), committed with the DDL it
describes, so a store is self-describing and survives its behavior being removed and re-uploaded.
`platform.BotStores` carries a **denormalised copy** of the version purely so `GET /admin/stores` and store
lookup never scan N stores.

Three things trigger a script run, and the third is easy to miss: registration (`BotRegistrationService`),
`Enable` (which is how a bot whose store was destroyed gets an empty one back), and **`StoreReconciliation` at
startup** — because a built-in behavior has no package to replace, so its scripts advance when a new image is
deployed with no admin call anywhere in the sequence. A reconciliation that fails aborts startup, for the same
reason an unreadable extension store does.

**The health interaction is the same trap the model seam has**, and `BotUpdateRouter` consults
`DataHealthSignal` beside `ModelHealthSignal`. The three-way split matters: a counted failure
(`StatementFailedError`, `StatementTimedOutError`, `DataStoreUnavailableError`) ⇒ `RecordFailure`; a refusal the
platform made *on the bot's behalf* (`ResultTooLargeError`, `FootprintExceededError`,
`ConnectionsExhaustedError`, `WriteConflictError`, `OutOfBoundsError`, `StoreNotConfiguredError`) ⇒ **neither**,
because a bot correctly told no has neither served nor failed; otherwise `RecordSuccess`. This is why the row
cap has its own `StoreFailureKind.ResultTooLarge` rather than arriving as a plain statement failure — the two
mean opposite things for health.

`ModelRateLimiter` is a **singleton** rolling-minute counter per bot plus one for the platform, over an
injected `TimeProvider`, and checks the **platform ceiling first** so a saturated platform is never
misattributed to whichever bot asked next. **Both counters are per process** — a ceiling of *N* becomes
*N × tasks* — as is `BotFailureCounter`. Correct under the single-task deployment; scaling out needs a shared
counter first.

`BotHealthTracker` marks a repeatedly-failing bot `Failing` while keeping it running at normal cadence (no
backoff, no auto-disable), and clears it on the next success. It is **scoped** (it reads/writes the scoped
`IBotRegistry`) and every update is consumed in its own scope, so its consecutive-failure counts live in the
singleton `BotFailureCounter` — counting on the tracker itself makes `Failing` unreachable in the running host
while every unit test that reuses one tracker still passes. `Failing` is *durable* but the counts are not, which
is why `BotFailureCounter.RecordSuccess` also answers true on the **first** success it sees for a bot: without
that, a bot left `Failing` by a previous process stays flagged for as long as it keeps working, because there is
no in-memory streak to break. The same counter is cleared (`Forget`) on disable/remove, so a bot brought back
does not inherit the streak it went down with.

### Layers (strict dependency direction)

- **`*.Public`** — interfaces & shared contracts only, no logic. This is the **plugin SDK**; extensions reference
  only this assembly. Its assembly name (`TelegramBotPlatform.Public`) is shared with plugins by
  `ExtensionAssemblyLoader` so `IBotBehavior` types unify — **don't rename it** without updating
  `PluginLoadContext.SharedAssemblyNames`. `Models/` adds the seam's vocabulary: `IModelCompletion`,
  `ModelRequest`/`ModelTurn`/`ModelAnswer`, the nine `ModelError` subtypes, and the two non-secret stores.
  `Data/` adds `IBotData`/`IBotDataUnit`, `DataRow`/`DataRows`, `StorageScript`, the nine `DataError` subtypes
  and `IBotStoreCatalog`.
- **`*.Application`** — logic (`BehaviorCatalog`, `BehaviorExtensionService`, `BotRegistrationService`,
  `BotUpdateRouter`, `BotHealthTracker` + `BotFailureCounter`). `Models/` holds the model orchestrator and the
  two types a plugin must not be able to name: `IModelProvider` and `IModelCredentialStore`. `Data/` holds
  `BotDataService` (all storage policy), `StorageMigrator`, `ScriptSequence`, `StoreReconciliation`,
  `BotStoreService`, `DataHealthSignal` — and `IBotStoreProvider`, the other port a plugin must not name.
- **`*.Infrastructure`** — external concerns + DI (`AddPlatformModule`): receivers, `BotSupervisor`, per-bot
  clients, admin API, security, the extension loader and the two `IExtensionStore` implementations, the
  bot-scope filter, `PlatformOptions`. `Models/` adds `ModelOptions`, `OpenAIModelProvider`, the scoped
  `BotModelCompletion`, the credential store and the usage-purge hosted service, registered by
  `AddModelSupport()`. `Data/` adds `DataOptions`, `PostgresBotStoreProvider`, the scoped `BotData` and the
  `StoreFootprintService` sweep, registered by `AddDataSupport()`.
- **`*.Persistence`** — the `platform` Postgres schema: `PlatformDbContext` (also holds the Data Protection key
  ring), `PostgresBotRegistry`, the model configuration and usage stores, `PostgresBotStoreCatalog`, migrations.
  Wired via `AddPlatformPersistence()`, called by `AddPlatformModule()`.
- **`WebApi`** — the host. Composes everything, registers built-in behaviors + reloads saved extensions, maps the
  admin API + per-bot webhook, applies migrations on `migrate`.

### Data & security

- The bot registry (`platform.Bots`) is **durable**; `BotRestoreHostedService` restarts every non-disabled bot on
  startup. Schema changes go through per-context EF migrations against `PlatformDbContext` (see the command table).
- **Behavior extension packages are durable too**, behind `IExtensionStore`: `FileSystemExtensionStore` over
  `Platform:PluginsDirectory` by default, `S3ExtensionStore` when `Platform:PluginsBucket` is set (ECS, where
  local disk is ephemeral). `BehaviorExtensionService` owns upload/replace/remove/restore; it restores every
  stored package before the host serves, and **aborts startup** if the store cannot be read within
  `Platform:ExtensionStoreStartupTimeout` rather than running with an incomplete catalog. That budget is one
  deadline shared by the listing and every package read, so the delay does not scale with package count. A
  single unloadable package is logged, skipped, and reported via `GET /admin/behaviors`.
- **Package names are validated in both directions**, by `ExtensionPackageName`. On the way in, `Validate`
  *normalises* (a client's `filename=` may carry a full path). It strips everything up to the last `/` or `\`
  **itself** rather than calling `Path.GetFileName`, which is OS-aware in more ways than the separator it
  recognises — on Windows it also strips a drive-relative prefix, so `C:evil.dll` came back as the valid
  `evil.dll` there and unchanged (then rejected on the `:`) on Linux. Keep the strip OS-blind; the same upload
  must not be accepted locally and refused in CI. On the way back out of a store, `ValidateStored` *refuses*
  anything it would have to rewrite: a tidied name would no longer address the object the store actually holds.
- **A "store" now means two different things, and the words are kept apart on purpose.** `IExtensionStore` is
  where uploaded behavior *packages* live; a **bot store** is one bot's data area. New types and routes use
  `Data…`/`BotStore…` and the pre-existing `StoreUnavailableError`, `PackageNotFoundError` and `IExtensionStore`
  keep the older sense — which is why the seam's unreachable-database error is spelled
  `DataStoreUnavailableError`. Shortening it is `CS0104` at every existing use, because both namespaces are
  globally imported.
- **Bot stores live in `platform.BotStores` plus one Postgres schema each**, on the same server and connection
  string as everything else. The index row has **no foreign key** to `Bots` and a nullable `BotId`, for the
  reasons in the mapping comment; `(TelegramBotId, BehaviorKey)` is the natural key. Its `Version` and `Bytes`
  are denormalised copies for reporting — the authoritative version is inside the store, and the footprint is
  whatever `StoreFootprintService` last measured (null before the first sweep). The gate that refuses writes and
  the figure `GET /admin/stores` reports are the same number by construction.
- **Per-bot model state lives in three tables**, and they are deliberately not treated alike.
  `BotModelConfigurations` and `ModelCredentials` cascade with the bot — and `BotRegistrationService.Remove`
  **also deletes them explicitly**, because a cascade is a property of one database engine and does nothing
  for the in-memory provider the suite runs the real stores against. `BotModelUsage` has **no foreign key at
  all**: it is the one record that outlives its subject, stamped `BotRemoved = true` on removal so a bot
  retired mid-month still reconciles. Reads address the current UTC month only; rollover is lazy (a write into
  a stale `PeriodStart` resets before applying) and `ModelUsageMaintenanceService` sweeps the rows nothing
  writes to again.
- **Provider credentials share the bot-token treatment**: encrypted via the same `ITokenProtector`, never
  returned by any route (there is no shape that could carry one), never logged, and never verified at write
  time — configuring the platform must not depend on the provider being reachable. `InvalidCredentialError`
  carries the *scope* that was used, which is the only way an operator learns which of the two to correct.
- **Bot tokens are encrypted at rest** via `ITokenProtector` (Data Protection, key ring in
  `platform.DataProtectionKeys`) — never stored in plaintext, never logged. Keeping the "never logged" half true
  takes two deliberate measures, because the token travels in the Telegram request **path**
  (`api.telegram.org/bot{token}/getMe`): `TelegramBotTokenValidator` logs only an exception's type/message,
  never the full exception; and `AddTelegramHttpClients()` calls `RemoveAllLoggers()` on both named clients,
  since `IHttpClientFactory`'s default handlers log the request URI at Information level. **Do not re-enable
  logging on those clients** — it publishes every bot's credential to the log sink on every call.
  `TelegramHttpClientLoggingTests` fails if either measure is dropped.
- The admin API is authenticated by a static `Platform:AdminApiKey` (constant-time compared) on every request, and
  is separate from the end-user Telegram surface. Webhook secret tokens are HMAC-derived from the admin key per bot.

## Conventions (match these — the codebase is consistent)

- **Result, not exceptions, for expected failures.** Public methods that can fail return `FluentResults.Result<T>`;
  check `.IsFailed` / `.Errors.First().Message`. Reserve `throw` for programmer errors / invariants.
  When a caller has to *act* on which failure it was, give the failure a type rather than a recognisable
  phrase — see `ExtensionErrors.cs` (`StoreUnavailableError`, `PackageNotFoundError`,
  `ExtensionConflictError`, `BehaviorInUseError`), which is how `AdminEndpoints.MapFailure` picks a status
  code and how startup decides an unreachable store is fatal. The bot endpoints still classify on message
  text; that is the older path, not the one to copy.
- **DI registration uses C# extension members** (not classic extension methods):
  ```csharp
  public static class ServiceInstaller
  {
      extension(IServiceCollection services)
      {
          public IServiceCollection AddXyz() { /* ... */ return services; }
      }
  }
  ```
- **Options pattern** for config: `services.AddOptions<TOptions>().BindConfiguration(TOptions.SectionName)
  .ValidateDataAnnotations().ValidateOnStart();`. Options are `record`s with a `const string SectionName`.
- **C# style:** file-scoped namespaces, `sealed` by default, primary constructors, `var`, expression-bodied members
  where they fit, Allman braces, private fields `_camelCase`. Common usings live in each project's `GlobalUsings.cs`.
  Nullable reference types are on solution-wide — keep code null-clean. See [.editorconfig](.editorconfig).
- **Central Package Management**: every NuGet version lives in [Directory.Packages.props](Directory.Packages.props);
  `.csproj` files reference packages **without** a `Version`.
- **No Async suffix** in async methods.

### Adding a built-in behavior
1. Implement `IBotBehavior` (in the host under `WebApi/Behaviors/`, or a new library the host references).
2. Register it in DI and add it to the catalog at startup in [Program.cs](src/TelegramBotPlatform.WebApi/Program.cs)
   (`behaviorCatalog.Register(theBehavior, "built-in")`), before the plugin-reload loop.
3. It's now assignable via `POST /admin/bots` with its `Key`.

### Adding a behavior extension (plugin)
Implement `IBotBehavior` in a class library that references only `TelegramBotPlatform.Public`, build it, and upload
the DLL via `POST /admin/behaviors`. See [samples/ReverseBehavior](samples/ReverseBehavior), or
[samples/AiChatBehavior](samples/AiChatBehavior) for one that uses a model. A behavior that itself needs the bus
would add its consumers in the host's `AddPlatformMessaging`.

A behavior that cannot work without a model declares `RequiresModelConfiguration => true` (a **default interface
member**, so every `1.0` build keeps compiling and reports `false`), which gates *registration*: a bot cannot be
registered against it without configuration, and the configuration cannot then be removed while the bot exists.
It does **not** gate the seam — a completion on an unconfigured bot is `NotConfiguredError` either way.

A behavior that stores data returns its ordered scripts from `StorageScripts` — likewise a **default interface
member**, so a `1.0` build keeps compiling and reports no storage, which is exactly "supplying none means the
behavior has no store". See [samples/CounterBehavior](samples/CounterBehavior). Two rules bind the author:
versions run from 1 with no gaps, and **a released script is never edited** — an upload that changed one any
store already applied is refused by checksum, so shape evolves by adding version 2. There are no
down-migrations.

`POST` is create-only (a stored name returns 409). Ship a new build with `PUT /admin/behaviors/{packageName}` —
it hot-swaps the behaviors for running bots, and rolls back completely if the new build fails to load. Retire one
with `DELETE /admin/behaviors/{packageName}`, which is refused while a registered bot is still assigned to any of
its behaviors. `BehaviorCatalog`'s per-source operations are atomic (immutable snapshot behind a write lock), so a
multi-key package is never observed half-swapped.

## Tests

Two projects, both xUnit v3 on **Microsoft.Testing.Platform** (MTP) — test projects are executables
(`<OutputType>Exe</OutputType>`) referencing `xunit.v3.mtp-v2`; MTP mode is set in [global.json](global.json).
Because of MTP mode, pass the target explicitly: `dotnet test --solution TelegramBotPlatform.slnx` or
`--project <test>.csproj`. Never a mocking library — collaborators are small hand-written fakes.

### How a test is written

- **Arrange, act, assert — three blank-line-separated blocks, no `// Arrange` labels.** The names carry
  that; the blank lines carry the shape. **One act per test**: if a test needs a second act to make its
  point, it is two tests. And **assertions only in the last block** — a check in the arrange block is a
  setup guard, and belongs behind an `...Ok` helper instead (see below).
- **Setup that must not fail says so, without asserting**: `RegisterBotOk`, `GetBotOk`, `UploadBehaviorOk`,
  `DisableBotOk`, `EnableBotOk`, `RotateTokenOk`, `RemoveBotOk`, `RemoveBehaviorOk` on `AdminApi`, and
  `HostedBot.DeliverOk`. Each fails the test with the response body quoted if the call did not do what the
  arrange assumed. The bare `DisableBot`/`Deliver`/… variants are for when the *response itself* is what
  the test is about.
- **Comments earn their place or go.** Keep the class-level `<summary>` saying what the file is for, and
  keep a comment that records a real past bug ("Regression: …") or a why that is not on the screen. Delete
  anything that restates the assertion below it — the test name and the assertion are the description.
- Test classes are `sealed`, like everything else here.

### `TelegramBotPlatform.UnitTests` — one component at a time

Keep them **pure**: no network, Telegram, filesystem, or real database. The one sanctioned exception is
`PostgresBotRegistryTests`, which uses the **EF Core in-memory provider** via `InMemoryDbContextFactory`.

### `TelegramBotPlatform.IntegrationTests` — the composed host

Boots the **host's real entry point** through `WebApplicationFactory<Program>` (which is why
[Program.cs](src/TelegramBotPlatform.WebApi/Program.cs) ends with `public partial class Program;`) and drives it
over HTTP. Everything between the endpoints and the edges is production code — admin API, auth filter,
MassTransit bus, `BotScopeFilter`, supervisor, catalog, extension service, the collectible-`AssemblyLoadContext`
loader, `FileSystemExtensionStore`, Data Protection and the EF registry.

Exactly five things are substituted, all at the edges, all in `PlatformTestHost`:

| Substituted | By | Why |
|---|---|---|
| Each bot's `ITelegramBotClient` | `RecordingBotClientRegistry` → `RecordingTelegramBotClient` | Telegram is the one true external system; tests assert on the calls the platform *made* — and, via `Clients.FailEvery<TRequest>`, on what it does when Telegram *refuses* one |
| `IBotTokenValidator` | `ScriptedTokenValidator` (`<id>:<secret>` ⇒ bot `<id>`) | It is a live `getMe` call; the seam exists for exactly this |
| Npgsql | EF in-memory provider, per `PlatformDatabase` | No Docker in CI; the real `PostgresBotRegistry` and key ring sit on top |
| `IModelProvider` | `ScriptedModelProvider` (registered **scoped**, so each recorded call carries the bot whose update made it) | The cut is at the *port*, so prompt and credential resolution, limits, reduction, retry, metering and classification all stay production code. A recorded call carries the credential's **scope**, never its value |
| `IBotStoreProvider` | `SqliteBotStoreProvider` — **a real SQL engine, not a stand-in**, one in-memory database per store | A store is defined by *running scripts*, and the EF in-memory provider above supports neither raw SQL nor transactions, so there is no offline store without a second engine. The cut is at the port, so the seam, the sequencing, the limits, the classification and the health signal all stay production code. Four properties survive only on Postgres and live in `IntegrationTests/Postgres/` — see the gotcha below |

Rules for adding to this project:

- **Prove the composition, not a component.** If a fake collaborator could demonstrate it, it belongs in the
  unit tests. The payoff assertion is usually a bot: an update goes in, the right reply comes out of the right
  client. `BotFailureCounter` exists because an integration test caught what six passing unit tests could not.
- **Never sleep; wait on the condition.** Handing an update to a behavior is the only asynchronous seam (the
  webhook is answered before the bus delivers). Use `Wait.Until` / `WaitForSentMessages`, which return as soon
  as the effect lands and report what they were waiting for when they do not.
- **Assert a negative only after something has provably flowed.** "Nothing was dispatched" is checked by
  sending a *valid* update afterwards, waiting for its reply, and finding only that one — never by sleeping.
- **One host per test** (`await using var platform = PlatformTestHost.Start()`), with its own database and its
  own temp plugins directory, both cleaned up on dispose. A class fixture is only for a class whose tests
  cannot observe each other (see `AdminApiSecurityTests`). Share a `PlatformDatabase` between two hosts to
  simulate a restart — see `PlatformRestartTests`.
- **Extension tests use the real sample assembly** (`samples/ReverseBehavior`, via `SamplePlugin`), because the
  extension path's correctness depends on reflection, a collectible load context and type identity unifying
  across it — none of which a stand-in loader exercises.
- Note that a minimal API **binds parameters before endpoint filters run**, so an auth test must send a body
  the route can bind or it will get a 400/415 without the filter ever being consulted.

## Gotchas

- Touching anything that affects `dotnet restore` at the repo root (the `Directory.*.props` files) also affects the
  Docker build — the Dockerfile copies the full source before `restore` for this reason.
- Behavior extensions are **trusted, operator-only** code (upload is gated by the admin key). The platform contains
  a *faulty* one (bad load, version mismatch, colliding key) without crashing, but does **not** sandbox it. Don't add
  sandboxing complexity; vetting an extension's source is the operator's job.
- `PluginLoadContext.SharedAssemblyNames` must list the Public assembly name, `Telegram.Bot` **and
  `FluentResults`** so plugin types unify with the host's — keep it in sync if you rename
  `TelegramBotPlatform.Public`. `FluentResults` is there because `Result<ModelAnswer>` now crosses the plugin
  `AssemblyLoadContext` boundary, where it previously unified only by accident.
- **Behaviors are what the model seam is for, and they must not learn anything about the provider.** Adding a
  provider name, a credential, a token count or a raw provider error to anything reachable from
  `IBotUpdateContext` undoes the point of the split. `ModelSdkSurfaceTests` pins the surface (with its known
  limit — `Services` is the whole container — recorded in the class summary). `DataSdkSurfaceTests` does the
  same for storage, and adds one rule of omission: **`IBotData` must never gain a statement-only overload, a
  `FormattableString` parameter or an interpolated-string handler.** FR-003 ("a value can never change what a
  statement does") is a property of what that surface *omits*, not of how carefully it is called.
- **The offline suite runs bot stores on SQLite while the contract dialect is PostgreSQL** (FR-010), and that
  cuts both ways. A behavior using `JSONB`, `SERIAL` or `gen_random_uuid()` is *correct per the contract* and
  will still fail the offline suite, so `samples/CounterBehavior` and the tests' own behaviors stay inside the
  subset both engines accept. Four properties cannot be observed offline at all — permission-based isolation
  (FR-012), the `platform` schema being revoked (FR-013), runtime DDL refused by privilege (FR-009), and a fleet
  upgrade being genuinely one transaction (FR-019/FR-024) — so `IntegrationTests/Postgres/` covers them and
  **skips itself** unless `TBP_TEST_POSTGRES` is set to a connection string. CI has no Docker, so those four are
  verified by a local run or by adding a `postgres:17` service container to the workflow; until one of those
  happens, treat "one bot cannot reach another's data" as proved by proxy rather than by the shipped mechanism.
- The observability seams (`Activity.Current?.SetTag("bot.id", …)`) are kept but no tracer is wired by default; add
  OpenTelemetry in the host if you need per-bot traces/metrics exported.
