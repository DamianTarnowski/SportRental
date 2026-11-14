namespace SportRental.Infrastructure.Domain;

/// <summary>
/// Per-tenant policy controlling how AI assistant write-actions behave.
/// Configurable by each rental shop owner.
/// </summary>
public enum AiWriteMode
{
    /// <summary>
    /// Assistant must present a preview first and await explicit user confirmation
    /// backed by a server-side pending action token before committing.
    /// </summary>
    Suggest = 0,

    /// <summary>
    /// Assistant executes valid write-actions immediately without a confirmation gate,
    /// recording every operation in the tenant audit log.
    /// </summary>
    AutoExecute = 1
}
