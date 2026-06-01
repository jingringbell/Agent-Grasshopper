#!/usr/bin/env python3
"""图标后处理工具：把任意来源的图标标准化为 32×32 PNG + 可选 ICO。

支持的输入：
- 任意尺寸 PNG / JPG / SVG
- 透明背景（推荐）
- 已生成的 1024×1024 概念图（AI 出图）

输出：
- plugin/assets/icon.png  (32×32 RGBA)
- plugin/assets/icon.ico  (多分辨率，仅 macOS/Windows)

用法：
    python3 postprocess_icon.py path/to/source.png
    python3 postprocess_icon.py path/to/source.svg
    python3 postprocess_icon.py  # 交互式选择
"""
import argparse
import shutil
import sys
from pathlib import Path

try:
    from PIL import Image
except ImportError:
    print("ERROR: 需要 Pillow。安装：pip3 install Pillow")
    sys.exit(1)


SCRIPT_DIR = Path(__file__).resolve().parent
DEFAULT_OUTPUT_DIR = SCRIPT_DIR


def log(msg: str) -> None:
    print(f"[icon-postprocess] {msg}", flush=True)


def resize_to_32(src: Path, dst: Path) -> None:
    """用 LANCZOS 重采样缩小到 32×32，保留 alpha 通道。"""
    img = Image.open(src)
    if img.mode != "RGBA":
        log(f"转换 mode: {img.mode} → RGBA")
        img = img.convert("RGBA")

    # 大图缩小用 LANCZOS，小图放大用 NEAREST 保持锐度
    if img.size[0] >= 64:
        resized = img.resize((32, 32), Image.Resampling.LANCZOS)
        log(f"缩小: {img.size} → 32x32 (LANCZOS)")
    else:
        resized = img.resize((32, 32), Image.Resampling.NEAREST)
        log(f"缩放: {img.size} → 32x32 (NEAREST)")

    resized.save(dst, "PNG", optimize=True)
    size_kb = dst.stat().st_size / 1024
    log(f"✅ 输出: {dst} ({size_kb:.1f} KB)")


def make_ico(src_png: Path, dst_ico: Path) -> bool:
    """从 32×32 PNG 生成多分辨率 ICO。"""
    try:
        img = Image.open(src_png)
        # ICO 格式在 Pillow 中需要 sizes 参数
        sizes = [(16, 16), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
        # 准备各尺寸
        imgs = [img.resize(s, Image.Resampling.LANCZOS) for s in sizes]
        # 第一个图作为主图，其余作为 sizes
        imgs[0].save(
            dst_ico,
            format="ICO",
            sizes=sizes,
            append_images=imgs[1:],
        )
        size_kb = dst_ico.stat().st_size / 1024
        log(f"✅ 输出: {dst_ico} ({size_kb:.1f} KB, {len(sizes)} sizes)")
        return True
    except Exception as e:
        log(f"⚠️  ICO 生成失败（macOS 上常见，Windows 需要）: {e}")
        return False


def verify(png: Path) -> bool:
    """验证图标是否符合规范。"""
    try:
        img = Image.open(png)
        assert img.size == (32, 32), f"尺寸不对: {img.size} (需要 32x32)"
        assert img.mode == "RGBA", f"模式不对: {img.mode} (需要 RGBA)"

        # 检查 alpha 通道实际有效
        if img.mode == "RGBA":
            alpha = img.split()[-1]
            extrema = alpha.getextrema()
            log(f"alpha 范围: {extrema}")
            if extrema == (255, 255):
                log("⚠️  没有 alpha 透明（如需透明背景，请用支持透明的源图）")

        log("✅ 验证通过")
        return True
    except AssertionError as e:
        log(f"❌ 验证失败: {e}")
        return False
    except Exception as e:
        log(f"❌ 验证出错: {e}")
        return False


def main() -> int:
    parser = argparse.ArgumentParser(description="图标后处理：标准化为 32×32 PNG")
    parser.add_argument("source", nargs="?", type=Path, help="源图路径（PNG/JPG/SVG）")
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=DEFAULT_OUTPUT_DIR,
        help="输出目录（默认：脚本所在目录 = plugin/assets/）",
    )
    parser.add_argument(
        "--no-ico",
        action="store_true",
        help="不生成 ICO（仅 PNG）",
    )
    args = parser.parse_args()

    src = args.source
    if src is None:
        # 交互式：找当前目录的 PNG
        candidates = list(Path.cwd().glob("*.png")) + list(Path.cwd().glob("*.jpg"))
        if not candidates:
            log("ERROR: 当前目录没有 PNG/JPG 文件")
            return 1
        log("候选文件：")
        for i, c in enumerate(candidates, 1):
            log(f"  {i}. {c.name}")
        log("输入编号选择（或回车选第一个）：")
        try:
            choice = input("> ").strip()
            idx = int(choice) - 1 if choice else 0
            src = candidates[idx]
        except (ValueError, IndexError):
            log("无效选择")
            return 1

    if not src.exists():
        log(f"ERROR: 源文件不存在: {src}")
        return 1

    args.out_dir.mkdir(parents=True, exist_ok=True)
    dst_png = args.out_dir / "icon.png"
    dst_ico = args.out_dir / "icon.ico"

    log(f"源: {src} ({src.stat().st_size / 1024:.1f} KB)")

    # 1. 缩放到 32×32
    resize_to_32(src, dst_png)

    # 2. 验证
    if not verify(dst_png):
        return 1

    # 3. 生成 ICO
    if not args.no_ico:
        make_ico(dst_png, dst_ico)

    log("")
    log("🎉 完成。下一步：")
    log("   1. 在 plugin/AgentGrasshopper.csproj 加 <EmbeddedResource Include=\"assets/icon.png\" />")
    log("   2. cd plugin && dotnet build -c Release")
    log("   3. python ../skills/agent-grasshopper/scripts/deploy_plugin.py")
    log("   4. 完全退出 Rhino + 重启，验证 GH 标签页图标")

    return 0


if __name__ == "__main__":
    sys.exit(main())
