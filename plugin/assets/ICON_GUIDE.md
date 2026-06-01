# AgentGrasshopper 插件 UI 图标规范

> 本文件说明图标需求 + 4 条产出路线的对比。
> 选好路线后，按对应章节执行。

## 图标最终要求

| 项 | 规格 |
|----|------|
| 主文件 | `plugin/assets/icon.png`（32×32 PNG 24-bit + Alpha） |
| 备选 | `plugin/assets/icon.ico`（可选，用于 Windows 多分辨率） |
| 尺寸 | **32×32 像素**（Grasshopper 组件图标标准） |
| 格式 | PNG 24-bit + Alpha 通道 |
| 主题 | 深色背景（GH 画布默认深灰 #1a1a1a）上需清晰可见 |
| 风格 | 线性/几何，简洁、像素精准、传递"信使 + 通信"概念 |

## 视觉方向建议

- **主色**：青蓝 `#4FC3F7`（象征 TCP 协议/数据流）
- **辅色**：白 `#FFFFFF` 或 深灰 `#1a1a1a`
- **元素候选**：
  - 字母 "H" 加一个箭头/信号线
  - 信使带翅膀的简化图形
  - 一个电路/数据流的简化曲线
  - 网格点阵（呼应 Grasshopper 的电池网格）
  - **鸟**（agent 信使的视觉隐喻）
- **避免**：渐变过强、阴影过深、文字细节、emoji 风格

---

## 4 条产出路线（按推荐度排序）

### 🥇 路线 A：手工设计（最可靠，30-60 分钟）

#### A1: Iconify（推荐，5-15 分钟）

1. 打开 https://icon-sets.iconify.design/
2. 搜索：`grasshopper`, `bug`, `ant`, `gear`, `rocket`, `signal`, `broadcast`, `network`
3. 选一个简洁的**线性**图标（24×24 outline 风格最容易改）
4. 点击图标 → "Get SVG" 或 "Get PNG"
5. 用 ImageMagick 或 sips 调整到 32×32 + 改色：

```bash
# 下载 SVG 后转 PNG
rsvg-convert -w 32 -h 32 icon.svg -o icon.png

# 或用 sips 调整已下载的 PNG
sips -z 32 32 icon-source.png --out icon.png

# 改主色为青蓝（如需）
# 用 ImageMagick: convert icon.png -fill '#4FC3F7' -colorize 100 icon.png
```

#### A2: Figma（最灵活，30 分钟）

1. Figma 新建设计稿，32×32 frame
2. 画简单几何（见"视觉方向建议"）
3. 描边 2px，圆角 4px
4. 导出 PNG @1x 和 @2x

#### A3: macOS Preview（最简，5 分钟）

```bash
# 1. 用 AppleScript 创建 32x32 透明画布
osascript -e 'tell application "Preview" to activate'
# 然后在 Preview 里：File → New from Clipboard → 调整大小到 32x32

# 2. 或用 Python + Pillow 一键生成
python3 -c "
from PIL import Image, ImageDraw
img = Image.new('RGBA', (32, 32), (0, 0, 0, 0))
draw = ImageDraw.Draw(img)
# 画一个 H 字母（白色）
# 简化：两条竖线 + 一条横线
draw.rectangle([8, 6, 12, 26], fill=(79, 195, 247, 255))   # 左竖
draw.rectangle([20, 6, 24, 26], fill=(79, 195, 247, 255))  # 右竖
draw.rectangle([8, 14, 24, 18], fill=(79, 195, 247, 255))  # 中横
img.save('icon.png')
print('✅ icon.png created')
"
```

### 🥈 路线 B：Open Design 的 imagegen 模式（10-20 分钟）

Open Design (`/Applications/Open Design.app`) 确实有 image generation 能力，只是**不在 prototype 模式，而在 image 模式**。

#### 步骤

1. 启动 `Open Design.app`
2. 在 picker 顶部 mode 下拉选 **"image"**（不是 prototype）
3. 选 `imagegen` 或 `imagen` skill
4. 写 prompt：

