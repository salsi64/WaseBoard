using WaseBoard.Services;

namespace WaseBoard.Tests;

public class SoundVolumeRulesTests
{
    [Fact]
    public void Amplifying_in_one_server_leaves_the_other_servers_alone()
    {
        // Bug signalé : amplifier un son partagé dans un serveur l'amplifiait dans tous les autres.
        var perGuild = new Dictionary<string, float>();
        var legacy = new Dictionary<string, float>();
        Assert.True(SoundVolumeRules.Set(perGuild, legacy, "s1", "g1", 1.8f));
        Assert.Equal(1.8f, SoundVolumeRules.For(perGuild, legacy, "s1", "g1"));
        Assert.Equal(1f, SoundVolumeRules.For(perGuild, legacy, "s1", "g2"));
        Assert.Empty(legacy);
    }

    [Fact]
    public void The_old_common_volume_stays_the_default_and_a_server_can_go_back_to_100()
    {
        var perGuild = new Dictionary<string, float>();
        var legacy = new Dictionary<string, float> { ["s1"] = 1.5f };
        Assert.Equal(1.5f, SoundVolumeRules.For(perGuild, legacy, "s1", "g2"));
        Assert.True(SoundVolumeRules.Set(perGuild, legacy, "s1", "g2", 1f));
        Assert.Equal(1f, perGuild["g2:s1"]);
        Assert.Equal(1f, SoundVolumeRules.For(perGuild, legacy, "s1", "g2"));
        Assert.Equal(1.5f, SoundVolumeRules.For(perGuild, legacy, "s1", "g3"));
        // Revenir à la valeur par défaut retire la clé.
        Assert.True(SoundVolumeRules.Set(perGuild, legacy, "s1", "g2", 1.5f));
        Assert.Empty(perGuild);
        Assert.False(SoundVolumeRules.Set(perGuild, legacy, "s1", "g2", 1.5f));
    }

    [Fact]
    public void Without_a_server_the_common_volume_is_used_and_values_are_bounded()
    {
        var perGuild = new Dictionary<string, float>();
        var legacy = new Dictionary<string, float>();
        Assert.True(SoundVolumeRules.Set(perGuild, legacy, "s1", null, 5f));
        Assert.Equal(2f, legacy["s1"]);
        Assert.True(SoundVolumeRules.Set(perGuild, legacy, "s1", null, 1f));
        Assert.Empty(legacy);
        Assert.Equal(0.33f, SoundVolumeRules.Clean(0.333f));
    }

    [Fact]
    public void Forgetting_a_sound_removes_every_server_volume()
    {
        var perGuild = new Dictionary<string, float> { ["g1:s1"] = 2f, ["g2:s1"] = 0.5f, ["g2:s10"] = 0.4f };
        var legacy = new Dictionary<string, float> { ["s1"] = 1.2f };
        SoundVolumeRules.Forget(perGuild, legacy, "s1");
        Assert.Equal(new[] { "g2:s10" }, perGuild.Keys);
        Assert.Empty(legacy);
    }

    [Fact]
    public void Play_guild_and_default_editor_scope()
    {
        Assert.Equal("g2", SoundVolumeRules.PlayGuild("g2", "g1"));
        Assert.Equal("g1", SoundVolumeRules.PlayGuild(null, "g1"));
        Assert.Null(SoundVolumeRules.PlayGuild("", ""));
        var ids = new[] { "g1", "g2" };
        Assert.Equal("g2", SoundVolumeRules.DefaultScope(ids, "g2", "g1", "g1"));
        Assert.Equal("g2", SoundVolumeRules.DefaultScope(ids, "g9", "g2", "g1"));
        Assert.Equal("g1", SoundVolumeRules.DefaultScope(ids, null, "Favorites", "g1"));
        Assert.Null(SoundVolumeRules.DefaultScope(Array.Empty<string>(), null, null, "g1"));
    }
}
