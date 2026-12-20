using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Drtv;

public class PluginConfiguration : BasePluginConfiguration
{
    public List<string> Urls { get; set; } = new();

    public string LibraryPath { get; set; } = "/media/drtv";

    public string YtDlpPath { get; set; } = "yt-dlp";
}
