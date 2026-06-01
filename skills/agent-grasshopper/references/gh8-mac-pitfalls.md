# GH 8 Mac 坑位与反射技巧

> 来源：源项目 `session-state.md` 多次实践的坑位汇总。
> 加载 `agent-grasshopper` skill 后遇到"命令成功但行为不对"时读本文。

## 端口名差异（必查）

GH 8 Mac 简化了部分组件的输入端口。**Windows 上的端口名可能在 Mac 上不存在**：

| 组件 | Windows 端口 | GH 8 Mac 实际 | 备注 |
|------|-------------|--------------|------|
| Circle | `P`, `R`, `N` | `P` (Plane), `R` (Radius) | ❌ **没有 N/Count 输入** |
| Move | `G`, `V` (Motion) | `G`, `T`/`Motion` | ❌ 没有 V，用 T 或 Motion |
| Revolve | 名为 Revolve | 名为 **Revolution** | `P`=Curve, `A`=Axis, `D`=Domain |
| Panel | 自身为 IGH_Param | 自身为 IGH_Param | `set_param(comp_id, "", value)` |
| Boolean Toggle | 自身为 IGH_Param | 自身为 IGH_Param | `set_param(comp_id, "", True/False)` |
| Colour Swatch | 自身为 IGH_Param | 自身为 IGH_Param | `set_param(comp_id, "", [R,G,B])` |
| Construct Point | `X`, `Y`, `Z` | `X`, `Y`, `Z` | 每个端口单独 set_param |
| Interpolate | `V`, `D`, `P`, `K` | `V`, `D`, `P`, `K` | 不是 IntCrv |
| Loft | `C`, `O` | `C`, `O` | |
| XY Plane | `O` (Origin) | `O` (Origin) | 注意 Z 偏移 |
| Rectangle | `P`, `X`, `Y` | `P`, `X`, `Y` | 正常 |
| Pipe | `C`, `R` | `C`, `R` | 正常 |
| Range | `D` (Domain), `N` (Steps) | `D`, `N` | 正常 |

**应对**：
- `set_param` 前用 `list_ports(id)` 实测
- 不熟悉的 API 用 `debug_reflect` / `debug_search_types` / `debug_ctors` 查

## IGH_Param 检测失败（GH 8 Mac）

`Panel`/`Boolean Toggle`/`Colour Swatch` 的 `is IGH_Param` 在 GH 8 Mac 上**检测失败**。

```csharp
// ❌ 失败
if (obj is IGH_Param) { ... }  // 返回 false

// ✅ 回退：按类型名匹配
if (obj is IGH_Param ||
    obj.GetType().FullName.Contains("GH_")) { ... }
```

**影响命令**：`add_wire`, `list_ports`, `get_sources`, `get_param_value`

## new_gh_file 不切换画布 UI

**症状**：`new_gh_file` 返回 ok 但 GH 窗口仍显示 "No document"。

**根因**：GH 8 Mac 的 `PromoteDocument()` 不会自动切换 GH 编辑器的标签页/画布。

**修复**（在 `AgentGrasshopperServer.cs:666`）：
```csharp
// 多策略并行
ActiveCanvas.Document = newDoc;  // 反射
Canvas.Invalidate();
doc.NewDocument(false);
doc.CloseAllDocuments();
```

## set_port_mode 图标不显示

**症状**：`set_port_mode graft C` 返回 ok，但 UI 图标不显示。

**根因**：`ScheduleSolution(0)` 只安排求解；端口模式变化时数据内容没变，求解器认为无需重算。

**修复**：
```csharp
ScheduleSolution(0);  // ❌ 不刷新图标
doc.NewSolution(true);  // ✅ 强制全量求解 + 重绘
```

## 反射坑位

### GH_Viewport.Zoom 重载冲突

`GH_Viewport.Zoom` 有两个重载（`Zoom` float 属性 + `Zoom(bool)` 属性），
`GetProperty("Zoom")` 抛 `AmbiguousMatchException`。

```csharp
// ❌ AmbiguousMatchException
var p = type.GetProperty("Zoom");

// ✅ 指定无参数 float 版本
var p = type.GetProperty("Zoom", typeof(float), Type.EmptyTypes);
```

### IGH_DocumentObject 缺属性

GH 8 Mac 上 `IGH_DocumentObject` **没有** `Enabled` 和 `Selected` 属性。

```csharp
// ❌ 编译错误 CS1061
obj.Enabled = true;
obj.Selected = true;

// ✅ 走 GH_Document API
doc.SetEnabledFlags(objects, enabled);
doc.Attributes.Selected = true;
```

### IGH_Param.AddSource 在 Group Param 上失败

Group Param (`Param_Group`) 的 `AddSource` 行为与单值 Param 不同，
**不能直接用通用 IGH_Param 流程**。需要反射调用底层 `AddSource` 或拆解为多个子 Param。

## set_param 类型分派

`set_param` 根据 JSON value 类型自动分派：

| value 类型 | 目标 | 备注 |
|-----------|------|------|
| Number | int / double | 自动 |
| String | text Param | Panel 等 |
| Boolean | bool Param | Boolean Toggle |
| Array[3] | Point / Vector / Colour | 按目标参数类型识别 |
| Array[4] | Colour (含 Alpha) | Colour Swatch |
| Array[6] | Line | A 点 + B 点 |

**Number Slider 特殊**：`SetSliderValue((decimal)value)`

## subscribe 动态编译失败

**症状**：`Expression.Lambda` 动态绑定 `SolutionEnd` 事件在 GH 8 Mac 上不触发。

**当前方案**（已采用）：**去掉 GH_Document 事件绑定**，改为从 `AddComponent`/`DeleteComponent`/`RunSolution` 等命令 handler 中**直接调用** `PushObjectsChanged()`。

**优点**：绕过 GH 事件委托类型问题，确定性触发。

## create_cluster 字段为 null

GH 8 Mac 的 `GH_Cluster.m_internalDocument` 在默认构造后为 null。

```csharp
// 修复流程
var cluster = new GH_Cluster();
var field = typeof(GH_Cluster).GetField("m_internalDocument", BindingFlags.NonPublic | BindingFlags.Instance);
var doc = new GH_Document();
field.SetValue(cluster, doc);
// 然后 cluster.AddObject(obj, true, 0)
```

## 已知未完成

### bake_objects 在 GH 8 Mac 未完成

- **问题**：Circle（`CurveComponents.Component_Circle`）等组件在 GH 8 Mac 上**未实现 IGH_Component** 接口
- **影响**：`obj as IGH_Component` 返回 null，无法遍历 `Params.Output` 烘焙几何
- **状态**：⏭️ 暂缓

## 中文输入法问题

`keystroke "-" using {shift down}` 在中文输入法下会输出中文破折号 `——` 而非 `_`。

**解决方案**：**所有中文文本和特殊符号都用剪贴板粘贴**。

```applescript
-- ❌ 中文名直输
keystroke "小模型-米"

-- ✅ 剪贴板粘贴
set the clipboard to "小模型-米"
delay 0.2
keystroke "v" using command down
```

## Debug 命令

遇到不熟悉的 API 用 `debug_reflect` 系列命令查：

```python
client.debug_reflect("Circle")           # 列出 Circle 的所有属性/方法
client.debug_search_types("Graph")       # 搜索类型
client.debug_ctors("GH_Cluster")         # 查构造函数
client.debug_find_code_api("SetSlider")  # 找代码 API
```
