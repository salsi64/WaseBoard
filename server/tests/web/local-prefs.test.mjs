// Réglages propres au navigateur (volume, raccourcis) et fichiers de catégorie. Lancer : node --test server/tests/web/*.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  categoryFileContent, categoryFileName, cleanVolume, comboAllowed, comboFromEvent, freeCategoryName, keyName, matchImportedSounds,
  parseCategoryFile, pingStats, sanitizeHotkeys, sanitizeVolumes, soundForCombo, volumeFor, withHotkey, withVolume,
  defaultVolumeGuild, playGuildId, soundGuilds, withoutSoundVolumes,
} from '../../web/local-prefs.js';

test('volume : borné à 0-200 %, arrondi au pour-cent, le volume normal n\'est pas gardé', () => {
  assert.equal(cleanVolume(0.333), 0.33);
  assert.equal(cleanVolume(5), 2);
  assert.equal(cleanVolume(-1), 0);
  assert.equal(cleanVolume('1'), null);
  assert.equal(cleanVolume(Number.NaN), null);
  assert.deepEqual(sanitizeVolumes({ a: 0.5, b: 1, c: 'x', d: 3, '': 0.2 }), { a: 0.5, d: 2 });
  assert.deepEqual(sanitizeVolumes(null), {});
  assert.deepEqual(sanitizeVolumes([1, 2]), {});
  assert.equal(volumeFor({ a: 0.5 }, 'a'), 0.5);
  assert.equal(volumeFor({ a: 0.5 }, 'b'), 1);
  assert.equal(volumeFor({}, '__proto__'), 1);
  assert.deepEqual(withVolume({ a: 0.5 }, 'a', 1), {});
  assert.deepEqual(withVolume({}, 'b', 1.5), { b: 1.5 });
});

test('volume par serveur : un son partagé garde un réglage différent dans chaque serveur', () => {
  // Bug signalé : amplifier un son dans un serveur l'amplifiait aussi dans tous les autres où il est partagé.
  let volumes = withVolume({}, 's1', 1.8, 'g1');
  assert.deepEqual(volumes, { 'g1:s1': 1.8 });
  assert.equal(volumeFor(volumes, 's1', 'g1'), 1.8);
  assert.equal(volumeFor(volumes, 's1', 'g2'), 1);
  // L'ancien réglage commun reste la valeur par défaut des serveurs sans réglage propre…
  volumes = { s1: 1.5 };
  assert.equal(volumeFor(volumes, 's1', 'g2'), 1.5);
  // … et un serveur peut revenir à 100 % malgré lui (clé gardée, même au nettoyage).
  volumes = withVolume(volumes, 's1', 1, 'g2');
  assert.deepEqual(volumes, { s1: 1.5, 'g2:s1': 1 });
  assert.deepEqual(sanitizeVolumes(volumes), volumes);
  assert.equal(volumeFor(volumes, 's1', 'g2'), 1);
  assert.equal(volumeFor(volumes, 's1', 'g3'), 1.5);
  // Égal à la valeur par défaut : rien à garder.
  assert.deepEqual(withVolume(volumes, 's1', 1.5, 'g2'), { s1: 1.5 });
  assert.deepEqual(withoutSoundVolumes({ s1: 1.5, 'g2:s1': 1, 'g2:s10': 0.5 }, 's1'), { 'g2:s10': 0.5 });
});

test('volume par serveur : serveurs du son, serveur de lecture et serveur montré par défaut', () => {
  const guilds = [{ id: 'g1' }, { id: 'g2' }, { id: 'g3' }];
  const sound = { id: 's1', guild_id: 'g1' };
  assert.deepEqual(soundGuilds(sound, guilds, { g2: ['s1'], g3: ['s9'] }).map((g) => g.id), ['g1', 'g2']);
  assert.deepEqual(soundGuilds(sound, guilds, null).map((g) => g.id), ['g1']);
  assert.equal(playGuildId(sound, 'g2'), 'g2');
  assert.equal(playGuildId(sound, null), 'g1');
  const choices = [{ id: 'g1' }, { id: 'g2' }];
  assert.equal(defaultVolumeGuild(choices, { voiceGuildId: 'g2', tab: 'g1', originId: 'g1' }), 'g2');
  assert.equal(defaultVolumeGuild(choices, { voiceGuildId: 'g9', tab: 'g2', originId: 'g1' }), 'g2');
  assert.equal(defaultVolumeGuild(choices, { tab: 'favorites', originId: 'g1' }), 'g1');
  assert.equal(defaultVolumeGuild([], { originId: 'g1' }), null);
});

