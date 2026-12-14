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
}
