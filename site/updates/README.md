# Update feed (static)

Velopack's real feed is the **GitHub Release assets** (`UPD-01` / `bevel-ym0`). Set
`updateFeedUrl` to the repository:

```
https://github.com/ikari-software/bevel
```

`VelopackUpdateSource` maps a `github.com` URL to Velopack's `GithubSource`, which reads
`releases.<channel>.json` from the latest release and downloads the `.nupkg` assets from that release.

The core checks every 30 minutes by default. Set `updateCheckIntervalMinutes` to a value
from 30 to 10080, or set `updateFeedUrl` to an empty string to disable checks.
Only a newer full package that Velopack has downloaded and verified appears in Start.

`https://bevel.run/updates` mirrors the same `releases.<channel>.json` files for visibility. It is
**not** a usable download source on its own: the JSON stores only `FileName`, so a web source would
look for the `.nupkg` next to the JSON on Deno Deploy, where the packages are deliberately not
hosted.

| Channel | File |
|---|---|
| Windows x64 stable | `releases.win-x64-stable.json` |
| macOS arm64 stable | `releases.osx-arm64-stable.json` |
| Linux x64 stable | `releases.linux-x64-stable.json` |

The release workflow copies the JSON that `vpk pack` produced into this directory, commits it to
`main`, and dispatches the site deploy. `--channel` is set in
`packaging/{windows,macos,linux}/velopack.sh` / `make-velopack.sh`; changing a channel name here
without changing the packer (or vice versa) means installed clients look for a file that does not
exist.
