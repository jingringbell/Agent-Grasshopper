# 安装、编译、部署、升级

> 加载 `agent-grasshopper` skill 后，按本文档完成首次安装。
>
> **Agent 视角**：如果你刚拿到这个项目并准备开始建模，按 `SKILL.md` 的"First-run setup"一节顺序执行 4 步即可。命令/出错细节回头看这里。

## 0. 环境要求

| 工具 | 版本 | 备注 |
|------|------|------|
| macOS | 12+ | 仅 Mac 验证（GH 8 Mac 行为差异） |
| Rhino 8 | 8.x | https://www.rhino3d.com/ |
| Grasshopper | 8.x | 随 Rhino 8 自动安装 |
| Python | 3.9+ | 系统或 pyenv |
| .NET SDK | 7.0 | **仅重新编译插件时需要** |

## 1. 编译插件

```bash
cd plugin
dotnet build -c Release
# 产物：bin/Release/net7.0/AgentGrasshopper.gha
```

> 💡 如果 `dotnet` 没装，去 https://dotnet.microsoft.com/download/dotnet/7.0 下 macOS x64 / arm64 安装包。
> 编译失败时通常是因为 GH SDK 路径没找到——确认 `plugin/AgentGrasshopper.csproj` 里的 `HintPath` 指向你机器上的 GH SDK。

## 2. 部署插件

### 方式 A：脚本（推荐）

```bash
python skills/agent-grasshopper/scripts/deploy_plugin.py
```

脚本行为：
1. 查找 `plugin/bin/Release/net7.0/AgentGrasshopper.gha`（自动多路径）
2. 复制到 `~/Library/Application Support/McNeel/Rhinoceros/8.0/Plug-ins/Grasshopper (b45a29b1-4343-4035-989e-044e8580d9cf)/Libraries/AgentGrasshopper.gha`
3. 对比 hash：相同 → 跳过；不同 → 覆盖
4. 退出码 0=已部署，1=失败

可选参数：

```bash
# 手动指定 .gha
python deploy_plugin.py --gha /path/to/AgentGrasshopper.gha

# 强制覆盖
python deploy_plugin.py --force
```

### 方式 B：手动

```bash
GHA="plugin/bin/Release/net7.0/AgentGrasshopper.gha"
DEST="$HOME/Library/Application Support/McNeel/Rhinoceros/8.0/Plug-ins/Grasshopper (b45a29b1-4343-4035-989e-044e8580d9cf)/Libraries"
mkdir -p "$DEST"
cp "$GHA" "$DEST/AgentGrasshopper.gha"
```

## 3. 完全退出 Rhino

```bash
pkill -9 -f Rhinoceros
```

**Grasshopper 不支持 .gha 热更新**。重新启动 Rhino 后新插件才加载。

## 4. 启动 + 验证

```bash
python skills/agent-grasshopper/scripts/launch_with_check.py
```

脚本会自动：
1. 检测 Rhino 是否运行（`pgrep -f Rhinoceros`）
2. 如未运行 → 启动 Rhino 8 + 选模板
3. 通过 AppleScript 打开 GH 窗口
4. 等待 TCP 18792 就绪
5. 调用 `AgentGrasshopperClient.ping()` 验证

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

启动失败 / AppleScript 出错 / 模板名乱码 / 端口冲突 → 详见 `references/launch.md`。

## 5. 验证清单

| 步骤 | 命令 | 通过标志 |
|------|------|----------|
| 1. 装好 | `ls "~/Library/Application Support/McNeel/Rhinoceros/8.0/Plug-ins/Grasshopper (b45a29b1-4343-4035-989e-044e8580d9cf)/Libraries/AgentGrasshopper.gha"` | 文件存在 |
| 2. 启动 | `python launch_with_check.py` | "Verified" |
| 3. 端口 | `lsof -nP -iTCP:18792 -sTCP:LISTEN` | Rhinoceros LISTEN |
| 4. ping | `python -c "...AgentGrasshopperClient().ping()..."` | `ok` |
| 5. 完整测试 | `python tests/test_commands.py` | 全过 |

> ⚠️ **不要在 GH 里找组件**——它**本来就没有**。AgentGrasshopper 是后台服务，不暴露组件。
> 装好后你只看到一个信号：**TCP 18792 端口在听**。

## 6. 集成到 Agent

> **人类的最终交付**：装好后只需把 `skills/agent-grasshopper/` 给你的 Agent 加载。下次开 Agent 时它会自动获取所有命令、协议、流程，并自己完成 ping/启动。

### opencode

```bash
mkdir -p ~/.config/opencode/skills
ln -s "$(pwd)/skills/agent-grasshopper" ~/.config/opencode/skills/agent-grasshopper
```

下次 opencode 启动时自动加载。

### Claude Code

```bash
mkdir -p .claude/skills
cp -r skills/agent-grasshopper .claude/skills/
```

### 其他 Agent

按各自 `SKILL.md` 加载机制；本 skill 使用通用 YAML frontmatter，兼容绝大多数 Agent 框架。复制 `skills/agent-grasshopper/` 到 agent 的 skill 路径即可。

## 7. 升级

```bash
# 1. 拉取最新代码
cd agent-grasshopper
git pull  # 如果是 git 仓库

# 2. 重新编译（如有源码改动）
cd plugin
dotnet build -c Release
cd ..

# 3. 重新部署
python skills/agent-grasshopper/scripts/deploy_plugin.py --force

# 4. 完全退出 Rhino，再启动
pkill -9 -f Rhinoceros
python skills/agent-grasshopper/scripts/launch_with_check.py
```

## 8. 卸载

```bash
rm "$HOME/Library/Application Support/McNeel/Rhinoceros/8.0/Plug-ins/Grasshopper (b45a29b1-4343-4035-989e-044e8580d9cf)/Libraries/AgentGrasshopper.gha"
```

## 9. 开发插件

```bash
# 1. 改源码
cd plugin
# 编辑 AgentGrasshopperServer.cs / BridgeStatusIndicator.cs / AssemblyInfo.cs
# ...

# 2. 编译
dotnet build -c Release

# 3. 部署 + 重启 Rhino
python ../skills/agent-grasshopper/scripts/deploy_plugin.py --force
pkill -9 -f Rhinoceros
python ../skills/agent-grasshopper/scripts/launch_with_check.py

# 4. 验证
python ../tests/test_commands.py
```

## 10. 性能提示

- **批量优先**：复杂拓扑用 `client.batch([...])`，避免逐条发送
- **订阅事件**：长期监听用 `client.subscribe()`，不要轮询 `get_canvas`
- **读大画布**：`get_canvas_stats()` 概览比 `get_canvas()` 快
- **分析 .gh 文件**：`analyze_gh_file()` 不修改画布，比 `load_gh_file()` 快
