const KEY = 'cortana.kiosk.v1';

export function load() {
    try {
        return localStorage.getItem(KEY);
    } catch {
        return null;
    }
}

export function save(value) {
    try {
        localStorage.setItem(KEY, value);
    } catch {
    }
}

export function setTouchMode(enabled) {
    document.documentElement.classList.toggle('kiosk-touch', !!enabled);
}

export function attachSwipe(viewportEl, trackEl, dotNetRef, tabCount) {
    if (!viewportEl || !trackEl) {
        return { dispose() {} };
    }

    const maxIndex = Math.max(0, (tabCount || 3) - 1);
    let disposed = false;
    let pointerId = null;
    let mode = null; // 'pending' | 'horizontal' | 'vertical'
    let startX = 0;
    let startY = 0;
    let lastX = 0;
    let lastTime = 0;
    let velocity = 0;
    let startIndex = 1;
    let stepPx = 0;
    let widthPx = 0;
    let suppressClickUntil = 0;
    let clearTimer = 0;

    function currentIndex() {
        const parsed = Number(viewportEl.dataset.index);
        return Number.isInteger(parsed) ? Math.max(0, Math.min(maxIndex, parsed)) : 1;
    }

    function measure() {
        const rect = viewportEl.getBoundingClientRect();
        widthPx = rect.width > 0 ? rect.width : window.innerWidth;
        const style = getComputedStyle(trackEl);
        const gap = parseFloat(style.columnGap || style.gap) || 0;
        stepPx = widthPx + gap;
    }

    function cancelClearTimer() {
        if (clearTimer) {
            clearTimeout(clearTimer);
            clearTimer = 0;
        }
    }

    function onClickCapture(e) {
        if (performance.now() < suppressClickUntil) {
            e.preventDefault();
            e.stopPropagation();
        }
    }

    function onPointerDown(e) {
        if (disposed || pointerId !== null) return;
        if (e.pointerType === 'mouse' && e.button !== 0) return;
        if (document.querySelector('dialog[open]')) return;
        if (e.target instanceof Element && e.target.closest('input, select, textarea, [data-no-swipe]')) return;

        pointerId = e.pointerId;
        mode = 'pending';
        startX = e.clientX;
        startY = e.clientY;
        lastX = e.clientX;
        lastTime = performance.now();
        velocity = 0;
        startIndex = currentIndex();
        measure();
    }

    function onPointerMove(e) {
        if (disposed || e.pointerId !== pointerId || mode === 'vertical') return;

        const now = performance.now();
        const dx = e.clientX - startX;
        const dy = e.clientY - startY;

        if (mode === 'pending') {
            if (Math.abs(dy) > 10 && Math.abs(dy) >= Math.abs(dx)) {
                mode = 'vertical';
                return;
            }
            if (Math.abs(dx) > 12 && Math.abs(dx) > Math.abs(dy) * 1.25) {
                mode = 'horizontal';
                cancelClearTimer();
                trackEl.classList.add('is-swiping');
                suppressClickUntil = now + 400;
                try {
                    viewportEl.setPointerCapture(e.pointerId);
                } catch {
                }
            } else {
                return;
            }
        }

        const dt = now - lastTime;
        if (dt > 0 && dt < 120) {
            const instantV = (e.clientX - lastX) / dt;
            velocity = velocity * 0.5 + instantV * 0.5;
        } else if (dt >= 120) {
            velocity = 0;
        }
        lastX = e.clientX;
        lastTime = now;

        const atEdge = (startIndex === 0 && dx > 0) || (startIndex === maxIndex && dx < 0);
        const offset = atEdge
            ? dx * 0.25
            : Math.max(-stepPx, Math.min(stepPx, dx));

        trackEl.style.transform = `translate3d(${-startIndex * stepPx + offset}px, 0, 0)`;
    }

    function finish(e, canceled) {
        if (e.pointerId !== pointerId) return;
        const wasHorizontal = mode === 'horizontal';
        const dx = e.clientX - startX;
        const idle = performance.now() - lastTime;

        pointerId = null;
        mode = null;

        if (!wasHorizontal) return;

        suppressClickUntil = performance.now() + 350;
        try {
            if (viewportEl.hasPointerCapture(e.pointerId)) {
                viewportEl.releasePointerCapture(e.pointerId);
            }
        } catch {
        }

        trackEl.classList.remove('is-swiping');

        let target = startIndex;
        if (!canceled) {
            const fastFlick = idle < 100 && Math.abs(dx) > 24 && Math.abs(velocity) > 0.35 && Math.sign(velocity) === Math.sign(dx);
            const pastThreshold = Math.abs(dx) >= widthPx * 0.22;
            if (fastFlick || pastThreshold) {
                if (dx > 0 && startIndex > 0) target = startIndex - 1;
                else if (dx < 0 && startIndex < maxIndex) target = startIndex + 1;
            }
        }

        if (target !== startIndex) {
            viewportEl.dataset.index = String(target);
            trackEl.style.transform = `translate3d(${-target * stepPx}px, 0, 0)`;
            cancelClearTimer();
            clearTimer = setTimeout(() => {
                clearTimer = 0;
                if (!disposed) trackEl.style.transform = '';
            }, 280);
            dotNetRef?.invokeMethodAsync('SelectViewIndex', target).catch(() => {});
        } else {
            trackEl.style.transform = '';
        }
    }

    function onPointerUp(e) { finish(e, false); }
    function onPointerCancel(e) { finish(e, true); }

    viewportEl.addEventListener('click', onClickCapture, true);
    viewportEl.addEventListener('pointerdown', onPointerDown);
    viewportEl.addEventListener('pointermove', onPointerMove);
    viewportEl.addEventListener('pointerup', onPointerUp);
    viewportEl.addEventListener('pointercancel', onPointerCancel);

    return {
        dispose() {
            disposed = true;
            cancelClearTimer();
            viewportEl.removeEventListener('click', onClickCapture, true);
            viewportEl.removeEventListener('pointerdown', onPointerDown);
            viewportEl.removeEventListener('pointermove', onPointerMove);
            viewportEl.removeEventListener('pointerup', onPointerUp);
            viewportEl.removeEventListener('pointercancel', onPointerCancel);
            trackEl.classList.remove('is-swiping');
            trackEl.style.transform = '';
        }
    };
}
