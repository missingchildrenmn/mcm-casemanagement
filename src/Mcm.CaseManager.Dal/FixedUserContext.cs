namespace Mcm.CaseManager.Dal;

/// <summary>
/// A user context that doesn't depend on a signed-in principal: for sign-in itself, for
/// checking a session in the background, and for work done by the system (no user).
/// </summary>
public sealed class FixedUserContext(Guid? userId, string? sessionId) : IUserContext
{
    public static readonly FixedUserContext System = new(null, null);

    public Guid? UserId { get; } = userId;

    public string? SessionId { get; } = sessionId;
}