```
A 32x32 pixel-perfect app icon for a Grasshopper plugin.
Geometric mark: the letter H combined with a small signal wave
or upward arrow, in cyan #4FC3F7 on transparent background.
Clean vector lines, no gradients, no shadows, no text decoration.
Square aspect ratio. High contrast for tiny size rendering.
```

5. 生成 4-8 个变体，挑一个
6. 用 `image-enhancer` skill 放大优化（可选）
7. 导出 PNG（默认 1024×1024）

#### 后处理（重要，AI 图标需要这一步）

```bash
# 1. 缩小到 32×32
sips -z 32 32 source-1024.png --out icon.png

# 2. 检查尺寸
sips -g pixelHeight -g pixelWidth icon.png

# 3. 验证 alpha 通道
python3 -c "
from PIL import Image
img = Image.open('icon.png')
print(f'Mode: {img.mode}, Size: {img.size}')
assert img.size == (32, 32), 'Need 32x32'
assert img.mode == 'RGBA', 'Need alpha channel'
print('✅ Valid icon')
"
```

#### 可选：制作 ICO

```bash
# macOS 用 ImageMagick
convert icon.png -define icon:auto-resize=16,32,48,64,128,256 icon.ico
```

### 🥉 路线 C：混合方案（灵感 + 品质，20-30 分钟）

1. **Open Design `imagegen` 模式**：用方案 B 的 prompt 生成 1024×1024（5 分钟）
2. **提取视觉元素**：从中挑一个形状/概念（比如一个信号波形状）
3. **Figma/Preview 手工复刻**：按方案 A 在 32×32 像素精准画（15 分钟）

**优点**：AI 给灵感，手工保品质。

### ⚪ 路线 D：纯字母 H（保底方案，5 分钟）

如果其他路线都没时间/不喜欢，单字母"H"永远不会失败：

```bash
python3 -c "
from PIL import Image, ImageDraw, ImageFont
img = Image.new('RGBA', (32, 32), (0, 0, 0, 0))
draw = ImageDraw.Draw(img)
# 尝试几个粗体 sans-serif 字体
for font_path in ['/System/Library/Fonts/Helvetica.ttc',
                  '/System/Library/Fonts/SFNSMono.ttf',
                  '/Library/Fonts/Arial Bold.ttf']:
    try:
        font = ImageFont.truetype(font_path, 22)
        break
    except: continue
# 居中画 H
bbox = draw.textbbox((0, 0), 'H', font=font)
w, h = bbox[2] - bbox[0], bbox[3] - bbox[1]
draw.text(((32 - w) / 2 - bbox[0], (32 - h) / 2 - bbox[1] - 2),
          'H', fill=(79, 195, 247, 255), font=font)
img.save('icon.png')
print('✅ icon.png with H letter created')
"
```

然后可以加装饰：
- 右下角加一个小三角箭头（信使）
- 顶部加 1-2 像素的横线（信号）

---

## 嵌入方式（不论用哪条路线，嵌入方式相同）

### 方案 1：Embedded Resource（推荐）

修改 `plugin/AgentGrasshopper.csproj`：

```xml
<ItemGroup>
  <EmbeddedResource Include="assets/icon.png" />
</ItemGroup>
```

在 `plugin/AgentGrasshopperServer.cs` 启动时通过反射注入到 GH 组件的 Icon 字段（GH 内部用 `Bitmap` 缓存）：

```csharp
// 在 GH_Component.Attributes 初始化后
var assembly = Assembly.GetExecutingAssembly();
using (var stream = assembly.GetManifestResourceStream("AgentGrasshopper.assets.icon.png"))
{
    if (stream != null)
    {
        var bitmap = new Bitmap(stream);
        // 反射设置 Icon 字段
        var iconField = typeof(GH_Attributes<IGH_Component>).GetField("m_icon",
            BindingFlags.NonPublic | BindingFlags.Instance);
        // ... 或通过其他公开 API
    }
}
```