test('raccourcis : touche indépendante de la disposition, modificateurs dans l\'ordre', () => {
  assert.equal(keyName({ code: 'KeyQ', key: 'a' }), 'Q');            // AZERTY : la touche physique Q donne « a »
  assert.equal(keyName({ code: 'Digit1', key: '&' }), '1');
  assert.equal(keyName({ code: 'Numpad7', key: '7' }), 'Num7');
  assert.equal(keyName({ code: 'F5', key: 'F5' }), 'F5');
  assert.equal(keyName({ code: 'ShiftLeft', key: 'Shift' }), null);
  assert.equal(comboFromEvent({ code: 'KeyK', key: 'k', ctrlKey: true, shiftKey: true }), 'Ctrl+Shift+K');
  assert.equal(comboFromEvent({ code: 'ControlLeft', key: 'Control', ctrlKey: true }), null);
  assert.ok(comboAllowed('K'));
  assert.ok(comboAllowed('Ctrl+Alt+K'));
  assert.ok(comboAllowed('Ctrl+Escape'));
  assert.ok(!comboAllowed('Escape'));
  assert.ok(!comboAllowed('/'));
  assert.ok(!comboAllowed('Alt+Ctrl+K'));
  assert.ok(!comboAllowed('Ctrl+Ctrl+K'));
  assert.ok(!comboAllowed('Super+K'));
  assert.ok(!comboAllowed(''));
});

test('raccourcis : une combinaison ne sert qu\'à un son, et la donner ailleurs la retire au précédent', () => {
  assert.deepEqual(sanitizeHotkeys({ a: 'K', b: 'K', c: 'Escape', d: 'Ctrl+1' }), { a: 'K', d: 'Ctrl+1' });
  const first = withHotkey({ a: 'K' }, 'b', 'K');
  assert.deepEqual(first, { hotkeys: { b: 'K' }, previous: 'a' });
  assert.deepEqual(withHotkey({ a: 'K' }, 'a', null).hotkeys, {});
  assert.deepEqual(withHotkey({ a: 'K' }, 'b', 'Escape'), { hotkeys: { a: 'K' }, previous: null });
  assert.equal(soundForCombo({ a: 'K', b: 'Ctrl+K' }, 'Ctrl+K'), 'b');
  assert.equal(soundForCombo({ a: 'K' }, 'J'), null);
});

test('fichier de catégorie : écrit au format exact de l\'application Windows', () => {
  const text = categoryFileContent('Mèmes', [{ id: 's1', name: 'Bruh' }, { id: 's2', name: 'Wow' }]);
  assert.deepEqual(JSON.parse(text), { Category: 'Mèmes', Sounds: [{ Id: 's1', Name: 'Bruh' }, { Id: 's2', Name: 'Wow' }] });
  assert.equal(categoryFileName('a/b:c*'), 'abc.wbcat.json');
  assert.equal(categoryFileName('   '), 'categorie.wbcat.json');
});

test('fichier de catégorie : relu en PascalCase comme en minuscules, invalide ou vide refusé', () => {
  const windows = '﻿{"Category":"Mèmes","Sounds":[{"Id":"s1","Name":"Bruh"},{"Id":"","Name":"Wow"},{"Id":"s3"},5]}';
  assert.deepEqual(parseCategoryFile(windows), { name: 'Mèmes', refs: [{ id: 's1', name: 'Bruh' }, { id: null, name: 'Wow' }, { id: 's3', name: '' }] });
  assert.deepEqual(parseCategoryFile('{"category":"x","sounds":[{"id":"a","name":"A"}]}'), { name: 'x', refs: [{ id: 'a', name: 'A' }] });
  assert.deepEqual(parseCategoryFile('pas du json'), { error: 'invalid' });
  assert.deepEqual(parseCategoryFile('[1,2]'), { error: 'invalid' });
  assert.deepEqual(parseCategoryFile('{"Category":"x","Sounds":"non"}'), { error: 'invalid' });
  assert.deepEqual(parseCategoryFile('{"Category":"x","Sounds":[]}'), { error: 'empty' });
});

test('import : sons retrouvés par identifiant puis par nom, les autres comptés', () => {
  const catalog = [{ id: 'a', name: 'Bruh' }, { id: 'b', name: 'Wow' }];
  const refs = [{ id: 'a', name: 'autre nom' }, { id: 'zz', name: 'WOW' }, { id: 'yy', name: 'Inconnu' }, { id: 'a', name: '' }];
  assert.deepEqual(matchImportedSounds(refs, catalog), { ids: ['a', 'b'], missing: 1 });
});

test('import : nom libre si la catégorie existe déjà', () => {
  const prefs = { categories: [{ name: 'Mèmes', ids: [] }, { name: 'Mèmes (2)', ids: [] }] };
  assert.equal(freeCategoryName(prefs, 'Mèmes'), 'Mèmes (3)');
  assert.equal(freeCategoryName(prefs, 'Autre'), 'Autre');
});

test('diagnostic : médiane, minimum et maximum des mesures', () => {
  assert.deepEqual(pingStats([30, 10, 20]), { count: 3, median: 20, min: 10, max: 30 });
  assert.deepEqual(pingStats([10, 20.4]), { count: 2, median: 15, min: 10, max: 20 });
  assert.equal(pingStats([]), null);
});
