// Éditeur de sons de la page web : la même fenêtre « Éditer » que l'application Windows (TrimWindow).
//  - Ajout (un ou plusieurs fichiers) : vignette + emoji, nom, serveur, découpe.
//  - Modification : en plus, favori, couleur, catégories (serveurs et personnelles), volume PAR SERVEUR, nouveau fichier, suppression.
//  - Son d'un autre (ni auteur ni admin) : « Personnaliser le son », seuls les réglages personnels et les serveurs que vous administrez.
// Ordre d'enregistrement, comme l'application : nouveau fichier (le serveur retire alors la découpe), réglages personnels (ce navigateur
// et la synchronisation des préférences), catégories des serveurs, puis nom / emoji / découpe. Le serveur refait toutes les
// vérifications de droits ; ici on ne fait que masquer ce qui serait refusé.
import { avatar, closeOverlay, confirmDialog, h, openOverlay, toast } from './dom.js';
import {
  ALLOWED_EXTENSIONS, EMOJI_CHOICES, MAX_NAME_LENGTH, applyPersonalEdits, applyVolumeEdits, choiceSummary, defaultNameFromFile,
  defaultUploadGuild, diffShares, findDuplicate, firstGrapheme, formatClock, patchBody, selectionFromSound, selectionToTrim, sha256Hex,
  shareChoices, uploadFields, uploadableGuilds, validateForm,
} from './editor-logic.js';
import { cleanVolume, defaultVolumeGuild, soundGuilds, volumeFor, withoutSoundVolumes } from './local-prefs.js';
import { CATEGORY_NAME_MAX, PALETTE, autoColor, checkCategoryName, errorText } from './logic.js';
import { createTrimEditor, decodeAudio } from './waveform.js';

const VOLUME_STEP = 5;   // en %, comme les boutons − / + de l'application

/**
 * @param ctx { t, api, fetchFile(id) → ArrayBuffer|null, getState(), refresh() → Promise, currentTab(), voiceGuildId(),
 *              editPrefs(change), setVolumes(volumes) }
 */
