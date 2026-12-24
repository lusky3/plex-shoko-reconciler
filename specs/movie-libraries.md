# Movie libraries

Status: approved on 2026-12-23 and implemented. The live checks are open. Target: 0.1.0-rc.9.

## Intent

Anime films often sit in a Plex library of type "movie". Such a library can be ticked in the library picker today, but
a run finds nothing in it and does not say so. After this change films sync like episodes.

## Goals

- A selected movie library syncs under the same rules (R1 to R4), for the owner and for paired users.
- A mixed library, with anime and other films, does not bury the rows that need attention.
- An install without a movie library behaves as it does today.

## Non-goals

- Ratings and resume position (separate specs).
- Libraries that use Shoko Relay's `!ShokoRelayVFS` folder.
- Joining a film split over several files, or AniDB's "Part 1 of 2" entries, into the complete film.

## Approaches

| Approach | Trade-off |
|---|---|
| **A. Ask Plex for each library's type at the start of a run (proposed)** | One more request per run. The type is always right. Only the confirmation in M-5 is stored. |
| B. Store the type with the selection | No extra request, but old selections have no type and it can become wrong. |
| C. Ask every library for films and episodes | No type needed, but every library is listed twice, and unsupported types still fail silently. |

## Findings

Read in code, not tested on a live server.

- `PlexClient.ListEpisodesAsync` always asks for `type=4` (episodes). `GetSectionsAsync` already returns each library's
  type.
- Play history, view counts and marking as played work by library id or rating key, not by item type.
- Webhooks and `/pxar/trigger` pass a rating key and don't look at the type.
- The planner works with files and AniDB episode ids. AniDB has an episode entry for a film too.

## Acceptance criteria

### Reading (M)

- **M-1** A run reads the library list once. It lists episodes (`type=4`) for a library of type `show` and films
  (`type=1`) for type `movie`.
- **M-2** A selected library that Plex no longer lists, or whose type is neither, is not read. The run goes on with the
  others, logs one warning per library, and adds one report row (`library_unavailable` or `library_unsupported`).
  A run that could read none of its selected libraries compared nothing: it ends as `no_library_read`, counts as failed
  and settles no re-check.
- **M-3** The change check of the Plex address and token covers the library list too.
- **M-4** When the list itself can't be read, the run fails as for any other Plex error while planning.

- **M-5** A movie library that was ticked before this version is not written for until the admin saves the library picker
  once. Until then a dry run lists what it would do, an apply run reports its actions as `library_not_confirmed`, and
  Status says so with a link to the picker. Otherwise an install with polling on would write years of film plays right
  after the update, before anyone could look at them. The picker also stores the Plex address it listed the libraries
  from, and the confirmation counts only for exactly that address, because library ids belong to one server. After any
  change of the address, also to another address of the same server, films wait until the picker is saved again or
  the earlier address is back.
  A picker page that was opened for another address is refused and saves nothing, also when the address changes while
  the save checks the libraries.

  While a watch date of such a film waits, a later watch date of the same user and AniDB episode waits too, also in a
  run that does not cover the film, and so do the later ones of the other episodes of a file that waits. Only plays
  after the last known watch count, so the film's play would otherwise be lost. An earlier date is written.

- **M-6** The rows about a library (M-2, M-5, P-5) are left out of a run started by a Shoko quick action. Such a run
  covers a few episodes, and a row about something else would hide that it had nothing to change.

### Planning and writing (P)

- **P-1** R1 to R4 apply to a film exactly as to an episode, also for paired users and for files linked by hand.
- **P-2** A film whose Plex item has several files keeps today's result: when it was played and more than one Shoko
  file matches, it is reported as `multi_version`.
- **P-3** A file present in a TV library and a movie library is written once, by the existing merge rule.
- **P-4** A film with no Shoko file is reported as `film_not_in_shoko`, not `no_shoko_match`.
- **P-5** When a movie library has films and none of them matches a Shoko file, the run adds one row
  (`library_without_match`) that points to the path map.

### Pages (U)

- **U-1** A film is shown as `Title (Year)`, or the title alone without a year. The text is untrusted, as for episodes.
- **U-2** The library picker offers only `show` and `movie` libraries and says how many others it left out. A saved
  library of another type stays visible, marked "not supported", until it is unticked.
- **U-3** The Reported page lists `film_not_in_shoko` last, with the text "Not in Shoko. Expected for films that aren't
  anime."

### Documentation (D)

- **D-1** README: movie libraries, mixed libraries, and split films. SPEC: the reading step and the new reasons.
- **D-2** The release notes say that a movie library ticked earlier has to be confirmed (M-5), that past plays are
  included, and advise a dry run first.

## To check on a live server

1. A dry run on a movie library lists films with title and year.
2. An apply run marks a film played that AniDB has as watched, and saves a watch date for one played in Plex.
3. A webhook for a film starts a run for that film.
