# AiChatBehavior — an LLM-backed behavior extension

A worked example of the platform's model seam: a bot that holds a conversation, built as an uploadable
behavior extension.

The whole point of this sample is what it **does not** contain. There is no provider package, no HTTP client,
no API key and no retry loop — [AiChatBehavior.csproj](AiChatBehavior.csproj) references exactly one
assembly, `TelegramBotPlatform.Public`. The model, the generation settings, the credential, the rate limits,
the deadlines and the failure classification all belong to the platform and are resolved from the bot the
update arrived for.

## Build and upload

```bash
dotnet build samples/AiChatBehavior -c Release
```

```bash
curl -X POST http://localhost:8080/admin/behaviors -H "X-Admin-Api-Key: $KEY" -F "package=@samples/AiChatBehavior/bin/Release/net10.0/AiChatBehavior.dll"
```

Then set a credential once, and register a bot against the `ai-chat` behavior with a model:

```bash
curl -X PUT http://localhost:8080/admin/model/credential -H "X-Admin-Api-Key: $KEY" -H "Content-Type: application/json" -d '{"apiKey":"sk-..."}'
```

```bash
curl -X POST http://localhost:8080/admin/bots -H "X-Admin-Api-Key: $KEY" -H "Content-Type: application/json" -d '{"label":"Plant helper","behaviorKey":"ai-chat","token":"123456:AA...","model":{"model":"gpt-4o-mini"}}'
```

The `model` object is **required** here, because this behavior declares `RequiresModelConfiguration => true`.
Without that declaration the bot would register happily and then answer every single message with *not
configured*.

## For a behavior author: how the seam is used

```csharp
var request = new ModelRequest(turns, "You are a concise assistant.");
var result = await context.Model.Complete(request, cancellationToken);

var reply = result.IsSuccess ? result.Value.Text : Explain(result.Errors[0]);
```

Three things are worth copying from this sample rather than reinventing:

- **Answer every failure.** `Explain` maps all nine failure categories to something a user can act on.
  Silence is the worst option: a user who is told nothing assumes the bot is broken and keeps messaging it,
  turning one failure into a stream of them. Never pass a provider's error text through — it tells your user
  about the operator's account rather than about their message.
- **Check `AnswerBounded`.** The platform truncates an over-long answer to the bot's limit. Without checking,
  you present a cut-off sentence as the model's final word.
- **Conversation is yours.** [ChatMemory.cs](ChatMemory.cs) keeps turns per `(botId, chatId)`, bounded, and
  resettable with `/reset`. It is **in-process**: lost on restart and on package replacement, and not shared
  between instances. The platform stores no user message and no model answer anywhere durable, so anything
  that must survive a restart is yours to store — knowingly.

## The one thing that will surprise you

**An operator who sets a prompt on the bot replaces this behavior's own, entirely.**

This behavior supplies a system prompt with every request, and it is used *unless* the operator has set one
with `PUT /admin/bots/{id}/model`. When they have, theirs is used and this one is discarded in full — not
merged, not appended, not ordered after it. The behavior is not told and cannot tell.

Read both ways round, because it lands on both audiences:

- **Authors**: anything your prompt is load-bearing for — an output shape you parse, a refusal rule you rely
  on — can be silently removed by an operator setting a personality. Do not depend on your prompt for
  correctness.
- **Operators**: setting a prompt replaces whatever the behavior was asking the model to do, which may be
  more than a personality. Clearing it (`"systemPrompt": null`, or blank) hands the prompt straight back,
  with no restart and no re-upload.

`GET /admin/bots/{id}/model` reports `promptSource` — `"Operator"` or `"Behavior"` — so you can always see
who owns it. When the behavior owns it, no text can be shown: it is composed while an update is being
handled, so there is nothing to display in advance.
