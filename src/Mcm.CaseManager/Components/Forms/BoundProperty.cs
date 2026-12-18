using System.Reflection;

namespace Mcm.CaseManager.Components.Forms;

/// <summary>What a form field needs to know about the business object property it's bound to.</summary>
public static class BoundProperty
{
    // Csla.Blazor.PropertyInfo keeps its business object in a protected Model property.
    private static readonly System.Reflection.PropertyInfo? ModelProperty =
        typeof(Csla.Blazor.PropertyInfo).GetProperty("Model",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    /// <summary>
    /// True only when the property is known to take null: a nullable value type (int?), or a
    /// reference type declared nullable (string?). Setting null on an int, or on a not-null CSLA
    /// property, throws inside CSLA's setter, and an exception there ends the whole Blazor
    /// session, so a property that can't be found counts as not taking null.
    /// </summary>
    public static bool AcceptsNull(Csla.Blazor.IPropertyInfo property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (Find(property) is not { } found)
            return false;
        if (found.PropertyType.IsValueType)
            return Nullable.GetUnderlyingType(found.PropertyType) is not null;
        return new NullabilityInfoContext().Create(found).WriteState == NullabilityState.Nullable;
    }

    /// <summary>The bound property's declared type, or null when it can't be found.</summary>
    public static Type? TypeOf(Csla.Blazor.IPropertyInfo property) => Find(property)?.PropertyType;

    private static System.Reflection.PropertyInfo? Find(Csla.Blazor.IPropertyInfo property)
    {
        ArgumentNullException.ThrowIfNull(property);
        if (property is not Csla.Blazor.PropertyInfo || ModelProperty?.GetValue(property) is not { } model)
            return null;
        // The most derived declaration, so a property hidden with `new` isn't ambiguous.
        for (var type = model.GetType(); type is not null; type = type.BaseType)
        {
            var found = type.GetProperty(property.PropertyName,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (found is not null)
                return found;
        }
        return null;
    }
}
