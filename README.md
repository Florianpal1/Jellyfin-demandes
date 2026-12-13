# Jellyfin-C411-Torbox

Plugin Jellyfin **12.2** (usage privé) :

- **Utilisateurs** : recherche d'un film, d'une série (fiches TMDB via Jellyfin) ou, depuis la 0.4.0, d'un **livre, d'une BD, d'un comics ou d'un journal** (fiches Google Books / Comic Vine si l'extension Jellyfin *Bookshelf* est installée, sinon recherche du titre saisi), choix d'un torrent C411 (API Torznab de C411 en direct, ou via Prowlarr) avec taille, seeders et leechers. Les torrents **déjà en cache Torbox** sont affichés en premier (⚡), puis les plus seedés. Demande en un clic.
- **Administrateurs** : validation / refus des demandes. Validation **automatique** si le torrent est en cache Torbox et sous le seuil de taille de son type, ou s'il est sous le seuil de taille (film / épisode / saison / livre) avec assez de seeders.
- **Torbox** : les demandes validées y sont ajoutées directement.
- **Téléchargement et rangement automatiques** (option, depuis la 0.3.0) : remplace l'application « RealDebrid » + Radarr / Sonarr. Une fois le torrent terminé sur Torbox, le plugin télécharge les fichiers sur le NAS (avec reprise), puis les range au format standard Radarr / Sonarr. Le média est connu d'après la fiche TMDB de la demande ; seuls les numéros d'épisode sont lus dans les noms de fichiers.
- Suivi : progression Torbox, puis progression du téléchargement vers le NAS, passage en « Disponible » quand le média arrive dans Jellyfin, notifications (dans la page + webhook Discord optionnel).
- **Changement de torrent** : tant qu'une demande attend la validation, son auteur ou un admin peut choisir un autre torrent du même média (même film, saison, épisode ou livre) ; les règles d'auto-validation sont réappliquées au nouveau torrent.
- **En cache** : les films et séries dont une des dernières sorties C411 est déjà en cache Torbox (disponibles sans attendre), avec leur affiche ; un clic ouvre la fiche pour faire la demande.
- **Pré-demandes** : quand aucun torrent n'existe encore (film pas sorti, épisode pas encore diffusé…), « 🔔 Me prévenir » enregistre une pré-demande ; la recherche est refaite chaque jour à 6 h et l'utilisateur est prévenu dès qu'un torrent apparaît.
- **Gestion des médias** (administrateurs) : liste des médias de la bibliothèque, suppression, et remplacement d'un fichier par un autre torrent (l'ancien fichier est supprimé une fois le nouveau rangé).
- **Annulation** : un utilisateur annule sa demande tant qu'elle n'est pas partie sur Torbox ; un admin annule toute demande en cours (avec, en option, la suppression du torrent sur Torbox) ou la marque « Disponible » si Jellyfin ne l'a pas reconnue.
- **Séries** : choix de l'épisode dans la liste de la saison (titres, épisodes déjà présents grisés), ou saisie du numéro si la liste est inconnue.
- **Surveillance** : un torrent supprimé ou en erreur sur Torbox passe la demande « En échec » (un admin la renvoie) ; un torrent sans source est signalé sous son statut ; les demandes toujours en cours après quelques jours sont signalées aux admins.

Le plan détaillé et les décisions sont dans [PLAN.md](PLAN.md).

## Installation

Prérequis de compilation : SDK .NET 10.

```powershell
./scripts/package.ps1
# ou, pour copier directement dans le dossier plugins du serveur :
./scripts/package.ps1 -PluginsPath "<dossier plugins de Jellyfin>"
```

Le script lance les tests, compile, puis produit `artifacts/C411 Torbox_<version>/` (DLL + `meta.json`) et une archive zip.

Copier le dossier `C411 Torbox_<version>` dans le dossier `plugins` de Jellyfin puis **redémarrer Jellyfin** :

| Installation | Dossier plugins |
|---|---|
| Docker | `/config/plugins` |
| Linux (paquet) | `/var/lib/jellyfin/plugins` |
| Windows | `%ProgramData%\Jellyfin\Server\plugins` |

