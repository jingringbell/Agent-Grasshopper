# Agent-Grasshopper 工作流（4 步）

> 加载 skill 后，按本流程执行建模任务。
>
> **规则在 best-practices.md**（A/B/C/D、R1~R4、规划模板、组件选型）；**流程在本文件**（每一步做什么、用什么命令）。

## 完整流程

```
用户需求
    │
    ▼
[1] 需求定级（A/B/C/D）
    │
    ├── A → 直接规划
    ├── B → 经验匹配标准模式 → 规划
    ├── C → R1~R4 前置研究 → 规划
    └── D → 部分 R1~R4 + 规划
    │
    ▼
[2] 规划拓扑（写规划模板）
    │
    ▼
[3] 搭建执行
    │  - 每加一个组件前 list_ports 实测
    │  - 用 batch 提交复杂拓扑
    │  - 关键输出挂 Panel 验证
    │
    ▼
[4] 验证与调整
       - get_canvas 读画布状态
       - get_param_value 读输出值
       - 必要时手动微调滑块
```

---

## 步骤 1：需求定级

判断用户需求属于 A/B/C/D 哪一级。详细规则 + 判断表 → `references/best-practices.md §4`。

C/D 级模糊需求必须走 R1~R4 前置研究 → `references/best-practices.md §5`。

## 步骤 2：规划拓扑

按规划模板写：任务 / 需求分析（A/B/C/D + R1~R4 结论）/ 拓扑规划（组件 + 数据流 + 滑块映射 + batch 指令）→ `references/best-practices.md §6`。

经验匹配逻辑 → `references/best-practices.md §3`。

## 步骤 3：搭建执行

### 3.1 搭建前 `list_ports` 实测

每个组件添加前必须：

```python
# 1. 添加一个待测组件
resp = client.add_component("Circle", x=200, y=200)
comp_id = resp.result["id"]

# 2. 探测端口
ports = client.list_ports(comp_id).result
# → [{'name': 'P', 'nick_name': 'Plane', 'type': 'Plane'},
#    {'name': 'R', 'nick_name': 'Radius', 'type': 'Number'}]
```

**不理解的组件不添加。实测后行动。**

### 3.2 组件排布规范

| 规范 | 详情 |
|------|------|
| 排布方向 | 数据流从左到右 |
| 垂直对齐 | 同类组件 Y 值相同 |
| 间距 | X 间隔 ≈ 200，Y 间隔 ≈ 120 |
| 多路分支 | 用 Merge / Join 合并，不堆叠连线 |
| 关键输出 | 挂 Panel 验证 |

### 3.3 连线规范

- 单条 `add_wire` 独立操作
- 复杂拓扑优先用 `batch` 批量提交
- 连线前确认端口索引正确（先用 `list_ports` 验证）

### 3.4 batch 提交示例

```python
client.batch([
    {"action": "add_component", "params": {"type": "Range", "x": 100, "y": 200}},
    {"action": "add_component", "params": {"type": "Circle", "x": 300, "y": 200}},
    {"action": "add_wire", "params": {
        "from": "<Range GUID>",
        "from_index": 0,
        "to": "<Circle GUID>",
        "to_index": 1,  # R 端口
    }},
    {"action": "set_slider_range", "params": {
        "component_id": "<Range GUID>",
        "min": 0, "max": 22, "value": 22, "decimals": 1,
    }},
])
```

## 步骤 4：验证与调整

### 4.1 读取画布状态

```python
# 全部组件
canvas = client.get_canvas().result
for comp in canvas:
    print(f"{comp['name']} @ ({comp['x']}, {comp['y']})")

# 选中组件
sel = client.get_selection().result

# 单个输出值
val = client.get_param_value(component_id, param_name).result
```

### 4.2 调整策略

- 数据类型不对 → 检查连线源的数据类型
- 输出为空 → 检查上游组件是否正确连接
- 求解失败 → 读 `get_runtime_messages`
- 行为不对 → 检查 `references/gh8-mac-pitfalls.md`

### 4.3 微调

- Number Slider 拖拽（在 GH UI 中）
- 必要时修改 topology 重发命令

---

## 完整示例

参见 `examples/workflow_demo.md`（一个 A 级 + B 级的真实建模任务）。

## 关键命令速查

| 命令 | 用途 |
|------|------|
| `ping` | 健康检查 |
| `new_gh_file` | 新建画布 |
| `add_component` | 添加组件 |
| `add_wire` | 连线 |
| `set_slider_range` | 设滑块 |
| `run_solution` | 求解 |
| `get_canvas` | 读画布 |
| `get_param_value` | 读输出 |
| `list_ports` | 列端口 |
| `batch` | 批量执行 |
| `subscribe` | 订阅事件 |
| `get_runtime_messages` | 读运行时错误 |

完整 135 条：`references/commands.md`
