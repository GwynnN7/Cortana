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

export function syncManifest() {
    const path = location.pathname.toLowerCase();
    const isKiosk = path === '/kiosk' || path.startsWith('/kiosk/');
    const link = document.getElementById('app-manifest') || document.querySelector('link[rel="manifest"]');
    const target = isKiosk ? '/kiosk.webmanifest' : '/manifest.webmanifest';
    if (link && link.getAttribute('href') !== target) {
        link.setAttribute('href', target);
    }
    const titleMeta = document.querySelector('meta[name="apple-mobile-web-app-title"]');
    if (titleMeta) {
        titleMeta.setAttribute('content', isKiosk ? 'Cortana Kiosk' : 'Cortana');
    }
}

export function getInstallState(installed = false) {
    const standalone = window.matchMedia('(display-mode: standalone)').matches || window.navigator.standalone === true;
    const ios = /iPad|iPhone|iPod/.test(navigator.userAgent);
    return {
        canPrompt: !!window.__cortanaInstallPrompt,
        standalone,
        ios,
        installed: !!installed
    };
}

export function attachInstallPrompt(dotNetRef) {
    let installed = false;
    const notify = () => {
        dotNetRef?.invokeMethodAsync('OnInstallStateChanged', getInstallState(installed)).catch(() => {});
    };
    const onReady = () => notify();
    const onInstalled = () => {
        installed = true;
        window.__cortanaInstallPrompt = null;
        notify();
    };
    window.addEventListener('cortana:install-ready', onReady);
    window.addEventListener('appinstalled', onInstalled);
    return {
        dispose() {
            window.removeEventListener('cortana:install-ready', onReady);
            window.removeEventListener('appinstalled', onInstalled);
        }
    };
}

export async function promptInstall() {
    const prompt = window.__cortanaInstallPrompt;
    if (!prompt) return 'unavailable';
    window.__cortanaInstallPrompt = null;
    try {
        await prompt.prompt();
        const choice = await prompt.userChoice;
        return choice?.outcome || 'dismissed';
    } catch {
        return 'dismissed';
    }
}

