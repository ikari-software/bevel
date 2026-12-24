# AGENTS.md

Start here, whatever agent you are — this repo's guidance applies to all of you, not just Claude.

- **Navigation first:** [`CODEMAP.md`](CODEMAP.md) — where the code lives and what owns what (process
  roles, theming, settings, IPC, the native helper). Read it before you grep; it records the things
  search can't see (ownership boundaries, sibling disambiguation, not-this trails, key symbols).
- **Code-map format + index:** [`docs/code-maps/FORMAT.md`](docs/code-maps/FORMAT.md) and
  [`docs/code-maps/INVENTORY.md`](docs/code-maps/INVENTORY.md). Add a package-level `CODEMAP.md` when a
  package earns one, and keep the inventory in sync.
- **Full project conventions** — build/test, architecture rules (e.g. `Bevel.Core` must not reference
  Avalonia; never block the UI thread), and task tracking — live in [`CLAUDE.md`](CLAUDE.md). Read it.

Quick reference: build `dotnet build Bevel.sln -clp:ErrorsOnly` · test `dotnet test Bevel.sln` · safe
dev run `dotnet run --project src/Bevel.App -- --pal=fake`. macOS/BSD shell syntax. Task tracking is
`bd` (beads) — not TodoWrite or markdown TODO lists (`bd prime` for context).

## Mistakes to avoid

An audit in December 2026 found 248 problems. Most were one of these.

- **"Not Windows" is not macOS.** Give Windows, macOS and Linux each their own branch. Hide a control where
  its feature does not work. Name things as that system does: take the file browser's name from
  `IFileOpener.FileBrowserName`, shortcuts from `CommandKey`, and paths on screen from `FilerPaths.Native`.
- **Tell the user when an action fails.** An empty `catch` or a log line is not enough for something the user
  clicked. Never show success, or keep a box ticked, before the system has accepted the change.
- **Protect the user's files.** Do not follow links when moving or deleting. Never leave a half-written file
  under the final name. Ask before anything that cannot be undone. Cancel must stop the work.
- **Late answers.** After an `await`, check that the window, folder or search is still the one that asked.
- **Settings.** One control saves one setting. Cancel also undoes what was applied live.
- **Every control** works by keyboard, has a name for screen readers, and takes its colours and font from
  theme tokens. Look at it in all four themes and in high contrast.
- **No dead ends.** Do not ship a menu item, link or button whose feature does not exist yet.
- **Paths.** Test with `/`, `C:\`, a network share, and a name with odd characters. On Linux all users share
  `/tmp`: use `UserRuntimeDir` and `CrashLog.TraceDir`.
- **Run every command that you put in a README or guide.**
- **Passing tests on one system prove little about the others.** Headless tests have no window manager, focus
  or real clicks, so also start the app. On Windows, Podman with the .NET SDK image, Xvfb and openbox runs the
  Linux build. Say plainly what you did not run.
