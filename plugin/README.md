# Agent-Grasshopper Plugin

This directory contains the C# source for the Agent-Grasshopper Grasshopper plugin (`AgentGrasshopper.gha`).

## Files

```
plugin/
├── AgentGrasshopper.csproj       # .NET 7 project file, builds to .gha
├── AssemblyInfo.cs               # GH_AssemblyInfo subclass (icon, name, server start)
├── AgentGrasshopperServer.cs     # The TCP server — 135+ command switch (~9000 lines)
├── BridgeStatusIndicator.cs      # The one visible component (canvas indicator light)
└── assets/
    ├── icon.png                  # 32x32 embedded icon (Phosphor bird, MIT)
    ├── icon.ico                  # multi-resolution .ico (Windows)
    ├── icon-source.svg           # Phosphor bird SVG source
    ├── icon-256.png              # HD preview
    ├── icon-preview.png          # on dark canvas preview
    ├── postprocess_icon.py       # regenerate icon.png and icon.ico from icon-source.svg
    └── ICON_GUIDE.md             # icon design notes
```

## Build

```bash
cd plugin
dotnet build -c Release
# → bin/Release/net7.0/AgentGrasshopper.gha
```

Requires:
- .NET SDK 7.0
- Rhino 8 + Grasshopper 8 (for the `Grasshopper` NuGet package; restored automatically)

## Deploy

```bash
cd ..
python skills/agent-grasshopper/scripts/deploy_plugin.py
# or with --force / --gha /path/to/AgentGrasshopper.gha
```

The script copies the `.gha` to:
```
~/Library/Application Support/McNeel/Rhinoceros/8.0/Plug-ins/Grasshopper (b45a29b1-4343-4035-989e-044e8580d9cf)/Libraries/AgentGrasshopper.gha
```

Then **fully quit and restart Rhino** — Grasshopper does not hot-reload `.gha` files.

## Namespaces and identifiers

| Identifier | Value |
|------------|-------|
| Root namespace | `AgentGrasshopper` |
| Assembly name | `AgentGrasshopper` |
| Server class | `AgentGrasshopper.AgentGrasshopperServer` |
| Visible component | `AgentGrasshopper.BridgeStatusIndicator` (display name "Bridge Status") |
| Embedded icon resource | `AgentGrasshopper.assets.icon.png` |
| Server TCP port | `18792` (loopback only) |
| Log file | `~/Desktop/agent_grasshopper_server.log` |

## Architecture in one paragraph

`AssemblyInfo.cs` registers a `GH_AssemblyInfo` subclass whose static constructor instantiates `AgentGrasshopperServer` and calls `.Start()`. The server opens a `TcpListener` on `127.0.0.1:18792`, accepts connections in a background thread, reads JSON requests terminated by `\n`, dispatches each `action` to a `switch` case in `AgentGrasshopperServer.cs`, and writes the JSON response back. Commands are queued to the GH UI thread via `RhinoApp.InvokeOnUiThread` (with a `Task.Run + Wait(timeout)` fallback that works on macOS where `InvokeOnUiThread` is unreliable).
