using Mcm.CaseManager.Components.Forms;

namespace Mcm.CaseManager.Tests;

/// <summary>
/// Clearing a number box bound to an int property gave the property null, which threw inside
/// CSLA's setter and ended the Blazor session: nothing could be saved until a reload. The form
/// fields ask BoundProperty whether null is allowed.
/// </summary>
[TestClass]
public sealed class BoundPropertyTests
{
    private sealed class Sample
    {
        public int Required { get; set; }
        public int? Optional { get; set; }
        public decimal? Hours { get; set; }
        public DateTimeOffset At { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? Note { get; set; }
    }

    private class Base
    {
        public int SortOrder { get; set; }
    }

    private sealed class Hiding : Base
    {
        public new int? SortOrder { get; set; }
    }

    private static Csla.Blazor.PropertyInfo Bound(string name) => new(new Sample(), name, ", ");

    [TestMethod]
    public void ValueTypesDontAcceptNull()
    {
        Assert.IsFalse(BoundProperty.AcceptsNull(Bound(nameof(Sample.Required))));
        Assert.IsFalse(BoundProperty.AcceptsNull(Bound(nameof(Sample.At))));
    }

    [TestMethod]
    public void NullableTypesAcceptNull()
    {
        Assert.IsTrue(BoundProperty.AcceptsNull(Bound(nameof(Sample.Optional))));
        Assert.IsTrue(BoundProperty.AcceptsNull(Bound(nameof(Sample.Hours))));
        Assert.IsTrue(BoundProperty.AcceptsNull(Bound(nameof(Sample.Note))));
    }

    [TestMethod]
    public void NotNullStringDoesntAcceptNull()
    {
        Assert.IsFalse(BoundProperty.AcceptsNull(Bound(nameof(Sample.Name))));
    }

    [TestMethod]
    public void HiddenPropertyUsesTheMostDerivedDeclaration()
    {
        var bound = new Csla.Blazor.PropertyInfo(new Hiding(), nameof(Hiding.SortOrder), ", ");
        Assert.IsTrue(BoundProperty.AcceptsNull(bound));
    }

    [TestMethod]
    public void FindsTheDeclaredType()
    {
        // Fails if a CSLA update moves Csla.Blazor.PropertyInfo's model: the fields would then
        // refuse to clear even optional numbers (safe, but wrong).
        Assert.AreEqual(typeof(int), BoundProperty.TypeOf(Bound(nameof(Sample.Required))));
    }

    [TestMethod]
    public void UnknownPropertyDoesntAcceptNull()
    {
        Assert.IsFalse(BoundProperty.AcceptsNull(Bound("Missing")));
    }
}
