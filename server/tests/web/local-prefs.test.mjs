// Réglages propres au navigateur (volume, raccourcis) et fichiers de catégorie. Lancer : node --test server/tests/web/*.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  categoryFileContent, categoryFileName, cleanVolume, comboAllowed, comboFromEvent, freeCategoryName, keyName, matchImportedSounds,
  parseCategoryFile, pingStats, sanitizeHotkeys, sanitizeVolumes, soundForCombo, volumeFor, withHotkey, withVolume,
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
