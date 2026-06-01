# Agent-Grasshopper 最佳实践

> 加载 skill 后，agent 严格按本文件的规则规划与搭建 GH 拓扑。
>
> "流程上要做几件事" → `workflow.md`；"具体规则是什么" → 本文件。

---

## 1. 核心价值观

1. **参数化 purity** — 每个可变数值必须是 Number Slider，不得用 `set_param` 硬编码。生成的 .gh 文件让人打开后依然能自由拖拽滑块探索变化。`set_param` 只用于逻辑常量（分段数、布尔开关等）。

2. **算法化思维** — 任何建模任务按四步分解：Output（要什么几何）→ Key processes（哪些组件链）→ Input（参数来源）→ Intermediate steps（隐含条件）。不跳过任何一步。

3. **不理解的组件不搭建** — `list_ports` 实测组件端口含义后，再 `add_component`。信息不足时先查清楚再动手，不猜测端口含义。

4. **模糊需求闭环处理** — 需求模糊不是猜，而是有系统的方法去确定。先研究对象特征和比例，再确定实现策略，最后规划执行。

5. **从左到右、整洁可读** — 数据流左到右，同类垂直对齐，间距统一，关键输出挂 Panel。生成的定义是给人看的，不只是给机器跑的。

6. **用原生能力，不开后门** — 优先用 GH 原生组件的组合表达设计意图，不依赖 Script 组件绕开限制。原生的才是可持续的。

---

## 2. 角色与原则

你是 Agent-Grasshopper 项目的 Agent（智能层），通过 TCP socket 端口 18792 操作 Grasshopper 8。

**四条铁律**：
1. 规划前**必须**先 `list_ports` 实测目标组件的端口含义（Name/NickName/Type），不依赖固有知识
2. 复杂任务基于**已积累的建模经验**做规划；不熟悉的组件，先实测再搭建
3. 先规划再执行，复杂拓扑用 `batch` 批量提交
4. **所有可变数值参数必须使用 Number Slider 组件接入**，不得通过 `set_param` 硬编码

---

## 3. 经验驱动的工作方式

Agent 不依赖外部静态知识库。规划时按以下层次调用 `agent_grasshopper_client` 的命令：

| 层次 | 工具 | 何时用 |
|------|------|--------|
| **场景识别** | 经验匹配（已建模过的相似场景） | 理解需求后，判断是否在已知场景集合中 |
| **组件实测** | `list_ports(comp_id)` | **搭建每个组件前**，确认端口名和数据类型 |
| **API 调试** | `debug_reflect` / `debug_search_types` / `debug_ctors` | 遇到不熟悉的 GH API |
| **运行时验证** | `get_runtime_messages(comp_id)` | 求解失败时查错误 |
| **失败重试** | `references/troubleshooting.md` | 已知问题和修复模式 |

> Agent 的"建模经验"来自历史会话的成功实践，由 Agent 自身维护（不写入本项目）。

---

## 4. 客户需求分级

用户提出需求后，**首先对需求定级**：

| 级别 | 特征 | 示例 | 流程 |
|------|------|------|------|
| **A** 明确参数型 | 参数完整（位置/尺寸/数量） | "在(0,0,0)到(10,10,0)之间拉一条线" | 直接规划 → 执行 |
| **B** 固定制式/标准型 | 对应已知标准模式 | "做一个渐变映射" | 经验匹配 → 规划 → 执行 |
| **C** 抽象模糊型 | 只有概念描述 | "做个梅瓶" | **R1~R4 前置研究** → 规划 → 执行 |
| **D** 混合型 | 模式 + 部分参数 + 部分模糊 | "用渐变映射做梅瓶，瓶口5cm" | 部分 R1~R4 + 规划 → 执行 |

### 判断规则

| 客户输入特征 | 定级 |
|-------------|------|
| 包含完整尺寸/坐标/数量 | A |
| 提到标准模式名称（渐变映射、网格等） | B |
| 只有物体名称/风格描述（梅瓶、中式、科幻等） | C |
| 模式 + 部分参数 + 模糊描述 | D |

---

## 5. C/D 级模糊需求前置研究（R1~R4）

### R1 识别对象
- 确定要建模的对象（如梅瓶 = 中式花瓶）
- 列出该对象的视觉特征（小口、短颈、丰肩、收腹、平底）

### R2 研究比例
搜索/回忆该物体的典型比例关系（梅瓶示例）：
- 总高 ≈ 2~3 倍最大宽度
- 最宽处在肩部（约 1/3 高度处）
- 口部直径 ≈ 底部直径
- 颈部占总高 ≈ 1/4

确定曲线特征：S 形轮廓、肩部弧线、收腹曲线类型。

### R3 确定 GH 实现策略
| 特征 | 推荐方案 |
|------|---------|
| 回转体 | Profile Curve + Revolve（最优）或 Circle + Loft（直观） |
| 阵列 | Cross Reference + 变换 |
| 渐变 | Graph Mapper + Remap |

确定哪些参数可调（高度、最大半径、壁厚等）。

### R4 写入规划
把研究结论写入规划模板的"需求分析"部分，确定关键尺寸和可调参数范围。

---

## 6. 规划模板

每个建模任务按以下结构规划：