### Releases GitHub

À chaque **release publiée** sur GitHub, le workflow `.github/workflows/release.yml` lance les tests, compile le plugin et attache à la release :

- `c411-torbox_<version>.zip` (DLL + `meta.json`, à décompresser dans le dossier plugins) ;
- `c411-torbox_<version>.zip.sha256`.

La version du plugin est tirée du tag : `v0.2.0` → `0.2.0.0`. Créer une release :

```powershell
gh release create v0.2.0 --generate-notes
```

Pour régénérer l'archive d'une release existante : onglet *Actions* → *Release* → *Run workflow* avec le tag.

### Dépôt de plugins Jellyfin (mises à jour depuis le tableau de bord)

Chaque release contient aussi un `manifest.json` (dépôt de plugins Jellyfin, dernière version, somme MD5 de l'archive). Dans Tableau de bord → Extensions → **Dépôts**, ajouter :

```
https://github.com/Florianpal1/Jellyfin-demandes/releases/latest/download/manifest.json
```

Le plugin s'installe ensuite et se met à jour depuis le catalogue, sans copie manuelle. Le manifest est joint aux releases à partir de la 0.8.0 (les précédentes n'en ont pas).

> Jellyfin lit le manifest et l'archive **sans authentification** : le dépôt GitHub doit rester **public**. Sinon, publier l'archive et le manifest sur un serveur web du réseau local :
>
> ```powershell
> ./scripts/package.ps1 -SourceUrlBase "http://nas.local/jellyfin-plugins"
> ```
>
> puis copier `artifacts/c411-torbox_<version>.zip` et `artifacts/manifest.json` dans ce dossier, et déclarer `http://nas.local/jellyfin-plugins/manifest.json` comme dépôt.

## Configuration

Tableau de bord → Extensions → **C411 Torbox** :

1. **Source des torrents** : par défaut **C411 en direct** → URL de l'API (`https://c411.org/api`, celle indiquée par C411 pour Radarr / Sonarr) et clé API C411, puis « Enregistrer et tester C411 ». Option « Via Prowlarr » si C411 est configuré dans un Prowlarr : URL et clé API de Prowlarr, puis choisir l'indexeur C411 dans la liste.
   Le NAS doit pouvoir joindre `c411.org` : si le test indique un certificat dont le nom ne correspond pas, le DNS du NAS renvoie vers un autre serveur (réglage réseau du NAS).
2. **Torbox** : clé API, puis « Enregistrer et tester Torbox ».
3. **Téléchargement et rangement automatiques** : cocher l'option, indiquer les dossiers Films, Séries et (facultatif) Livres (chemins vus par le serveur Jellyfin ; vide = premier dossier de la bibliothèque Jellyfin du bon type), puis « Enregistrer et vérifier les dossiers » (existence et droit d'écriture).
4. **Validation automatique** : seuils en Go (0 = désactivé) et nombre minimum de seeders.
5. **Notifications** : webhook Discord facultatif. Par défaut, les notifications des utilisateurs (validation, refus et motif, disponibilité) y partent aussi, précédées du nom du demandeur ; décocher l'option pour n'y envoyer que celles des admins.
6. **Suivi et ménage** : alerte des admins pour une demande toujours en cours après N jours (3 par défaut) ; suppression des demandes terminées (disponibles, refusées, annulées) après 180 jours et des notifications lues après 90 jours. 0 = désactivé.

### Rangement (format Radarr / Sonarr)

```
Films/Dune (2021) [tmdbid-438631]/Dune (2021) Bluray-1080p.mkv
Films/Dune (2021) [tmdbid-438631]/Dune (2021) Bluray-1080p.fr.srt
Séries/The Bear (2022) [tmdbid-136315]/Season 01/The Bear - S01E02 - Mains propres WEBDL-1080p.mkv
Livres/Astérix le Gaulois (1961)/Astérix le Gaulois (1961).cbz
```

