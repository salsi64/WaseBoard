using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using WaseBoard.Models;
using WaseBoard.Services.Localization;

namespace WaseBoard.Services
{
    /// <summary>Issue d'un sondage d'activité : réponse reçue, refus d'authentification (clé du serveur), ou autre échec (réseau, 5xx…).</summary>
    public enum ActivityPollStatus { Ok, Unauthorized, Failed }

    /// <summary>Client HTTP du serveur WaseBoard (catalogue, upload, lecture, activité partagée)
    /// et gestion des préférences locales (favoris, catégories, ordre, raccourcis, volumes).</summary>
    public partial class SoundLibraryService
    {
        private readonly string _appDataFolder;
        private readonly string _cacheFolder;
        private readonly string _settingsFilePath;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

        public AppSettings Settings { get; private set; } = new();

        /// <summary>Dossier de cache local (fichiers audio, et mini-waveforms), pour les services qui doivent y écrire en plus.</summary>
        public string CacheFolder => _cacheFolder;

        /// <summary>Détail de la dernière erreur réseau rencontrée, pour affichage/diagnostic.</summary>
        public string? LastErrorDetail { get; private set; }

        private class CatalogEntry
        {
            public string id { get; set; } = "";
            public string name { get; set; } = "";
            public string extension { get; set; } = ".wav";

            /// <summary>SHA-256 du contenu, calculé côté serveur à l'upload. Absent sur les sons
            /// uploadés avant l'ajout de la détection de doublons (null, ne matche jamais).</summary>
            public string? hash { get; set; }

            /// <summary>Emoji du son, partagé entre tous les utilisateurs (contrairement à
            /// favoris/catégories/volume/raccourcis, qui restent des préférences locales).</summary>
            public string? emoji { get; set; }

            /// <summary>Guilde Discord d'origine (celle où ce son a été uploadé).</summary>
            public string? guild_id { get; set; }

            /// <summary>Id Discord de l'auteur ; absent sur les sons uploadés avant les rôles.</summary>
            public string? uploaded_by { get; set; }

            /// <summary>Calculés par le serveur pour la session qui demande le catalogue.</summary>
            public bool is_mine { get; set; }
            public bool can_edit { get; set; }

            /// <summary>Portion gardée d'un son découpé (ms) : le fichier stocké est le son complet.
            /// Absents = son entier (et tous les sons ajoutés avant les découpes non destructives).</summary>
            public int? trim_start_ms { get; set; }
            public int? trim_end_ms { get; set; }
        }

        private static SoundItem ToSoundItem(CatalogEntry entry) => new()
        {
            Id = entry.id,
            Name = entry.name,
            Extension = entry.extension,
            ContentHash = entry.hash,
            Emoji = string.IsNullOrEmpty(entry.emoji) ? null : entry.emoji,
            GuildId = entry.guild_id,
            UploadedBy = entry.uploaded_by,
            IsMine = entry.is_mine,
            CanEdit = entry.can_edit,
            TrimStartMs = entry.trim_start_ms,
            TrimEndMs = entry.trim_end_ms
        };

        /// <summary>Message d'erreur lisible d'une réponse serveur : le champ "error" du corps JSON s'il
        /// existe (les refus de droits y expliquent le motif), sinon le texte de repli.</summary>
        private static async Task<string> ReadServerErrorAsync(HttpResponseMessage response, string fallback)
        {
            try
            {
                var body = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("error", out var error)
                    && error.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(error.GetString()))
                    return error.GetString()!;
            }
            catch
            {
                // Corps absent ou non JSON : on garde le texte de repli.
            }
            return fallback;
        }

        private class CatalogResponse
        {
            public List<CatalogEntry> sounds { get; set; } = new();
        }

        public SoundLibraryService()
        {
            _appDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                AppIdentity.DataFolderName);
            _cacheFolder = Path.Combine(_appDataFolder, "Cache");
            _settingsFilePath = Path.Combine(_appDataFolder, "settings.json");

