// Column chooser (ColumnCogMenu.razor): Space on a focused column item toggles it, so it must not also
// scroll the page. Blazor can only preventDefault for every key of an element, which would break Tab and the
// arrows, so the one key we claim is handled here. Idempotent: the listener is installed once per document.
let installed = false;

export function install() {
    if (installed) return;
    installed = true;
    document.addEventListener(
        'keydown',
        e => {
            if ((e.key === ' ' || e.key === 'Spacebar') && e.target instanceof Element && e.target.closest('[role="menuitemcheckbox"]')) {
                e.preventDefault();
            }
        },
        true
    );
}
