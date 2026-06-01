# Agent-Grasshopper

[English](README.md) · [简体中文](README.zh-CN.md)

> Open-source bridge that lets any AI Agent drive **Rhino 8 / Grasshopper 8** via a simple JSON-over-TCP protocol on `127.0.0.1:18792`.

```
┌──────────────┐   JSON over TCP   ┌────────────────────┐
│ AI Agent     │ ───────────────► │ AgentGrasshopper   │ ─► Rhino 8 / GH 8
│ (your stack) │   :18792         │ .gha (this repo)   │
└──────────────┘                  └────────────────────┘
```

Agent-Grasshopper is **not** a regular Grasshopper plugin you'd drag components from. It's a **headless TCP bridge** that exposes ~135 commands for reading and manipulating the Grasshopper canvas. The only visible component (`Bridge Status`) is a tiny status indicator you can optionally place on the canvas to confirm the bridge is alive.

- **License**: MIT
- **Platform**: macOS 12+ with Rhino 8 and Grasshopper 8
- **Runtime**: Python 3.9+ (client) · .NET 7 (plugin build)

> ⚠️ **Required third-party software**
>
> Agent-Grasshopper is a thin plugin wrapper. You must hold a **valid, paid Rhino 8 license** before you can use this project. This repo does **not** bundle, redistribute, host, or pirate Rhino or Grasshopper — obtain them yourself from [McNeel](https://www.rhino3d.com/). The compiled `.gha` will not function without a real Rhino 8 install. See [`NOTICE`](NOTICE) for the full disclaimer.

---

## What is this

A Grasshopper plugin (`AgentGrasshopper.gha`) that starts a `TcpListener` on `127.0.0.1:18792` as soon as Grasshopper loads it. A Python client (`agent_grasshopper_client.py`) speaks a tiny JSON-RPC-like protocol to that listener, and the server translates each request into the corresponding Grasshopper / RhinoCommon API calls.

Result: an AI Agent can add, move, delete, group, hide, disable, wire, unwire, parametrize, and query any component on the canvas; inspect runtime topology, data trees, slider ranges, ports, errors; trigger solution runs, save/load `.gh` files, bake geometry to Rhino; subscribe to live canvas events — all from a Python `client.<method>()` call.

The plugin registers exactly **one** visible component — `Bridge Status` — a tiny indicator light. Everything else is invisible to the GH panel: the plugin looks like a background service, because that is what it is.

## Who is this for

| Role | Use case |
|------|----------|
| **Agent developers** | Make any Agent (opencode, Claude Code, custom) drive GH to automate canvas construction. |
| **Parametric modelers** | Describe a model in natural language; the Agent builds a real `.gh` file you can keep tweaking by hand. |
| **GH tutorial authors** | Build topology by describing it conversationally, then save the resulting `.gh`. |
| **Tool integrators** | Glue GH into your own pipeline without writing a custom plugin per use case. |

Not a fit if you need Windows-GH behavior (this is tested on macOS 8.x only), or if you want to drag components with your mouse (this is for Agents).

## How to use this project

The whole project is built around a single idea: **clone it, point your Agent at the skill, and start talking to it about the model you want.**

### 1. Get the code

```bash
git clone https://github.com/jingringbell/Agent-Grasshopper.git
cd Agent-Grasshopper
```

### 2. Give the skill to your Agent

> **The skill is the API for the Agent.** Everything the Agent needs to drive Grasshopper — the install procedure, the protocol, the 135 commands, the 4-step workflow, the planning template, the troubleshooting recipes — lives in `skills/agent-grasshopper/`. Once the Agent has read it, it can install the plugin, start Rhino, and build models on its own.

**opencode**:
```bash
mkdir -p ~/.config/opencode/skills
ln -s "$(pwd)/skills/agent-grasshopper" ~/.config/opencode/skills/agent-grasshopper
```

**Claude Code**:
```bash
mkdir -p .claude/skills
cp -r skills/agent-grasshopper .claude/skills/
```

**Anything else**: copy `skills/agent-grasshopper/` to wherever your Agent reads skills. The skill is a plain directory with a `SKILL.md` (YAML frontmatter) + `references/` + `scripts/` + `examples/` — no build step.

### 3. Tell the Agent what you want

Just describe the model in plain language. The Agent will:
1. **Read `SKILL.md`** → figure out that the plugin needs to be built & deployed (first time only)
2. **Run the install + start + verify** → see `SKILL.md §1 First-run setup`
3. **Plan the topology** → 4-step workflow in `SKILL.md §5` and `references/workflow.md`
4. **Build it on the canvas** → calls `client.add_component(...)`, `client.add_wire(...)`, `client.batch(...)`
5. **Verify** → `client.get_canvas()`, `client.get_param_value()`

You can keep tweaking the sliders in the GH UI afterwards — every variable number lives in a Number Slider, not hardcoded.

> 💡 **If you prefer to install manually** (or want the build/deploy commands spelled out for a human):
> read [`skills/agent-grasshopper/references/install.md`](skills/agent-grasshopper/references/install.md) — it covers compile, deploy, verify, upgrade, dev workflow, and uninstall.

## Architecture (concept at a glance)

The project intentionally has just **two moving parts**:

```
┌────────────────────┐    JSON over TCP :18792    ┌─────────────────────────┐
│      Agent         │ ──────────────────────────►│  AgentGrasshopper       │
│ (any LLM / any     │                            │  plugin (.gha)          │
│  framework)        │ ◄───────────────────────── │  · TCP server on :18792 │
│                    │     result / event         │  · maps JSON → GH API   │
│ · plan topology    │                            │  · runs inside GH       │
│ · call commands    │                            └────────────┬────────────┘
│ · verify outputs   │                                         │
└────────────────────┘                                         ▼
                                                   Rhino 8 / Grasshopper 8
                                                   (the canvas you see)
```

That's it. No separate knowledge base server, no message queue, no orchestrator.

- **Agent = the brain.** Plans the topology from its own accumulated modeling experience, then calls commands on the bridge. Verifies the result via `get_canvas` / `get_param_value` / `get_runtime_messages`. The Agent is the only thing that "thinks" in this loop.
- **Plugin = the hands.** A pure executor. Listens on `127.0.0.1:18792`, parses JSON, dispatches to the corresponding Grasshopper / RhinoCommon API call, returns the result. The plugin never decides anything on its own.

The Agent discovers component port information by calling `list_ports(id)` against a freshly added component, and by using `debug_reflect` / `debug_search_types` / `debug_ctors` for unfamiliar GH APIs. There is no static knowledge base shipped with this project — what the Agent "knows" about Grasshopper lives in the Agent itself, across sessions.

## Repository layout

```
agent-grasshopper/
├── README.md                              ← this file (human-facing)
├── LICENSE                                ← MIT
├── NOTICE                                 ← third-party attribution (Phosphor, McNeel, .NET)
├── package.json                           ← repo metadata
├── .gitignore
│
├── plugin/                                ── the .gha plugin
│   ├── AgentGrasshopper.csproj
│   ├── AssemblyInfo.cs                    (static ctor starts the TCP server)
│   ├── AgentGrasshopperServer.cs          (~9000 lines, the 135-command switch)
│   ├── BridgeStatusIndicator.cs           (the only visible component)
│   └── assets/                            (icon + ICON_GUIDE.md)
│
├── skills/agent-grasshopper/              ── the Agent skill (read this, Agent)
│   ├── SKILL.md                           (entry point: first-run setup + core principles + references map)
│   ├── references/
│   │   ├── install.md                     (compile / deploy / verify / upgrade)
│   │   ├── launch.md                      (start / restart / AppleScript / port conflicts)
│   │   ├── workflow.md                    (4-step procedure: 定级 → 规划 → 搭建 → 验证)
│   │   ├── best-practices.md              (core values, A/B/C/D, R1~R4, planning template, Range/Rotate, GH 8 port quirks)
│   │   ├── commands.md                    (135+ command reference)
│   │   ├── protocol.md                    (JSON over TCP spec)
│   │   ├── gh8-mac-pitfalls.md            (Mac-specific gotchas)
│   │   └── troubleshooting.md             (error → fix)
│   ├── scripts/
│   │   ├── agent_grasshopper_client.py    (the Python client, ~1150 lines)
│   │   ├── deploy_plugin.py               (copy .gha to Plug-ins/)
│   │   ├── launch_with_check.py           (one-shot start + verify)
│   │   ├── restart_rhino.py               (low-level restart helper)
│   │   └── session_helper.py              (optional dev log helper)
│   └── examples/
│       └── workflow_demo.md               (16-square ring frame, end-to-end)
│
└── tests/
    └── test_commands.py                   (12-category command smoke test)
```

> **For humans**: read this README + `skills/agent-grasshopper/SKILL.md` (the entry point the Agent will read).
>
> **For Agents**: start with `SKILL.md`, then follow its references map.

## Project name vs. internal namespaces

| Where | What it looks like |
|-------|--------------------|
| Project name (display, README, GitHub) | `Agent-Grasshopper` (with hyphen) |
| C# namespace, assembly name, `.gha` file | `AgentGrasshopper` (no hyphen; C# identifiers) |
| Python client class | `AgentGrasshopperClient` |
| The one visible component | `Bridge Status` (short name `Agent`, category `AgentGrasshopper`) |
| TCP port | `127.0.0.1:18792` (unchanged for compatibility) |
| Agent skill directory | `agent-grasshopper/` (with hyphen, matches the skill's `name:` field) |

## The 135+ command surface

| Category | Count | What it does |
|----------|:----:|--------------|
| **CORE** | 22 | Document lifecycle, solution control, event subscription, batch |
| **CRUD** | 21 | Add / find / move / delete / duplicate / search components |
| **DATA** | 26 | Parameters, sliders, data trees, panels, scripts, graph mappers |
| **SELECT** | 11 | Select / deselect / filter / count selection |
| **WIRE** | 7 | Add / delete / inspect wires |
| **EDIT** | 26 | Enable / disable / undo / group / align / distribute / hide |
| **VIEW** | 11 | Zoom / pan / viewport / export / invalidate |
| **CLUSTER** | 7 | Cluster CRUD + introspection |
| **PREVIEW** | 9 | Preview color / mode / force / state |
| **SETTINGS** | 5 | GH settings + folders + component server info |
| **BAKE** | 3 | Bake to Rhino + doc association |
| **DEBUG** | 4 | Reflection, type search, ctor discovery |

> The `commands.md` reference (inside the skill) is the source of truth for individual command signatures.

## Optional: bootstrap the Agent's modeling experience

The skill in this repo ships with **zero** pre-built modeling knowledge — every planning decision, every component choice, every ratio comes from the Agent itself. By default the Agent's "modeling experience" lives in the Agent's own memory across sessions.

To make your Agent smarter over time, mount an **external knowledge base** alongside this skill and let the Agent write / consult notes between sessions. A typical setup:

1. Point the Agent at a directory of Markdown notes (e.g. `~/agent-notes/`).
2. After each modeling session, have the Agent write a short note: *"for `梅瓶`, I used Profile Curve + Revolve with these ratios…"*
3. Next time a similar task comes up, the Agent consults its own notes first.

**Recommended tool**: **LLM Wiki** — a lightweight, self-hosted wiki engine designed for exactly this use case (an Agent writing structured notes and querying them later). It is one of several suitable options; any Markdown-backed KB that the Agent can read and write works equally well. The skill in this repo does not depend on any specific KB tool, and works fine without one — this section is purely a productivity suggestion.

> 💡 **One suggested structure for the LLM Wiki**: organize the Agent's notes by **scenario** (场景), not by individual component. LLM Wiki's `entities/` layer can hold per-**battery** (single GH component) knowledge — ports, types, quirks — while the `concepts/` layer holds per-**scenario** "battery groups" (固定组合) like "渐变缩放 = `Range` + `Graph Mapper` + target" or "绕 Y 轴旋转 = `XZ Plane` + `Rotate`". The Agent then **recognizes the scenario first, then locks the battery group**, instead of re-deriving the topology from scratch every time.

## Disclaimers and licensing

- **This project is licensed under the MIT License** — see [`LICENSE`](LICENSE).
- **Rhino 8 and Grasshopper 8 are commercial products of Robert McNeel & Associates**. You are responsible for obtaining a valid, paid license from McNeel (https://www.rhino3d.com/) before using this plugin. The compiled `.gha` will not load on an unlicensed Rhino installation. This repo does not bundle, redistribute, or pirate Rhino or Grasshopper.
- **The plugin is built against the McNeel Grasshopper SDK and RhinoCommon**; only the public .NET assembly references are used at build time. See `NOTICE` for full attribution.
- **The default icon is derived from [Phosphor Icons](https://phosphoricons.com/)** (MIT). See `NOTICE` and `plugin/assets/ICON_GUIDE.md`.
- **This repo includes no knowledge base, no static GH component reference, and no wiki**. The Agent's modeling experience is whatever the Agent itself has learned.
