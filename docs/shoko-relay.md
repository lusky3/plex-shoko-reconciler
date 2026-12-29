# Running alongside Shoko Relay

[Shoko Relay](https://github.com/natyusha/ShokoRelay) is another Shoko plugin. It gives Plex its metadata from Shoko and has a watched sync of its own. This section is based on the source code of both (Relay 1.1.0); the two have not been tested together.

You don't need Relay for this plugin. This one works with TV and movie libraries that use any Plex agent, because it finds the Shoko file by its path.

Relay libraries are the exception: this plugin can't sync them. Relay has Plex scan a folder of links named `!ShokoRelayVFS`, and Shoko doesn't know the files by those paths. If you select such a library, its episodes are reported as `no_shoko_match` (films as `film_not_in_shoko`) and nothing is written for them. A path map entry doesn't help, because the file names differ too.

If you use both, give each plugin its own libraries:

- In this plugin, select only the libraries that don't use Relay.
- Let Relay sync its own libraries. Its sync leaves other libraries alone unless you fill in its "Temporary Library Filter", so don't enter a library there that this plugin syncs.

Watches then meet in Shoko. A play that this plugin saves can reach a Relay library with Relay's sync from Shoko to Plex, which you start by hand. A play in a Relay library is saved to Shoko by Relay, and this plugin marks the episode played in your other library once the AniDB MyList has it as watched. That last step is for the Plex owner only, and only for an episode never played there.

If you turn on [Sync resume positions](resume-positions.md#resume-positions), Relay's "Include Progress" should not cover the same library, so that only one plugin copies its positions.

Two things to know when both save watches for the same Shoko user:

- This plugin never replaces a watch date that a file already has in Shoko. Relay can: with its "Ignore Rewatches" setting off, its webhook saves the date of a new play over the old one. Turn that setting on to keep the first date.
- Both can use a Plex webhook at the same time. Plex accepts several webhook addresses, and each plugin has its own.
