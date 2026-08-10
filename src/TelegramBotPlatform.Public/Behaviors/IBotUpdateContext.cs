using TelegramBotPlatform.Public.Data;
using TelegramBotPlatform.Public.Models;

namespace TelegramBotPlatform.Public.Behaviors;

/// <summary>Everything a <see cref="IBotBehavior"/> needs to handle one update for one bot.</summary>
public interface IBotUpdateContext
{
    long BotId { get; }

    Update Update { get; }

    /// <summary>This bot's own Telegram client (correct token) — reply through it.</summary>
    ITelegramBotClient Client { get; }

    /// <summary>The current update's DI scope, for resolving behavior-specific dependencies.</summary>
    IServiceProvider Services { get; }

    /// <summary>
    /// This bot's model seam. The platform resolves its configuration and credential, so a completion is
    /// always answered for the bot this update arrived for.
    /// <para>
    /// A plain member rather than a default one: plugins only <em>consume</em> this interface — the sole
    /// implementation is private inside the platform's update router — so adding to it is source- and
    /// binary-compatible for them.
    /// </para>
    /// </summary>
    IModelCompletion Model { get; }

    /// <summary>
    /// This bot's own store. Statements run against it and nothing else — the boundary is enforced by what
    /// the connection is permitted to reach, so it holds whatever the behavior submits.
    /// <para>
    /// A plain member rather than a default one, for the same reason as <see cref="Model"/>: plugins only
    /// <em>consume</em> this interface — the sole implementation is private inside the platform's update
    /// router — so adding to it is source- and binary-compatible for them.
    /// </para>
    /// </summary>
    IBotData Data { get; }
}