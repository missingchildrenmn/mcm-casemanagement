using Csla;
using Mcm.CaseManager.Dal;

namespace Mcm.CaseManager.Components;

/// <summary>What to tell people when a data portal call fails: never the exception's own text.</summary>
public static class UiMessages
{
    public const string SaveFailed = "Saving didn't work. Try again; if it keeps failing, tell the administrator.";
    public const string OpenFailed = "This couldn't be opened. Try again; if it keeps failing, tell the administrator.";
    public const string NotAllowed = "Your role doesn't allow this.";

    public static string? For(Exception? ex, string fallback = SaveFailed) => ex switch
    {
        null => null,
        DataPortalException { BusinessException: ConcurrencyException or RecordNotFoundException or ChangeRefusedException } dp => dp.BusinessException!.Message,
        DataPortalException { BusinessException: Csla.Security.SecurityException } => NotAllowed,
        Csla.Security.SecurityException => NotAllowed,
        _ => fallback,
    };
}
