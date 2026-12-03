# Brand assets

| File | What it is |
|---|---|
| `bevel-mark.svg` | The canonical 100-unit glass-cube mark (mirrors `src/Bevel.UI/BevelMark.cs`). |
| `bevel.icns` | Generated macOS app icon: the mark centred on the blue squircle plate. Committed. |
| `bevel.ico` | Generated Windows app icon: 32/64/128/256 PNG entries packed from `bevel.icns`. Committed. |
| `bevel-icon.svg` | Composed 1024px tile variant kept for design reference; packaging uses the mark above. |
| `generate-icons.sh` | Regenerates `bevel.icns` (when rsvg-convert + magick + iconutil exist) and `bevel.ico` (from the ICNS PNG entries). |

Regenerate after changing the mark:

```bash
./branding/generate-icons.sh
```

The `.icns` step needs macOS tools; the `.ico` step works anywhere with Python. Both generated
files are committed because the release jobs do not run the icon toolchain.
