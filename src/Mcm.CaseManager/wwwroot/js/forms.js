// Small form helpers called from Blazor (Components/Forms/RequiredText.cs).
window.mcmForms = {
    // Puts the cursor in a box by element id; does nothing if it isn't on the page.
    focus: function (id) {
        const element = document.getElementById(id);
        if (element) {
            element.focus();
        }
    }
};
