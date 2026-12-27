using Microsoft.AspNetCore.Components;

namespace Mcm.CaseManager.Components.Forms;

/// <summary>
/// A part of a form that edits a CSLA object given by the page: <see cref="Field"/> binds one of
/// its properties as the page's view model does, with its label, rules and permissions.
/// </summary>
public abstract class BoundFields : ComponentBase
{
    private readonly Dictionary<(object Model, string Property), Csla.Blazor.IPropertyInfo> _fields = new(new ByReference());

    protected Csla.Blazor.IPropertyInfo Field(object model, string property)
    {
        if (!_fields.TryGetValue((model, property), out var field))
            _fields[(model, property)] = field = new Csla.Blazor.PropertyInfo(model, property, " ");
        return field;
    }

    private sealed class ByReference : IEqualityComparer<(object Model, string Property)>
    {
        public bool Equals((object Model, string Property) x, (object Model, string Property) y)
            => ReferenceEquals(x.Model, y.Model) && x.Property == y.Property;

        public int GetHashCode((object Model, string Property) value)
            => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value.Model), value.Property);
    }
}
