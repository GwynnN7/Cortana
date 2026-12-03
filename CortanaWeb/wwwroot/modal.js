const dialogs = new WeakMap();

export function setOpen(dialog, open) {
    if (!dialogs.has(dialog)) {
        const state = { returnTo: null };
        dialogs.set(dialog, state);
        function close() {
            dialog.querySelector("[data-dialog-close]")?.click();
        }
        dialog.addEventListener("cancel", event => {
            event.preventDefault();
            close();
        });
        dialog.addEventListener("click", event => {
            if (event.target !== dialog) return;
            const bounds = dialog.getBoundingClientRect();
            if (event.clientX < bounds.left || event.clientX > bounds.right ||
                event.clientY < bounds.top || event.clientY > bounds.bottom) close();
        });
    }

    const state = dialogs.get(dialog);
    if (open && !dialog.open) {
        state.returnTo = document.activeElement;
        dialog.showModal();
        dialog.querySelector("[autofocus]")?.focus();
    } else if (!open && dialog.open) {
        dialog.close();
        if (state.returnTo?.isConnected) state.returnTo.focus();
        state.returnTo = null;
    }
}
