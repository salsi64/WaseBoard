// Réglages propres à ce navigateur, comme dans l'application Windows où ils restent sur l'ordinateur (AppSettings) : volume de
// chaque son, raccourcis clavier ; et les fichiers de catégorie (.wbcat.json) échangés avec l'application. Logique pure, sans
// navigateur : testée telle quelle avec Node (server/tests/web/local-prefs.test.mjs).

const ID_MAX = 200;
const validId = (value) => typeof value === 'string' && value.length > 0 && value.length <= ID_MAX;
const ENTRIES_MAX = 2000;

// ---------- Volume de chaque son (0 à 200 %, comme le curseur de l'application ; envoyé avec POST /play) ----------
// Un même son peut être affiché dans plusieurs serveurs (catégories partagées) : son volume se règle PAR SERVEUR, clé
// « idServeur:idSon ». L'ancienne clé « idSon » seule (avant ce découpage) reste la valeur par défaut de tous les serveurs.
// Même règle dans l'application Windows (AppSettings.GuildSoundVolumes).
export const VOLUME_MIN = 0;
export const VOLUME_MAX = 2;

/** Volume valide (nombre fini borné à [0, 2], arrondi au pour-cent), ou null. */
export function cleanVolume(value) {
  const number = typeof value === 'number' ? value : Number.NaN;
  if (!Number.isFinite(number)) return null;
  return Math.round(Math.min(Math.max(number, VOLUME_MIN), VOLUME_MAX) * 100) / 100;
}

export const volumeKey = (guildId, id) => (guildId ? `${guildId}:${id}` : id);
const isGuildKey = (key) => key.includes(':');

/**
 * { clé: volume } lu du stockage, nettoyé. Une ancienne clé à 100 % n'est pas gardée ; une clé de serveur l'est (elle peut
 * justement ramener ce serveur à 100 % quand l'ancien réglage commun vaut autre chose).
 */
export function sanitizeVolumes(value) {
  const result = {};
  if (!value || typeof value !== 'object' || Array.isArray(value)) return result;
  for (const [key, raw] of Object.entries(value).slice(0, ENTRIES_MAX)) {
    const volume = cleanVolume(raw);
    if (validId(key) && volume !== null && (volume !== 1 || isGuildKey(key))) result[key] = volume;
  }
  return result;
}

function stored(volumes, key) {
  return volumes && Object.hasOwn(volumes, key) ? cleanVolume(volumes[key]) : null;
}

/** Volume du son dans ce serveur : son réglage propre, sinon l'ancien réglage commun, sinon 100 %. */
export function volumeFor(volumes, id, guildId = null) {
  const own = guildId ? stored(volumes, volumeKey(guildId, id)) : null;
  if (own !== null) return own;
  const shared = stored(volumes, id);
  return shared === null ? 1 : shared;
}

/** Nouveau dictionnaire avec ce volume pour ce serveur (sans serveur : l'ancien réglage commun). Égal à la valeur par défaut : retiré. */
export function withVolume(volumes, id, value, guildId = null) {
  const next = { ...volumes };
  const key = volumeKey(guildId, id);
  const volume = cleanVolume(value);
  const fallback = guildId ? volumeFor(volumes, id) : 1;
  if (volume === null || volume === fallback) delete next[key]; else next[key] = volume;
  return next;
}

/** Oublie tous les volumes d'un son (supprimé). */
export function withoutSoundVolumes(volumes, id) {
  const next = {};
  for (const [key, value] of Object.entries(volumes || {})) if (key !== id && !key.endsWith(`:${id}`)) next[key] = value;
  return next;
}

/** Serveurs (parmi les vôtres) où ce son est affiché : son serveur d'origine et ceux où il est partagé. */
export function soundGuilds(sound, guilds, shared) {
  return (guilds || []).filter((guild) => guild.id === sound.guild_id || ((shared && shared[guild.id]) || []).includes(sound.id));
}

/** Serveur où le son va jouer : celui du salon vocal (ou de l'Activité), sinon son serveur d'origine. */
export function playGuildId(sound, voiceGuildId) {
  return voiceGuildId || sound.guild_id || null;
}

