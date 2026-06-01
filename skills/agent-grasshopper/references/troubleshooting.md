# AgentGrasshopper 故障排查

> 加载 `agent-grasshopper` skill 后遇到命令失败或行为异常时，按本文档排查。

## 5 步排查法

```
[1] TCP 链路通吗？            → c.ping()
[2] 命令格式对吗？            → references/protocol.md
[3] 端口名对吗（GH 8 Mac）？  → references/gh8-mac-pitfalls.md
[4] 端口索引对吗？            → c.list_ports(id)
[5] 已知问题？                → 本文档
```

## 一、TCP 链路问题

### `connection refused — is AgentGrasshopper loaded in Grasshopper?`

**原因**：TCP 18792 无服务监听。

| 根因 | 解决 |
|------|------|
| Rhino 未启动 | 启动 Rhino |
| Grasshopper 未启动 | `launch_with_check.py` 包含开 GH |
| AgentGrasshopper.gha 未部署 | `deploy_plugin.py` |
| .gha 版本不匹配 | 重新编译 + 部署 + 重启 Rhino |
| Rhino 未完全重启 | GH 不支持热更新，必须完全退出再启动 |

**验证**：
```bash
# macOS 看端口监听
lsof -i :18792

# 应该有 Python 进程或 Rhino 进程在听
```

### `connection timed out`

**原因**：连接建立了但没响应。

| 根因 | 解决 |
|------|------|
| GH 加载中 | 等待 5s 重试 |
| 防火墙拦截 | 关闭本地防火墙 |
| TCP 队列满 | 重启 Rhino |

## 二、命令执行错误

### `error: component not found`

**原因**：`component_id` 不存在或已删除。

**解决**：
```python
# 1. 重新获取 ID
canvas = c.get_canvas().result
for comp in canvas:
    print(comp['id'], comp['name'])

# 2. 用真实 ID 重试
```

### `error: parameter not found`

**原因**：端口名写错（GH 8 Mac 差异）。

**解决**：
```python
# 先 list_ports
ports = c.list_ports(comp_id).result
for p in ports:
    print(p['name'], p['nick_name'], p['type'])

# 用真实 Name 或 NickName
c.set_param(comp_id, "R", 5.0)  # Circle 的 Radius
c.set_param(comp_id, "T", [10, 0, 0])  # Move 的 Motion
```

详见 `references/gh8-mac-pitfalls.md`。

### `error: cannot connect output to input`

**原因**：端口数据类型不匹配。

**常见情况**：

| 源端口 | 目标端口 | 错误 |
|--------|---------|------|
| Point | Number | ❌ 数据类型不匹配 |
| Curve | Point | ❌ |
| Number | String | ❌ |
| Tree | Single value | ⚠️ 需要先 Flatten |

**解决**：
- 检查 `list_ports` 返回的 `type` 字段
- 不匹配时插入转换组件（`Param` 类）

### `error: source not found`

**原因**：`add_wire` 的 `from_id` 不存在。

**解决**：
- 用 `get_canvas()` 查真实 ID
- 或用 `get_sources(target_id)` 反查当前连线

### `error: connection refused (during set_param on Group Param)`

**原因**：Group Param 的输入源不通过 `AddSource` 工作。

**解决**：
- 拆解为多个子 Param
- 或跳过 Group Param，直接连子 Param

## 三、行为异常

### `set_param` 成功但 UI 不更新

**症状**：例如 `set_port_mode graft C` 返回 ok，但端口图标不显示 graft。

**原因**：`ScheduleSolution(0)` 不会触发端口模式的重绘。

**解决**：
- 已修复（服务端）：使用 `doc.NewSolution(true)` 强制全量求解
- 客户端无需处理

### `set_param` 对 GH_NumberSlider 写入但滑块不显示新值

**原因**：滑块自身的 `SetSliderValue` 与 `VolatileData` 写入是两条路径。

**解决**：
- 已修复（服务端）：检测到 `GH_NumberSlider` 时调 `slider.SetSliderValue((decimal)value)`
- 客户端无需处理

### `new_gh_file` 成功但 GH 窗口显示 "No document"

**原因**：GH 8 Mac 的 `PromoteDocument()` 不会自动切换编辑器标签。

