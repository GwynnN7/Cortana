const dialogs = new WeakMap();

export function setOpen(dialog, open, visibleWhen) {
    if (!dialogs.has(dialog)) {
        const state = { returnTo: null, stopWatching: null };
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
        const viewport = visibleWhen ? window.matchMedia(visibleWhen) : null;
        if (viewport && !viewport.matches) {
            dialog.querySelector("[data-dialog-close]")?.click();
            return;
        }

        state.returnTo = document.activeElement;
        dialog.showModal();
        dialog.querySelector("[autofocus]")?.focus();
        if (viewport) {
            const onChange = event => {
                if (!event.matches) dialog.querySelector("[data-dialog-close]")?.click();
            };
            viewport.addEventListener("change", onChange);
            state.stopWatching = () => viewport.removeEventListener("change", onChange);
        }
    } else if (!open && dialog.open) {
        state.stopWatching?.();
        state.stopWatching = null;
        dialog.close();
        if (state.returnTo?.isConnected) state.returnTo.focus();
        state.returnTo = null;
    }
}
