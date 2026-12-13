# LingServe

Run many Ling, Flask and static sites side by side, watch their traffic, console output and events, freeze each site's
app image and rewind its data.

| Part | Folder | Runs on |
|---|---|---|
| Control panel (written in Ling) | `ling/` | Windows, Linux, macOS (Intel and Apple Silicon), Linux ARM64 / Raspberry Pi 5 |
| Engine that supervises the sites (.NET 8) | `engine/` | Windows only |
| Tray icon (.NET 8, WinForms) | `tray/` | Windows only |

The panel builds for every platform above, but the engine is Windows only, so supervising sites needs Windows.

## Build on Windows

```
dotnet build engine/LingServe.Engine.csproj -c Release -o bin
dotnet build tray/LingServe.Tray.csproj -c Release -o bin
run.bat
```

`run.bat` uses the `ling` toolchain from a sibling `ling` folder or from `PATH`.

`docs/PROTOCOL.md` describes how the panel and the engine talk.

License: Apache-2.0 OR MIT
