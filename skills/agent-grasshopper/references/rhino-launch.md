# Rhino + Grasshopper 启动 / 重启

> 加载 `agent-grasshopper` skill 后，按本文档处理 Rhino+GH+AgentGrasshopper 启动失败 / AppleScript 异常 / 模板选错 / 端口冲突等场景。
>
> **常规启动**用 `python skills/agent-grasshopper/scripts/launch_with_check.py`（详细参数见 `references/install.md §4`）。
> **本文件**是 `launch_with_check.py` 不够用时的细节排查。

## 一键启动（通常你只需要这个）

```bash
python skills/agent-grasshopper/scripts/launch_with_check.py
```

可选参数：

```bash
# 列出所有模板
python launch_with_check.py --list

# 指定模板
python launch_with_check.py --template default   # 小模型-米
python launch_with_check.py --template cm         # 小模型-厘米
python launch_with_check.py --template mm         # 小模型-毫米

# 跳过选模板（Rhino 已运行但未开文件时用）
python launch_with_check.py --no-template

# 调整 TCP 等待超时
python launch_with_check.py --tcp-timeout 60
```

## 启动流程详解

`launch_with_check.py` 内部执行：

```
1. is_rhino_running()       # pgrep -f Rhinoceros
   ├─ True  → 跳过启动步骤
   └─ False → launch_rhino()
               ├─ open /Applications/Rhino 8.app
               └─ sleep 8（等 UI 加载）

2. select_template(name)    # 通过 AppleScript 选模板
   ├─ Cmd+N（新文件）
   ├─ 剪贴板粘贴中文模板名（避免输入法问题）
   └─ Enter 确认

3. open_grasshopper_window()
   ├─ Escape（清命令栏）
   ├─ 剪贴板粘贴 "_grasshopper"
   ├─ Cmd+V + Enter
   ├─ sleep 3（等 GH 加载）
   └─ Escape × 2（关 Start Page）

4. wait_tcp(127.0.0.1, 18792, 30 retries)
   └─ 每秒尝试一次 connect，最多 30 秒

5. AgentGrasshopperClient.ping() 验证
   └─ status == "ok" → 返回 0
```

## 多模板选择

模板名通过剪贴板粘贴输入，**避免中文输入法截获**：

| key | 中文名 | 适用场景 |
|-----|--------|----------|
| `default` | 小模型-米 | 默认，最常用 |
| `cm` | 小模型-厘米 | 室内、家具等 |
| `mm` | 小模型-毫米 | 精密零件、首饰 |

> **为什么用剪贴板？** 在中文输入法下 `keystroke "n" using {command down}` 会被输入法捕获，
> 导致 Cmd+V 变成中文输入而非粘贴。剪贴板粘贴是 GH 8 Mac 上最稳定的方案。

## Rhino 已运行场景

- **完全退出 Rhino 后再启动插件**：GH 不支持热加载 .gha 改动。
- **切换文档后**：用 `client.switch_document(doc_id)`，无需重启 Rhino。
- **GH 关闭后重开**：`launch_with_check.py --no-template`（跳过选模板），
  然后手动在 Rhino 中点 Grasshopper 标签。

## 端口冲突

AgentGrasshopper 监听 `127.0.0.1:18792`。如果端口被占用：

```bash
# 查找占用进程
lsof -i :18792

# 杀掉
kill -9 <PID>
```

> 18792 选了一个不太可能被常用应用占用的本地回环端口（与默认 Rhino 端口无冲突）。
> 端口在插件启动时硬编码，需要改端口请改 `plugin/AgentGrasshopperServer.cs` 后重新编译。

## AppleScript 注意事项

| 问题 | 解决方案 |
|------|----------|
| 中文输入法下键盘事件被截获 | 改用剪贴板粘贴（所有中文文本都这样处理） |
| Cmd+N 弹出文件对话框 | 等 1.5s 再粘贴模板名 |
| Start Page 遮挡画布 | Escape × 2 |
| GH 启动后未激活窗口 | 显式 `tell application "Rhino 8" to activate` |

## 完全重启

如果遇到诡异问题（如命令乱码、状态错乱），完全重启：

```bash
# 1. 杀掉 Rhino（注意：会丢失未保存的 GH 文档！请先保存）
pkill -9 -f Rhinoceros

# 2. 启动
python skills/agent-grasshopper/scripts/launch_with_check.py
```

## 启动失败排查

| 症状 | 原因 | 解决 |
|------|------|------|
| `pgrep` 返回空 | Rhino 未启动 | 自动启动 |
| TCP 连不上 | GH 未加载 AgentGrasshopper | 检查部署 + 重启 Rhino |
| ping 返错 | 插件版本不对 | `deploy_plugin.py --force` |
| AppleScript 超时 | 系统繁忙 | 重试或增加 sleep |
| 模板名变乱码 | 输入法干扰 | 剪贴板粘贴（已自动处理） |

## 编程式启动

如果想从 Python 代码内部启动（而非 CLI）：

```python
import sys
from pathlib import Path
sys.path.insert(0, "skills/agent-grasshopper/scripts")
from agent_grasshopper_client import AgentGrasshopperClient

# 1. 启动 Rhino（如有可执行 macOS 自动化能力）
#    import subprocess
#    subprocess.Popen(["open", "/Applications/Rhino 8.app"])
#    ... 等就绪 ...

# 2. 连接
client = AgentGrasshopperClient()

# 3. 验证
resp = client.ping()
assert resp.status == "ok", f"AgentGrasshopper not ready: {resp.message}"
```
