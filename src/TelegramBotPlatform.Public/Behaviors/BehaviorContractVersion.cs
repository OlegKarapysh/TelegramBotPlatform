namespace TelegramBotPlatform.Public.Behaviors;

/// <summary>
/// The SDK contract version behaviors are built against.
/// <para>
/// Only the <b>major</b> component is a compatibility statement — <c>BehaviorCatalog</c> compares that and
/// nothing else — so bump the minor for an additive change and the major only for a breaking one. The minor
/// moved to <c>1.1</c> when the model seam was added: every <c>1.0</c> package keeps loading and running
/// unchanged.
/// </para>
/// </summary>
public static class BehaviorContractVersion
{
    public const string Current = "1.1";
}