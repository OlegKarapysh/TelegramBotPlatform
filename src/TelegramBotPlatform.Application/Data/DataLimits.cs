namespace TelegramBotPlatform.Application.Data;

/// <summary>
/// The budgets <see cref="BotDataService"/> enforces, in a shape this layer can name.
/// <para>
/// The operator-facing options record lives in Infrastructure, where configuration binding belongs, and the
/// composition root projects it into this. Application cannot reference Infrastructure, and the policy that
/// applies these numbers must not move out of Application to get at them — so the numbers come here instead.
/// </para>
/// </summary>
public sealed record DataLimits(
    TimeSpan StatementTimeout,
    int MaxRows,
    int MaxConnectionsPerBot,
    long MaxStoreBytes,
    TimeSpan UpgradeBudget,
    TimeSpan RegistrationTimeout);