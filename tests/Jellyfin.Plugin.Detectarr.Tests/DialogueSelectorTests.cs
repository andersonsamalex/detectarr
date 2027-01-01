using Jellyfin.Plugin.Detectarr.Subtitles;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Detectarr.Tests;

public class DialogueSelectorTests
{
    private static MediaStream Audio(string? language, bool isDefault = false)
        => new() { Type = MediaStreamType.Audio, Language = language, IsDefault = isDefault };

    private static MediaStream Subtitle(int index, string? language = "eng", string codec = "subrip")
        => new() { Type = MediaStreamType.Subtitle, Index = index, Language = language, Codec = codec };

    private static DialogueChoice Choose(string? original, params MediaStream[] streams)
        => DialogueSelector.Choose(streams, original, "eng", l => l switch { "en" or "eng" => "eng", "ja" or "jpn" => "jpn", "fre" => "fra", _ => null });

    [Fact]
    public void EnglishVideoNeedsNoDialogue()
    {
        Assert.False(Choose("en", Audio("eng"), Audio("fre"), Subtitle(2)).Needed);
        Assert.False(Choose(null, Audio("eng"), Subtitle(1)).Needed);
    }

    [Fact]
    public void ForeignAudioNeedsDialogue()
        => Assert.Equal(1, Choose(null, Audio("jpn"), Subtitle(1)).Source!.Index);

    [Fact]
    public void DubbedForeignVideoStillGetsDialogueButPlaysEnglish()
    {
        var choice = Choose("ja", Audio("jpn"), Audio("eng", true), Subtitle(2));
        Assert.NotNull(choice.Source);
        Assert.False(choice.PlaysForeignAudio);
        Assert.True(Choose("ja", Audio("jpn", true), Audio("eng"), Subtitle(2)).PlaysForeignAudio);
    }

    [Fact]
    public void EnglishFilmWithOnlyAForeignDubNeedsDialogue()
        => Assert.True(Choose("en", Audio("fre"), Subtitle(1)) is { Needed: true, PlaysForeignAudio: true });

    [Fact]
    public void UnknownLanguageIsNotTreatedAsForeign() => Assert.False(Choose(null, Audio("und"), Subtitle(1)).Needed);

    [Fact]
    public void PrefersFullDialogue()
    {
        var signs = Subtitle(1);
        signs.Title = "Signs & Songs";
        signs.IsDefault = true;
        var impaired = Subtitle(2);
        impaired.IsHearingImpaired = true;
        Assert.Equal(3, Choose("ja", signs, impaired, Subtitle(3)).Source!.Index);
        Assert.Equal(2, Choose("ja", signs, impaired).Source!.Index);
    }

    [Fact]
    public void IgnoresWhatCannotBeMerged()
    {
        var forced = Subtitle(1);
        forced.IsForced = true;
        var ours = Subtitle(2, codec: "ass");
        ours.Path = "/media/Film.Detectarr.eng.default.ass";
        var choice = Choose("ja", forced, ours, Subtitle(3, codec: "DVDSUB"), Subtitle(4, "fre"));
        Assert.True(choice.Needed);
        Assert.Null(choice.Source);
    }

    [Fact]
    public void UsesPicturesOnlyWithoutText()
    {
        Assert.Equal(1, Choose("ja", Subtitle(1, codec: "PGSSUB")).Source!.Index);
        Assert.Equal(2, Choose("ja", Subtitle(1, codec: "PGSSUB"), Subtitle(2)).Source!.Index);
    }
}