**当前实现状态**：AssemblyInfo.cs 已写好引用，但 AgentGrasshopperServer.cs 中尚未注入 icon 字段。如需开启，**需修改 AgentGrasshopperServer.cs 添加反射代码**（约 10 行）。

### 方案 2：暂不嵌入（最简）

- `plugin/assets/` 放好 `icon.png`
- 文档中说明用户可手动引用
- 插件功能完全不受影响

**推荐先走方案 2**，等图标定稿后再做方案 1。

---

## 验证清单

```bash
# 1. 文件存在 + 尺寸正确
ls -la plugin/assets/icon.png
sips -g pixelHeight -g pixelWidth plugin/assets/icon.png
# 期望：32 32

# 2. alpha 通道
python3 -c "from PIL import Image; img = Image.open('plugin/assets/icon.png'); assert img.mode == 'RGBA'; print('✅')"

# 3. 部署插件
python skills/agent-grasshopper/scripts/deploy_plugin.py

# 4. 完全退出 Rhino + 重启
pkill -9 -f Rhinoceros
python skills/agent-grasshopper/scripts/launch_with_check.py

# 5. 打开 GH → 看组件标签页/图标是否更新
```

---

## 推荐决策

| 你的情况 | 推荐路线 |
|----------|----------|
| 想快速搞定（< 15 分钟） | A3 (Preview/Python) 或 D (单字母 H) |
| 想要专业品质 + 愿意花 30 分钟 | A1 (Iconify) 或 A2 (Figma) |
| 想要 AI 生成 + 不在意精度 | B (Open Design imagegen) |
| 想要 AI 灵感 + 手工品质 | C (混合) |

**我的首选**：先 A1 Iconify 5 分钟试一下，不满意再走 D 单字母 H 保底。

---

## Open Design 用法速查（给本任务）

| 任务 | 操作 |
|------|------|
| 启动 | 打开 `/Applications/Open Design.app` |
| 选模式 | 顶部下拉选 `image`（不是 prototype） |
| 选 skill | `imagegen`（OpenAI）或 `imagen`（Google） |
| 触发词 | "icon design"、"create image" |
| 输出 | 1024×1024 PNG → 缩小到 32×32 |
| 完整能力 | 137 skills / 71 design systems / 5 视觉方向（用于 HTML 不是 icon） |

**关键认知**：Open Design 的 `prototype` 模式是给 app/web 用的；`image` 模式才是产 PNG/封面/icon 的正确入口。

---

## 文件清单（路线完成后）

```
plugin/assets/
├── ICON_GUIDE.md          (本文件)
├── icon-source.svg        ← 原始矢量（Phosphor hand-pointing，#4FC3F7）
├── icon.png               ← 32×32 PNG，alpha 通道
├── icon-256.png           ← 256×256 高清预览
├── icon-preview.png       ← 256×256 + 深色背景（模拟 GH 画布）
├── icon.ico               ← 7 尺寸多分辨率（16/24/32/48/64/128/256）
└── postprocess_icon.py    ← 一键后处理脚本
```

## ✅ 2026-06-01 已完成（含嵌入到 .gha）

**采用路线 A1（Iconify 改色）**：
- 来源：Phosphor Icons `bird`（SVG 256×256 viewBox，鸟的轮廓 + 翅膀张开）
- 改色：`#4FC3F7`（青蓝，呼应 AgentGrasshopper 视觉）
- 工具链：`sips` (macOS CoreSVG) → 32×32 PNG → `Pillow` 多分辨率 ICO

**生成产物**：
- `icon.png` — 1063 字节，32×32 RGBA ✅
- `icon.ico` — 91.5 KB，7 尺寸多分辨率（Windows 用）✅
- `icon-256.png` — 2.4 KB，用于文档预览
- `icon-preview.png` — 2.8 KB，模拟 GH 画布深色背景（#1a1a1a）

