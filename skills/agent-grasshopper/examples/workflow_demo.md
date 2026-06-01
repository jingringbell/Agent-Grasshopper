# 完整建模示例：16 方环渐变框架

> 本示例展示一个**A 级 + B 级**混合的完整建模任务：从启动到求解的端到端流程。

## 任务描述

用户说：
> "做一个 16 方环，方环做 Pipe，然后旋转 16 份做框架"

**定级**：
- 16（数量）→ A 级（明确参数）
- 旋转 16 份做框架 → B 级（标准模式：绕 Y 轴旋转 + 等距序列）

## 步骤 0：前置准备

```python
import sys
from pathlib import Path
sys.path.insert(0, str(Path("skills/agent-grasshopper/scripts").resolve()))
from agent_grasshopper_client import AgentGrasshopperClient

# 启动 Rhino + GH（已运行可跳过）
# python skills/agent-grasshopper/scripts/launch_with_check.py

client = AgentGrasshopperClient()
assert client.ping().status == "ok", "AgentGrasshopper not ready"

# 新建画布
client.new_gh_file()
```

## 步骤 1：规划拓扑

按 `references/workflow.md` 写规划：

```
任务：16 方环渐变框架
需求定级：A + B（数量明确 + 旋转模式标准）

【拓扑规划】
1. 组件清单：
   - Rectangle：创建方形（X, Y = 边长）
   - Pipe：圆管化（Radius）
   - Move：复制（输入位置向量）
   - Rotate：旋转（XZ Plane 绕 Y 轴）

2. 数据流：
   - 滑块"边长" → Rectangle.X
   - 滑块"边长" → Rectangle.Y
   - 滑块"管径" → Pipe.R
   - Rectangle 出口 → Pipe.C
   - 滑块"数量" → Range.N
   - Range 出口 → Move.T
   - Move 出口 → Rotate.G
   - XZ Plane 出口 → Rotate.P

3. 滑块映射：
   - 边长 Slider：min=0.1, max=2, default=0.5（米）
   - 管径 Slider：min=0.01, max=0.2, default=0.05
   - 数量 Slider：min=4, max=32, default=16（整数）

4. 执行计划（batch 格式）：
   - 添加组件
   - 设置滑块范围
   - 连线
   - 求解
```

## 步骤 2：搭建（batch 提交）

```python
# 阶段 1: 添加所有组件
batch_add = client.batch([
    {"action": "add_component", "params": {"type": "Rectangle", "x": 200, "y": 300}},
    {"action": "add_component", "params": {"type": "Pipe", "x": 400, "y": 300}},
    {"action": "add_component", "params": {"type": "Number Slider", "x": 100, "y": 100, "nickname": "边长"}},
    {"action": "add_component", "params": {"type": "Number Slider", "x": 100, "y": 250, "nickname": "管径"}},
    {"action": "add_component", "params": {"type": "Number Slider", "x": 100, "y": 400, "nickname": "数量"}},
    {"action": "add_component", "params": {"type": "Range", "x": 100, "y": 500}},
    {"action": "add_component", "params": {"type": "Move", "x": 600, "y": 300}},
    {"action": "add_component", "params": {"type": "Rotate", "x": 800, "y": 300}},
    {"action": "add_component", "params": {"type": "XZ Plane", "x": 700, "y": 450}},
])

# 获取组件 ID 映射
canvas = client.get_canvas().result
ids = {c['name']: c['id'] for c in canvas}
print(ids)
# {'Rectangle': '...', 'Pipe': '...', ...}
```

## 步骤 3：设置滑块

```python
client.batch([
    {
        "action": "set_slider_range",
        "params": {
            "component_id": ids["Number Slider"],  # 第一个滑块 = 边长
            "min": 0.1, "max": 2.0, "value": 0.5,
            "decimals": 2, "slider_type": "number",
        }
    },
    # ... 其他滑块类似
])
```

> 实际中需要更精确地把 `component_id` 匹配到具体滑块。可以用 `find_component` 找带 nickname 的。

## 步骤 4：连线

```python
# 先 list_ports 确认端口名
ports_rect = client.list_ports(ids["Rectangle"]).result
ports_pipe = client.list_ports(ids["Pipe"]).result
# ... 各组件端口

# 连线
client.batch([
    {"action": "add_wire", "params": {
        "from": slider_length_id, "from_index": 0,
        "to": ids["Rectangle"], "to_index": 1,  # X Size
    }},
    {"action": "add_wire", "params": {
        "from": slider_length_id, "from_index": 0,
        "to": ids["Rectangle"], "to_index": 2,  # Y Size
    }},
    # ... 全部连线
])
```

## 步骤 5：求解 + 验证

```python
# 求解
client.run_solution()

# 读画布
canvas = client.get_canvas().result
print(f"画布组件数：{len(canvas)}")

# 检查 Rotate 输出
rotated = client.get_param_value(ids["Rotate"], "G").result
print(f"旋转后几何数：{len(rotated) if isinstance(rotated, list) else 'N/A'}")
```

## 步骤 6：调整

