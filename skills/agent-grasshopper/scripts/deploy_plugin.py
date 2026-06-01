#!/usr/bin/env python3
"""部署 AgentGrasshopper 插件到 Rhino 8 Plug-ins 目录。

行为：
- 找到编译产物（默认 plugin/bin/Release/net7.0/AgentGrasshopper.gha）
- 复制到 ~/Library/Application Support/McNeel/Rhinoceros/8.0/Plug-ins/Grasshopper (...)/Libraries/AgentGrasshopper.gha
- 对比 hash 决定是否覆盖
- 退出码 0=已部署，1=失败
"""
import argparse
import hashlib
import shutil
import sys
from pathlib import Path

PLUGINS_REL = (
    "Library/Application Support/McNeel/Rhinoceros/8.0/"
    "Plug-ins/Grasshopper (b45a29b1-4343-4035-989e-044e8580d9cf)/Libraries"
)
PLUGIN_NAME = "AgentGrasshopper.gha"


def log(msg: str) -> None:
    print(f"[deploy] {msg}", flush=True)


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(8192), b""):
            h.update(chunk)
    return h.hexdigest()


def find_gha(package_root: Path) -> Path:
    """查找已编译的 .gha，允许多个候选位置。"""
    candidates = [
        package_root / "plugin" / "bin" / "Release" / "net7.0" / PLUGIN_NAME,
        package_root / "plugin" / "bin" / "Debug" / "net7.0" / PLUGIN_NAME,
        package_root / "plugin" / "bin" / "Release" / "net7.0-windows" / PLUGIN_NAME,
    ]
    for c in candidates:
        if c.exists():
            return c
    return candidates[0]


def main() -> int:
    parser = argparse.ArgumentParser(description="部署 AgentGrasshopper 插件到 Rhino Plug-ins 目录")
    parser.add_argument(
        "--gha",
        type=Path,
        default=None,
        help="手动指定 .gha 路径（默认查找 plugin/bin/）",
    )
    parser.add_argument(
        "--package-root",
        type=Path,
        default=Path(__file__).resolve().parents[3],
        help="agent-grasshopper 根目录（默认自动推断）",
    )
    parser.add_argument(
        "--force",
        action="store_true",
        help="即使 hash 相同也强制覆盖",
    )
    args = parser.parse_args()

    gha = args.gha or find_gha(args.package_root)
    if not gha.exists():
        log(f"ERROR: 找不到 .gha 文件：{gha}")
        log("请先编译插件：cd plugin && dotnet build -c Release")
        return 1

    dest_dir = Path.home() / PLUGINS_REL
    dest = dest_dir / PLUGIN_NAME

    try:
        dest_dir.mkdir(parents=True, exist_ok=True)
    except Exception as e:
        log(f"ERROR: 无法创建目标目录 {dest_dir}: {e}")
        return 1

    if dest.exists() and not args.force:
        try:
            if sha256(gha) == sha256(dest):
                log(f"OK: 已部署（hash 匹配），无需覆盖：{dest}")
                return 0
        except Exception as e:
            log(f"WARN: hash 对比失败：{e}，继续复制")

    try:
        shutil.copy2(gha, dest)
        size_kb = dest.stat().st_size / 1024
        log(f"OK: 已部署 {dest} ({size_kb:.1f} KB)")
        log("⚠️  必须完全退出 Rhino 再启动才能加载新插件（GH 不支持热更新）")
        return 0
    except Exception as e:
        log(f"ERROR: 复制失败：{e}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