**嵌入到 .gha**（已完成）：
- `AgentGrasshopper.csproj` 添加 `<EmbeddedResource Include="assets/icon.png" />`
- `AssemblyInfo.cs` 在静态构造函数中加载嵌入资源（`AgentGrasshopper.assets.icon.png`）
- 重写 `GH_AssemblyInfo.Icon` 属性返回加载的 `Bitmap`
- 添加 `System.Drawing.Common` NuGet 引用
- 构建成功（1 个 CA1416 平台警告，macOS 上 Bitmap 只读操作完全支持）
- 验证：.gha 实际包含 1 个 32×32 PNG 资源（1063 字节，@ offset 377856）
- 已通过 `deploy_plugin.py` 部署到 Rhino Plug-ins 目录（372.0 KB）

**效果**：在 GH 默认深色画布上呈现青色"鸟"形态（agent 信使的视觉隐喻）。

## 嵌入方式（最终实现）

```csharp
// AssemblyInfo.cs
private static Bitmap _icon;

static AgentGrasshopper_AssemblyInfo()
{
    // ... _server.Start() ...
    
    // 加载嵌入资源
    var asm = Assembly.GetExecutingAssembly();
    using (var stream = asm.GetManifestResourceStream("AgentGrasshopper.assets.icon.png"))
    {
        if (stream != null) _icon = new Bitmap(stream);
    }
}

public override Bitmap Icon => _icon ?? base.Icon;
```

> **注意**：`GH_AssemblyInfo.Icon` 是 `Bitmap { get; }` 公开可重写属性，
> 不需要反射注入到 `GH_Component.Attributes`（那是组件级图标）。
> 这里的 `Icon` 是**程序集级图标**，显示在 GH 组件面板底部"作者"区域和
> F1 帮助对话框的"GHA Info"页。

## 重要：图标的实际作用范围

> **这个图标不会出现在 GH 标签栏或组件面板**。AgentGrasshopper 原本是后台服务，
> 没有注册任何 `GH_Component` 派生类，所以 GH 不会在面板里显示它。
> 嵌入图标的目的是给**开发者**和**调试者**用：

| 位置 | 看得到吗 | 何时 |
|------|---------|------|
| F1 帮助 → GHA Info 对话框 | ✅ | 在任意 GH 画布上选中一个组件 → F1 → GHA Information → 看图标 |
| Special Folders 文件列表 | ⚠️ macOS 看 Finder 图标 | File → Special Folders → Components Folder → 右键 AgentGrasshopper.gha |
| **GH 标签栏** | ❌ **永远不显示** | 这是设计取舍：注册 Category 就要注册组件，我们不要 |
| **组件面板** | ⚠️ **v0.2 起显示 1 个** | "Bridge Status" 组件，Category=AgentGrasshopper，SubCategory=Status |

**v0.2 新增 "Bridge Status" 组件**（指示灯）：
- Agent 启动会话时自动放到画布（也可手动拖）
- 组件本体右上角画一个**彩色圆点**：
  - 🟢 **绿** (76,195,112) = server 在听、运行正常
  - 🟡 **黄** (255,193,7) = server 在听但有 runtime warning（比如通信异常、端口被占等）
  - ⚪ **浅灰** (120,120,120) = server 没启动（.gha 未加载或异常）
- 输出端口：`Running` (B) / `Clients` (I) / `Status` (S)
- 1Hz 自动刷新（System.Threading.Timer）
- 这是**画布上的"指示灯"**——人拖出来就能看到 agent 是否在连
- **设计取舍**：不区分"刚刚连"还是"5 分钟前连过"——避免颜色细微变化干扰判断

## 真机验证（待人工执行）

- [ ] 完全退出 Rhino 8
- [ ] 启动 Rhino 8 + 打开 GH + 新建文件
- [ ] 放任意一个组件 → 选中 → F1
- [ ] F1 帮助里点 "GHA Information" 标签
- [ ] 应该看到青色鸟图标
- [ ] 看不到 → 排查：
  - 完全退出 Rhino 了吗？
  - .gha 部署到位了吗？
  - PNG 资源真的嵌入了？（用 mono.cecil 或 strings 验证）
