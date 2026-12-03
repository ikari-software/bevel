# Update feed (static)

Canonical base URL for Velopack (`UPD-01` / `bevel-ym0`):

```
https://bevel.run/updates
```

`updateFeedUrl` points at that directory. Velopack requests `releases.<channel>.json` next to the
`.nupkg` assets; the channel names are per OS/RID/feature:

| Channel | File |
|---|---|
| Windows x64 stable | `releases.win-x64-stable.json` |
| macOS arm64 stable | `releases.osx-arm64-stable.json` |
| Linux x64 stable | `releases.linux-x64-stable.json` |

The release workflow copies the JSON that `vpk pack` produced into this directory, commits it to
`main`, and dispatches the site deploy. The JSON points at the GitHub Release assets, so the `.nupkg`
files themselves are never hosted on Deno Deploy. Stub files keep the URL live (an empty `Assets`
list) between the first release and the first update.

`--channel` is set in `packaging/{windows,macos,linux}/velopack.sh` / `make-velopack.sh`; changing a
channel name here without changing the packer (or vice versa) means installed clients look for a
file that does not exist.