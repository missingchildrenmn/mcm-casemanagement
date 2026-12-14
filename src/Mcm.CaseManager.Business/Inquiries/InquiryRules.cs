using Csla.Core;
using Csla.Rules;

namespace Mcm.CaseManager.Business.Inquiries;

/// <summary>A date and time that can't be later than now (allowing a few minutes of clock difference).</summary>
internal sealed class NotInFutureRule : BusinessRule
{
    private readonly string _message;

    public NotInFutureRule(IPropertyInfo primary, string message)
        : base(primary)
    {
        _message = message;
        InputProperties.Add(primary);
    }

    protected override void Execute(IRuleContext context)
    {
        var value = context.InputPropertyValues[PrimaryProperty!] switch
        {
            DateTimeOffset d => d,
            DateTime d => new DateTimeOffset(d),
            _ => (DateTimeOffset?)null,
        };
        if (value is { } v && v > DateTimeOffset.UtcNow.AddMinutes(5))
            context.AddErrorResult(_message);
    }
}

/// <summary>An int? within a range, or empty.</summary>
internal sealed class OptionalRangeRule : BusinessRule
{
    private readonly int _min;
    private readonly int _max;
    private readonly string _message;

    public OptionalRangeRule(IPropertyInfo primary, int min, int max, string message)
        : base(primary)
    {
        _min = min;
        _max = max;
        _message = message;
        InputProperties.Add(primary);
    }

    protected override void Execute(IRuleContext context)
    {
        if (context.InputPropertyValues[PrimaryProperty!] is int n && (n < _min || n > _max))
            context.AddErrorResult(_message);
    }
}
