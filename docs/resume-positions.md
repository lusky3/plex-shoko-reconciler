# Resume positions

If you stop an episode or film halfway in Plex, the plugin can carry that position to Shoko, so that a player that reads Shoko picks up where you left off. It works the other way round too. Turn on "Sync resume positions" in the plugin's settings in Shoko; it is off by default, and while it is off the plugin neither asks for positions nor stores any.

What starts a copy:

| What happens | Whose position | Direction | When |
| --- | --- | --- | --- |
| An apply run over your whole library, such as "Apply changes", the poll or the scheduled action | the Plex owner's | both | after the run's watch dates and marks |
| A player saves a new position in Shoko | the Plex owner's | both | right away, then at most once a minute for each file |
| The owner pauses or stops in Plex | the Plex owner's | both | 10 seconds after the last pause or stop, but not within a minute after such a copy wrote the item's position to Plex |
| A paired user pauses or stops in Plex | theirs | Plex to Shoko only | right away |

The last two need a [Plex webhook](triggers-and-api.md#post-pxarwebhookplex), and so Plex Pass. For the owner everything works without one, but a position from Plex then waits for the next full run or a save in Shoko.

A copy waits while a run is active. It also takes longer when the plugin has to list your libraries first, for example after a restart of Shoko or for an item that is new in Plex. It does that at most once an hour. Until the libraries are listed again, a pause, stop or save for such an item is not copied, and it is not tried again later. The owner's position is copied by the next full run, with a later pause or stop in Plex, or when a player saves a new position in Shoko, at least 5 seconds away from the last one. Saving the same position again starts nothing, apart from the first save after a restart of Shoko. A paired user's is copied only when they pause or stop again.

A dry run lists what it would copy for the owner. A run for single items, such as a quick action, leaves positions alone. The positions a run copies count towards its "Max writes per run". A copy without a run is one write for each pause, stop or save, and these are not counted together. With 0 there none is copied, with or without a run. So if you want to look first, set it to 0, turn on "Sync resume positions" and do a dry run.

With the setting on, the first run can take a while. Each position written to Plex takes at least a second, because the plugin reads the item back to check that Plex saved it.

What is copied:

- Items in the libraries you selected that neither side counts as watched and that have no play in Plex's history. For a paired user, their own Shoko user and their own history count.
- Positions of 60 seconds or more, and below Plex's played threshold. Two positions less than 5 seconds apart count as the same.
- Items with exactly one Shoko file that no other Plex item uses. If Plex shows a file as two episodes, for example, both are left out: each has its own position in Plex, and Shoko has only one for the file. A file that Plex shows as one episode is copied, also when AniDB counts it as several.
- A position that a player saved in Shoko with a duration of its own is left alone, because it belongs to another timeline.
- To Plex, only a position before the first credits marker, because Plex can count an item as played from there on.

Nothing is written for a film of a movie library that is [not confirmed](movie-libraries.md#a-movie-library-you-ticked-in-rc8-or-older), or to a Plex item while it is being played. Copying a position does not mark anything watched, change a watch date or send anything to AniDB.

## Paired users

If you paired [other Plex users](other-plex-users.md#other-plex-users), their positions are copied too, each to their own Shoko user:

- Only from Plex to Shoko, and only through the Plex webhook. Full runs don't copy them, because the owner's token doesn't show their positions. If a webhook gets lost, that position is not copied.
- The position replaces the one in Shoko, also when it is an earlier one, because people go back.
- It is dropped when something other than this plugin saved Shoko's data for that file and user less than 2 minutes before the webhook arrived, or after it.

This has not been tried on a live server yet: that the webhook for a paired user carries that person's position and account id is not confirmed.

## When both sides have a position

This is about the Plex owner. The plugin remembers the position it last saw on each side, for the Plex server and the Shoko user in its settings, and the side that changed since then is copied to the other. If you reset one side to the start and the other hasn't changed since, nothing is copied and the other side keeps its position. When both changed, the rule below decides, and a reset that wins copies nothing.

When both changed, or on a first look that finds two different positions, the newer one is copied if it is certain which one that is:

- Plex wins if you last played the item there at least 2 minutes after Shoko last saved its data for the file and, if the plugin saw the position in Shoko change, at least 2 minutes after that too.
- Shoko wins only if the plugin saw its position change. That change, and Shoko's last save for the file, must both be at least 2 minutes after you last played the item in Plex.

The plugin sees a change when a player saves a position in Shoko that differs from an earlier save. It knows only the saves since Shoko started, and only those made while the setting is on, so the first save of a file does not count. Shoko's own time is not enough, because a new subtitle or audio choice moves it too.

In every other case it is a conflict, `position_conflict`, and neither side is changed. Play the item again in either place and that position is copied.

Because the plugin only compares what it sees each time it looks, an older position can come back in rare cases: when a side moves by less than 5 seconds from the remembered position, or when it moves and is reset between two looks. A conflict that could not be stored can end the same way.

The times come from two machines. If the clocks of Plex and Shoko differ by more than 2 minutes, the wrong side can count as newer when both changed, so keep both clocks right.

## Where you see them

Copies made without a run are in no report. The "Resume positions" panel on the Status page shows them:

- The owner's last 10 copies and conflicts, with or without a run, and the number of open conflicts.
- Under "Paired users", the last 10 copies for paired users, also those that failed. This list is kept in memory only and is empty after a restart of Shoko.
- A warning when you have paired users but no webhook token, because their positions then don't arrive.

A conflict stops counting once an apply run over your whole library finds that the item has been watched or played, no longer pairs one Plex item with one Shoko file, has a position with a duration of its own in Shoko, or is gone from the selected libraries.

In the reports of full runs the owner's positions have the rule `R5`. Two reasons stand for rows of their own:

- `position_conflict`: the two positions differ and neither is certainly newer. It stays until you play the item again. The detail shows both positions.
- `positions_unreadable`: Shoko's positions could not be read, so the run copied none. The detail shows the error.

Other rows are copies. The detail shows both positions. A copy that was only planned has the status `dry_run`, and one over "Max writes per run" has `capped`. When a copy was skipped or failed, the detail starts with the reason or the error:

- `position_playing`: the item was being played in Plex.
- `position_in_credits`: the position is at or past the first credits marker, or Plex's answer didn't say where that marker starts. It is not copied to Plex.
- `position_changed`: one side moved between planning and writing.
- `position_not_saved`: Plex accepted the write but still showed the old position. After two writes in a row that Plex didn't save, the run writes no more positions to Plex.
- `position_plex_unknown`: Plex didn't say what was playing, or stopped answering. A single failed read shows its error instead.

The next full apply run tries these copies again, and so does the next pause or stop of the item in Plex. A save in Shoko does so only with a new position, at least 5 seconds away from the last one. A `position_in_credits` row comes back in every full apply run until you play the item on or finish it.
