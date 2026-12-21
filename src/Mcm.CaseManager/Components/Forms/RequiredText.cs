using Microsoft.JSInterop;

namespace Mcm.CaseManager.Components.Forms;

/// <summary>
/// Text boxes a button needs filled in. The button stays clickable: a button disabled until
/// something is typed gave no hint of what it was waiting for. A click with an empty box marks
/// the box (<see cref="Css"/>), shows its <see cref="MissingTextNote"/> and moves the cursor there.
/// </summary>
/// <remarks>Keys are the boxes' element ids, so the cursor can be put in the first empty one.</remarks>
public sealed class RequiredText
{
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);

    /// <summary>Whether the box was empty at the last click.</summary>
    public bool IsMissing(string id) => _missing.Contains(id);

    /// <summary>"is-invalid" while the box is marked, for its class attribute.</summary>
    public string Css(string id) => IsMissing(id) ? "is-invalid" : "";

    /// <summary>For aria-invalid: "true" while the box is marked, otherwise left out.</summary>
    public string? AriaInvalid(string id) => IsMissing(id) ? "true" : null;

    /// <summary>For aria-describedby: the id of the box's note while it shows.</summary>
    public string? DescribedBy(string id) => IsMissing(id) ? NoteId(id) : null;

    internal static string NoteId(string id) => id + "-missing";

    /// <summary>
    /// Marks every empty box and unmarks every filled one. Returns true when all are filled;
    /// otherwise puts the cursor in the first empty box and returns false.
    /// </summary>
    public Task<bool> CheckAsync(IJSRuntime js, params (string Id, string? Value)[] boxes)
        => CheckAsync(js, boxes.Select(b => (b.Id, !string.IsNullOrWhiteSpace(b.Value))).ToArray());

    /// <summary>
    /// As above, for fields that aren't typed in, such as a list to choose from: each says whether
    /// it's filled in.
    /// </summary>
    public async Task<bool> CheckAsync(IJSRuntime js, params (string Id, bool Filled)[] fields)
    {
        string? first = null;
        foreach (var (id, filled) in fields)
        {
            if (!filled)
            {
                _missing.Add(id);
                first ??= id;
            }
            else
            {
                _missing.Remove(id);
            }
        }
        if (first is null)
            return true;
        try
        {
            await js.InvokeVoidAsync("mcmForms.focus", first);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or OperationCanceledException)
        {
            // Putting the cursor there is only a convenience; the note under the box says what's needed.
        }
        return false;
    }

    /// <summary>Unmarks the box once something is typed in it (call from @bind:after).</summary>
    public void Typed(string id, string? value) => Typed(id, !string.IsNullOrWhiteSpace(value));

    /// <summary>Unmarks the field once it's filled in, e.g. a choice made in a list.</summary>
    public void Typed(string id, bool filled)
    {
        if (filled)
            _missing.Remove(id);
    }

    /// <summary>Unmarks every box, e.g. when the form is closed or its record changes.</summary>
    public void Clear() => _missing.Clear();

    /// <summary>Unmarks just these boxes, e.g. when one of several forms on a page is cancelled.</summary>
    public void Clear(params string[] ids)
    {
        foreach (var id in ids)
            _missing.Remove(id);
    }
}
