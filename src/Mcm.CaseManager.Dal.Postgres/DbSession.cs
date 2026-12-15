using Dapper;
using Mcm.CaseManager.Dal;
using Npgsql;

namespace Mcm.CaseManager.Dal.Postgres;

/// <summary>
/// One transaction on the application's login, with <c>app.user_id</c> and
/// <c>app.request_id</c> set locally so the audit triggers record who made each change
/// (data-model.md "Audit").
/// </summary>
public sealed class DbSessionFactory(NpgsqlDataSource dataSource, IUserContext userContext) : IDalSessionFactory
{
    private static readonly AsyncLocal<DbSession?> Current = new();

    /// <summary>
    /// Joins the open session in this async flow if it is for the same database and user, or
    /// starts a new one. A session is never joined across users: a lookup for another user (or
    /// for the system) inside a user's unit of work gets its own transaction. Not an async
    /// method on purpose: the ambient session must be set in the caller's execution context.
    /// </summary>
    public ValueTask<DbSession> BeginAsync(CancellationToken ct = default)
    {
        var userId = userContext.UserId;
        var current = Ambient;
        if (current is { IsOpen: true } && current.IsFor(dataSource, userId))
            return ValueTask.FromResult(current.Join());

        var session = new DbSession(dataSource, userId, previous: current);
        Current.Value = session;
        return session.OpenAsync(ct);
    }

    /// <summary>
    /// A new session that reads one consistent snapshot of the whole database (repeatable read),
    /// never joining an open one; work inside it joins it as usual. For the full export (ADM-3).
    /// </summary>
    public ValueTask<DbSession> BeginSnapshotAsync(CancellationToken ct = default)
    {
        var session = new DbSession(dataSource, userContext.UserId, previous: Ambient, System.Data.IsolationLevel.RepeatableRead);
        Current.Value = session;
        return session.OpenAsync(ct);
    }

    /// <summary>
    /// The request id of the session open in this async flow for this user, if any: work done on
    /// another connection (the access log) carries it so it can be matched to the transaction.
    /// </summary>
    public Guid? AmbientRequestId
        => Ambient is { IsOpen: true } current && current.IsFor(dataSource, userContext.UserId) ? current.RequestId : null;

    /// <summary>
    /// The ambient session, past any that failed to open. A failed open can't clear itself from
    /// the caller's execution context (it fails inside an async method, whose changes to the
    /// context never reach the caller), so it is skipped here instead: a session open around it
    /// is still joined, and its request id still found.
    /// </summary>
    private static DbSession? Ambient
    {
        get
        {
            var current = Current.Value;
            while (current is { FailedToOpen: true })
                current = current.Previous;
            return current;
        }
    }

    /// <summary>
    /// Not an async method on purpose, like <see cref="BeginAsync"/>: an async wrapper would set
    /// the ambient session in its own execution context, which is dropped when it returns, so
    /// the business layer's sessions would never be joined.
    /// </summary>
    ValueTask<IDalSession> IDalSessionFactory.BeginAsync(CancellationToken ct)
    {
        var opening = BeginAsync(ct);
        return opening.IsCompletedSuccessfully ? ValueTask.FromResult<IDalSession>(opening.Result) : Opened(opening);

        static async ValueTask<IDalSession> Opened(ValueTask<DbSession> opening) => await opening;
    }

    /// <summary>Ends a session's turn as the ambient one, restoring the session it replaced.</summary>
    internal static void Restore(DbSession session, DbSession? previous)
    {
        // Sessions that failed to open above this one are dropped with it.
        if (ReferenceEquals(Ambient, session))
            Current.Value = previous;
    }
}

public sealed class DbSession : IDalSession
{
    private readonly NpgsqlDataSource _dataSource;
    private readonly Guid? _userId;
    private readonly DbSession? _outer;
    private readonly DbSession? _previous;
    private readonly System.Data.IsolationLevel _isolation;
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private bool _committed;
    private bool _ended;

    internal DbSession(NpgsqlDataSource dataSource, Guid? userId, DbSession? previous,
        System.Data.IsolationLevel isolation = System.Data.IsolationLevel.ReadCommitted)
    {
        _dataSource = dataSource;
        _userId = userId;
        _previous = previous;
        _isolation = isolation;
        RequestId = Guid.CreateVersion7();
    }

    private DbSession(DbSession outer)
    {
        _dataSource = outer._dataSource;
        _userId = outer._userId;
        _outer = outer;
        RequestId = outer.RequestId;
    }

    public Guid RequestId { get; }

    public Guid? UserId => _userId;

    /// <summary>The session this one replaced as the ambient one.</summary>
    internal DbSession? Previous => _previous;

    /// <summary>Set when opening failed: the session never ran and can't be joined.</summary>
    internal bool FailedToOpen { get; private set; }

    internal bool IsOpen => _connection is not null && _transaction is not null && !_committed && !_ended;

    public NpgsqlConnection Connection => (_outer ?? this)._connection
        ?? throw new InvalidOperationException("The session is not open.");

    public NpgsqlTransaction Transaction => (_outer ?? this)._transaction
        ?? throw new InvalidOperationException("The session is not open.");

    internal DbSession Join() => new(this);

    internal bool IsFor(NpgsqlDataSource dataSource, Guid? userId)
        => ReferenceEquals(_dataSource, dataSource) && _userId == userId;

    internal async ValueTask<DbSession> OpenAsync(CancellationToken ct)
    {
        try
        {
            _connection = await _dataSource.OpenConnectionAsync(ct);
            _transaction = await _connection.BeginTransactionAsync(_isolation, ct);
            await _connection.ExecuteAsync(new CommandDefinition(
                "SELECT set_config('app.user_id', @user, true), set_config('app.request_id', @request, true)",
                new { user = _userId?.ToString() ?? string.Empty, request = RequestId.ToString() },
                _transaction, cancellationToken: ct));
            return this;
        }
        catch
        {
            // This runs in OpenAsync's own execution context, so it can't clear the caller's
            // ambient session: the flag makes the factory look past this one instead.
            FailedToOpen = true;
            await CloseAsync();
            throw;
        }
    }

    /// <summary>
    /// Commits. A token cancelled before the commit starts stops it (the transaction then rolls
    /// back when disposed); once it has started, the commit is never cancelled, because a
    /// cancelled COMMIT leaves the caller unable to tell whether the work was saved.
    /// </summary>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (_outer is not null)
            return;
        if (_transaction is null)
            throw new InvalidOperationException("The session is not open.");
        if (ct.IsCancellationRequested)
        {
            // Never joined again: it only waits to be disposed, which rolls it back.
            _ended = true;
            ct.ThrowIfCancellationRequested();
        }
        await _transaction.CommitAsync(CancellationToken.None);
        _committed = true;
    }

    /// <summary>
    /// Not an async method on purpose: clearing the ambient session must happen in the
    /// caller's execution context.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (_outer is not null)
            return ValueTask.CompletedTask;
        DbSessionFactory.Restore(this, _previous);
        return CloseAsync();
    }

    private async ValueTask CloseAsync()
    {
        if (_transaction is not null)
        {
            // Disposing a transaction that wasn't committed rolls it back.
            await _transaction.DisposeAsync();
            _transaction = null;
        }
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
            _connection = null;
        }
    }

    /// <summary>Dapper command bound to this session's transaction.</summary>
    public CommandDefinition Command(string sql, object? parameters = null, CancellationToken ct = default)
        => new(sql, parameters, Transaction, cancellationToken: ct);
}
