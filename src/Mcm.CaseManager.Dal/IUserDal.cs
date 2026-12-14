namespace Mcm.CaseManager.Dal;

/// <summary>Users and their roles (data-model.md "Users, access and audit").</summary>
public interface IUserDal
{
    /// <summary>
    /// The user's status and roles, read on every request so a change takes effect at once
    /// (requirements ADM-8). Returns null for an unknown user.
    /// </summary>
    Task<UserAccessData?> GetAccessAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="GetAccessAsync(Guid, CancellationToken)"/>, for a session signed in with a
    /// sign-in account: null once that account has been removed from the user (ADM-9), so the
    /// session ends.
    /// </summary>
    Task<UserAccessData?> GetAccessAsync(Guid userId, Guid? loginId, CancellationToken ct = default);

    /// <summary>Records a sign-in time on the user.</summary>
    Task RecordSignInAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Active users, for the development-only sign-in page.</summary>
    Task<IReadOnlyList<UserAccessData>> ListActiveAsync(CancellationToken ct = default);
}

public sealed record UserAccessData(
    Guid Id,
    string DisplayName,
    bool IsActive,
    IReadOnlyList<string> Roles);
