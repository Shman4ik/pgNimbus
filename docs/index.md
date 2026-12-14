# pgNimbus documentation

pgNimbus is a fast, open-source PostgreSQL client that talks to your database
and nothing else. It is on screen in about half a second on Windows and 0.2 s on
Linux, streams results while the query runs, and sends no telemetry.

These pages cover how to use it. For why it exists and the benchmark numbers,
see the [README on GitHub](https://github.com/Shman4ik/pgNimbus); for what may
come next, the [roadmap](https://github.com/Shman4ik/pgNimbus/blob/main/ROADMAP.md).

<div class="grid cards" markdown>

- **[Installation](getting-started/installation.md)**

    Microsoft Store, WinGet, a portable `.zip`, `.dmg`, AppImage, `.deb`, `.tar.gz`, and how to
    verify a download you didn't get from the Store.

- **[Connecting to a database](getting-started/connecting.md)**

    Paste any connection string, save profiles, colour-code production, tunnel
    over SSH, and open several servers side by side.

- **[SQL editor](guide/editor.md)**

    Schema-aware completion, FK-aware `JOIN` suggestions, formatting, scripts,
    tabs, and file handling.

- **[Results grid](guide/results.md)**

    Browsing, inline editing, safe mode, following foreign keys, the cell
    inspector, and import/export.

- **[Query plans](guide/explain.md)**

    `EXPLAIN` and `EXPLAIN ANALYZE` as a heat-mapped tree with plain-language
    warnings, pasting a plan from somewhere else, and comparing two plans in
    Query Lab.

- **[Monitoring](guide/monitoring.md)**

    Server activity, the who-blocks-whom lock tree, the database overview, slow
    queries, and the `LISTEN`/`NOTIFY` monitor.

- **[Backup and restore](guide/backup.md)**

    Back up a database, a schema or a table with PostgreSQL's own `pg_dump`, and
    restore an archive into a new database or the current one.

</div>

## Two things worth learning first

The command palette. <kbd>Ctrl</kbd>+<kbd>K</kbd> (or <kbd>Ctrl</kbd>+<kbd>P</kbd>)
fuzzy-searches every table, saved query, and action in the app. Most features
have no toolbar button on purpose, so the palette is where they live. Each row
shows its keyboard shortcut, which is how you stop needing the palette for the
things you do often.

The cheat sheet. <kbd>F1</kbd> lists every shortcut, grouped by area. The same
list is published here as the
[keyboard shortcut reference](reference/keyboard-shortcuts.md). Both come from
one catalog in the source, so neither can drift from what the app does.

## Conventions in these pages

Shortcuts are written with <kbd>Ctrl</kbd>. On macOS, <kbd>Cmd</kbd> takes its
place automatically, and you can force either scheme in Settings, under Shortcut
modifier on the General tab. The one exception is autocomplete, which stays on
<kbd>Ctrl</kbd>+<kbd>Space</kbd> everywhere, because
<kbd>Cmd</kbd>+<kbd>Space</kbd> is Spotlight on macOS.

## Interface language

pgNimbus speaks English, Russian, Simplified Chinese, German, French and
Spanish. On first launch it follows the operating system's language when it
has that language, and English otherwise. To change it, use the language button
at the right end of the connection window's bar, or **Language** in Settings, on
the General tab. The new language takes over at once, with no restart.

Only the app's own text changes: menus, dialogs and messages. SQL keywords,
messages from the server and your data stay as they are, and a string that has
no translation yet shows in English.