```python
# 改数量为 32
client.set_slider_range(slider_count_id, value=32)
client.run_solution()

# 导出截图
client.export_canvas_image("/tmp/framework_32.png")
```

## 完整脚本

```python
#!/usr/bin/env python3
"""16 方环渐变框架 - 完整示例。"""
import sys
from pathlib import Path
sys.path.insert(0, str(Path(__file__).parents[1] / "scripts"))
from agent_grasshopper_client import AgentGrasshopperClient

def main():
    c = AgentGrasshopperClient()
    assert c.ping().status == "ok"
    c.new_gh_file()

    # 1. 添加组件
    c.batch([
        {"action": "add_component", "params": {"type": "Rectangle", "x": 200, "y": 300}},
        {"action": "add_component", "params": {"type": "Pipe", "x": 400, "y": 300}},
        {"action": "add_component", "params": {"type": "Number Slider", "x": 100, "y": 100}},
        {"action": "add_component", "params": {"type": "Number Slider", "x": 100, "y": 250}},
        {"action": "add_component", "params": {"type": "Number Slider", "x": 100, "y": 400}},
        {"action": "add_component", "params": {"type": "Range", "x": 100, "y": 500}},
        {"action": "add_component", "params": {"type": "Move", "x": 600, "y": 300}},
        {"action": "add_component", "params": {"type": "Rotate", "x": 800, "y": 300}},
        {"action": "add_component", "params": {"type": "XZ Plane", "x": 700, "y": 450}},
    ])

    # 2. 获取 ID（按添加顺序）
    canvas = c.get_canvas().result
    comp_ids = [comp['id'] for comp in canvas]
    rect, pipe, s_len, s_rad, s_n, rng, mv, rot, xz = comp_ids

    # 3. 设滑块
    c.batch([
        {"action": "set_slider_range", "params": {"component_id": s_len, "min": 0.1, "max": 2.0, "value": 0.5, "decimals": 2}},
        {"action": "set_slider_range", "params": {"component_id": s_rad, "min": 0.01, "max": 0.2, "value": 0.05, "decimals": 3}},
        {"action": "set_slider_range", "params": {"component_id": s_n, "min": 4, "max": 32, "value": 16, "decimals": 0}},
        {"action": "set_slider_range", "params": {"component_id": rng, "min": 0, "max": 1, "value": 1, "decimals": 4}},
    ])

    # 4. 连线
    c.batch([
        # 边长 → Rectangle X, Y
        {"action": "add_wire", "params": {"from": s_len, "from_index": 0, "to": rect, "to_index": 1}},
        {"action": "add_wire", "params": {"from": s_len, "from_index": 0, "to": rect, "to_index": 2}},
        # Rectangle → Pipe
        {"action": "add_wire", "params": {"from": rect, "from_index": 0, "to": pipe, "to_index": 0}},
        # 管径 → Pipe R
        {"action": "add_wire", "params": {"from": s_rad, "from_index": 0, "to": pipe, "to_index": 1}},
        # 数量 → Range Steps
        {"action": "add_wire", "params": {"from": s_n, "from_index": 0, "to": rng, "to_index": 1}},
        # Range → Move T
        {"action": "add_wire", "params": {"from": rng, "from_index": 0, "to": mv, "to_index": 1}},
        # Pipe → Move G
        {"action": "add_wire", "params": {"from": pipe, "from_index": 0, "to": mv, "to_index": 0}},
        # XZ Plane → Rotate P
        {"action": "add_wire", "params": {"from": xz, "from_index": 0, "to": rot, "to_index": 1}},
        # Move → Rotate G
        {"action": "add_wire", "params": {"from": mv, "from_index": 0, "to": rot, "to_index": 0}},
    ])

    # 5. 求解
    c.run_solution()

    # 6. 验证
    print(f"✅ 画布组件数: {len(c.get_canvas().result)}")

if __name__ == "__main__":
    main()
```

## 实战要点

| 要点 | 体现 |
|------|------|
| **batch 一次提交** | 9 个 add_component + 4 个 set_slider + 9 个 add_wire 全部一次完成 |
| **GH 8 Mac 端口名差异** | Move 用 T（不是 V） |
| **XZ Plane 绕 Y 轴** | 用 XZ Plane + Rotate 而不是 Rotate 3D |
| **数量用滑块** | 不硬编码 16 |
| **求解前检查** | 用 `get_canvas()` 验证所有组件已加 |

## 失败时的修复

- Move 端口 V 报错 → 改成 T
- Rotate 不工作 → 确认 XZ Plane 已连线到 P 端口
- Range 输出 0~1 → 确认 Steps > 0
- 求解失败 → 读 `get_runtime_messages` 查错误

## 进阶：加渐变映射

如果想做"渐变方框"（每份边长不同），加一个 Graph Mapper：

```python
c.batch([
    {"action": "add_component", "params": {"type": "Graph Mapper", "x": 250, "y": 200}},
])
# Range 出口 → Graph Mapper → Rectangle X
# （具体连线略）
```

详见 Agent 自身积累的"渐变控制"模式（Range → Graph Mapper → 缩放/旋转/颜色 因子）。