- Fichiers retenus : la vidéo principale d'un film ; pour une série, l'épisode demandé ou tous les épisodes de la saison (S01E02, S01E02E03, 1x02…). Les extraits (*sample*), bonus, `.nfo`, exécutables, etc. sont ignorés. Les épisodes déjà présents dans Jellyfin ne sont pas retéléchargés.
- Livres : tous les fichiers `epub`, `pdf`, `mobi`, `azw3`, `fb2`, `djvu`, `cbz`, `cbr`, `cb7`, `cbt`. Un fichier seul est renommé d'après la fiche ; un pack (intégrale, collection, numéros de presse) garde le nom de chaque fichier, à plat dans le dossier du livre.
- Livres : catégories C411 configurables (par défaut 7000 Livres, 7010 Magazines, 7020 E-books, 7030 Comics). Un livre est « déjà dans la bibliothèque » seulement s'il est reconnu par son identifiant (Google Books, Comic Vine, ISBN) ; la demande passe en « Disponible » quand un livre de même titre, ou rangé dans son dossier, apparaît dans la bibliothèque Livres de Jellyfin.
- Une série déjà présente dans Jellyfin garde son dossier (et ses dossiers de saison) actuels, comme dans Sonarr.
- Titres d'épisodes : ils viennent des fournisseurs de métadonnées de Jellyfin (TMDB, en français). Sans titre, le fichier est nommé `The Bear - S01E02 WEBDL-1080p.mkv`.
- Le téléchargement se fait en `.c411part` (ignoré par Jellyfin), puis le fichier est renommé une fois complet : Jellyfin ne voit jamais de fichier incomplet. Un arrêt du serveur ou une coupure réseau reprend là où le téléchargement s'était arrêté.
- Une demande à la fois. L'espace libre est vérifié avant de commencer (taille du torrent + 1 Go de marge).
- En cas d'échec (coupure réseau, partage NAS démonté, disque plein, épisode absent du torrent…), le rangement est retenté automatiquement 5 min puis 30 min plus tard (l'heure du prochain essai s'affiche sous le statut). Après 3 essais, la demande passe en « Échec du rangement » avec la raison, et les admins sont notifiés. Bouton **Relancer** dans l'onglet Administration.
- Option : supprimer le torrent de Torbox une fois rangé.

### Passer de l'application « RealDebrid » + Radarr / Sonarr au plugin

1. Dans l'application « RealDebrid », désactiver la récupération automatique des torrents Torbox (sinon chaque fichier est téléchargé deux fois).
2. Cocher l'option du plugin, vérifier les dossiers.
3. Radarr / Sonarr peuvent être arrêtés pour ce qui passe par le plugin. Les demandes déjà terminées sur Torbox sont rangées tout de suite, sauf si le média est déjà dans Jellyfin (passage direct en « Disponible »).

L'intervalle de suivi Torbox (10 min par défaut) se règle dans Tableau de bord → Tâches planifiées → « Suivi des demandes Torbox ». Quand le rangement automatique est activé, Torbox est en plus consulté toutes les 2 minutes tant qu'une demande y est en cours.

- Torrent absent du compte Torbox pendant plus d'une heure (supprimé à la main, expiré) ou en erreur sur Torbox : la demande passe « En échec ». **Renvoyer** la renvoie ; un torrent en erreur est alors supprimé de Torbox puis ajouté à nouveau.
- La tâche « Ménage des demandes » (chaque nuit à 4 h) signale les demandes qui stagnent et supprime les anciennes demandes terminées et notifications lues.
- La tâche « Vérification des pré-demandes » (chaque jour à 6 h, heure du serveur) relance la recherche de chaque pré-demande en attente.
- Un envoi à Torbox interrompu par un arrêt du serveur passe « En échec » au redémarrage (à renvoyer) ; un téléchargement vers le NAS interrompu reprend tout seul.

## Utilisation

