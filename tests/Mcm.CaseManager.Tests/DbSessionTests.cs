using Mcm.CaseManager.Dal;
using Mcm.CaseManager.Dal.Postgres;

namespace Mcm.CaseManager.Tests;

[TestClass]
public sealed class DbSessionTests
{
    [TestMethod]
    public async Task NestedSessionsForTheSameUserShareOneTransaction()
    {
        var user = Guid.CreateVersion7();
        await using var outer = await TestDatabase.SessionsFor(user).BeginAsync();
        await using var inner = await TestDatabase.SessionsFor(user).BeginAsync();

        Assert.AreEqual(outer.RequestId, inner.RequestId);
        Assert.AreSame(outer.Transaction, inner.Transaction);
    }

    [TestMethod]
    public async Task ASessionForAnotherUserIsNeverJoined()
    {
        var a = Guid.CreateVersion7();
        var b = Guid.CreateVersion7();
        await using var outer = await TestDatabase.SessionsFor(a).BeginAsync();
        var other = await TestDatabase.SessionsFor(b).BeginAsync();
        var system = await TestDatabase.SessionsFor(null).BeginAsync();

        Assert.AreEqual(b, other.UserId);
        Assert.AreNotEqual(outer.RequestId, other.RequestId);
        Assert.AreNotSame(outer.Transaction, other.Transaction);
        Assert.IsNull(system.UserId);
        Assert.AreNotSame(outer.Transaction, system.Transaction);

        // Once they end, the user's own unit of work is the ambient one again.
        await system.DisposeAsync();
        await other.DisposeAsync();
        await using var again = await TestDatabase.SessionsFor(a).BeginAsync();
        Assert.AreEqual(outer.RequestId, again.RequestId);
    }

    [TestMethod]
    public async Task ASessionBegunThroughTheInterfaceIsJoined()
    {
        // The business layer begins sessions through IDalSessionFactory; the DAL joins them.
        var user = Guid.CreateVersion7();
        IDalSessionFactory sessions = TestDatabase.SessionsFor(user);
        await using var outer = await sessions.BeginAsync();
        await using var inner = await TestDatabase.SessionsFor(user).BeginAsync();

        Assert.AreEqual(outer.RequestId, inner.RequestId);
        Assert.AreSame(((DbSession)outer).Transaction, inner.Transaction);
    }

    [TestMethod]
    public async Task ASessionDisposedUnderAFailedOneRestoresTheOneBeforeIt()
    {
        var user = Guid.CreateVersion7();
        var sessions = TestDatabase.SessionsFor(user);
        await using var outer = await sessions.BeginAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var snapshot = await sessions.BeginSnapshotAsync();
        try
        {
            await using var failed = await sessions.BeginSnapshotAsync(cancelled.Token);
            Assert.Fail("A cancelled open should fail.");
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await snapshot.DisposeAsync();
        }

        Assert.AreEqual(outer.RequestId, sessions.AmbientRequestId);
        await using var inner = await sessions.BeginAsync();
        Assert.AreSame(outer.Transaction, inner.Transaction);
    }

    [TestMethod]
    public async Task ASessionThatFailsToOpenLeavesTheOuterOneAmbient()
    {
        var user = Guid.CreateVersion7();
        var sessions = TestDatabase.SessionsFor(user);
        await using var outer = await sessions.BeginAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Called here, not in a lambda, so the failed session is left in this method's context
        // just as it is in a data portal method's.
        try
        {
            await using var failed = await sessions.BeginSnapshotAsync(cancelled.Token);
            Assert.Fail("A cancelled open should fail.");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.AreEqual(outer.RequestId, sessions.AmbientRequestId);
        await using var inner = await sessions.BeginAsync();
        Assert.AreEqual(outer.RequestId, inner.RequestId);
        Assert.AreSame(outer.Transaction, inner.Transaction);
    }

    [TestMethod]
    public async Task ACommitWithACancelledTokenDoesNotCommit()
    {
        var sessions = TestDatabase.SessionsFor(Guid.CreateVersion7());
        await using var session = await sessions.BeginAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => session.CommitAsync(cancelled.Token));
        Assert.IsNotNull(session.Transaction.Connection, "The transaction is still open, to be rolled back.");
        Assert.IsNull(sessions.AmbientRequestId, "A session whose commit was refused is never joined again.");
    }

    [TestMethod]
    [DataRow("Host=db;Username=u", 20, 20)]
    [DataRow("Host=db;Username=u;Maximum Pool Size=7", 20, 7)]
    [DataRow("Host=db;Username=u;maximum pool size=9", 5, 9)]
    [DataRow("Host=db;Username=u;MaxPoolSize=11", 5, 11)]
    [DataRow("Host=db;Username=u;Minimum Pool Size=30", 20, 20)]
    public void PoolsHaveALimitUnlessTheConnectionStringSetsOne(string connectionString, int limit, int expected)
    {
        var result = new Npgsql.NpgsqlConnectionStringBuilder(ServiceCollectionExtensions.WithPoolLimit(connectionString, limit));

        Assert.AreEqual(expected, result.MaxPoolSize);
        Assert.IsLessThanOrEqualTo(result.MaxPoolSize, result.MinPoolSize);
    }
}
