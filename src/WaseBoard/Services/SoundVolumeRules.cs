using System;
using System.Collections.Generic;
using System.Linq;

namespace WaseBoard.Services
{
    /// <summary>
    /// Volume de chaque son, PAR SERVEUR : un même son peut être affiché dans plusieurs serveurs (catégories partagées), et
    /// l'amplifier dans l'un ne doit pas l'amplifier dans les autres. Clé « idServeur:idSon » dans AppSettings.GuildSoundVolumes ;
    /// l'ancien réglage commun (AppSettings.SoundVolumes, clé « idSon ») reste la valeur par défaut de tous les serveurs.
    /// Même règle sur la page web (server/web/local-prefs.js). Logique pure : testée dans WaseBoard.Tests.
    /// </summary>
    public static class SoundVolumeRules
    {
        public const float Min = 0f;
        public const float Max = 2f;

        public static string Key(string guildId, string soundId) => guildId + ":" + soundId;

        public static float Clean(float volume) => (float)Math.Round(Math.Clamp(volume, Min, Max), 2);

        /// <summary>Réglage commun d'un son (ancien réglage, avant le découpage par serveur), sinon 100 %.</summary>
        public static float Fallback(IReadOnlyDictionary<string, float> legacy, string soundId)
            => legacy.TryGetValue(soundId, out var volume) ? Clean(volume) : 1f;

        /// <summary>Volume du son dans ce serveur : son réglage propre, sinon le réglage commun, sinon 100 %.</summary>
        public static float For(IReadOnlyDictionary<string, float> perGuild, IReadOnlyDictionary<string, float> legacy, string soundId, string? guildId)
        {
            if (!string.IsNullOrEmpty(guildId) && perGuild.TryGetValue(Key(guildId, soundId), out var own)) return Clean(own);
            return Fallback(legacy, soundId);
        }

        /// <summary>
        /// Enregistre le volume du son pour ce serveur (sans serveur : le réglage commun). Égal à la valeur par défaut : la clé est retirée.
        /// Renvoie true si quelque chose a changé.
        /// </summary>
        public static bool Set(IDictionary<string, float> perGuild, IDictionary<string, float> legacy, string soundId, string? guildId, float volume)
        {
            volume = Clean(volume);
            if (string.IsNullOrEmpty(guildId))
            {
                var had = legacy.TryGetValue(soundId, out var old);
                if (Math.Abs(volume - 1f) < 0.001f) return legacy.Remove(soundId);
                legacy[soundId] = volume;
                return !had || Math.Abs(old - volume) >= 0.001f;
            }
            var key = Key(guildId, soundId);
            var fallback = legacy.TryGetValue(soundId, out var common) ? Clean(common) : 1f;
            if (Math.Abs(volume - fallback) < 0.001f) return perGuild.Remove(key);
            var existed = perGuild.TryGetValue(key, out var previous);
            perGuild[key] = volume;
            return !existed || Math.Abs(previous - volume) >= 0.001f;
        }

        /// <summary>Oublie tous les volumes d'un son (supprimé).</summary>
        public static void Forget(IDictionary<string, float> perGuild, IDictionary<string, float> legacy, string soundId)
        {
            legacy.Remove(soundId);
            foreach (var key in perGuild.Keys.Where(k => k.EndsWith(":" + soundId, StringComparison.Ordinal)).ToList()) perGuild.Remove(key);
        }

        /// <summary>Serveur où le son va jouer : celui du salon vocal où se trouve le bot avec vous, sinon le serveur d'origine du son.</summary>
        public static string? PlayGuild(string? voiceGuildId, string? originGuildId)
            => !string.IsNullOrEmpty(voiceGuildId) ? voiceGuildId : string.IsNullOrEmpty(originGuildId) ? null : originGuildId;

        /// <summary>Serveur dont l'éditeur montre le volume en premier : salon vocal, sinon section ouverte, sinon origine, sinon le premier.</summary>
        public static string? DefaultScope(IReadOnlyList<string> guildIds, string? voiceGuildId, string? sectionGuildId, string? originGuildId)
        {
            foreach (var candidate in new[] { voiceGuildId, sectionGuildId, originGuildId })
                if (!string.IsNullOrEmpty(candidate) && guildIds.Contains(candidate)) return candidate;
            return guildIds.Count > 0 ? guildIds[0] : null;
        }
    }
}
