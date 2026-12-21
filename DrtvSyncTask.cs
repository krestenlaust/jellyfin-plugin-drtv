using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Drtv;

public class DrtvSyncTask : IScheduledTask
{
    private readonly ILogger<DrtvSyncTask> _logger;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IProviderManager _providerManager;
    private readonly IDirectoryService _directoryService;

    public DrtvSyncTask(
        ILogger<DrtvSyncTask> logger,
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        IProviderManager providerManager,
        IDirectoryService directoryService)
    {
        _logger = logger;
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _providerManager = providerManager;
        _directoryService = directoryService;
    }

    public string Name => "DRTV Sync";

    public string Key => "d4f1a7c2-3b8e-4e6a-9f21-7c5d2b8a1e64";

    public string Description => "Syncs configured DRTV series into the DRTV library folder.";

    public string Category => "Library";

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var syncer = new DrtvSyncer(_logger, _libraryManager, _libraryMonitor, _providerManager, _directoryService);
        return syncer.SyncAsync(progress, cancellationToken);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return new[]
        {
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.StartupTrigger
            },
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromHours(6).Ticks
            }
        };
    }
}