export function createEditor(ctx) {
  const { t } = ctx;

  /** Ouvre l'éditeur d'ajout pour chaque fichier, l'un après l'autre. */
  async function openAdd(files) {
    for (let i = 0; i < files.length; i++) {
      await runEditor({ mode: 'add', file: files[i], position: files.length > 1 ? t('editor.queue', i + 1, files.length) : null });
    }
  }

  function openEdit(sound) {
    return runEditor({ mode: 'edit', sound });
  }

  function runEditor({ mode, file = null, sound = null, position = null }) {
    const state = ctx.getState();
    return new Promise((resolve) => {
      const isAdd = mode === 'add';
      const canEdit = isAdd || Boolean(sound.can_edit);   // nom, emoji, découpe, fichier : auteur et admins seulement
      const personal = !isAdd;                            // favori, couleur, catégories, volume : à vous, pour tout son
      let busy = false;
      let finished = false;
      let originalAudio = null;          // son actuel (édition) ou fichier choisi (ajout), décodé
      let replacementAudio = null;       // nouveau fichier décodé, s'il y en a un
      let replacementFile = null;
      let originalSelection = null;
      let muted = false;

      const originalTrim = !isAdd && Number.isInteger(sound.trim_start_ms) && Number.isInteger(sound.trim_end_ms)
        ? { trim_start_ms: sound.trim_start_ms, trim_end_ms: sound.trim_end_ms } : null;
      const original = isAdd ? null : { name: sound.name, emoji: sound.emoji || '', trim: originalTrim };

      const uploadGuilds = uploadableGuilds(state.guilds);
      const startGuild = defaultUploadGuild(state.guilds, { tab: ctx.currentTab(), voiceGuildId: ctx.voiceGuildId() });
      const initialShares = isAdd ? [] : shareChoices(sound, state.guilds, state.shared);
      const shares = initialShares.map((choice) => ({ ...choice }));

      // Réglages personnels de départ.
      const initialFavorite = personal && state.favorites.has(sound.id);
      const initialColor = personal ? state.colors[sound.id] || null : null;
      let favorite = initialFavorite;
      let color = initialColor;
      const categoryNames = personal ? state.prefs.categories.map((category) => category.name) : [];
      const initialCategories = new Set(personal ? state.prefs.categories.filter((category) => category.ids.includes(sound.id)).map((category) => category.name) : []);
      const selectedCategories = new Set(initialCategories);

      // Volume : un réglage par serveur où le son est affiché (clé '' : aucun serveur connu, réglage commun).
      const volumeGuilds = personal ? soundGuilds(sound, state.guilds, state.shared) : [];
      const scopeIds = volumeGuilds.length ? volumeGuilds.map((guild) => guild.id) : [''];
      const initialVolumes = personal ? Object.fromEntries(scopeIds.map((id) => [id, volumeFor(state.volumes, sound.id, id || null)])) : { '': 1 };
      const volumes = { ...initialVolumes };
      let scope = volumeGuilds.length
        ? defaultVolumeGuild(volumeGuilds, { voiceGuildId: ctx.voiceGuildId(), tab: ctx.currentTab(), originId: sound.guild_id }) : '';

      // ---------- Vignette (emoji + couleur), favori et nom ----------
      const thumbEmoji = h('span', { class: 'ed-thumb-emoji', 'aria-hidden': 'true' });
      const thumb = h('button', {
        type: 'button', class: 'ed-thumb', id: 'ed-thumb', disabled: !canEdit, title: canEdit ? t('editor.emoji.choose') : null,
        'aria-label': t('editor.emoji.choose'), 'aria-expanded': 'false', onclick: () => toggleEmojiPanel(),
      }, thumbEmoji, canEdit ? h('span', { class: 'ed-thumb-badge', 'aria-hidden': 'true', text: '✎' }) : null);
      const favButton = personal ? h('button', { type: 'button', class: 'ed-fav', id: 'ed-favorite', onclick: () => { favorite = !favorite; paintFavorite(); refreshState(); } }) : null;

      const nameInput = h('input', {
        type: 'text', id: 'ed-name', maxlength: MAX_NAME_LENGTH, autocomplete: 'off', value: isAdd ? defaultNameFromFile(file.name) : sound.name, oninput: refreshState,
      });
      if (!canEdit) { nameInput.readOnly = true; nameInput.title = t('editor.rename.restricted'); }
      const emojiInput = h('input', { type: 'text', id: 'ed-emoji', class: 'emoji-input', autocomplete: 'off', value: sound ? sound.emoji || '' : '', inputmode: 'text', 'aria-label': t('editor.emoji'), placeholder: t('editor.emoji.hint'), oninput: onEmojiInput });
      const emojiPanel = h('div', { class: 'ed-emoji-panel', hidden: true },
        emojiInput,
        h('div', { class: 'emoji-grid' }, EMOJI_CHOICES.map((emoji) => h('button', {
          type: 'button', class: 'emoji-choice', text: emoji, 'aria-label': emoji,
          onclick: () => { emojiInput.value = emoji; toggleEmojiPanel(false); onEmojiInput(); },
        }))));
      const guildSelect = isAdd ? h('select', { id: 'ed-guild', onchange: refreshState }, uploadGuilds.map((guild) => h('option', {
        value: guild.id, text: guild.name, selected: startGuild && guild.id === startGuild.id,
      }))) : null;
      const errorLine = h('p', { class: 'form-error', role: 'alert', hidden: true });
      const saveButton = h('button', { type: 'button', class: 'btn primary', id: 'ed-save', onclick: save, text: t(isAdd ? 'editor.save.add' : 'editor.save.edit') });
      const cancelButton = h('button', { type: 'button', class: 'btn', onclick: () => closeOverlay(overlay), text: t('editor.cancel') });

      const identity = h('div', { class: 'ed-identity' },
        h('div', { class: 'ed-thumb-wrap' }, thumb, favButton),
        h('div', { class: 'ed-name' },
          h('label', { class: 'label', for: 'ed-name', text: t('editor.name') }), nameInput,
          canEdit ? null : h('p', { class: 'hint', text: t('editor.rename.restricted') })));

      // ---------- Couleur ----------
      const swatchRow = h('div', { class: 'swatches ed-swatches' });
      const colorBlock = personal ? h('section', { class: 'field' }, h('div', { class: 'label', text: t('editor.color') }), swatchRow) : null;

      // ---------- Catégories : serveurs (où le son apparaît) puis catégories personnelles ----------
      const categorySummary = h('span', { class: 'ed-cat-summary' });
      const categoryList = h('div', { class: 'share-list' });
      const newCategoryInput = h('input', {
        type: 'text', id: 'ed-new-category', maxlength: CATEGORY_NAME_MAX, autocomplete: 'off', placeholder: t('picker.newPlaceholder'), 'aria-label': t('picker.newPlaceholder'),
        onkeydown: (event) => { if (event.key === 'Enter') { event.preventDefault(); addNewCategory(); } },
      });
      const newCategoryError = h('p', { class: 'form-error', role: 'alert' });
      const categoryBlock = personal ? h('section', { class: 'field' },
        h('div', { class: 'label', text: t('editor.categories') }),
        h('details', { class: 'ed-categories' },
          h('summary', { id: 'ed-categories' }, categorySummary),
          categoryList,
          h('div', { class: 'field new-category' }, newCategoryInput,
            h('button', { type: 'button', class: 'btn', id: 'ed-new-category-add', onclick: addNewCategory, text: t('picker.create') }), newCategoryError))) : null;

      // ---------- Volume (un réglage par serveur) ----------
      const volumeChip = h('span', { class: 'ed-chip', id: 'ed-volume-chip' });
      const volumeReset = h('button', { type: 'button', class: 'icon-btn small', id: 'ed-volume-reset', title: t('editor.volume.reset'), 'aria-label': t('editor.volume.reset'), text: '↺', onclick: () => setVolume(1) });
      const volumeSlider = h('input', { type: 'range', id: 'ed-volume', min: 0, max: 200, step: VOLUME_STEP, oninput: () => setVolume(Number(volumeSlider.value) / 100) });
      const volumeScope = volumeGuilds.length > 1 ? h('select', { id: 'ed-volume-guild', onchange: () => { scope = volumeScope.value; paintVolume(); } },
        volumeGuilds.map((guild) => h('option', { value: guild.id, text: guild.name, selected: guild.id === scope }))) : null;
      const volumeBlock = personal ? h('section', { class: 'field' },
        h('div', { class: 'ed-line' }, h('label', { class: 'label', for: 'ed-volume', text: t('editor.volume') }), h('span', { class: 'spacer' }), volumeReset, volumeChip),
        volumeScope ? h('div', { class: 'ed-line ed-scope' }, h('label', { class: 'hint', for: 'ed-volume-guild', text: t('editor.volume.guild') }), volumeScope) : null,
        h('div', { class: 'volume-line' },
          h('button', { type: 'button', class: 'icon-btn small', id: 'ed-volume-down', title: t('editor.volume.down'), 'aria-label': t('editor.volume.down'), text: '−', onclick: () => setVolume(volumes[scope] - VOLUME_STEP / 100) }),
          volumeSlider,
          h('button', { type: 'button', class: 'icon-btn small', id: 'ed-volume-up', title: t('editor.volume.up'), 'aria-label': t('editor.volume.up'), text: '+', onclick: () => setVolume(volumes[scope] + VOLUME_STEP / 100) })),
        h('p', { class: 'hint', text: t(volumeScope ? 'editor.volume.hint.guilds' : 'editor.volume.hint') })) : null;

      // ---------- Découpe ----------
      const trimEditor = createTrimEditor({
        labels: { start: t('editor.trim.start'), end: t('editor.trim.end'), play: t('editor.trim.play'), stop: t('editor.trim.stop'), all: t('editor.trim.all'), hint: t('editor.trim.hint') },
        onChange: refreshState,
        getGain: () => (muted ? 0 : volumes[scope]),   // l'écoute correspond au volume choisi (jusqu'à 200 %), comme dans l'application
      });
      const muteButton = h('button', { type: 'button', class: 'icon-btn small', id: 'ed-mute', 'aria-pressed': 'false', onclick: toggleMute });
      const trimNote = h('p', { class: 'hint', text: t('editor.trim.loading') });
      const totalLine = h('p', { class: 'hint ed-total', hidden: true });
      const trimBlock = canEdit ? h('section', { class: 'field' },
        h('div', { class: 'ed-line' }, h('div', { class: 'label', text: t('editor.trim') }), h('span', { class: 'spacer' }), muteButton),
        trimNote, trimEditor.element, totalLine) : null;
      trimEditor.element.hidden = true;

      // ---------- Le son : nouveau fichier, suppression (édition, auteur et admins) ----------
      const replaceInput = h('input', { type: 'file', accept: audioAccept(), hidden: true, onchange: onReplacementChosen });
      const replaceName = h('span', { class: 'hint' });
      const replaceUndo = h('button', { type: 'button', class: 'btn', hidden: true, onclick: undoReplacement, text: `↩ ${t('editor.replace.undo')}` });
      const fileBlock = !isAdd && canEdit ? h('section', { class: 'field' },
        h('div', { class: 'label', text: t('editor.file') }),
        h('div', { class: 'row-wrap' },
          h('button', { type: 'button', class: 'btn', id: 'ed-replace', onclick: () => replaceInput.click(), text: t('editor.replace') }),
          replaceUndo,
          h('span', { class: 'spacer' }),
          h('button', { type: 'button', class: 'btn danger-outline', id: 'ed-delete', onclick: removeSound, text: `🗑 ${t('editor.delete')}` })),
        replaceName, replaceInput) : null;

      const title = t(isAdd ? 'editor.add.title' : canEdit ? 'editor.edit.title' : 'editor.customize.title');
      const panel = h('div', { class: 'sheet editor', role: 'dialog', 'aria-modal': 'true', 'aria-label': title },
        h('div', { class: 'editor-head' },
          h('h2', { text: title }),
          h('button', { type: 'button', class: 'icon-btn', 'aria-label': t('editor.cancel'), onclick: () => closeOverlay(overlay), text: '✕' })),
        position ? h('p', { class: 'hint', text: position }) : null,
        isAdd ? h('p', { class: 'file-line' }, h('span', { 'aria-hidden': 'true', text: '🎵 ' }), h('strong', { text: file.name }), h('span', { class: 'hint', text: ` · ${formatBytes(file.size)}` })) : null,
        identity,
        canEdit ? emojiPanel : null,
        isAdd ? h('section', { class: 'field' }, h('label', { class: 'label', for: 'ed-guild', text: t('editor.guild') }), guildSelect) : null,
        colorBlock,
        categoryBlock,
        volumeBlock,
        trimBlock,
        fileBlock,
        errorLine,
        h('div', { class: 'actions editor-actions' }, h('span', { class: 'spacer' }), cancelButton, saveButton));

      const overlay = h('div', { class: 'overlay editor-overlay', role: 'presentation' }, panel);
      overlay.addEventListener('wb-close', () => {
        trimEditor.destroy();
        if (!finished) { finished = true; resolve('cancelled'); }
      });

      function finish(result) {
        finished = true;
        closeOverlay(overlay);
        resolve(result);
      }

      // ---------- Dessin ----------
      function paintThumb() {
        const emoji = firstGrapheme(emojiInput.value);
        thumbEmoji.textContent = emoji || '＋';
        thumb.classList.toggle('empty', !emoji);
        if (personal) thumb.style.setProperty('--c', color || autoColor(sound.id));   // CSSOM : permis par la CSP
      }

      function paintFavorite() {
        if (!favButton) return;
        const label = t(favorite ? 'sheet.favorite.remove' : 'sheet.favorite.add');
        favButton.textContent = favorite ? '★' : '☆';
        favButton.classList.toggle('on', favorite);
        favButton.setAttribute('aria-pressed', String(favorite));
        favButton.setAttribute('aria-label', label);
        favButton.title = label;
      }

      function paintSwatches() {
        const swatch = (value) => {
          const selected = (color || null) === value;
          return h('button', {
            type: 'button', class: `swatch ${value ? '' : 'auto'}`, vars: value ? { '--c': value } : {}, 'aria-pressed': String(selected),
            'aria-label': value || t('sheet.color.auto'), title: selected && value ? t('editor.color.reset') : value || t('sheet.color.auto'),
            onclick: () => { color = selected ? null : value; paintSwatches(); paintThumb(); refreshState(); },   // recliquer : retour à l'automatique
          });
        };
        swatchRow.replaceChildren(swatch(null), ...PALETTE.map(swatch));
      }

      function drawCategories() {
        if (!personal) return;
        const rows = [];
        if (shares.length > 0) {
          rows.push(h('div', { class: 'ed-group', text: t('editor.categories.servers') }));
          for (const choice of shares) {
            rows.push(h('label', { class: 'share', title: choice.locked ? t('editor.share.originHint') : null },
              h('input', { type: 'checkbox', checked: choice.member, disabled: choice.locked || busy, onchange: (event) => { choice.member = event.target.checked; drawCategories(); refreshState(); } }),
              avatar(choice.iconUrl, 22),
              h('span', { class: 'share-name', text: choice.guildName }),
              choice.locked ? h('span', { class: 'hint', text: t('editor.share.native') }) : null));
          }
        }
        rows.push(h('div', { class: 'ed-group', text: t('editor.categories.mine') }));
        if (categoryNames.length === 0) rows.push(h('p', { class: 'hint', text: t('picker.none') }));
        for (const name of categoryNames) {
          rows.push(h('label', { class: 'share' },
            h('input', { type: 'checkbox', checked: selectedCategories.has(name), disabled: busy, onchange: (event) => { if (event.target.checked) selectedCategories.add(name); else selectedCategories.delete(name); drawCategories(); refreshState(); } }),
            h('span', { class: 'emoji-small', 'aria-hidden': 'true', text: '📁' }),
            h('span', { class: 'share-name', text: name })));
        }
        categoryList.replaceChildren(...rows);
        categorySummary.textContent = choiceSummary(
          [...shares.filter((choice) => choice.member).map((choice) => choice.guildName), ...categoryNames.filter((name) => selectedCategories.has(name))],
          t('editor.categories.none'));
      }

      function paintVolume() {
        if (!personal) return;
        const percent = Math.round(volumes[scope] * 100);
        volumeSlider.value = String(percent);
        volumeChip.textContent = `${percent} %`;
        volumeReset.hidden = percent === 100;
      }

      function paintMute() {
        const label = t(muted ? 'editor.unmute' : 'editor.mute');
        muteButton.textContent = muted ? '🔇' : '🔊';
        muteButton.setAttribute('aria-pressed', String(muted));
        muteButton.setAttribute('aria-label', label);
        muteButton.title = label;
      }

      // ---------- Réactions ----------
      function toggleEmojiPanel(open = emojiPanel.hidden) {
        emojiPanel.hidden = !open;
        thumb.setAttribute('aria-expanded', String(open));
        if (open) emojiInput.focus();
      }

      function onEmojiInput() {
        paintThumb();
        refreshState();
      }

      function addNewCategory() {
        const typed = newCategoryInput.value.trim();
        const checked = checkCategoryName({ categories: categoryNames.map((name) => ({ name })) }, typed);
        if (checked.error && checked.error !== 'exists') { newCategoryError.textContent = t(`category.error.${checked.error}`); newCategoryInput.focus(); return; }
        const name = checked.error === 'exists' ? typed : checked.name;
        if (!categoryNames.includes(name)) categoryNames.push(name);   // créée à l'enregistrement, comme dans l'application
        selectedCategories.add(name);
        newCategoryInput.value = '';
        newCategoryError.textContent = '';
        drawCategories();
        refreshState();
      }

      function setVolume(value) {
        const volume = cleanVolume(value);
        if (volume === null) return;
        volumes[scope] = volume;
        paintVolume();
        refreshState();
      }

      function toggleMute() {
        muted = !muted;
        paintMute();
      }

      // ---------- État du formulaire ----------
      function currentAudio() { return replacementFile ? replacementAudio : originalAudio; }

      function currentTrim() {
        const audio = currentAudio();
        if (audio) return selectionToTrim(trimEditor.getSelection(), audio.duration);
        return replacementFile ? null : originalTrim;   // son illisible : l'ancienne découpe reste telle quelle ; nouveau fichier illisible : aucune
      }

      function edited() {
        return { name: nameInput.value.trim() || 'Son', emoji: firstGrapheme(emojiInput.value), trim: currentTrim() };
      }

      function changedVolumes() {
        return Object.fromEntries(scopeIds.filter((id) => volumes[id] !== initialVolumes[id]).map((id) => [id, volumes[id]]));
      }

      function personalDirty() {
        if (!personal) return false;
        const sameCategories = selectedCategories.size === initialCategories.size && [...selectedCategories].every((name) => initialCategories.has(name));
        return favorite !== initialFavorite || (color || null) !== (initialColor || null) || !sameCategories || Object.keys(changedVolumes()).length > 0;
      }

      function isDirty() {
        if (isAdd || replacementFile) return true;
        return (canEdit && patchBody(original, edited()) !== null) || diffShares(initialShares, shares).length > 0 || personalDirty();
      }

      function refreshState() {
        if (busy) return;
        saveButton.disabled = !isDirty();
        errorLine.hidden = true;
      }

      function setBusy(value) {
        busy = value;
        for (const control of panel.querySelectorAll('input, select, button')) {
          if (control !== cancelButton) control.disabled = value;
        }
        if (!value) {
          thumb.disabled = !canEdit;
          drawCategories();   // rétablit les cases (le serveur d'origine reste verrouillé)
          saveButton.disabled = !isDirty();
        }
        saveButton.textContent = value ? t('editor.saving') : t(isAdd ? 'editor.save.add' : 'editor.save.edit');
      }

      function showError(message) {
        errorLine.textContent = message;
        errorLine.hidden = false;
        setBusy(false);
      }

      function failure(result) {
        showError(result.offline ? t('offline') : t('editor.fail', errorText(result.status, result.data)));
      }

      // ---------- Audio ----------
      function showAudio(audio, selection) {
        trimEditor.setAudio(audio, selection);
        trimNote.hidden = true;
        trimEditor.element.hidden = false;
        totalLine.textContent = t('editor.trim.total', formatClock(audio.duration));
        totalLine.hidden = false;
      }

      function hideAudio(message) {
        trimNote.hidden = false;
        trimNote.textContent = message;
        trimEditor.element.hidden = true;
        totalLine.hidden = true;
      }

      async function loadAudio() {
        if (!canEdit) return;   // rien à découper : inutile de télécharger le son
        try {
          const bytes = isAdd ? await file.arrayBuffer() : await ctx.fetchFile(sound.id);
          if (!bytes) throw new Error('indisponible');
          originalAudio = await decodeAudio(bytes);
          originalSelection = isAdd ? { start: 0, end: originalAudio.duration } : selectionFromSound(sound, originalAudio.duration);
          showAudio(originalAudio, originalSelection);
        } catch {
          hideAudio(t('editor.trim.unavailable'));
        }
        refreshState();
      }

      async function onReplacementChosen() {
        const chosen = replaceInput.files && replaceInput.files[0];
        replaceInput.value = '';
        if (!chosen) return;
        const problem = validateForm({ mode: 'edit', emoji: '', replacementFile: chosen });
        if (problem) return showError(t(problem.key, ...problem.args));
        replacementFile = chosen;
        replacementAudio = null;
        replaceName.textContent = t('editor.replace.chosen', chosen.name);
        replaceUndo.hidden = false;
        hideAudio(t('editor.trim.loading'));
        try {
          replacementAudio = await decodeAudio(await chosen.arrayBuffer());
          showAudio(replacementAudio);
        } catch {
          hideAudio(t('editor.trim.unavailable'));
        }
        refreshState();
      }

      function undoReplacement() {
        replacementFile = null;
        replacementAudio = null;
        replaceName.textContent = '';
        replaceUndo.hidden = true;
        if (originalAudio) showAudio(originalAudio, originalSelection);
        else hideAudio(t('editor.trim.unavailable'));
        refreshState();
      }

      // ---------- Enregistrement ----------
      async function save() {
        if (busy) return;
        const values = edited();
        const audio = currentAudio();
        const problem = canEdit ? validateForm({
          mode, file, emoji: values.emoji, guildId: guildSelect ? guildSelect.value : null, replacementFile,
          selection: audio ? trimEditor.getSelection() : null, duration: audio ? audio.duration : 0, trimAvailable: Boolean(audio),
        }) : null;
        if (problem) {
          if (problem.key.startsWith('editor.error.emoji')) toggleEmojiPanel(true);
          return showError(t(problem.key, ...problem.args));
        }
        return isAdd ? saveAdd(values) : saveEdit(values);
      }

      async function saveAdd(values) {
        setBusy(true);
        const guildId = guildSelect.value;
        let hash = null;
        try {
          if (window.crypto && window.crypto.subtle) hash = await sha256Hex(await file.arrayBuffer(), window.crypto.subtle);
        } catch { /* contexte non sécurisé ou fichier illisible : seul le nom sera comparé */ }
        const duplicate = findDuplicate(state.sounds, state.shared, guildId, { hash, name: values.name });
        if (duplicate) {
          setBusy(false);
          const message = duplicate.kind === 'content' ? t('editor.duplicate.content', duplicate.sound.name) : t('editor.duplicate.name', duplicate.sound.name);
          if (!(await confirmDialog(message, { ok: t('editor.add.anyway'), cancel: t('editor.cancel') }))) return;
          setBusy(true);
        }
        const form = new FormData();
        for (const [key, value] of uploadFields({ name: values.name, emoji: values.emoji, guildId, trim: values.trim })) form.append(key, value);
        form.append('file', file, file.name);
        const result = await ctx.api('/sounds', { method: 'POST', form });
        if (!result.ok) return failure(result);
        await ctx.refresh();
        toast(t('editor.added', values.name), 'success');
        finish('saved');
      }

      /** Favori, couleur, catégories personnelles (préférences synchronisées) et volumes (ce navigateur) : appliqués sans attendre le serveur. */
      function applyPersonal() {
        if (!personal) return;
        ctx.editPrefs((prefs) => applyPersonalEdits(prefs, sound.id, { favorite, color, categories: [...selectedCategories] }));
        const changed = changedVolumes();
        if (Object.keys(changed).length > 0) ctx.setVolumes(applyVolumeEdits(ctx.getState().volumes, sound.id, changed));
      }

      async function saveEdit(values) {
        if (replacementFile && !(await confirmDialog(t('editor.replace.confirm', original.name), { ok: t('editor.replace.ok'), cancel: t('editor.cancel'), danger: true }))) return;
        setBusy(true);
        let serverChanged = false;
        if (replacementFile) {
          const form = new FormData();
          form.append('file', replacementFile, replacementFile.name);
          const result = await ctx.api(`/sounds/${encodeURIComponent(sound.id)}/file`, { method: 'PUT', form });
          if (!result.ok) return failure(result);
          serverChanged = true;
        }
        applyPersonal();
        const shareErrors = [];
        for (const change of diffShares(initialShares, shares)) {
          serverChanged = true;
          const result = await ctx.api('/shared-categories/sounds', { method: 'POST', body: { guild_id: change.guild_id, sound_id: sound.id, action: change.action } });
          if (!result.ok) shareErrors.push(result.offline ? t('offline') : errorText(result.status, result.data));
        }
        // Après un remplacement, le serveur a retiré la découpe : la référence est « aucune découpe ».
        const body = canEdit ? patchBody({ ...original, trim: replacementFile ? null : original.trim }, values) : null;
        if (body) {
          serverChanged = true;
          const result = await ctx.api(`/sounds/${encodeURIComponent(sound.id)}`, { method: 'PATCH', body });
          if (!result.ok) { await ctx.refresh(); return failure(result); }
        }
        if (serverChanged) await ctx.refresh();
        if (shareErrors.length > 0) toast(t('editor.share.failed', shareErrors[0]), 'error');
        toast(t('editor.updated', canEdit ? values.name : original.name), 'success');
        finish('saved');
      }

      async function removeSound() {
        if (busy) return;
        if (!(await confirmDialog(t('editor.delete.confirm', original.name), { ok: t('editor.delete'), cancel: t('editor.cancel'), danger: true }))) return;
        setBusy(true);
        const result = await ctx.api(`/sounds/${encodeURIComponent(sound.id)}`, { method: 'DELETE' });
        if (!result.ok) return failure(result);
        ctx.setVolumes(withoutSoundVolumes(ctx.getState().volumes, sound.id));
        await ctx.refresh();
        toast(t('editor.deleted', original.name), 'success');
        finish('deleted');
      }

      openOverlay(overlay, { focus: false });   // pas de saisie au premier plan : le clavier d'un téléphone ne doit pas surgir
      panel.setAttribute('tabindex', '-1');
      panel.focus();
      paintThumb();
      paintFavorite();
      paintMute();
      if (personal) { paintSwatches(); drawCategories(); paintVolume(); }
      if (isAdd && !firstGrapheme(emojiInput.value)) { emojiPanel.hidden = false; thumb.setAttribute('aria-expanded', 'true'); }   // emoji obligatoire à l'ajout
      refreshState();
      loadAudio();
    });
  }

  return { openAdd, openEdit };
}

function audioAccept() {
  return ['audio/*', ...ALLOWED_EXTENSIONS].join(',');
}

function formatBytes(bytes) {
  return bytes >= 1048576 ? `${(bytes / 1048576).toFixed(1)} Mo` : `${Math.max(1, Math.round(bytes / 1024))} Ko`;
}