/** Serveur dont l'éditeur montre le volume en premier : salon vocal, sinon onglet ouvert, sinon origine, sinon le premier. */
export function defaultVolumeGuild(choices, { voiceGuildId = null, tab = null, originId = null } = {}) {
  const ids = choices.map((guild) => guild.id);
  return [voiceGuildId, tab, originId].find((id) => id && ids.includes(id)) || ids[0] || null;
}

// ---------- Raccourcis clavier (actifs quand la page a le focus : un navigateur n'a pas de raccourci global) ----------
// Forme : « Ctrl+Alt+Shift+K » (modificateurs dans cet ordre, puis la touche), lisible et proche de l'application Windows.
const MODIFIERS = ['Ctrl', 'Alt', 'Shift', 'Meta'];
const RESERVED = new Set(['Escape', 'Tab', '/', 'Enter', 'Space']);   // fermer, naviguer, rechercher, valider, activer un bouton
const COMBO_MAX = 40;

/** Touche d'un évènement clavier, indépendante de la disposition pour les lettres et chiffres (KeyA → A, Digit1 → 1). */
export function keyName(event) {
  const code = String(event.code || '');
  if (/^Key[A-Z]$/.test(code)) return code.slice(3);
  if (/^Digit[0-9]$/.test(code)) return code.slice(5);
  if (/^Numpad[0-9]$/.test(code)) return `Num${code.slice(6)}`;
  if (/^F([1-9]|1[0-9]|2[0-4])$/.test(code)) return code;
  if (code === 'Space') return 'Space';
  const key = String(event.key || '');
  if (!key || ['Control', 'Alt', 'Shift', 'Meta', 'AltGraph', 'CapsLock', 'Dead', 'Unidentified', 'Process'].includes(key)) return null;
  return key.length === 1 ? key.toUpperCase() : key;
}

/** Combinaison d'un évènement clavier (« Ctrl+K »), ou null pour une touche de modification seule. */
export function comboFromEvent(event) {
  const key = keyName(event);
  if (!key) return null;
  const mods = [event.ctrlKey && 'Ctrl', event.altKey && 'Alt', event.shiftKey && 'Shift', event.metaKey && 'Meta'].filter(Boolean);
  return [...mods, key].join('+');
}

/** Combinaison acceptée comme raccourci ? Les touches réservées à la page ne le sont que avec un modificateur. */
export function comboAllowed(combo) {
  if (typeof combo !== 'string' || combo.length === 0 || combo.length > COMBO_MAX) return false;
  const parts = combo.split('+');
  const key = parts[parts.length - 1];
  const mods = parts.slice(0, -1);
  if (!key || mods.some((mod) => !MODIFIERS.includes(mod)) || new Set(mods).size !== mods.length) return false;
  if (mods.join('+') !== MODIFIERS.filter((mod) => mods.includes(mod)).join('+')) return false;   // ordre canonique
  return mods.length > 0 || !RESERVED.has(key);
}

/** { idDeSon: combinaison } nettoyé : une combinaison ne sert qu'à un seul son (le premier rencontré la garde). */
export function sanitizeHotkeys(value) {
  const result = {};
  if (!value || typeof value !== 'object' || Array.isArray(value)) return result;
  const taken = new Set();
  for (const [id, combo] of Object.entries(value).slice(0, ENTRIES_MAX)) {
    if (validId(id) && comboAllowed(combo) && !taken.has(combo)) { taken.add(combo); result[id] = combo; }
  }
  return result;
}

/** Donne ce raccourci à ce son (combo null : le retire). Un autre son qui l'avait le perd : { hotkeys, previous } (son qui l'avait). */
export function withHotkey(hotkeys, id, combo) {
  const next = { ...hotkeys };
  let previous = null;
  if (combo === null) { delete next[id]; return { hotkeys: next, previous }; }
  if (!comboAllowed(combo)) return { hotkeys, previous };
  for (const [other, value] of Object.entries(next)) {
    if (value === combo && other !== id) { previous = other; delete next[other]; }
  }
  next[id] = combo;
  return { hotkeys: next, previous };
}

export function soundForCombo(hotkeys, combo) {
  for (const [id, value] of Object.entries(hotkeys)) if (value === combo) return id;
  return null;
}

