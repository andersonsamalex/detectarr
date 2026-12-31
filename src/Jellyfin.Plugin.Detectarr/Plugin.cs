using Jellyfin.Plugin.Detectarr.Configuration;
using Jellyfin.Plugin.Detectarr.Vision;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Detectarr;

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Detectarr";

    public override string Description => "Finds triggers in videos and adds a forced countdown subtitle track.";

    public override Guid Id => Guid.Parse("6f1c1a52-0f0e-4a52-9d0b-6c7f0f4a7d31");

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo { Name = Name, EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html" }
    ];
}

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ModelStore>();
        serviceCollection.AddSingleton<VideoScanner>();
        serviceCollection.AddSingleton<ItemCache>();
        serviceCollection.AddSingleton<Subtitles.DialogueReader>();
        serviceCollection.AddSingleton<Subtitles.TrackBuilder>();
        serviceCollection.AddSingleton<Subtitles.SubtitlePublisher>();
    }
}