export function attachSwipe(viewportEl, trackEl, dotNetRef, tabCount) {
    if (!viewportEl || !trackEl) {
        return { dispose() {} };
    }

    const maxIndex = Math.max(0, (tabCount || 3) - 1);
    let disposed = false;
    let activeKind = null; // 'touch' | 'mouse' | null
    let activeId = null;
    let mode = null; // 'pending' | 'horizontal' | 'vertical'
    let canScrollY = false;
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

    function shouldIgnoreTarget(target) {
        if (document.querySelector('dialog[open]')) return true;
        return target instanceof Element && !!target.closest('input, select, textarea, [data-no-swipe]');
    }

    function hasVerticalOverflow(target) {
        if (!(target instanceof Element)) return false;
        const scroller = target.closest('.kiosk-scroll, .kiosk-procs-scroll');
        return !!scroller && scroller.scrollHeight > scroller.clientHeight + 2;
    }

    function begin(kind, id, x, y, target) {
        activeKind = kind;
        activeId = id;
        mode = 'pending';
        canScrollY = hasVerticalOverflow(target);
        startX = x;
        startY = y;
        lastX = x;
        lastTime = performance.now();
        velocity = 0;
        startIndex = currentIndex();
        measure();
    }

    function move(x, y) {
        const now = performance.now();
        const dx = x - startX;
        const dy = y - startY;

        if (mode === 'pending') {
            if (canScrollY && Math.abs(dy) > 14 && Math.abs(dy) > Math.abs(dx) * 1.15) {
                mode = 'vertical';
                return false;
            }
            if (Math.abs(dx) > 8 && (!canScrollY || Math.abs(dx) >= Math.abs(dy))) {
                mode = 'horizontal';
                cancelClearTimer();
                trackEl.classList.add('is-swiping');
                suppressClickUntil = now + 500;
            } else {
                return false;
            }
        }

        if (mode !== 'horizontal') return false;

        const dt = now - lastTime;
        if (dt > 0 && dt < 140) {
            const instantV = (x - lastX) / dt;
            velocity = velocity * 0.5 + instantV * 0.5;
        } else if (dt >= 140) {
            velocity = 0;
        }
        lastX = x;
        lastTime = now;

        const atEdge = (startIndex === 0 && dx > 0) || (startIndex === maxIndex && dx < 0);
        const offset = atEdge
            ? dx * 0.25
            : Math.max(-stepPx, Math.min(stepPx, dx));

        trackEl.style.transform = `translate3d(${-startIndex * stepPx + offset}px, 0, 0)`;
        return true;
    }

    function complete(endX) {
        const wasHorizontal = mode === 'horizontal';
        const dx = (Number.isFinite(endX) ? endX : lastX) - startX;
        const idle = performance.now() - lastTime;

        activeKind = null;
        activeId = null;
        mode = null;

        if (!wasHorizontal) return false;

        suppressClickUntil = performance.now() + 400;
        trackEl.classList.remove('is-swiping');

        const threshold = Math.min(80, widthPx * 0.14);
        const fastFlick = idle < 160 && Math.abs(dx) > 20 && Math.abs(velocity) > 0.20 && Math.sign(velocity) === Math.sign(dx);
        const pastThreshold = Math.abs(dx) >= threshold;

        let target = startIndex;
        if (fastFlick || pastThreshold) {
            if (dx > 0 && startIndex > 0) target = startIndex - 1;
            else if (dx < 0 && startIndex < maxIndex) target = startIndex + 1;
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

        return true;
    }

    function findTouch(list, id) {
        for (let i = 0; i < list.length; i++) {
            if (list[i].identifier === id) return list[i];
        }
        return null;
    }

    function onClickCapture(e) {
        if (performance.now() < suppressClickUntil) {
            e.preventDefault();
            e.stopPropagation();
        }
    }

    // Touch events with passive: false on touchmove so Chromium on Wayland cannot cancel mid-swipe.
    function onTouchStart(e) {
        if (disposed || activeKind !== null) return;
        if (e.touches.length !== 1) return;
        if (shouldIgnoreTarget(e.target)) return;
        const touch = e.touches[0];
        begin('touch', touch.identifier, touch.clientX, touch.clientY, e.target);
    }

    function onTouchMove(e) {
        if (disposed || activeKind !== 'touch') return;
        const touch = findTouch(e.touches, activeId);
        if (!touch) return;
        if (move(touch.clientX, touch.clientY)) {
            e.preventDefault();
        }
    }

    function onTouchEnd(e) {
        if (activeKind !== 'touch') return;
        const touch = findTouch(e.changedTouches, activeId);
        if (!touch && findTouch(e.touches, activeId)) return;
        const endedHorizontal = complete(touch ? touch.clientX : lastX);
        if (endedHorizontal && e.cancelable) {
            e.preventDefault();
        }
    }

    // Mouse drag support via pointer events (touch is handled exclusively above).
    function onPointerDown(e) {
        if (disposed || activeKind !== null) return;
        if (e.pointerType !== 'mouse' || e.button !== 0) return;
        if (shouldIgnoreTarget(e.target)) return;
        begin('mouse', e.pointerId, e.clientX, e.clientY, e.target);
    }

    function onPointerMove(e) {
        if (disposed || activeKind !== 'mouse' || e.pointerId !== activeId) return;
        const locked = mode === 'horizontal';
        if (move(e.clientX, e.clientY) && !locked) {
            try {
                viewportEl.setPointerCapture(e.pointerId);
            } catch {
            }
        }
    }

    function onPointerEnd(e) {
        if (activeKind !== 'mouse' || e.pointerId !== activeId) return;
        try {
            if (viewportEl.hasPointerCapture(e.pointerId)) {
                viewportEl.releasePointerCapture(e.pointerId);
            }
        } catch {
        }
        complete(e.clientX);
    }

    viewportEl.addEventListener('click', onClickCapture, true);
    viewportEl.addEventListener('touchstart', onTouchStart, { passive: true });
    viewportEl.addEventListener('touchmove', onTouchMove, { passive: false });
    viewportEl.addEventListener('touchend', onTouchEnd, { passive: false });
    viewportEl.addEventListener('touchcancel', onTouchEnd, { passive: true });
    viewportEl.addEventListener('pointerdown', onPointerDown);
    viewportEl.addEventListener('pointermove', onPointerMove);
    viewportEl.addEventListener('pointerup', onPointerEnd);
    viewportEl.addEventListener('pointercancel', onPointerEnd);

    return {
        dispose() {
            disposed = true;
            cancelClearTimer();
            viewportEl.removeEventListener('click', onClickCapture, true);
            viewportEl.removeEventListener('touchstart', onTouchStart);
            viewportEl.removeEventListener('touchmove', onTouchMove);
            viewportEl.removeEventListener('touchend', onTouchEnd);
            viewportEl.removeEventListener('touchcancel', onTouchEnd);
            viewportEl.removeEventListener('pointerdown', onPointerDown);
            viewportEl.removeEventListener('pointermove', onPointerMove);
            viewportEl.removeEventListener('pointerup', onPointerEnd);
            viewportEl.removeEventListener('pointercancel', onPointerEnd);
            trackEl.classList.remove('is-swiping');
            trackEl.style.transform = '';
        }
    };
}