**解决**：
- 已修复（服务端）：多策略并行（`ActiveCanvas.Document` 反射 + `Canvas.Invalidate()` + `NewDocument(false)` + `CloseAllDocuments()`）
- 客户端无需处理

### `subscribe` 收不到事件

**原因 1**：旧版用 `Expression.Lambda` 动态绑定 `SolutionEnd`，GH 8 Mac 不触发。

**解决**：
- 已修复（服务端）：去掉 GH_Document 事件绑定，从命令 handler 直接 `PushObjectsChanged()`

**原因 2**：客户端未保持连接。

**解决**：
- subscribe 模式必须保持长连接
- 客户端实现：见 `agent_grasshopper_client.py` 的 `subscribe()` 方法

### `create_cluster` 创建后内部为空

**原因**：GH 8 Mac 的 `GH_Cluster.m_internalDocument` 默认构造后为 null。

**解决**：
- 已修复（服务端）：手动 `new GH_Document()` 赋值给该字段，再 `AddObject`

## 四、特殊场景

### `bake_objects` 在某些组件失败

**原因**：Circle（`CurveComponents.Component_Circle`）等组件在 GH 8 Mac 上**未实现 IGH_Component** 接口。

**状态**：⏭️ 暂缓未实现

**临时方案**：
- 改用 `bake_objects` + 其他已实现 IGH_Component 的组件
- 或手动从 GH 拖到 Rhino

### 中文模板名乱码

**原因**：中文输入法下 AppleScript 的 `keystroke` 会被截获。

**解决**：
- `launch_with_check.py` 已自动用剪贴板粘贴
- 如果仍乱码：检查 `defaults read -g AppleLanguages`

### `set_param` 的 line 类型

**协议**：
```json
{"action": "set_param", "params": {
  "component_id": "<Line comp>",
  "param_name": "A",  // 或 "B"
  "value": [0, 0, 0, 10, 10, 10]  // 6 个数 = 2 个点
}}
```

### 端口名包含特殊字符

某些端口的 Name 含空格或符号：
- 读 `list_ports` 取真实的 `name` 字段
- 不要猜

## 五、调试技巧

### 用 `debug_*` 命令查 API

```python
# 查 Circle 的所有属性/方法
c.debug_reflect("Circle")

# 搜索类型
c.debug_search_types("Graph")

# 查构造函数
c.debug_ctors("GH_Cluster")
```

### 读运行时消息

```python
# 查某个组件的错误/警告
msgs = c.get_runtime_messages(comp_id).result
for m in msgs:
    print(m)
```

### 重连

如果状态错乱（如订阅的事件流挂掉），完全重连：

```python
c = AgentGrasshopperClient()  # 重新创建实例
c.ping()  # 验证
```

## 六、已知未解决问题

| 问题 | 状态 | 备注 |
|------|:----:|------|
| `bake_objects` 在 Curve 类组件失败 | ⏭️ 暂缓 | GH 8 Mac IGH_Component 接口未实现 |
| `selection_changed` 事件 | ❌ 未实现 | GH_Canvas 在 macOS 上依赖 WinForms 引用 |

## 七、紧急情况

### 杀掉 Rhino 重建

```bash
pkill -9 -f Rhinoceros
python skills/agent-grasshopper/scripts/launch_with_check.py
```

⚠️ 会丢失未保存的 GH 文档！

### 重新部署插件

```bash
python skills/agent-grasshopper/scripts/deploy_plugin.py --force
# 然后完全退出 Rhino 再启动
```

### 报 Bug

记录到 session-state.md 的"待补 entity 列表"，附：
1. 命令名 + params
2. 错误响应（status + message）
3. `get_runtime_messages` 输出（如有）
4. 复现步骤

## 八、性能问题

### 单条命令慢

| 原因 | 解决 |
|------|------|
| 反射调用多 | 已优化（缓存反射结果） |
| UI 线程阻塞 | 服务端用 `RhinoApp.InvokeOnUiThread` |
| 大 .gh 文件加载 | `analyze_gh_file` 比 `load_gh_file` 快 |

### 批量 30+ 命令慢

**解决**：用 `batch` 一次提交，延迟从 N×10ms 降到 <1s。

```python
# ❌ 30 条 add_wire
for w in wires:
    c.add_wire(...)

# ✅ 一次 batch
c.batch([{"action": "add_wire", "params": w} for w in wires])
```
