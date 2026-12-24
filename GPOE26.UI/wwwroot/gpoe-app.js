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

/** Lit le thème actif ("light" ou "dark") et l'applique sur <html>. */
export function getTheme() {
    try {
        const saved = localStorage.getItem(THEME_KEY);
        const theme = saved === 'dark' || saved === 'light'
            ? saved
            : (document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light');
        document.documentElement.dataset.theme = theme;
        return theme;
    } catch {
        return document.documentElement.dataset.theme === 'dark' ? 'dark' : 'light';
    }
}

/** Applique et mémorise le thème ("light" ou "dark"). */
export function setTheme(theme) {
    const normalized = theme === 'dark' ? 'dark' : 'light';
    document.documentElement.dataset.theme = normalized;
    try { localStorage.setItem(THEME_KEY, normalized); } catch { }
    return normalized;
}

/** Bascule entre mode clair et mode sombre. */
export function toggleTheme() {
    return setTheme(getTheme() === 'dark' ? 'light' : 'dark');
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

