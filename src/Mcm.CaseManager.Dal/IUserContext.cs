namespace Mcm.CaseManager.Dal;

/// <summary>
/// Who is acting. The data layer stamps every transaction with this user
/// (<c>app.user_id</c>) so the change log records who made each change, and uses it in every
/// access filter. Implemented by the business layer from the signed-in principal.
/// </summary>
public interface IUserContext
{
    /// <summary>The signed-in user's <c>app_user</c> id, or null when nobody is signed in.</summary>
    Guid? UserId { get; }

    /// <summary>The sign-in session id, recorded in the access log.</summary>
    string? SessionId { get; }
}
