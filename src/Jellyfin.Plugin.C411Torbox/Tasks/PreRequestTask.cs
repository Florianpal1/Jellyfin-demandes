using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.C411Torbox.Services;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.C411Torbox.Tasks;

/// <summary>
/// Tâche planifiée quotidienne (6 h par défaut) : relance la recherche des pré-demandes en attente et prévient
/// les utilisateurs dont le torrent est apparu, puis supprime les pré-demandes abouties anciennes.
/// Heure modifiable dans Tableau de bord > Tâches planifiées.
/// </summary>
public class PreRequestTask : IScheduledTask
{
    private readonly PreRequestService _preRequests;

    public PreRequestTask(PreRequestService preRequests)
    {
        _preRequests = preRequests;
    }

    public string Name => "Vérification des pré-demandes";

    public string Key => "C411TorboxPreRequests";

    public string Description => "Cherche un torrent pour chaque pré-demande en attente et prévient l'utilisateur dès qu'il en existe un.";

    public string Category => "C411 Torbox";

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        await _preRequests.CheckAsync(progress, cancellationToken).ConfigureAwait(false);
        _preRequests.Purge();
        progress.Report(100);
    }

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(6).Ticks,
        };
    }
}
