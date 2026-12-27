// Petits services navigateur de l'espace d'apprentissage (module ES chargé à la demande).
// KaTeX et Prism sont fournis par l'hôte (GPOE26.Web) : s'ils manquent, le texte reste lisible tel quel.

// Dernière action de l'élève sur la page (défilement, clic, frappe, toucher) : le temps d'étude ne compte que s'il est là.
let lastActivity = Date.now();
for (const type of ['scroll', 'keydown', 'pointerdown', 'pointermove', 'touchstart', 'wheel'])
    window.addEventListener(type, () => { lastActivity = Date.now(); }, { passive: true, capture: true });

/** Page visible et action de l'élève depuis moins de `ms` millisecondes. */
export function activeWithin(ms) {
    return document.visibilityState === 'visible' && Date.now() - lastActivity <= ms;
}

/** Rend les formules produites par Markdig (.math : \( … \) ou \[ … \]) et colore le code. */
/**
 * Rend les formules KaTeX et le code. `element` : nœud DOM (ElementReference) ou sélecteur CSS.
 * Le fragment peut ne pas exister au premier appel (espace de travail) : on réessaie quelques fois, sans jamais lever d'erreur.
 */
export function renderMath(element) {
    let tries = 20;
    const resolve = () => (typeof element === 'string' ? document.querySelector(element) : element);
    const run = () => {
        const el = resolve();
        if (!el || typeof el.querySelectorAll !== 'function') {
            if (tries-- > 0) setTimeout(run, 100);
            return;
        }
        if (!window.katex) { if (tries > 0) setTimeout(run, 150); return; }
        el.querySelectorAll('.math:not([data-rendered])').forEach(m => {
            let tex = m.textContent.trim();
            if ((tex.startsWith('\\(') && tex.endsWith('\\)')) || (tex.startsWith('\\[') && tex.endsWith('\\]')))
                tex = tex.substring(2, tex.length - 2);
            try {
                window.katex.render(tex, m, { displayMode: m.tagName === 'DIV', throwOnError: false });
                m.setAttribute('data-rendered', '1');
            } catch { /* formule laissée en texte */ }
        });
    };
    run();
    const root = resolve();
    if (root && typeof root.querySelector === 'function' && root.querySelector('code.language-simulation'))
        import('./gpoe-labs.js').then(labs => labs.mountLabs(root));
    if (window.Prism && root && typeof root.querySelectorAll === 'function') window.Prism.highlightAllUnder(root);
}

/** Entoure la sélection d'un champ de texte (barre d'outils Markdown) et renvoie le nouveau contenu. */
export function insertAtCursor(id, before, after) {
    const el = document.getElementById(id);
    if (!el) return '';
    const { selectionStart: start, selectionEnd: end, value } = el;
    const selected = value.substring(start, end);
    el.value = value.substring(0, start) + before + selected + after + value.substring(end);
    el.focus();
    el.selectionStart = start + before.length;
    el.selectionEnd = start + before.length + selected.length;
    return el.value;
}

/** Texte sélectionné dans un champ. */
export function selectionText(id) {
    const el = document.getElementById(id);
    return el ? el.value.substring(el.selectionStart, el.selectionEnd) : '';
}

/** Remplace la sélection d'un champ et renvoie le nouveau contenu. */
export function replaceSelection(id, text) {
    const el = document.getElementById(id);
    if (!el) return '';
    el.value = el.value.substring(0, el.selectionStart) + text + el.value.substring(el.selectionEnd);
    return el.value;
}

/** Fait défiler une zone jusqu'en bas (dernier message). */
export function scrollToEnd(element) {
    if (element) element.scrollTop = element.scrollHeight;
}

/** Centre un élément (message épinglé ouvert depuis la liste des explications). */
export function reveal(id) {
    const el = document.getElementById(id);
    if (el) { el.scrollIntoView({ block: 'center' }); el.classList.add('flash'); }
}

/** Fuseau horaire du navigateur (IANA, ex. « America/Mexico_City »), ou chaîne vide s'il est inconnu. */
export function timeZone() {
    try { return Intl.DateTimeFormat().resolvedOptions().timeZone || ''; } catch { return ''; }
}

/** Télécharge un fichier chargé via une API authentifiée, sans exposer son URL de stockage. */
export function downloadDataUrl(dataUrl, fileName) {
    const link = document.createElement('a');
    link.href = dataUrl;
    link.download = fileName;
    link.style.display = 'none';
    document.body.append(link);
    link.click();
    link.remove();
}

const THEME_KEY = 'gpoe26.theme.v1';
const FONT_KEY = 'gpoe26.font.v1';
const DENSITY_KEY = 'gpoe26.density.v1';
const SCALE_KEY = 'gpoe26.readingScale.v1';

