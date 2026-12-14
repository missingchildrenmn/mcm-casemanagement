using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Tests;

[TestClass]
public sealed class McmTimeTests
{
    [TestMethod]
    public void EveningInMinnesotaIsStillThatDay()
    {
        // 9:30 PM CST on 3 March is 03:30 UTC on 4 March.
        var instant = new DateTimeOffset(2026, 3, 4, 3, 30, 0, TimeSpan.Zero);
        Assert.AreEqual(new DateOnly(2026, 3, 3), McmTime.LocalDate(instant));
        Assert.AreEqual("3/3/2026", McmTime.FormatDate(instant));
    }

    [TestMethod]
    public void DaylightSavingTimeIsApplied()
    {
        // 11:30 PM CDT on 4 July is 04:30 UTC on 5 July.
        var instant = new DateTimeOffset(2026, 7, 5, 4, 30, 0, TimeSpan.Zero);
        Assert.AreEqual(new DateOnly(2026, 7, 4), McmTime.LocalDate(instant));
        Assert.AreEqual(TimeSpan.FromHours(-5), McmTime.ToLocal(instant).Offset);
    }
}
