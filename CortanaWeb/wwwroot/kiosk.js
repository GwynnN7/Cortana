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
