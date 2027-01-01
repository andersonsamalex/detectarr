using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Detectarr.Configuration;

public enum ScanSpeed
{
    /// <summary>Checks the key frames first, then everything around those that look suspicious.</summary>
    Quick,

    /// <summary>Decodes the whole video.</summary>
    Thorough
}

public enum ComputeDevice
{
    /// <summary>The graphics card if it works and is faster, otherwise the processor.</summary>
    Automatic,

    /// <summary>The graphics card whenever it works, even if it is slower.</summary>
    Gpu,

    Cpu
}

public enum DetailLevel
{
    /// <summary>Overlapping full-height squares across the frame.</summary>
    Standard,

    /// <summary>Standard plus a second pass at twice the zoom, for small objects.</summary>
    Fine
}

public sealed class TriggerDefinition
{
    /// <summary>Gets or sets the name, which is only shown on the settings page.</summary>
    public string Name { get; set; } = string.Empty;

    public bool Enabled { get; set; } = true;

    /// <summary>Gets or sets descriptions of the trigger, one per line.</summary>
    public string Prompts { get; set; } = string.Empty;

    /// <summary>Gets or sets descriptions of harmless look-alikes, one per line.</summary>
    public string LookAlikes { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the score (0-1) at which a frame counts as containing the trigger.
    /// Was called Threshold up to version 0.5, when another model gave scores that cannot be compared.
    /// </summary>
    public double MinimumScore { get; set; } = 0.25;

    /// <summary>Gets or sets the matching topic on DoesTheDogDie.com; 0 means none.</summary>
    public int TopicId { get; set; }
}

public sealed class PluginConfiguration : BasePluginConfiguration
{
    public TriggerDefinition[] Triggers { get; set; } = [];

    /// <summary>Gets or sets the ids of the libraries to scan. Empty means all.</summary>
    public string[] LibraryIds { get; set; } = [];

    /// <summary>Gets or sets how long before the trigger the yellow countdown starts.</summary>
    public double WarningSeconds { get; set; } = 10;

    /// <summary>Gets or sets the longest off-screen gap that still counts as the same appearance.</summary>
    public double MergeGapSeconds { get; set; } = 10;

    /// <summary>Gets or sets the longest time, in seconds, that a quick scan leaves between two pictures.</summary>
    public double CheckInterval { get; set; } = 4;

    /// <summary>Gets or sets the score that the more accurate model has to give.</summary>
    public double ConfirmationThreshold { get; set; } = 0.2;

    /// <summary>Gets or sets a value indicating whether a more accurate model has to confirm what the first one found.</summary>
    public bool DoubleCheck { get; set; } = true;

    /// <summary>Gets or sets how many sampled frames in a row must match before an appearance is believed.</summary>
    public int MinimumHits { get; set; } = 2;

    public double SamplesPerSecond { get; set; } = 2;

    public ScanSpeed Speed { get; set; } = ScanSpeed.Quick;

    public DetailLevel Detail { get; set; } = DetailLevel.Standard;

    /// <summary>Gets or sets the language viewers read. Its subtitles are merged into the track of videos in other languages.</summary>
    public string SubtitleLanguage { get; set; } = "eng";

    /// <summary>Gets or sets a value indicating whether the track is also flagged default, so that it outranks other external subtitles.</summary>
    public bool MarkAsDefault { get; set; } = true;

    /// <summary>Gets or sets the user's own API key for DoesTheDogDie.com. Nothing is requested from there without one.</summary>
    public string CommunityApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets how many "no" votes it takes to trust that a trigger does not occur.</summary>
    public int MinimumNoVotes { get; set; } = 5;

    public ComputeDevice Device { get; set; } = ComputeDevice.Automatic;

    /// <summary>Gets or sets the CPU threads used for detection. 0 means half of the cores.</summary>
    public int Threads { get; set; }
}
