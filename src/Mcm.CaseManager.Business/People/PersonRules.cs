using Csla.Core;
using Csla.Rules;

namespace Mcm.CaseManager.Business.People;

/// <summary>A person needs at least one of a given name and a family name (PER-1).</summary>
internal sealed class NameRequiredRule : BusinessRule
{
    private readonly IPropertyInfo _other;

    public NameRequiredRule(IPropertyInfo primary, IPropertyInfo other)
        : base(primary)
    {
        _other = other;
        InputProperties.Add(primary);
        InputProperties.Add(other);
    }

    protected override void Execute(IRuleContext context)
    {
        var a = context.InputPropertyValues[PrimaryProperty!] as string;
        var b = context.InputPropertyValues[_other] as string;
        if (string.IsNullOrWhiteSpace(a) && string.IsNullOrWhiteSpace(b))
            context.AddErrorResult("Enter a given name, a family name, or both.");
    }
}

/// <summary>A date of birth can't be in the future or implausibly long ago.</summary>
internal sealed class BirthDateRule : BusinessRule
{
    public BirthDateRule(IPropertyInfo primary)
        : base(primary)
    {
        InputProperties.Add(primary);
    }

    protected override void Execute(IRuleContext context)
    {
        if (context.InputPropertyValues[PrimaryProperty!] is not DateTime date)
            return;
        var today = Mcm.CaseManager.Dal.McmTime.LocalDate(DateTimeOffset.UtcNow);
        if (DateOnly.FromDateTime(date) > today)
            context.AddErrorResult("The date of birth can't be in the future.");
        else if (date.Year < 1880)
            context.AddErrorResult("Check the date of birth: the year is too early.");
    }
}

/// <summary>
/// An approximate birth year is a plausible year, and is given only when the date of birth
/// isn't known.
/// </summary>
internal sealed class BirthYearRule : BusinessRule
{
    private readonly IPropertyInfo _birthDate;

    public BirthYearRule(IPropertyInfo primary, IPropertyInfo birthDate)
        : base(primary)
    {
        _birthDate = birthDate;
        InputProperties.Add(primary);
        InputProperties.Add(birthDate);
    }

    protected override void Execute(IRuleContext context)
    {
        if (context.InputPropertyValues[PrimaryProperty!] is not int year)
            return;
        var thisYear = Mcm.CaseManager.Dal.McmTime.LocalDate(DateTimeOffset.UtcNow).Year;
        if (year > thisYear || year < 1880)
            context.AddErrorResult($"Enter a birth year between 1880 and {thisYear}.");
        else if (context.InputPropertyValues[_birthDate] is DateTime)
            context.AddErrorResult("Give either the date of birth or an approximate birth year, not both.");
    }
}

/// <summary>A value must be one of a fixed list (or empty, when <c>allowEmpty</c>).</summary>
internal sealed class OneOfRule : BusinessRule
{
    private readonly IReadOnlyList<(string Value, string Display)> _values;
    private readonly bool _allowEmpty;
    private readonly string _message;

    public OneOfRule(IPropertyInfo primary, IReadOnlyList<(string Value, string Display)> values, bool allowEmpty, string message)
        : base(primary)
    {
        _values = values;
        _allowEmpty = allowEmpty;
        _message = message;
        InputProperties.Add(primary);
    }

    protected override void Execute(IRuleContext context)
    {
        var value = context.InputPropertyValues[PrimaryProperty!] as string;
        if (string.IsNullOrEmpty(value) ? !_allowEmpty : !PersonValues.IsOneOf(_values, value))
            context.AddErrorResult(_message);
    }
}

/// <summary>A non-empty Guid (a lookup choice that has been made).</summary>
internal sealed class ChosenRule : BusinessRule
{
    private readonly string _message;

    public ChosenRule(IPropertyInfo primary, string message)
        : base(primary)
    {
        _message = message;
        InputProperties.Add(primary);
    }

    protected override void Execute(IRuleContext context)
    {
        if (context.InputPropertyValues[PrimaryProperty!] is not Guid id || id == Guid.Empty)
            context.AddErrorResult(_message);
    }
}

/// <summary>
/// A phone number has enough digits to call, and an email address looks like one. Other kinds
/// (addresses, social media) are free text.
/// </summary>
internal sealed class ContactValueRule : BusinessRule
{
    private readonly IPropertyInfo _kind;

    public ContactValueRule(IPropertyInfo primary, IPropertyInfo kind)
        : base(primary)
    {
        _kind = kind;
        InputProperties.Add(primary);
        InputProperties.Add(kind);
    }

    protected override void Execute(IRuleContext context)
    {
        var value = (context.InputPropertyValues[PrimaryProperty!] as string ?? string.Empty).Trim();
        if (value.Length == 0)
            return;
        switch (context.InputPropertyValues[_kind] as string)
        {
            case "phone" when value.Count(char.IsAsciiDigit) < 7:
                context.AddErrorResult("A phone number needs at least 7 digits.");
                break;
            case "email" when !LooksLikeEmail(value):
                context.AddErrorResult("Enter an email address like name@example.org.");
                break;
        }
    }

    private static bool LooksLikeEmail(string value)
    {
        var at = value.IndexOf('@', StringComparison.Ordinal);
        return at > 0 && at == value.LastIndexOf('@') && value.IndexOf('.', at) > at + 1
               && !value.EndsWith('.') && !value.Any(char.IsWhiteSpace);
    }
}
