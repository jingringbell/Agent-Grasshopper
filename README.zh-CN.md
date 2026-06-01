[English](README.md) · [简体中文](README.zh-CN.md)

# Agent-Grasshopper

> 一个开源的桥接层，让任何 AI Agent 通过 `127.0.0.1:18792` 上的 JSON-over-TCP 协议驱动 **Rhino 8 / Grasshopper 8**。

```
┌──────────────┐   JSON over TCP   ┌────────────────────┐
│ AI Agent     │ ───────────────► │ AgentGrasshopper   │ ─► Rhino 8 / GH 8
│ (你的框架)   │   :18792         │ .gha（本仓库）     │
└──────────────┘                  └────────────────────┘
```

Agent-Grasshopper **不是**一个普通的、你用鼠标拖组件的 Grasshopper 插件。它是一个**后台 TCP 桥接**，对外暴露约 135 条命令，用来读写 Grasshopper 画布。唯一可见的组件（`Bridge Status`）是一个小巧的状态指示灯，你可以选择性地放在画布上，用来确认桥接是否存活。

- **许可证**：MIT
- **平台**：macOS 12+，需要 Rhino 8 + Grasshopper 8
- **运行时**：Python 3.9+（客户端）· .NET 7（插件编译）

> ⚠️ **第三方软件依赖**
>
> Agent-Grasshopper 是一个轻量插件包装。你必须先持有**正版付费的 Rhino 8 许可证**才能使用本项目。本仓库**不**捆绑、不再分发、不托管、不盗版 Rhino 或 Grasshopper —— 请自行从 [McNeel](https://www.rhino3d.com/) 获取。编译出的 `.gha` 没有正版 Rhino 8 安装将无法运行。完整免责声明见 [`NOTICE`](NOTICE)。

---

## 这是什么

一个 Grasshopper 插件（`AgentGrasshopper.gha`），一旦被 Grasshopper 加载，就会在 `127.0.0.1:18792` 上启动一个 `TcpListener`。一个 Python 客户端（`agent_grasshopper_client.py`）通过一个轻量的类 JSON-RPC 协议跟这个监听器通信，服务器把每个请求转译成对应的 Grasshopper / RhinoCommon API 调用。

结果就是：AI Agent 可以添加、移动、删除、分组、隐藏、禁用、启用、连线、断开连线、参数化、查询画布上的任何组件；查看运行时拓扑、数据树、滑块范围、端口、错误；触发求解、加载 / 保存 `.gh` 文件、把几何烤到 Rhino；订阅画布的实时事件 —— 全部通过 Python 的 `client.<method>()` 调用完成。

插件**只**注册**一个**可见组件 —— `Bridge Status`，一个微小的指示灯。其它一切对 GH 面板都不可见：插件看起来像一个后台服务，因为它本身就是后台服务。

## 适用人群

| 角色 | 用途 |
|------|------|
| **Agent 开发者** | 让任何 Agent（opencode、Claude Code、自研）驱动 GH，自动搭建画布。 |
| **参数化建模师** | 用自然语言描述模型；Agent 产出真实 `.gh` 文件，你后续可以手动继续调。 |
| **GH 教程作者** | 用对话方式生成拓扑，保存为 `.gh` 文件。 |
| **工具集成者** | 把 GH 接入你自己的流水线，而不用每种场景都写一个自定义插件。 |

不适合：需要 Windows 版 GH 行为（这个项目仅在 macOS 8.x 上验证），或者想用鼠标拖组件的人（这个是给 Agent 用的）。

## 怎么用

整个项目围绕一个核心理念：**克隆下来，把 skill 喂给你的 Agent，然后开始跟它聊你想要的模型。**

### 1. 拿到代码

```bash
git clone https://github.com/jingringbell/Agent-Grasshopper.git
cd Agent-Grasshopper
```

### 2. 把 skill 喂给你的 Agent

> **skill 是给 Agent 的 API。** Agent 驱动 Grasshopper 需要的一切 —— 安装流程、协议、135 条命令、4 步工作流、规划模板、错误排查 —— 都在 `skills/agent-grasshopper/` 里。Agent 一旦读完，就能自己装插件、起 Rhino、开始建模。

**opencode**：
```bash
mkdir -p ~/.config/opencode/skills
ln -s "$(pwd)/skills/agent-grasshopper" ~/.config/opencode/skills/agent-grasshopper
```

**Claude Code**：
```bash
mkdir -p .claude/skills
cp -r skills/agent-grasshopper .claude/skills/
```

**其它 Agent**：把 `skills/agent-grasshopper/` 复制到你 Agent 读取 skill 的目录即可。skill 是一个普通目录，含 `SKILL.md`（YAML frontmatter）+ `references/` + `scripts/` + `examples/`，无需构建。

### 3. 跟 Agent 说你要什么

用日常语言描述模型即可。Agent 会：
1. **读 `SKILL.md`** → 知道插件需要先编译、部署（仅首次）
2. **执行安装 + 启动 + 验证** → 见 `SKILL.md §1 First-run setup`
3. **规划拓扑** → 见 `SKILL.md §5` 和 `references/workflow.md` 的 4 步工作流
4. **在画布上搭出来** → 调用 `client.add_component(...)`、`client.add_wire(...)`、`client.batch(...)`
5. **验证** → `client.get_canvas()`、`client.get_param_value()`

搭好之后你可以继续在 GH UI 里拖滑块 —— 任何可变数值都在 Number Slider 里，不是硬编码的。

> 💡 **如果想自己手动装**（或者想看到给人看的编译 / 部署步骤）：
> 看 [`skills/agent-grasshopper/references/install.md`](skills/agent-grasshopper/references/install.md) —— 涵盖编译、部署、验证、升级、开发流程、卸载。

## 架构（一图速览）

项目刻意只保留**两个活动组件**：

```
┌────────────────────┐    JSON over TCP :18792    ┌─────────────────────────┐
│      Agent         │ ──────────────────────────►│  AgentGrasshopper       │
│（任何 LLM /        │                            │  插件 (.gha)            │
│ 任何框架）         │ ◄───────────────────────── │  · TCP server on :18792 │
│                    │     结果 / 事件            │  · JSON → GH API 映射   │
│ · 规划拓扑         │                            │  · 在 GH 内运行         │
│ · 调用命令         │                            └────────────┬────────────┘
│ · 验证输出         │                                         │
└────────────────────┘                                         ▼
                                                  Rhino 8 / Grasshopper 8
                                                  （你看到的画布）
```

就这样。没有独立知识库服务器，没有消息队列，没有编排器。

- **Agent = 大脑。** 凭自己积累的建模经验规划拓扑，然后调用桥接命令。通过 `get_canvas` / `get_param_value` / `get_runtime_messages` 验证结果。Agent 是这个循环里唯一"会思考"的东西。
- **Plugin = 双手。** 纯执行器。监听 `127.0.0.1:18792`，解析 JSON，分派到对应的 Grasshopper / RhinoCommon API 调用，返回结果。插件自身不做任何决策。

Agent 通过对新加的组件调用 `list_ports(id)` 来发现组件的端口信息；对不熟悉的 GH API 用 `debug_reflect` / `debug_search_types` / `debug_ctors`。本项目不打包任何静态知识库 —— Agent 关于 Grasshopper "知道"什么，都存在 Agent 自己里、跨会话积累。

## 仓库结构

```
agent-grasshopper/
├── README.md                              ← 本文件（人类视角）
├── LICENSE                                ← MIT
├── NOTICE                                 ← 第三方归因（Phosphor / McNeel / .NET）
├── package.json                           ← 仓库元数据
├── .gitignore
│
├── plugin/                                ── .gha 插件
│   ├── AgentGrasshopper.csproj
│   ├── AssemblyInfo.cs                    （静态构造函数启动 TCP 服务器）
│   ├── AgentGrasshopperServer.cs          （~9000 行，135 条命令的 switch）
│   ├── BridgeStatusIndicator.cs           （唯一可见组件）
│   └── assets/                            （图标 + ICON_GUIDE.md）
│
├── skills/agent-grasshopper/              ── Agent skill（Agent 读这个）
│   ├── SKILL.md                           （入口：first-run setup + 核心原则 + references 地图）
│   ├── references/
│   │   ├── install.md                     （编译 / 部署 / 验证 / 升级）
│   │   ├── launch.md                      （启动 / 重启 / AppleScript / 端口冲突）
│   │   ├── workflow.md                    （4 步流程：定级 → 规划 → 搭建 → 验证）
│   │   ├── best-practices.md              （核心价值观、A/B/C/D、R1~R4、规划模板、Range/Rotate、GH 8 端口速查）
│   │   ├── commands.md                    （135+ 命令速查）
│   │   ├── protocol.md                    （JSON over TCP 协议规范）
│   │   ├── gh8-mac-pitfalls.md            （Mac 特定坑点）
│   │   └── troubleshooting.md             （错误 → 修复）
│   ├── scripts/
│   │   ├── agent_grasshopper_client.py    （Python 客户端，~1150 行）
│   │   ├── deploy_plugin.py               （把 .gha 复制到 Plug-ins/）
│   │   ├── launch_with_check.py           （一键启动 + 验证）
│   │   ├── restart_rhino.py               （底层重启辅助）
│   │   └── session_helper.py              （可选的开发日志辅助）
│   └── examples/
│       └── workflow_demo.md               （16 方环渐变框架，端到端）
│
└── tests/
    └── test_commands.py                   （12 类命令冒烟测试）
```

> **给人类**：读本 README + `skills/agent-grasshopper/SKILL.md`（Agent 会读的入口）。
>
> **给 Agent**：从 `SKILL.md` 开始，然后按它的 references 地图走。

## 项目名 vs 内部命名空间

| 用途 | 长这样 |
|------|--------|
| 项目名（显示、README、GitHub） | `Agent-Grasshopper`（带连字符） |
| C# namespace、assembly 名、`.gha` 文件名 | `AgentGrasshopper`（不带连字符；C# 标识符规则） |
| Python 客户端 class | `AgentGrasshopperClient` |
| 唯一可见组件 | `Bridge Status`（短名 `Agent`，类别 `AgentGrasshopper`） |
| TCP 端口 | `127.0.0.1:18792`（为兼容性保持不变） |
| Agent skill 目录 | `agent-grasshopper/`（带连字符，与 skill 的 `name:` 字段一致） |

## 135+ 命令速查

| 类别 | 数量 | 用途 |
|------|:----:|------|
| **CORE** | 22 | 文档生命周期、求解控制、事件订阅、batch |
| **CRUD** | 21 | 添加 / 查找 / 移动 / 删除 / 复制 / 搜索组件 |
| **DATA** | 26 | 参数、滑块、数据树、Panel、Script、Graph Mapper |
| **SELECT** | 11 | 选中 / 取消选中 / 过滤 / 统计 |
| **WIRE** | 7 | 添加 / 删除 / 检查连线 |
| **EDIT** | 26 | 启用 / 禁用 / 撤销 / 分组 / 对齐 / 分布 / 隐藏 |
| **VIEW** | 11 | 缩放 / 平移 / 视口 / 导出 / 重绘 |
| **CLUSTER** | 7 | Cluster CRUD + 自省 |
| **PREVIEW** | 9 | 预览颜色 / 模式 / 强制 / 状态 |
| **SETTINGS** | 5 | GH 设置 + 文件夹 + 组件服务器信息 |
| **BAKE** | 3 | 烤到 Rhino + 文档关联 |
| **DEBUG** | 4 | 反射、类型搜索、构造函数发现 |

> 具体命令的入参出参以 skill 内的 `commands.md` 为准。

## 可选：引导 Agent 的建模经验

本仓库的 skill 自带**零**预置建模知识 —— 每一个规划决策、每一个组件选择、每一个比例，都来自 Agent 自身。默认情况下 Agent 的"建模经验"存在它自己的记忆里、跨会话保留。

要让 Agent 越来越聪明，可以挂载一个**外部知识库**，让 Agent 在会话之间写 / 查笔记。一个典型流程：

1. 给 Agent 指定一个 Markdown 笔记目录（比如 `~/agent-notes/`）。
2. 每次建模任务结束后，让 Agent 写一段简短笔记：*"做 `梅瓶` 时，我用了 Profile Curve + Revolve，比例是…"*
3. 下次碰到类似需求，Agent 先查自己的笔记。

**推荐工具**：**LLM Wiki** —— 一个轻量级、自托管的 wiki 引擎，专为这种"Agent 写结构化笔记 + 之后查询"的场景设计。它只是几个合适选项之一；任何 Agent 可读可写的 Markdown 知识库都行。本仓库的 skill 不依赖任何特定 KB 工具，没 KB 也完全能用 —— 这一节纯粹是 productivity 建议。

> 💡 **LLM Wiki 的一种建议组织方式**：按**场景**（scenario）而不是按单个组件来组织 Agent 的笔记。LLM Wiki 的 `entities/` 层可以存放**单个电池**（单个 GH 组件）的知识 —— 端口、类型、坑点；`concepts/` 层存放**场景**下的"电池组"（固定组合），比如"渐变缩放 = `Range` + `Graph Mapper` + 目标组件"或"绕 Y 轴旋转 = `XZ Plane` + `Rotate`"。这样 Agent 就**先识别场景，再锁定电池组**，而不是每次都从头规划拓扑。

## 免责声明与许可

- **本项目采用 MIT 许可证** —— 见 [`LICENSE`](LICENSE)。
- **Rhino 8 和 Grasshopper 8 是 Robert McNeel & Associates 的商业产品。** 你必须自行从 McNeel（https://www.rhino3d.com/）获取正版付费许可证，才能使用本插件。编译出的 `.gha` 在没有正版 Rhino 安装的机器上无法加载。本仓库不捆绑、不再分发、不盗版 Rhino 或 Grasshopper。
- **插件基于 McNeel Grasshopper SDK 和 RhinoCommon 构建**；仅在构建时使用了公开的 .NET 程序集引用。完整归因见 `NOTICE`。
- **默认图标派生自 [Phosphor Icons](https://phosphoricons.com/)**（MIT）。见 `NOTICE` 和 `plugin/assets/ICON_GUIDE.md`。
- **本仓库不包含任何知识库、不包含静态 GH 组件参考、不包含 wiki。** Agent 的建模经验全靠它自己积累。
