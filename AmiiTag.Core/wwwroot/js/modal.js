// Keeps keyboard focus in a blocking dialog: while one is up, everything behind it is inert, so Tab can't reach (and
// Enter or Space can't press) the controls of the page underneath. An in-page dialog marks itself with
// data-modal-layer and stays usable (the topmost one, when they stack); with none (a native dialog over the page), the
// whole page is inert. Focus goes back where it was afterwards.

let inerted = [];
let restoreFocus = null;

function block(element) {
    if (element.inert || element.tagName === "SCRIPT" || element.tagName === "STYLE" || element.tagName === "LINK") {
        return;
    }

    element.inert = true;
    inerted.push(element);
}

export function setBlocked(blocked) {
    for (const element of inerted) {
        element.inert = false;
    }

    inerted = [];

    if (!blocked) {
        if (restoreFocus && restoreFocus.isConnected) {
            try {
                restoreFocus.focus({ preventScroll: true });
            } catch { }
        }

        restoreFocus = null;
        return;
    }

    const layers = document.querySelectorAll("[data-modal-layer]");
    const top = layers.length > 0 ? layers[layers.length - 1] : null;
    const active = document.activeElement;
    if (restoreFocus === null && active && active !== document.body && !(top && top.contains(active))) {
        restoreFocus = active;
    }

    if (top) {
        // The siblings of the dialog and of each of its ancestors: everything on the page but the dialog.
        for (let node = top; node && node !== document.body && node.parentElement; node = node.parentElement) {
            for (const sibling of node.parentElement.children) {
                if (sibling !== node) {
                    block(sibling);
                }
            }
        }

        // Into the dialog: a field that asks for it, else the dialog itself (so Tab goes on to its buttons, and Enter
        // doesn't press one by surprise).
        if (!top.contains(document.activeElement)) {
            const target = top.querySelector("[autofocus]") || top.querySelector("[role=dialog]") || top;
            try {
                target.focus({ preventScroll: true });
            } catch { }
        }
    } else {
        for (const child of Array.from(document.body.children)) {
            block(child);
        }

        if (document.activeElement && document.activeElement !== document.body) {
            document.activeElement.blur();
        }
    }
}