- **Utilisateurs** : `https://<votre-jellyfin>/demandes/ui` (`/C411Torbox/ui` avant la 0.5.0) (le lien exact est affiché dans la page de configuration). La page reprend la session du client web Jellyfin ; sinon elle propose de se connecter avec le compte Jellyfin. Navigateur uniquement (pas dans les applis TV / mobiles).
- **En cache** (onglet « En cache ⚡ », tous les utilisateurs, depuis la 0.11.0) : les 200 dernières sorties C411 de la catégorie Films ou Séries sont soumises au cache Torbox ; celles qui y sont déjà sont regroupées par média (fiche TMDB retrouvée par l'identifiant donné par C411, sinon par le titre lu dans le nom du torrent). Pour une série, les saisons en cache sont indiquées et un clic cherche directement la saison (ou l'épisode) du torrent le plus récent. Les films déjà dans la bibliothèque sont masqués (case à décocher). La liste est commune à tous et gardée 30 min ; « Actualiser » la reconstruit (au plus toutes les 2 min). Les sorties sans infohash ne sont pas vérifiées : leur .torrent n'est pas téléchargé, pour ménager le quota C411.
- **Pré-demandes** (depuis la 0.12.0) : si la recherche ne trouve aucun torrent, le bouton « 🔔 Me prévenir » enregistre une pré-demande pour ce film, cette saison, cet épisode ou ce livre (50 au plus en attente par utilisateur). Chaque jour à 6 h, la tâche « Vérification des pré-demandes » refait la recherche (une seule fois pour plusieurs utilisateurs qui suivent le même média) ; un torrent compte s'il est en cache Torbox ou a au moins un seeder. L'utilisateur reçoit alors une notification (et sur Discord si activé) et « Voir les torrents », dans l'onglet « Mes demandes », ouvre la fiche pour faire la demande. Une pré-demande dont le média arrive dans Jellyfin entre-temps est close ; les pré-demandes abouties sont supprimées après la durée de conservation des demandes.
- **Administrateurs** : onglet « Administration » de la même page, ou menu **Demandes** du tableau de bord.
- **Gestion des médias** (administrateurs, onglet « Médias », depuis la 0.10.0) : liste des films, séries et livres de la bibliothèque (recherche par titre, tri par date d'ajout ou par titre, qualité, taille), avec les saisons et épisodes de chaque série.
  - **Supprimer** retire le média de Jellyfin et efface ses fichiers du disque (comme « Supprimer le média » de Jellyfin). Une saison est supprimée épisode par épisode, sans toucher au reste de la série.
  - **Remplacer** propose les torrents C411 du même film, de la même saison, du même épisode ou du même livre. Le torrent choisi part directement sur Torbox (pas de validation : c'est un admin qui le choisit), puis est téléchargé et rangé comme une demande ; la demande apparaît dans l'onglet Administration avec l'étiquette « Remplacement ». **Une fois le nouveau fichier rangé**, l'ancien est supprimé avec ses sous-titres, `.nfo` et vignette du même nom. Un film garde son dossier actuel ; un fichier au même nom est écrasé seulement quand le nouveau est complet. Pour une saison, un ancien épisode absent du nouveau torrent est conservé (les admins sont prévenus). Nécessite le téléchargement et rangement automatiques.

## Développement

```powershell
dotnet build
dotnet test
```

- `src/Jellyfin.Plugin.C411Torbox` : le plugin (API, services, pages web embarquées).
- `tests/Jellyfin.Plugin.C411Torbox.Tests` : tests unitaires et scénarios complets (SQLite réel, C411/Prowlarr/Torbox simulés), et tests de l'interface web (`WebUiTests` : syntaxe des scripts embarqués, fonctions de `app.js`, champs de la page de configuration) exécutés avec le moteur JavaScript [Jint](https://github.com/sebastienros/jint), sans navigateur ni Node.

Les packages `Jellyfin.Controller` / `Jellyfin.Model` sont épinglés en **12.2.0** et `Microsoft.Data.Sqlite` en **10.0.11** exactement (version embarquée par Jellyfin 12.2, patch compris ; Dependabot ne propose que les correctifs de `Jellyfin.Controller` / `Jellyfin.Model` et ignore Sqlite). Ces assemblies ne sont pas copiées avec le plugin : elles sont fournies par le serveur.
