# Movie libraries

Movie libraries are synced like TV libraries, under the same [rules](rules-and-reasons.md#rules), for the Plex owner and for paired users. Films are matched to Shoko by their file path, so the path map applies to them too. Reports show a film as `Title (Year)`, or the title alone when Plex has no year.

Movie libraries have not been tried on a live Plex and Shoko server yet. The open checks are listed in [the specification](../specs/movie-libraries.md#to-check-on-a-live-server).

## A movie library you ticked in rc.8 or older

rc.8 and older read nothing from a movie library. So that years of plays are not written before you have seen them, the plugin writes nothing for such a library until you save the library picker again:

1. Do a dry run from the Status page.
2. Read it on the Runs page. Rows with status `dry_run` are what would be written.
3. On the Status page, follow "Choose libraries" and press "Save libraries".

The Status page says that a movie library is not confirmed only after a run of rc.9 or newer. Don't take a Status page without that note to mean there is nothing to confirm.

Until you save, an apply run lists what it would write for these films as `skipped` with `library_not_confirmed`. An episode in a TV library also waits, with the same `library_not_confirmed`, in two cases: the movie library holds the same file, or the same person played a film of the same AniDB episode earlier and that play is still waiting. Written first, the later date would make the film's play impossible to write. If the waiting file holds more than one AniDB episode, later plays of its other episodes wait too. An earlier play is written right away. What waits is written after you save.

Press "Apply changes" on the Status page after you save, or let the next poll run. A webhook or Shoko action for a single episode can come first: a later play of the same AniDB episode then waits, as `prerequisite_not_applied`, until a full apply run has written the earlier play. The exception is `partial_episode` in [the list of reasons](rules-and-reasons.md#reasons-you-are-likely-to-see).

## After a change of the Plex URL

The confirmation counts only for the Plex URL that was set when you saved the library picker, because another server uses the same library ids for other libraries. When the URL changes, films wait again as described above, until you save the picker or set the earlier URL again. This also happens when you only choose another address of the same server. TV libraries need no confirmation.

## A movie library you tick now

Saving the picker confirms the movie libraries you ticked, so the next apply run writes their past plays. If you want to look first, do it in this order:

1. Turn off what starts apply runs by itself: polling, "Run when Shoko marks a file watched", and the webhook in Plex or Tautulli.
2. Restart Shoko. A changed poll interval only applies after a restart, and re-checks that are already waiting can still start an apply run until then.
3. Tick the library in the picker and press "Save libraries".
4. Do a dry run and read it on the Runs page. If it doesn't look right, untick the library and save before you go on.
5. When it looks right, turn on again what you turned off, and restart Shoko so that polling starts. With polling on, the first apply run starts right after that restart; with polling off, press "Apply changes" on the Status page first.

With "Sync resume positions" on, the positions of its films can be copied without a run as soon as you save the library. Turning that setting off as well holds them back, but then a dry run does not list them either. To look at them first, set "Max writes per run" to 0 as described in [Resume positions](resume-positions.md#resume-positions).

## Going back to rc.8

If you go back to `0.1.0-rc.8`, films are no longer synced: that version finds nothing in a movie library. The plays already written stay. It does not know the confirmation either, and drops it when it saves the libraries, the path map, the re-watch rule or the user pairs. After you upgrade again, films then wait until you save the picker. If it saved none of these, the confirmation can still count, and the next apply run writes films.

## Libraries with other films

A movie library can also hold films that aren't anime. A film with no file that Shoko knows is reported as `film_not_in_shoko`, which is expected. The Reported page lists that reason last. When a movie library has films and Shoko knows none of them, not counting films that Plex lists without a file, the run adds one `library_without_match` row: if the library holds anime, check the path map.

## Films with several files

A played film whose Plex item holds several different Shoko files is reported as `multi_version`. If Shoko knows only some of the item's files, the film is reported as `no_shoko_match`. A film split over several files, or AniDB's "Part 1 of 2" entries, are not joined into the complete film.