            Directory.CreateDirectory(_cacheFolder);
        }

        // ---------- Réglages locaux ----------

        // Faux tant que Load() n'a pas lu settings.json : SaveSettings() refuse alors d'écrire. Sans ce garde-fou,
        // n'importe quel gestionnaire d'évènement déclenché pendant InitializeComponent() (case cochée par défaut,
        // curseur...) qui sauvegarderait ÉCRASERAIT les vrais réglages par des valeurs par défaut — adresse du
        // serveur, jetons, catégories, favoris perdus.
        private bool _settingsLoaded;

        public void Load()
        {
            LoadFromDisk();
            _settingsLoaded = true;
            MigrateAppearance();
            StartPreferencesSync();
        }

        /// <summary>Première ouverture depuis l'arrivée des palettes (PaletteId absent) : adopte la palette
        /// par défaut et désactive « suivre l'accent Windows » — par défaut à vrai jusque-là, il aurait
        /// masqué l'accent de la nouvelle palette. Reste modifiable ensuite dans Paramètres > Apparence.</summary>
        private void MigrateAppearance()
        {
            var changed = false;

            // Flat devient le thème par défaut : l'ancien défaut (Moderne) bascule une seule fois, un choix Classique reste.
            if (!Settings.FlatThemeApplied)
            {
                if (Settings.UiTheme == "Modern") Settings.UiTheme = "Flat";
                Settings.FlatThemeApplied = true;
                changed = true;
            }

            if (Settings.PaletteId is null)
            {
                Settings.PaletteId = PalettePresets.DefaultId;
                Settings.FollowSystemAccent = false;
                // L'ancien écran d'Apparence enregistrait toujours le fond violet par défaut, même sans
                // personnalisation : ce n'est pas un vrai choix, et il masquerait la nouvelle palette.
                if (string.Equals(Settings.BackgroundColorHex, "#1E1E2E", StringComparison.OrdinalIgnoreCase))
                    Settings.BackgroundColorHex = null;
                changed = true;
            }

            if (changed) SaveSettings();
        }

        private void LoadFromDisk()
        {
            if (File.Exists(_settingsFilePath))
            {
                try
                {
                    var json = File.ReadAllText(_settingsFilePath);
                    Settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
                    ApplySecretsAfterLoad();
                    return;
                }
                catch
                {
                    // settings.json illisible/corrompu : on retombe sur la sauvegarde ci-dessous
                    // plutôt que de repartir avec des réglages vides.
                }
            }

            var backupPath = _settingsFilePath + ".bak";
            if (!File.Exists(backupPath))
            {
                ApplyDefaultServer();
                return;
            }
            try
            {
                var backupJson = File.ReadAllText(backupPath);
                Settings = JsonSerializer.Deserialize<AppSettings>(backupJson) ?? new AppSettings();
                ApplySecretsAfterLoad();
            }
            catch
            {
                // sauvegarde également illisible : on repart de réglages par défaut
                ApplyDefaultServer();
            }
        }

        /// <summary>Premier lancement réel (ni settings.json ni sa sauvegarde) : pré-remplit le
        /// serveur public par défaut (voir AppIdentity.DefaultServerUrl) pour que l'onboarding
        /// n'ait pas besoin de lien Discord ni de saisie manuelle dans le cas courant. Absent en
        /// build Dev (AppIdentity.DefaultServerUrl est alors null) — comportement inchangé.</summary>
        private void ApplyDefaultServer()
        {
            if (string.IsNullOrEmpty(AppIdentity.DefaultServerUrl)) return;
            Settings.ServerUrl = AppIdentity.DefaultServerUrl;
            Settings.ServerToken = AppIdentity.DefaultServerToken;
        }

        /// <summary>Déchiffre les secrets persistés (DPAPI) dans les champs en mémoire, et migre
        /// une éventuelle installation existante dont ServerToken était encore en clair — lu une
        /// fois depuis l'ancien champ, puis immédiatement re-sauvegardé chiffré, sans quoi le
        /// renommage du champ JSON aurait silencieusement perdu ce jeton pour tout le monde.</summary>
        private void ApplySecretsAfterLoad()
        {
            var migrated = false;
            if (string.IsNullOrEmpty(Settings.EncryptedServerToken) && !string.IsNullOrEmpty(Settings.LegacyServerTokenPlaintext))
            {
                Settings.ServerToken = Settings.LegacyServerTokenPlaintext;
                migrated = true;
            }
            else
            {
                Settings.ServerToken = SecretProtector.Unprotect(Settings.EncryptedServerToken);
            }
            Settings.LegacyServerTokenPlaintext = null;

            Settings.DiscordSessionToken = SecretProtector.Unprotect(Settings.EncryptedDiscordSessionToken);

            if (migrated) SaveSettings();
        }

        /// <summary>Vide le cache local de fichiers audio téléchargés — à appeler quand on change
        /// de serveur (ex: lien waseboard://connect vers une autre instance) : les fichiers mis en
        /// cache appartiennent à l'ancien serveur et n'ont plus lieu d'être conservés (par ailleurs,
        /// deux instances différentes pourraient en théorie réutiliser le même ID de son).</summary>
        public void ClearLocalCache()
        {
            try
            {
                foreach (var file in Directory.GetFiles(_cacheFolder))
                {
                    try { File.Delete(file); } catch { /* best-effort, fichier verrouillé ou déjà supprimé */ }
                }
            }
            catch { /* dossier inaccessible : rien de grave, juste de l'espace disque non libéré */ }
        }

        public void SaveSettings()
        {
            if (!_settingsLoaded) return; // réglages pas encore lus : écrire maintenant détruirait ceux du disque (voir _settingsLoaded)

            // Sauvegarde de secours (un seul niveau) avant d'écraser : en cas de perte de données
            // (ex: deux instances de l'app ouvertes en même temps, la dernière à sauvegarder
            // écrasant l'autre), settings.json.bak garde toujours l'état juste avant la dernière
            // écriture — récupérable manuellement en le renommant en settings.json.
            if (File.Exists(_settingsFilePath))
            {
                try { File.Copy(_settingsFilePath, _settingsFilePath + ".bak", overwrite: true); }
                catch { /* best-effort, ne doit jamais empêcher l'enregistrement normal */ }
            }

            Settings.EncryptedServerToken = SecretProtector.Protect(Settings.ServerToken);
            Settings.EncryptedDiscordSessionToken = SecretProtector.Protect(Settings.DiscordSessionToken);

            var json = JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_settingsFilePath, json);

            QueuePreferencesSync();
        }

        public void ToggleFavorite(SoundItem item)
        {
            item.IsFavorite = !item.IsFavorite;

            if (item.IsFavorite && !Settings.FavoriteSoundIds.Contains(item.Id))
                Settings.FavoriteSoundIds.Add(item.Id);
            else if (!item.IsFavorite)
                Settings.FavoriteSoundIds.Remove(item.Id);

            SaveSettings();
        }

        public void SetHotkey(SoundItem item, string? hotkey)
        {
            item.Hotkey = hotkey;
            if (string.IsNullOrEmpty(hotkey))
                Settings.SoundHotkeys.Remove(item.Id);
            else
                Settings.SoundHotkeys[item.Id] = hotkey;
            SaveSettings();
        }

        /// <summary>Serveur du salon vocal où le bot est avec vous (dernier statut reçu), sinon null.</summary>
        public string? VoiceGuildId { get; private set; }

        /// <summary>Volume du son dans ce serveur (null : le réglage commun). Voir SoundVolumeRules.</summary>
        public float VolumeFor(SoundItem item, string? guildId)
            => SoundVolumeRules.For(Settings.GuildSoundVolumes, Settings.SoundVolumes, item.Id, guildId);

        /// <summary>Volume à utiliser pour jouer le son maintenant : celui du serveur où il va jouer.</summary>
        public float PlaybackVolume(SoundItem item) => VolumeFor(item, SoundVolumeRules.PlayGuild(VoiceGuildId, item.GuildId));

        /// <summary>Enregistre le volume du son pour ce serveur seulement (null : le réglage commun, valeur par défaut de tous les serveurs).</summary>
        public void SetVolume(SoundItem item, string? guildId, float volume)
        {
            if (!SoundVolumeRules.Set(Settings.GuildSoundVolumes, Settings.SoundVolumes, item.Id, guildId, volume)) return;
            item.Volume = SoundVolumeRules.Fallback(Settings.SoundVolumes, item.Id);
            SaveSettings();
        }

        /// <summary>Choisit la couleur d'un son ("#RRGGBB") ; null = retour à la couleur automatique.</summary>
        public void SetColor(SoundItem item, string? hex)
        {
            item.ColorHex = hex;
            if (string.IsNullOrEmpty(hex)) Settings.SoundColors.Remove(item.Id);
            else Settings.SoundColors[item.Id] = hex;
            SaveSettings();
        }

        // ---------- Ordre personnalisé des sons ----------

        public List<SoundItem> ApplyCustomOrder(List<SoundItem> items)
        {
            if (Settings.SoundOrder.Count == 0) return items;

            var byId = items.ToDictionary(i => i.Id);
            var ordered = new List<SoundItem>();

            foreach (var id in Settings.SoundOrder)
                if (byId.TryGetValue(id, out var item)) { ordered.Add(item); byId.Remove(id); }

            ordered.AddRange(byId.Values);
            return ordered;
        }

        public void SaveSoundOrder(IEnumerable<SoundItem> orderedItems)
        {
            Settings.SoundOrder = orderedItems.Select(i => i.Id).ToList();
            SaveSettings();
        }

        // ---------- Catégories personnalisées ----------

        public void CreateCategory(string name)
        {
            if (Settings.Categories.ContainsKey(name)) return;
            Settings.Categories[name] = new List<string>();
            Settings.CategoryOrder.Add(name);
            SaveSettings();
        }

        public void DeleteCategory(string name)
        {
            Settings.Categories.Remove(name);
            Settings.CategoryOrder.Remove(name);
            SaveSettings();
        }

        public void RenameCategory(string oldName, string newName)
        {
            if (!Settings.Categories.TryGetValue(oldName, out var soundIds) || Settings.Categories.ContainsKey(newName)) return;
            Settings.Categories.Remove(oldName);
            Settings.Categories[newName] = soundIds;

            var idx = Settings.CategoryOrder.IndexOf(oldName);
            if (idx >= 0) Settings.CategoryOrder[idx] = newName;

            SaveSettings();
        }

        public void SaveCategoryOrder(IEnumerable<string> orderedNames)
        {
            Settings.CategoryOrder = orderedNames.ToList();
            SaveSettings();
        }

        public void AddSoundToCategory(string category, SoundItem item)
        {
            if (!Settings.Categories.TryGetValue(category, out var list))
            {
                list = new List<string>();
                Settings.Categories[category] = list;
                if (!Settings.CategoryOrder.Contains(category)) Settings.CategoryOrder.Add(category);
            }
            if (!list.Contains(item.Id)) list.Add(item.Id);
            SaveSettings();
        }

        public void RemoveSoundFromCategory(string category, SoundItem item)
        {
            if (Settings.Categories.TryGetValue(category, out var list))
                list.Remove(item.Id);
            SaveSettings();
        }

        /// <summary>Ordre des catégories personnelles (+ partagées si des GuildId sont fournis).
        /// Auto-corrige CategoryOrder : ajoute les clés inconnues, retire les obsolètes.</summary>
        public List<string> GetCategoriesInOrder(IEnumerable<string>? sharedGuildIds = null)
        {
            var validKeys = new HashSet<string>(Settings.Categories.Keys);
            if (sharedGuildIds is not null)
                foreach (var id in sharedGuildIds) validKeys.Add(id);

            var order = Settings.CategoryOrder.Where(validKeys.Contains).ToList();
            var known = new HashSet<string>(order);
            var changed = order.Count != Settings.CategoryOrder.Count;

            foreach (var key in validKeys)
                if (known.Add(key)) { order.Add(key); changed = true; }

            if (changed)
            {
                Settings.CategoryOrder = order;
                SaveSettings();
            }
            return order;
        }

        public List<SoundItem> GetSoundsInCategory(string category, IEnumerable<SoundItem> allSounds)
        {
            if (!Settings.Categories.TryGetValue(category, out var ids)) return new List<SoundItem>();
            var set = new HashSet<string>(ids);
            return allSounds.Where(s => set.Contains(s.Id)).ToList();
        }

        public async Task<bool> RenameSoundAsync(SoundItem item, string newName)
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Patch, $"/sounds/{item.Id}");
                var payload = JsonSerializer.Serialize(new { name = newName });
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.rename_failed", (int)response.StatusCode));
                    return false;
                }

                item.Name = newName;
                return true;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return false;
            }
        }

        /// <summary>Emoji partagé entre tous les utilisateurs (contrairement à favoris/catégories/
        /// volume/raccourcis, préférences locales) : assigné par quelqu'un, visible et modifiable
        /// par tous, donc stocké côté serveur plutôt que dans Settings.</summary>
        public async Task<bool> SetEmojiAsync(SoundItem item, string? emoji)
        {
            LastErrorDetail = null;
            var trimmed = string.IsNullOrWhiteSpace(emoji) ? null : emoji.Trim();
            try
            {
                using var request = CreateRequest(HttpMethod.Patch, $"/sounds/{item.Id}");
                var payload = JsonSerializer.Serialize(new { emoji = trimmed ?? "" });
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.emoji_failed", (int)response.StatusCode));
                    return false;
                }

                item.Emoji = trimmed;
                return true;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return false;
            }
        }

        /// <summary>Modifie en un seul appel le nom, l'emoji et/ou la portion gardée d'un son (fenêtre « Éditer »).
        /// `trim` : null = ne pas toucher à la découpe ; (null, null) = retirer la découpe (le son entier est toujours
        /// là côté serveur) ; (début, fin) = nouvelle portion. Met à jour le SoundItem en cas de succès.</summary>
        public async Task<bool> UpdateSoundDetailsAsync(SoundItem item, string? name, string? emoji,
            (int? StartMs, int? EndMs)? trim)
        {
            LastErrorDetail = null;
            var payload = new Dictionary<string, object?>();
            if (name is not null) payload["name"] = name;
            if (emoji is not null) payload["emoji"] = emoji;
            if (trim is { } t) { payload["trim_start_ms"] = t.StartMs; payload["trim_end_ms"] = t.EndMs; }
            if (payload.Count == 0) return true;

            try
            {
                using var request = CreateRequest(HttpMethod.Patch, $"/sounds/{item.Id}");
                request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.edit_failed", (int)response.StatusCode));
                    return false;
                }

                if (name is not null) item.Name = name;
                if (emoji is not null) item.Emoji = string.IsNullOrWhiteSpace(emoji) ? null : emoji.Trim();
                if (trim is { } applied) { item.TrimStartMs = applied.StartMs; item.TrimEndMs = applied.EndMs; }
                return true;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return false;
            }
        }

        // ---------- Communication serveur ----------

        private string BaseUrl => Settings.ServerUrl.TrimEnd('/');

        private HttpRequestMessage CreateRequest(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, BaseUrl + path);
            // La langue de l'interface : le serveur y rédige ses messages d'erreur (français si l'en-tête est absent).
            request.Headers.AcceptLanguage.ParseAdd(Loc.Language);
            if (!string.IsNullOrEmpty(Settings.ServerToken))
                request.Headers.Add("X-WaseBoard-Token", Settings.ServerToken);
            if (!string.IsNullOrEmpty(Settings.DiscordSessionToken))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Settings.DiscordSessionToken);
            return request;
        }

        /// <summary>Levé une seule fois quand une session Discord est détectée invalide/révoquée
        /// (401 "invalid_session"/"revoked") — jamais pour "missing_session", qui signifie
        /// simplement "pas encore connecté" et n'a rien d'anormal.</summary>
        public event Action? SessionInvalidated;

        /// <summary>Point de passage unique pour tous les appels serveur : détecte une session
        /// Discord devenue invalide et l'efface IMMÉDIATEMENT en mémoire, pour que les appels
        /// suivants (y compris ceux déjà programmés par les sondages 300ms/3s) cessent d'envoyer
        /// un Bearer connu-invalide au lieu de re-déclencher l'évènement en boucle.</summary>
        private readonly object _sessionInvalidationLock = new();

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
        {
            var response = await _http.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.Unauthorized && Settings.DiscordSessionToken is not null)
            {
                var body = await response.Content.ReadAsStringAsync();
                if (body.Contains("invalid_session") || body.Contains("revoked"))
                {
                    // Plusieurs requêtes quasi simultanées (sondages 300ms/3s) peuvent toutes
                    // recevoir ce 401 avant que l'une d'elles ait fini d'effacer la session —
                    // le verrou garantit qu'une seule déclenche réellement l'évènement/la sauvegarde.
                    var shouldNotify = false;
                    lock (_sessionInvalidationLock)
                    {
                        if (Settings.DiscordSessionToken is not null)
                        {
                            Settings.DiscordSessionToken = null;
                            shouldNotify = true;
                        }
                    }
                    if (shouldNotify)
                    {
                        SaveSettings();
                        SessionInvalidated?.Invoke();
                    }
                }
            }
            return response;
        }

        public async Task<List<SoundItem>> FetchCatalogAsync()
        {
            LastErrorDetail = null;
            if (string.IsNullOrEmpty(Settings.DiscordSessionToken))
            {
                LastErrorDetail = Loc.T("api.not_connected");
                return new List<SoundItem>();
            }
            try
            {
                using var request = CreateRequest(HttpMethod.Get, "/sounds");
                using var response = await SendAsync(request);

                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = Loc.T("api.server_replied", (int)response.StatusCode);
                    return new List<SoundItem>();
                }

                var json = await response.Content.ReadAsStringAsync();
                var catalog = JsonSerializer.Deserialize<CatalogResponse>(json) ?? new CatalogResponse();

                var items = catalog.sounds.Select(entry =>
                {
                    var item = ToSoundItem(entry);
                    item.IsFavorite = Settings.FavoriteSoundIds.Contains(entry.id);
                    item.Hotkey = Settings.SoundHotkeys.TryGetValue(entry.id, out var hk) ? hk : null;
                    item.Volume = Settings.SoundVolumes.TryGetValue(entry.id, out var vol) ? vol : 1.0f;
                    item.ColorHex = Settings.SoundColors.TryGetValue(entry.id, out var color) ? color : null;
                    return item;
                }).ToList();

                // Après le lancement ou la connexion : premier échange des préférences (favoris, couleurs, catégories) avec le serveur.
                QueuePreferencesSync(force: true);

                return ApplyCustomOrder(items);
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return new List<SoundItem>();
            }
        }

        /// <summary>Extensions de fichier audio acceptées par le serveur (même liste que server.py).</summary>
        public static readonly string[] SupportedExtensions = { ".mp3", ".wav", ".ogg", ".flac", ".m4a", ".wma" };

        /// <summary>Fichier « .sha » à côté d'un fichier en cache : le hash serveur du contenu téléchargé. Sert à détecter
        /// qu'un son a été REMPLACÉ depuis (le hash du catalogue change, le fichier en cache n'est plus le bon).</summary>
        private static string HashSidecarPath(string cachePath) => cachePath + ".sha";

        private bool IsCachedFileCurrent(SoundItem item, string cachePath)
        {
            if (string.IsNullOrEmpty(item.ContentHash)) return true; // ancien son sans hash : on ne peut pas savoir
            try
            {
                var sidecar = HashSidecarPath(cachePath);
                if (File.Exists(sidecar))
                    return string.Equals(File.ReadAllText(sidecar).Trim(), item.ContentHash, StringComparison.OrdinalIgnoreCase);

                // Cache d'avant le suivi des versions : on l'authentifie une fois, par son vrai contenu.
                if (string.Equals(ComputeFileHash(cachePath), item.ContentHash, StringComparison.OrdinalIgnoreCase))
                {
                    File.WriteAllText(sidecar, item.ContentHash);
                    return true;
                }
                return false;
            }
            catch
            {
                return true; // en cas de doute on garde le fichier plutôt que de re-télécharger en boucle
            }
        }

        /// <summary>Supprime un fichier du cache et son marqueur de version ; false si le fichier est verrouillé (en cours de lecture).</summary>
        private static bool TryDeleteCachedFile(string cachePath)
        {
            try
            {
                if (File.Exists(cachePath)) File.Delete(cachePath);
                var sidecar = HashSidecarPath(cachePath);
                if (File.Exists(sidecar)) File.Delete(sidecar);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<string?> GetOrDownloadCachedFileAsync(SoundItem item)
        {
            var cachePath = Path.Combine(_cacheFolder, item.Id + item.Extension);
            if (File.Exists(cachePath))
            {
                if (IsCachedFileCurrent(item, cachePath)) return cachePath;
                // Périmé : le fichier de ce son a été remplacé. On retélécharge ; si l'ancien est verrouillé, on le garde pour cette fois.
                if (!TryDeleteCachedFile(cachePath)) return cachePath;
            }

            try
            {
                using var request = CreateRequest(HttpMethod.Get, $"/sounds/{item.Id}/file");
                using var response = await SendAsync(request);

                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = Loc.T("api.download_failed", (int)response.StatusCode);
                    return null;
                }

                await using (var fileStream = File.Create(cachePath))
                    await response.Content.CopyToAsync(fileStream);
                if (!string.IsNullOrEmpty(item.ContentHash))
                    try { File.WriteAllText(HashSidecarPath(cachePath), item.ContentHash); } catch { /* le marqueur est facultatif */ }

                // Le son a pu changer d'extension (remplacé par un autre format) : on retire les copies orphelines.
                foreach (var ext in SupportedExtensions)
                    if (!string.Equals(ext, item.Extension, StringComparison.OrdinalIgnoreCase))
                        TryDeleteCachedFile(Path.Combine(_cacheFolder, item.Id + ext));
                return cachePath;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return null;
            }
        }

        /// <summary>SHA-256 d'un fichier local, en minuscules hexadécimal — même format que le hash calculé
        /// côté serveur à l'upload, pour permettre au client de détecter un doublon AVANT d'envoyer le fichier.</summary>
        public static string ComputeFileHash(string filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            return Convert.ToHexString(sha256.ComputeHash(stream)).ToLowerInvariant();
        }

        /// <summary>Envoie le fichier ORIGINAL (le serveur le garde complet) avec, si besoin, la portion gardée
        /// (trimStartMs/trimEndMs : les deux ou aucun) et l'emoji choisi — un seul appel.</summary>
        public async Task<SoundItem?> UploadSoundAsync(string localFilePath, string name, string guildId,
            int? trimStartMs = null, int? trimEndMs = null, string? emoji = null)
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Post, "/sounds");
                using var form = new MultipartFormDataContent();
                using var fileStream = File.OpenRead(localFilePath);
                using var fileContent = new StreamContent(fileStream);

                form.Add(new StringContent(name, Encoding.UTF8), "name");
                form.Add(fileContent, "file", Path.GetFileName(localFilePath));
                form.Add(new StringContent(guildId, Encoding.UTF8), "guild_id");
                if (trimStartMs is { } trimStart && trimEndMs is { } trimEnd)
                {
                    form.Add(new StringContent(trimStart.ToString(), Encoding.UTF8), "trim_start_ms");
                    form.Add(new StringContent(trimEnd.ToString(), Encoding.UTF8), "trim_end_ms");
                }
                if (!string.IsNullOrWhiteSpace(emoji))
                    form.Add(new StringContent(emoji.Trim(), Encoding.UTF8), "emoji");
                request.Content = form;

                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.upload_failed", (int)response.StatusCode));
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync();
                var entry = JsonSerializer.Deserialize<CatalogEntry>(json);
                return entry is null ? null : ToSoundItem(entry);
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return null;
            }
        }

        /// <summary>Remplace le fichier audio d'un son EXISTANT (le son garde son identité : nom, emoji, favoris, catégories,
        /// volume, raccourci...). Le serveur retire la découpe (elle visait l'ancien fichier) et n'en garde pas l'ancienne
        /// version. Met à jour le SoundItem et invalide le fichier en cache en cas de succès.</summary>
        public async Task<bool> ReplaceSoundFileAsync(SoundItem item, string localFilePath)
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Put, $"/sounds/{item.Id}/file");
                using var form = new MultipartFormDataContent();
                using var fileStream = File.OpenRead(localFilePath);
                using var fileContent = new StreamContent(fileStream);
                form.Add(fileContent, "file", Path.GetFileName(localFilePath));
                request.Content = form;

                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    // 405 : une instance qui n'a pas encore la route de remplacement (PUT refusé sur /sounds/{id}/file).
                    LastErrorDetail = response.StatusCode == HttpStatusCode.MethodNotAllowed
                        ? Loc.T("api.replace_unsupported")
                        : await ReadServerErrorAsync(response, Loc.T("api.replace_failed", (int)response.StatusCode));
                    return false;
                }

                var entry = JsonSerializer.Deserialize<CatalogEntry>(await response.Content.ReadAsStringAsync());
                var oldCachePath = Path.Combine(_cacheFolder, item.Id + item.Extension);
                TryDeleteCachedFile(oldCachePath);

                if (entry is not null)
                {
                    item.Extension = entry.extension;
                    item.ContentHash = entry.hash;
                }

                // On vient d'envoyer ce fichier : inutile de le retélécharger, il devient directement la version en cache.
                try
                {
                    var newCachePath = Path.Combine(_cacheFolder, item.Id + item.Extension);
                    File.Copy(localFilePath, newCachePath, overwrite: true);
                    if (!string.IsNullOrEmpty(item.ContentHash)) File.WriteAllText(HashSidecarPath(newCachePath), item.ContentHash);
                }
                catch { /* sera simplement retéléchargé à la demande */ }

                item.TrimStartMs = null;
                item.TrimEndMs = null;
                item.WaveformPeaks = null;
                item.DurationMs = 0;
                return true;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return false;
            }
        }

        public async Task<bool> DeleteSoundAsync(SoundItem item)
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Delete, $"/sounds/{item.Id}");
                using var response = await SendAsync(request);

                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.delete_failed", (int)response.StatusCode));
                    return false;
                }

                TryDeleteCachedFile(Path.Combine(_cacheFolder, item.Id + item.Extension));

                Settings.FavoriteSoundIds.Remove(item.Id);
                Settings.SoundHotkeys.Remove(item.Id);
                SoundVolumeRules.Forget(Settings.GuildSoundVolumes, Settings.SoundVolumes, item.Id);
                Settings.SoundColors.Remove(item.Id);
                Settings.SoundOrder.Remove(item.Id);
                foreach (var list in Settings.Categories.Values) list.Remove(item.Id);
                SaveSettings();

                return true;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return false;
            }
        }

        /// <summary>Déclenche la lecture du son côté serveur. Le salon Discord est déduit automatiquement de votre présence vocale — rien à choisir.</summary>
        public async Task<bool> PlayOnServerAsync(string soundId, float volume)
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Post, "/play");
                var payload = JsonSerializer.Serialize(new { id = soundId, volume });
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                var timer = System.Diagnostics.Stopwatch.StartNew();
                using var response = await SendAsync(request);
                timer.Stop();
                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.server_replied", (int)response.StatusCode));
                    return false;
                }
                Latency.Add(timer.ElapsedMilliseconds, await ReadServerPlayMsAsync(response));
                return true;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return false;
            }
        }

        /// <summary>Temps de traitement annoncé par le serveur dans la réponse de /play (champ « ms »), null s'il est absent.</summary>
        private static async Task<int?> ReadServerPlayMsAsync(HttpResponseMessage response)
        {
            try
            {
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return doc.RootElement.TryGetProperty("ms", out var ms) && ms.ValueKind == JsonValueKind.Number ? ms.GetInt32() : null;
            }
            catch
            {
                return null; // serveur plus ancien ou réponse inattendue : la mesure du client reste valable
            }
        }

        /// <summary>Coupe tous les sons en cours sur le salon Discord ciblé (déduit de votre présence vocale).</summary>
        public async Task<bool> StopAllOnServerAsync()
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Post, "/stop");

                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.server_replied", (int)response.StatusCode));
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return false;
            }
        }

        /// <summary>Résultat détaillé de GetServerStatusAsync : le serveur répond "200 + connected:
        /// false" aussi bien pour "jeton correct mais bot pas en vocal" que pour d'autres cas — sans
        /// cette distinction, l'UI ne pouvait afficher qu'un message générique regroupant à tort
        /// une vraie panne réseau, un jeton faux, et le cas bénin "personne n'a encore fait /join".</summary>
        public enum ServerStatusResult
        {
            /// <summary>Serveur joignable, jeton correct, bot connecté à un salon vocal.</summary>
            Connected,
            /// <summary>Serveur joignable, jeton correct, mais le bot n'est dans aucun salon vocal pour l'instant.</summary>
            BotNotInVoice,
            /// <summary>Le jeton (shared_secret) est incorrect.</summary>
            Unauthorized,
            /// <summary>Serveur injoignable (réseau, DNS, TLS...) ou erreur inattendue — voir LastErrorDetail.</summary>
            Unreachable
        }

        /// <summary>Fonctionnalités annoncées par le serveur dans /status (champ "features") ; null tant qu'aucune réponse n'a été
        /// lue. Un serveur plus ancien n'envoie pas le champ : ensemble vide, et le client n'y propose pas les actions récentes.</summary>
        public HashSet<string>? ServerFeatures { get; private set; }

        /// <summary>Le serveur gère-t-il cette fonctionnalité ? Vrai tant qu'on ne sait pas encore (on tente, l'erreur est explicite).</summary>
        public bool ServerSupports(string feature) => ServerFeatures is null || ServerFeatures.Contains(feature);

        private void ReadServerFeatures(JsonElement root)
        {
            var features = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("features", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } name) features.Add(name);
            ServerFeatures = features;
            ReadServerVersion(root);
        }

        public async Task<(ServerStatusResult Result, string? Channel)> GetServerStatusAsync()
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Get, "/status");
                using var response = await SendAsync(request);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    return (ServerStatusResult.Unauthorized, null);

                if (!response.IsSuccessStatusCode)
                {
                    LastErrorDetail = Loc.T("api.server_replied", (int)response.StatusCode);
                    return (ServerStatusResult.Unreachable, null);
                }

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                ReadServerFeatures(doc.RootElement);
                var connected = doc.RootElement.TryGetProperty("connected", out var c) && c.GetBoolean();
                string? channel = doc.RootElement.TryGetProperty("channel", out var ch) && ch.ValueKind == JsonValueKind.String
                    ? ch.GetString() : null;
                return (connected ? ServerStatusResult.Connected : ServerStatusResult.BotNotInVoice, channel);
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return (ServerStatusResult.Unreachable, null);
            }
        }

        /// <summary>
        /// Statut vocal en direct, strict : contrairement à GetServerStatusAsync (qui peut supposer
        /// "vous êtes là" par défaut s'il n'y a qu'un seul salon connecté), celui-ci ne renvoie
        /// "connecté" que si l'utilisateur est RÉELLEMENT présent dans ce salon vocal en ce moment —
        /// utilisé pour l'indicateur de la barre latérale, qui ne doit jamais mentir.
        /// </summary>
        public async Task<(bool Connected, string? Channel, string? GuildId, string? GuildName, List<UserActivity> ChannelMembers, string? Error)> GetLiveVoiceStatusAsync()
        {
            if (string.IsNullOrEmpty(Settings.DiscordSessionToken)) return (false, null, null, null, new(), null);

            try
            {
                using var request = CreateRequest(HttpMethod.Get, "/status?strict=1");
                using var response = await SendAsync(request);
                var raw = await response.Content.ReadAsStringAsync();

                if (!response.IsSuccessStatusCode)
                    return (false, null, null, null, new(), Loc.T("api.server_replied", (int)response.StatusCode));

                JsonDocument doc;
                try { doc = JsonDocument.Parse(raw); }
                catch
                {
                    // Réponse qui n'est pas du JSON (ex: page d'erreur 404 générique d'aiohttp) :
                    // presque toujours le signe que le serveur tourne encore avec une ancienne
                    // version de server.py, sans cette route/ce champ.
                    return (false, null, null, null, new(),
                        Loc.T("api.unexpected_response"));
                }
                using (doc)
                {
                    ReadServerFeatures(doc.RootElement);
                    var connected = doc.RootElement.TryGetProperty("connected", out var c) && c.GetBoolean();
                    string? channel = doc.RootElement.TryGetProperty("channel", out var ch) && ch.ValueKind == JsonValueKind.String ? ch.GetString() : null;
                    string? guildId = doc.RootElement.TryGetProperty("guild_id", out var gi) && gi.ValueKind == JsonValueKind.String ? gi.GetString() : null;
                    string? guildName = doc.RootElement.TryGetProperty("guild_name", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;

                    VoiceGuildId = connected ? guildId : null;   // le volume d'un son dépend du serveur où il va jouer

                    var members = new List<UserActivity>();
                    if (doc.RootElement.TryGetProperty("channel_members", out var membersArray))
                        foreach (var m in membersArray.EnumerateArray())
                            members.Add(new UserActivity
                            {
                                UserId = m.GetProperty("user_id").GetString() ?? "",
                                Username = m.GetProperty("username").GetString() ?? "",
                                AvatarUrl = m.GetProperty("avatar_url").GetString() ?? ""
                            });

                    return (connected, channel, guildId, guildName, members, null);
                }
            }
            catch (Exception ex)
            {
                return (false, null, null, null, new(), ex.Message);
            }
        }

        /// <summary>Demande au bot de rejoindre le salon vocal où vous vous trouvez actuellement, sans passer par /join dans Discord.</summary>
        public async Task<(bool Success, string? GuildName, string? ChannelName, string? Error)> JoinMyChannelAsync()
        {
            if (string.IsNullOrEmpty(Settings.DiscordSessionToken))
                return (false, null, null, Loc.T("api.not_connected"));

            try
            {
                using var request = CreateRequest(HttpMethod.Post, "/join-my-channel");

                using var response = await SendAsync(request);
                var raw = await response.Content.ReadAsStringAsync();

                JsonDocument doc;
                try { doc = JsonDocument.Parse(raw); }
                catch
                {
                    return (false, null, null,
                        Loc.T("api.not_json", raw.Substring(0, Math.Min(120, raw.Length))));
                }

                using (doc)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        var error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : Loc.T("api.server_replied", (int)response.StatusCode);
                        return (false, null, null, error);
                    }

                    var guildName = doc.RootElement.TryGetProperty("guild_name", out var g) ? g.GetString() : null;
                    var channelName = doc.RootElement.TryGetProperty("channel_name", out var c) ? c.GetString() : null;
                    return (true, guildName, channelName, null);
                }
            }
            catch (Exception ex)
            {
                return (false, null, null, ex.Message);
            }
        }

        /// <summary>Récupère l'identifiant client OAuth2 Discord de cette instance serveur —
        /// propre à chaque déploiement auto-hébergé, nécessaire pour construire l'URL d'autorisation.</summary>
        public async Task<string?> FetchOAuthClientIdAsync()
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, "/oauth/client-id");
                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode) return null;

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("client_id", out var c) ? c.GetString() : null;
            }
            catch (Exception ex)
            {
                LastErrorDetail = ex.Message;
                return null;
            }
        }

        /// <summary>Échange un code d'autorisation Discord (obtenu via le navigateur système) contre
        /// une session WaseBoard — voir DiscordOAuthService pour le flux complet.</summary>
        public async Task<(bool Success, string? SessionToken, string? UserId, string? Username, string? AvatarUrl, string? Error)> ExchangeOAuthCodeAsync(string code, string redirectUri)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Post, "/oauth/exchange");
                var payload = JsonSerializer.Serialize(new { code, redirect_uri = redirectUri });
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

                using var response = await SendAsync(request);
                var raw = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(raw);

                if (!response.IsSuccessStatusCode)
                {
                    var error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : Loc.T("api.server_replied", (int)response.StatusCode);
                    return (false, null, null, null, null, error);
                }

                return (
                    true,
                    doc.RootElement.GetProperty("session_token").GetString(),
                    doc.RootElement.GetProperty("user_id").GetString(),
                    doc.RootElement.GetProperty("username").GetString(),
                    doc.RootElement.TryGetProperty("avatar_url", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null,
                    null
                );
            }
            catch (Exception ex)
            {
                return (false, null, null, null, null, ex.Message);
            }
        }

        /// <summary>
        /// Récupère l'activité en cours (qui joue quoi) et la liste des utilisateurs actuellement
        /// en ligne (application ouverte), pour le highlight/avatars et la barre "en ligne" des
        /// catégories partagées. Signale au passage notre propre présence au serveur.
        /// </summary>
        public async Task<(Dictionary<string, List<UserActivity>> Activity, List<UserActivity> Online, ActivityPollStatus Status)> GetActivityAsync()
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, "/activity");
                using var response = await SendAsync(request);
                if (response.StatusCode == HttpStatusCode.Unauthorized) return (new(), new(), ActivityPollStatus.Unauthorized);
                if (!response.IsSuccessStatusCode) return (new(), new(), ActivityPollStatus.Failed);

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                var activity = new Dictionary<string, List<UserActivity>>();

                foreach (var prop in doc.RootElement.GetProperty("activity").EnumerateObject())
                {
                    var users = new List<UserActivity>();
                    foreach (var u in prop.Value.EnumerateArray())
                        users.Add(ParseUserActivity(u));
                    activity[prop.Name] = users;
                }

                var online = new List<UserActivity>();
                if (doc.RootElement.TryGetProperty("online", out var onlineArray))
                    foreach (var u in onlineArray.EnumerateArray())
                        online.Add(ParseUserActivity(u));

                return (activity, online, ActivityPollStatus.Ok);
            }
            catch
            {
                return (new(), new(), ActivityPollStatus.Failed); // effet visuel, pas une fonction critique : l'appelant ralentit le sondage, sans bruit
            }
        }

        private static UserActivity ParseUserActivity(JsonElement u) => new()
        {
            UserId = u.GetProperty("user_id").GetString() ?? "",
            Username = u.GetProperty("username").GetString() ?? "",
            AvatarUrl = u.GetProperty("avatar_url").GetString() ?? ""
        };

        // ---------- Catégorie partagée automatique par serveur Discord ----------
        // Une catégorie par Discord dont l'utilisateur est membre, sans nom à choisir ni bouton
        // de création : son existence découle directement de la présence du serveur Discord.

        /// <summary>Une catégorie partagée automatique, une par serveur Discord dont l'utilisateur est membre.</summary>
        public class SharedCategoryInfo
        {
            public string GuildId { get; set; } = "";
            public string GuildName { get; set; } = "";
            public string? IconUrl { get; set; }
            public List<string> SoundIds { get; set; } = new();

            /// <summary>Vous administrez ce serveur (propriétaire, permission Administrateur ou rôle désigné) —
            /// calculé par le serveur ; sert à afficher les actions d'admin, le serveur re-vérifie chaque requête.</summary>
            public bool IsAdmin { get; set; }

            /// <summary>Vous pouvez y uploader des sons (pas restreint aux admins, pas bloqué).</summary>
            public bool CanUpload { get; set; } = true;
        }

        /// <summary>
        /// Liste, pour chaque serveur Discord dont l'utilisateur est membre, sa catégorie
        /// partagée automatique (créée à la volée si elle est vide). Retourne une liste vide si
        /// l'identité Discord n'est pas configurée ou si l'utilisateur n'est membre d'aucun
        /// serveur connu du bot.
        /// </summary>
        public async Task<List<SharedCategoryInfo>> FetchSharedCategoriesAsync()
        {
            if (string.IsNullOrEmpty(Settings.DiscordSessionToken)) return new();

            try
            {
                using var request = CreateRequest(HttpMethod.Get, "/my-guilds");
                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode) return new();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                var guilds = doc.RootElement.GetProperty("guilds").EnumerateArray()
                    .Select(g => (
                        Id: g.GetProperty("id").GetString() ?? "",
                        Name: g.GetProperty("name").GetString() ?? "",
                        IconUrl: g.TryGetProperty("icon_url", out var icon) && icon.ValueKind == JsonValueKind.String ? icon.GetString() : null,
                        IsAdmin: g.TryGetProperty("is_admin", out var admin) && admin.ValueKind == JsonValueKind.True,
                        // Un serveur plus ancien (sans les rôles) n'envoie pas "can_upload" : permissif par défaut.
                        CanUpload: !g.TryGetProperty("can_upload", out var canUpload) || canUpload.ValueKind != JsonValueKind.False
                    ))
                    .ToList();

                var result = new List<SharedCategoryInfo>();
                foreach (var (guildId, guildName, iconUrl, isAdmin, canUploadHere) in guilds)
                {
                    var soundIds = await FetchSharedCategorySoundIdsAsync(guildId);
                    result.Add(new SharedCategoryInfo
                    {
                        GuildId = guildId, GuildName = guildName, IconUrl = iconUrl, SoundIds = soundIds,
                        IsAdmin = isAdmin, CanUpload = canUploadHere
                    });
                }
                return result;
            }
            catch (Exception ex) { LastErrorDetail = ex.Message; return new(); }
        }

        private async Task<List<string>> FetchSharedCategorySoundIdsAsync(string guildId)
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, $"/shared-categories?guild_id={Uri.EscapeDataString(guildId)}");
                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode) return new();

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.GetProperty("sound_ids").EnumerateArray().Select(x => x.GetString() ?? "").ToList();
            }
            catch (Exception ex) { LastErrorDetail = ex.Message; return new(); }
        }

        /// <summary>Ajoute ou retire un son de la catégorie partagée automatique d'un serveur Discord.</summary>
        public async Task<bool> SetSharedCategorySoundAsync(string guildId, SoundItem item, bool add)
        {
            LastErrorDetail = null;
            try
            {
                using var request = CreateRequest(HttpMethod.Post, "/shared-categories/sounds");
                var payload = JsonSerializer.Serialize(new { guild_id = guildId, sound_id = item.Id, action = add ? "add" : "remove" });
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await SendAsync(request);
                if (!response.IsSuccessStatusCode)
                    LastErrorDetail = await ReadServerErrorAsync(response, Loc.T("api.server_replied", (int)response.StatusCode));
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex) { LastErrorDetail = ex.Message; return false; }
        }
    }
}