function resolveTheme(theme) {
    if (theme === 'dark' || theme === 'light') return theme;
    return window.matchMedia && window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
}

/** Lit le thème actif ("light" ou "dark") et l'applique sur <html>. */
export function getTheme() {
    try {
        const saved = localStorage.getItem(THEME_KEY);
        const theme = resolveTheme(saved || document.documentElement.dataset.theme || 'light');
        document.documentElement.dataset.theme = theme;
        return theme;
    } catch {
        return document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light';
    }
}

/** Applique et mémorise le thème ("light", "dark" ou "system"). */
export function setTheme(theme) {
    const raw = theme === 'dark' || theme === 'light' || theme === 'system' ? theme : 'light';
    const resolved = resolveTheme(raw);
    document.documentElement.dataset.theme = resolved;
    try { localStorage.setItem(THEME_KEY, raw); } catch { }
    return resolved;
}

/** Bascule entre mode clair et mode sombre. */
export function toggleTheme() {
    return setTheme(getTheme() === 'dark' ? 'light' : 'dark');
}

/** Applique et mémorise les préférences d'apparence (thème, police, densité, échelle de lecture). */
export function applyUiPreferences(theme, font, density, readingScale) {
    const resolvedTheme = setTheme(theme || 'light');
    const cleanFont = ['default', 'geist', 'inter', 'mono', 'system'].includes(font) ? font : 'default';
    const cleanDensity = density === 'comfortable' ? 'comfortable' : 'compact';
    const cleanScale = Math.max(85, Math.min(130, Number(readingScale) || 100));

    document.documentElement.dataset.font = cleanFont;
    document.documentElement.dataset.density = cleanDensity;
    document.documentElement.style.setProperty('--ga-reading-scale', String(cleanScale / 100));
    try {
        localStorage.setItem(FONT_KEY, cleanFont);
        localStorage.setItem(DENSITY_KEY, cleanDensity);
        localStorage.setItem(SCALE_KEY, String(cleanScale));
    } catch { }
    return resolvedTheme;
}

/** Déclenche le téléchargement d'un fichier texte (ex. export Markdown des carnets d'étude). */
export function downloadTextFile(fileName, text, mimeType = 'text/markdown;charset=utf-8') {
    try {
        const blob = new Blob([text || ''], { type: mimeType });
        const url = URL.createObjectURL(blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = fileName || 'notes-gpoe26.md';
        link.style.display = 'none';
        document.body.appendChild(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 1000);
        return true;
    } catch {
        return false;
    }
}

/** Renvoie le passage sélectionné par l'utilisateur dans la page (pour citer au tuteur). */
export function selectedPageText(maxLength = 600) {
    try {
        const text = (window.getSelection?.()?.toString() || '').replace(/\s+/g, ' ').trim();
        if (!text) return '';
        return text.length > maxLength ? text.slice(0, maxLength - 1) + '…' : text;
    } catch {
        return '';
    }
}

/** Remonte un conteneur scrollable tout en haut. */
export function scrollToTop(selector) {
    const el = document.querySelector(selector);
    if (el) el.scrollTop = 0;
}

/** Convertit une data URL (ex. PDF base64) en URL blob: fiable dans les iframes de tous les navigateurs. */
export function dataUrlToBlobUrl(dataUrl) {
    try {
        const comma = dataUrl.indexOf(',');
        if (comma < 0) return dataUrl;
        const header = dataUrl.slice(0, comma);
        const mimeMatch = header.match(/data:([^;]+)/i);
        const mime = mimeMatch ? mimeMatch[1] : 'application/pdf';
        const bin = atob(dataUrl.slice(comma + 1));
        const bytes = new Uint8Array(bin.length);
        for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
        return URL.createObjectURL(new Blob([bytes], { type: mime }));
    } catch {
        return dataUrl;
    }
}

/** Libère une URL blob: précédemment créée. */
export function revokeObjectUrl(url) {
    try {
        if (url && url.startsWith('blob:')) URL.revokeObjectURL(url);
    } catch { }
}

/** Copie un texte (BibTeX, AI Overview, lien) dans le presse-papiers. */
export async function copyText(text) {
    try {
        if (navigator.clipboard?.writeText) {
            await navigator.clipboard.writeText(text || '');
            return true;
        }
    } catch { }
    try {
        const area = document.createElement('textarea');
        area.value = text || '';
        area.style.position = 'fixed';
        area.style.opacity = '0';
        document.body.appendChild(area);
        area.select();
        const ok = document.execCommand('copy');
        area.remove();
        return ok;
    } catch {
        return false;
    }
}

/** Ouvre la boîte d'impression sur un iframe PDF same-origin. */
export function printFrame(selector) {
    try {
        const frame = document.querySelector(selector);
        frame?.contentWindow?.print();
    } catch { }
}

