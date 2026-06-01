---
name: agent-grasshopper
description: |
  Agent-Grasshopper: AI Agent 通过 TCP 18792 远程操控 Rhino 8 / Grasshopper 8。
  触发场景：用户要做参数化建模、需要批量改画布、需要自动搭建 GH 拓扑。
  不适用：纯 Rhino 3D 操作（无 GH 拓扑）、Windows GH 行为差异、纯几何计算任务。
version: 0.1.0
target: macOS + Rhino 8 + Grasshopper 8
runtime: python>=3.9
---

# Agent-Grasshopper

> **任何 Agent 加载本 skill 后**：先读本文件，然后按需跳到 `references/` 中的主题文档。
>
> 加载完成后你应当能：① 自己安装/启动插件，② 跑 `ping()` 确认链路活着，③ 按 4 步流程开始建模。

## 一句话讲清架构

Agent 通过 TCP 18792 与 Agent-Grasshopper 插件通信；插件监听命令并操作 Rhino/Grasshopper 画布；Agent 基于自身积累的建模经验 + 实时 `list_ports` 探测来规划拓扑。

```
Agent (你)  →  agent_grasshopper_client.py (Python)  →  TCP 18792  →  AgentGrasshopper.gha  →  Rhino 8 / GH 8
                                                                                              ↑
                                                                       Agent 建模经验 + 实时 list_ports
```

### 唯一可见组件

| 组件 | 类别 | 用途 | Agent 何时放 |
|------|------|------|------------|
| **Bridge Status** | AgentGrasshopper / Status | 画布指示灯，1Hz 刷新，显示绿/灰/黄圆点 + 运行/客户端数/状态文字 | 启动会话时第一个组件 |

> ⚠️ **不要在画布搜 "agent"**——本 skill 大部分工作是 `client.add_component("Circle")` 这种调用 GH 内置组件。
> Bridge Status 指示灯是**唯一** Agent-Grasshopper 自己的可见组件。

---

## 1. First-run setup（仅首次装机）

> 这一节 4 步让插件装好、Rhino+GH 就绪。**装好之后 Grasshopper 面板里不会多任何东西**——它是后台服务。
> 验证靠 TCP 18792 端口监听 + `ping()` 返回 `ok`。

依次执行：

### 1.1 编译（如 `.gha` 不存在）

```bash
cd plugin && dotnet build -c Release && cd ..
# 产物：plugin/bin/Release/net7.0/AgentGrasshopper.gha
```

需要 .NET SDK 7。没装的话：https://dotnet.microsoft.com/download/dotnet/7.0

### 1.2 部署插件

```bash
python skills/agent-grasshopper/scripts/deploy_plugin.py
```

### 1.3 完全退出 Rhino（GH 不支持 .gha 热更新）

```bash
pkill -9 -f Rhinoceros
```

### 1.4 启动 + 验证

```bash
python skills/agent-grasshopper/scripts/launch_with_check.py
```

脚本会自动：启动 Rhino → 开 GH 窗口 → 等 TCP 18792 → 跑 `ping()`。看到 "Verified" 即就绪。

> 任何一步出错 → `references/install.md`（详细命令/坑点）。
> 启动失败 / AppleScript 出错 / 模板选错 → `references/launch.md`。

---

## 2. Quick start（每个 task 的最小代码）

```python
import sys
from pathlib import Path
sys.path.insert(0, str(Path("skills/agent-grasshopper/scripts").resolve()))

from agent_grasshopper_client import AgentGrasshopperClient

c = AgentGrasshopperClient()
assert c.ping().status == "ok"        # 链路活着才继续

c.new_gh_file()                       # 新建画布（可选）
c.add_component("Bridge Status", x=50, y=50)  # 唯一可见组件，可选放
# → 然后按 references/workflow.md 的 4 步走
```

---

## 3. 核心原则（写进你的规划）

1. **参数化 purity** — 每个可变数值必须是 Number Slider，不准用 `set_param` 硬编码
2. **不理解的组件不搭建** — `list_ports` 实测端口含义后再 `add_component`
3. **批量优先** — >3 条命令用 `client.batch([...])`
4. **失败排查有套路** — `references/troubleshooting.md` 的 5 步排查法
5. **模糊需求不是猜** — C/D 级需求走 R1~R4 前置研究 + 规划模板
6. **整洁可读** — 左到右、垂直对齐、关键输出挂 Panel

完整 6 条核心价值观、需求分级、规划模板、Range/Rotate 最佳实践、GH 8 端口速查 → `references/best-practices.md`。

---

## 4. 何时用 / 不用

### ✅ 用本 skill
- 用户说"用 GH 做..." / "参数化建模..." / "自动搭建..."
- 需要批量读取/修改画布（数十个组件）
- 需要数据驱动的 GH 拓扑生成（按用户参数自动建模型）
- 需要把已有 .gh 文件加载、改造或衍生出新版本

### ❌ 不用本 skill
- 纯 Rhino 3D 建模（不涉及 GH 拓扑）→ 用 Rhino MCP 类工具
- Windows 版 GH 行为差异（本 skill 仅在 Mac 8.x 验证）
- 实时交互拖拽（Agent 不适合毫秒级 UI 操作）
- 渲染/出图（用 Rhino 原生命令）

---

## 5. 工作流（4 步）

```
[1] 需求定级（A/B/C/D）         → references/best-practices.md §4
[2] 规划拓扑（写规划模板）       → references/best-practices.md §6
[3] 搭建执行（每加一个组件前 list_ports 实测） → references/workflow.md §3
[4] 验证与调整                  → references/workflow.md §4
```

每步的细节见 `references/workflow.md`。

---

## 6. 命令规模

| 类别 | 数量 | 类别 | 数量 |
|------|:----:|------|:----:|
| CORE | 22 | CLUSTER | 7 |
| CRUD | 21 | PREVIEW | 9 |
| DATA | 26 | SETTINGS | 5 |
| SELECT | 11 | BAKE | 3 |
| WIRE | 7 | DEBUG | 4 |
| EDIT | 26 | **总计** | **135+** |
| VIEW | 11 | | |

完整列表 + 每个命令的入参出参 → `references/commands.md`。

---

## 7. 何时跳到哪些 references

| 任务 | 读 |
|------|-----|
| 第一次装 / 编译 / 部署 / 升级 / 卸载 | `references/install.md` |
| 启动失败 / AppleScript 出错 / 模板选错 / 端口冲突 | `references/launch.md` |
| 4 步流程（定级 → 规划 → 搭建 → 验证）| `references/workflow.md` |
| 核心价值观、需求分级、规划模板、Range/Rotate 最佳实践、GH 8 端口速查 | `references/best-practices.md` |
| 查 135+ 命令的入参出参 | `references/commands.md` |
| 命令成功但行为不对（Mac 端口名差异） | `references/gh8-mac-pitfalls.md` |
| 错误码 / 已知问题修复 | `references/troubleshooting.md` |
| JSON 协议规范 | `references/protocol.md` |
| 完整建模示例 | `examples/workflow_demo.md` |