// ---------- Fichiers de catégorie (.wbcat.json), au format de l'application Windows ----------
// L'application écrit { "Category": nom, "Sounds": [{ "Id", "Name" }] } (System.Text.Json, noms en PascalCase) et relit sans
// tolérer d'autre casse : on écrit donc exactement ce format, et on accepte aussi la forme en minuscules à la lecture.
export const CATEGORY_FILE_MAX_BYTES = 512 * 1024;
const FILE_SOUNDS_MAX = 5000;

export function categoryFileContent(name, sounds) {
  const file = { Category: String(name || ''), Sounds: sounds.map((sound) => ({ Id: String(sound.id), Name: String(sound.name || '') })) };
  return `${JSON.stringify(file, null, 2)}\n`;
}

/** Nom de fichier sans caractère interdit par Windows (comme SanitizeFileName de l'application), suivi de « .wbcat.json ». */
export function categoryFileName(name, fallback = 'categorie') {
  // eslint-disable-next-line no-control-regex
  const cleaned = String(name || '').replace(/[<>:"/\\|?*\u0000-\u001f]/g, '').trim();
  return `${cleaned || fallback}.wbcat.json`;
}

/** Lit un fichier de catégorie : { name, refs: [{ id, name }] } ou { error: 'invalid' | 'empty' }. */
export function parseCategoryFile(text) {
  let data;
  try { data = JSON.parse(String(text).replace(/^﻿/, '')); } catch { return { error: 'invalid' }; }
  if (!data || typeof data !== 'object' || Array.isArray(data)) return { error: 'invalid' };
  const rawName = data.Category ?? data.category;
  const rawSounds = data.Sounds ?? data.sounds;
  if (rawSounds !== undefined && !Array.isArray(rawSounds)) return { error: 'invalid' };
  const refs = [];
  for (const item of (rawSounds || []).slice(0, FILE_SOUNDS_MAX)) {
    if (!item || typeof item !== 'object') continue;
    const id = item.Id ?? item.id;
    const soundName = item.Name ?? item.name;
    const ref = { id: validId(id) ? id : null, name: typeof soundName === 'string' ? soundName.trim() : '' };
    if (ref.id || ref.name) refs.push(ref);
  }
  if (refs.length === 0) return { error: 'empty' };
  return { name: typeof rawName === 'string' ? rawName.trim() : '', refs };
}

/** Sons du catalogue retrouvés : par identifiant, sinon par nom (casse ignorée), comme l'application. { ids, missing }. */
export function matchImportedSounds(refs, sounds) {
  const byId = new Map(sounds.map((sound) => [sound.id, sound]));
  const byName = new Map();
  for (const sound of sounds) {
    const key = String(sound.name || '').toLocaleLowerCase();
    if (!byName.has(key)) byName.set(key, sound);
  }
  const ids = [];
  let missing = 0;
  for (const ref of refs) {
    const match = (ref.id && byId.get(ref.id)) || (ref.name && byName.get(ref.name.toLocaleLowerCase())) || null;
    if (match) { if (!ids.includes(match.id)) ids.push(match.id); } else missing++;
  }
  return { ids, missing };
}

/** Nom libre pour une catégorie importée : « Nom », sinon « Nom (2) », « Nom (3) »… */
export function freeCategoryName(prefs, wanted) {
  const taken = new Set(prefs.categories.map((category) => category.name));
  const base = String(wanted || '').trim();
  if (base && !taken.has(base)) return base;
  for (let n = 2; n < 1000; n++) {
    const candidate = `${base} (${n})`;
    if (!taken.has(candidate)) return candidate;
  }
  return base;
}

// ---------- Diagnostic ----------
/** Médiane, minimum et maximum (en ms, entiers) d'une série de mesures ; null si elle est vide. */
export function pingStats(samples) {
  const values = samples.filter((value) => Number.isFinite(value)).map((value) => Math.round(value)).sort((a, b) => a - b);
  if (values.length === 0) return null;
  const middle = Math.floor(values.length / 2);
  const median = values.length % 2 ? values[middle] : Math.round((values[middle - 1] + values[middle]) / 2);
  return { count: values.length, median, min: values[0], max: values[values.length - 1] };
}
