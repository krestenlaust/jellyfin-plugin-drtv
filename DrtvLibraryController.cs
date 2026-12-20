using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Drtv;

[ApiController]
[Authorize]
public class DrtvLibraryController : ControllerBase
{
    private static readonly object ConfigLock = new();
    private readonly ITaskManager _taskManager;
    private readonly ILogger<DrtvLibraryController> _logger;

    public DrtvLibraryController(ITaskManager taskManager, ILogger<DrtvLibraryController> logger)
    {
        _taskManager = taskManager;
        _logger = logger;
    }

    public sealed class UrlRequest
    {
        public string? Url { get; set; }
    }

    [HttpGet("Drtv/Items")]
    public ActionResult GetItems()
    {
        var config = Plugin.Instance.Configuration;
        return Ok(new
        {
            urls = config.Urls ?? new List<string>(),
            libraryPath = config.LibraryPath,
            ytDlpPath = config.YtDlpPath
        });
    }

    [HttpPost("Drtv/Add")]
    public ActionResult Add([FromBody] UrlRequest request)
    {
        if (!TryNormalize(request?.Url, out var url, out var error))
        {
            return BadRequest(new { error });
        }

        bool added;
        List<string> urls;
        lock (ConfigLock)
        {
            var config = Plugin.Instance.Configuration;
            urls = (config.Urls ?? new List<string>())
                .Select(u => u.Trim())
                .Where(u => u.Length > 0)
                .ToList();
            added = !urls.Any(u => string.Equals(u, url, StringComparison.OrdinalIgnoreCase));
            if (added)
            {
                urls.Add(url);
                config.Urls = urls;
                Plugin.Instance.UpdateConfiguration(config);
                _logger.LogInformation("DRTV: added {Url}", url);
            }
        }

        if (added)
        {
            QueueSync();
        }

        return Ok(new { added, urls });
    }

    [HttpPost("Drtv/Remove")]
    public ActionResult Remove([FromBody] UrlRequest request)
    {
        if (!TryNormalize(request?.Url, out var url, out var error))
        {
            return BadRequest(new { error });
        }

        bool removed;
        List<string> urls;
        lock (ConfigLock)
        {
            var config = Plugin.Instance.Configuration;
            urls = (config.Urls ?? new List<string>())
                .Select(u => u.Trim())
                .Where(u => u.Length > 0)
                .ToList();
            removed = urls.RemoveAll(u => string.Equals(u, url, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                config.Urls = urls;
                Plugin.Instance.UpdateConfiguration(config);
                _logger.LogInformation("DRTV: removed {Url}", url);
            }
        }

        if (removed)
        {
            QueueSync();
        }

        return Ok(new { removed, urls });
    }

    [HttpPost("Drtv/Sync")]
    public ActionResult Sync()
    {
        QueueSync();
        return Ok(new { queued = true });
    }

    private void QueueSync()
    {
        try
        {
            _taskManager.QueueIfNotRunning<DrtvSyncTask>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DRTV: could not queue sync");
        }
    }

    private static bool TryNormalize(string? input, out string url, out string error)
    {
        url = string.Empty;
        error = string.Empty;
        var itemPath = DrtvClient.TryGetItemPath(input ?? string.Empty);
        if (itemPath is null || string.IsNullOrEmpty(DrtvClient.GetIdFromPath(itemPath)))
        {
            error = "Expected a DRTV series or programme URL, e.g. https://www.dr.dk/drtv/serie/name_1234";
            return false;
        }

        url = "https://www.dr.dk/drtv" + itemPath;
        return true;
    }
}