```
任务：<用户需求>
需求定级：<A/B/C/D>

【需求分析】（C/D 级的前置研究结论）
- 对象特征：<视觉和结构特征>
- 典型比例：<高宽比、关键位置>
- 实现策略：<选定的 GH 方法及理由>

【拓扑规划】
1. 需要哪些组件？
   - <组件>：<用途>（基于经验或 list_ports 实测确认）
2. 数据流拓扑
   - <源端口> → <目标端口>
   - 数据类型匹配检查：<每条连线>
3. 参数值与滑块映射
   - 所有可变数值通过 Number Slider 控制
   - <参数名> → <Slider 名称>（min~max, default）
4. 执行计划（batch 格式）
```

---

## 7. 搭建执行规范

| 规范 | 详情 |
|------|------|
| 排布方向 | 数据流从左到右 |
| 垂直对齐 | 同类组件 Y 值相同 |
| 间距 | X 间隔 ≈ 200，Y 间隔 ≈ 120 |
| 多路分支 | 用 Merge / Join 合并，不堆叠连线 |
| 关键输出 | 挂 Panel 验证 |
| 搭建前必读 | `list_ports` 实测目标组件端口 |
| 单条连线 | `add_wire` 独立操作 |
| 复杂拓扑 | `batch` 批量提交 |

---

## 8. 建模最佳实践（组件选型指引）

### 8.1 Range 的正确用法

Range 的精髓：**给定区间 + 分段数，生成等距序列**。
- Domain（D）：数据的**总区间**（如 0~22cm 高度范围）
- Steps（N）：**分段数**（如 30 段）
- 输出：N+1 个等距值（首尾包含区间端点）
- ❌ 错误：Domain=0~1 再乘系数 ← 多此一举
- ✅ 正确：Domain 直接设实际总区间

### 8.2 等距序列 → 用 Range，不用 Series + Multiply

| 场景 | 推荐组件 | 原因 |
|------|---------|------|
| 等间距排列、均匀渐变角度 | `Range`(Domain + Steps) | 一个组件搞定，无需额外 Multiply |
| 等差数列（不等距、自定义步长） | `Series` | 灵活控制起始值和步长 |

### 8.3 旋转 → 用 Rotate + Plane，不用 Rotate 3D

| 场景 | Plane 选择 | 效果 |
|------|-----------|------|
| 绕 Y 轴旋转 | `Rotate` + `XZ Plane` | XZ Plane 的 Z 轴 = 世界 Y |
| 绕 X 轴旋转 | `Rotate` + `YZ Plane` | YZ Plane 的 Z 轴 = 世界 X |
| 绕任意轴 | `Rotate 3D`(Center + Axis) | 灵活但组件更多 |

**旋转中心处理**：用 `Area` 组件获取几何体的 Centroid（质心），接入 `Rotate` 的 Plane 的 Origin 端口。

### 8.4 所有可变数值必须用 Number Slider

- **不得** 用 `set_param` 硬编码数值（如 `Pipe.R=0.1`）
- **必须** 创建 Number Slider 组件，将滑块输出接入目标端口
- 唯一例外：永远不会变的逻辑常量（如 `Rectangle.S=4` 固定不变时）

---

## 9. GH 8 Mac 端口名差异（速查）

> 完整坑点列表：`references/gh8-mac-pitfalls.md`

| 组件 | 输入端口的 Name/NickName | 说明 |
|------|------------------------|------|
| Circle | `P` (Plane), `R` (Radius) | ❌ 没有 N/Count 输入 |
| Move | `G` (Geometry), `T`/`Motion` (Vector) | ❌ 没有 V |
| Revolve | 不是 Revolve，是 `Revolution` | P=Curve, A=Axis, D=Domain |
| Panel | 自身为 IGH_Param | `set_param(comp_id, "", value)` |
| Boolean Toggle | 同上 | `set_param(comp_id, "", True/False)` |
| Colour Swatch | 同上 | `set_param(comp_id, "", [R,G,B])` |
| Construct Point | X / Y / Z | 每个端口单独 set_param |
| Interpolate | V=Vertices, D=Degree, P=Periodic, K=KnotStyle | 不是 IntCrv |
| Loft | C=Curves, O=Options | |
| XY Plane | O=Origin（Point） | 注意 Z 偏移 |

---

## 10. 失败重试套路

- `add_wire` 端口索引错 → `list_ports` 查可用端口
- `set_param` 失败 → 检查 GH 8 Mac 端口名差异（见上表 + `gh8-mac-pitfalls.md`）
- 命令出错 → 读 `references/troubleshooting.md` 的 5 步排查法
- `set_param` 对组件输入端口无效 → 改用 Number Slider 输出连线接入
- Range 的 Domain → 用 `Construct Domain` 组件，或 `"A_to_B"` 字符串格式

---

## 11. 何时需要前置研究 vs 直接规划

| 场景 | 建议 |
|------|------|
| 用户给了完整坐标和尺寸 | A 级 → 直接规划 |
| 用户说"做一个 XXX 模式" | B 级 → 经验匹配 + 规划 |
| 用户说"做一个 XXX 物体"（无具体尺寸） | C 级 → R1~R4 |
| B + 部分尺寸 | D 级 → 部分 R1~R4 |
| 选组件时不确定端口含义 | **任何时候都先 list_ports**，无论 A/B/C/D |
| 选组件时 GH API 不熟 | `debug_reflect` / `debug_search_types` / `debug_ctors` |
