namespace Mcm.CaseManager.Dal;

/// <summary>
/// Starts a unit of work: one database transaction, stamped with the current user and a new
/// request id so the change log can tie every change to who made it and which action it was
/// part of (requirements AUD-1). DAL calls made while a session is open join it; a DAL call
/// made with no session open runs in its own.
/// </summary>
public interface IDalSessionFactory
{
    ValueTask<IDalSession> BeginAsync(CancellationToken ct = default);
}

public interface IDalSession : IAsyncDisposable
{
    /// <summary>Ties the change-log and access-log entries of this unit of work together.</summary>
    Guid RequestId { get; }

    /// <summary>
    /// Commits the transaction. A session disposed without a commit is rolled back. Inside a
    /// session that joined an outer one, this does nothing: the outer session commits.
    /// </summary>
    Task CommitAsync(CancellationToken ct = default);
}
