#!/usr/bin/env python3
"""启动 Rhino 8 + Grasshopper（含 AgentGrasshopper 插件），并验证 TCP 链路。

特性：
- 检测 Rhino 是否已运行（避免重复启动）
- 支持多模板选择（default/cm/mm）
- 等待 AgentGrasshopper TCP:18792 就绪
- 调用 agent_grasshopper_client.ping() 验证

依赖：restart_rhino.py（提供低层启动逻辑）+ agent_grasshopper_client.py
"""
import argparse
import socket
import subprocess
import sys
import time
from pathlib import Path

SCRIPT_DIR = Path(__file__).resolve().parent
sys.path.insert(0, str(SCRIPT_DIR))

TCP_HOST = "127.0.0.1"
TCP_PORT = 18792

TEMPLATES = {
    "default": "小模型-米",
    "cm": "小模型-厘米",
    "mm": "小模型-毫米",
}


def log(msg: str) -> None:
    print(f"[{time.strftime('%H:%M:%S')}] {msg}", flush=True)


def is_rhino_running() -> bool:
    """检测 Rhino 8 是否已在运行。"""
    try:
        result = subprocess.run(
            ["pgrep", "-f", "Rhinoceros"],
            capture_output=True, text=True, timeout=5,
        )
        return result.returncode == 0 and bool(result.stdout.strip())
    except Exception as e:
        log(f"WARN: pgrep 失败：{e}，按未运行处理")
        return False


def wait_tcp(host: str, port: int, retries: int = 30, delay: float = 1.0) -> bool:
    for i in range(retries):
        try:
            s = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            s.settimeout(1.5)
            s.connect((host, port))
            s.close()
            return True
        except (ConnectionRefusedError, OSError):
            if i < retries - 1:
                time.sleep(delay)
    return False


def open_grasshopper_window() -> None:
    """通过 AppleScript 打开 GH 窗口（开 _grasshopper 命令 + 关闭 Start Page）。"""
    log("Opening Grasshopper via AppleScript...")
    subprocess.run(
        [
            "osascript", "-e",
            'tell application "Rhino 8" to activate',
            "-e", "delay 0.3",
            "-e", 'tell application "System Events"',
            "-e", "  key code 53",  # Escape
            "-e", "  delay 0.2",
            # 剪贴板粘贴避免中文输入法问题
            "-e", '  set the clipboard to "_grasshopper"',
            "-e", "  delay 0.1",
            "-e", '  keystroke "v" using command down',
            "-e", "  delay 0.3",
            "-e", "  key code 36",  # Enter
            "-e", "  delay 3",
            "-e", "  key code 53",  # Escape dismiss Start Page
            "-e", "  delay 0.3",
            "-e", "  key code 53",
            "-e", "end tell",
        ],
        capture_output=True, timeout=20,
    )


def select_template(template_name: str) -> None:
    """运行 'New' 命令并选择指定模板（通过剪贴板粘贴中文模板名）。"""
    log(f"Creating new document with template: {template_name}")
    subprocess.run(
        [
            "osascript", "-e",
            'tell application "Rhino 8" to activate',
            "-e", "delay 0.5",
            "-e", 'tell application "System Events"',
            "-e", '  keystroke "n" using {command down}',
            "-e", "  delay 1.5",
            f'-e "  set the clipboard to \\"{template_name}\\""',
            "-e", "  delay 0.2",
            "-e", '  keystroke "v" using command down',
            "-e", "  delay 0.5",
            "-e", "  key code 36",  # Enter
            "-e", "  delay 2",
            "-e", "end tell",
        ],
        capture_output=True, timeout=30,
    )


def launch_rhino() -> None:
    """启动 Rhino 8.app 并等待 UI 加载。"""
    log("Launching Rhino 8...")
    subprocess.Popen(["open", "/Applications/Rhino 8.app"])
    log("Waiting 8 seconds for Rhino UI to load...")
    time.sleep(8)


def main() -> int:
    parser = argparse.ArgumentParser(description="启动 Rhino + Grasshopper + 验证 AgentGrasshopper")
    parser.add_argument(
        "--template",
        choices=list(TEMPLATES.keys()),
        default="default",
        help="新文档模板（默认：小模型-米）",
    )
    parser.add_argument(
        "--list",
        action="store_true",
        help="列出所有可用模板并退出",
    )
    parser.add_argument(
        "--no-template",
        action="store_true",
        help="跳过新建文档/选模板步骤（已运行 Rhino 但未开文件时用）",
    )
    parser.add_argument(
        "--tcp-timeout",
        type=int, default=30,
        help="等待 AgentGrasshopper TCP 就绪的最大秒数（默认 30）",
    )
    args = parser.parse_args()

    if args.list:
        log("可用模板：")
        for k, v in TEMPLATES.items():
            log(f"  {k:8s} → {v}")
        return 0

    template_name = TEMPLATES[args.template]
    log(f"Template: {args.template} ({template_name})")

    if is_rhino_running():
        log("Rhino 8 已在运行，跳过启动步骤")
    else:
        launch_rhino()

    if not args.no_template:
        select_template(template_name)

    open_grasshopper_window()

    log(f"Waiting for AgentGrasshopper TCP {TCP_HOST}:{TCP_PORT} ready...")
    if not wait_tcp(TCP_HOST, TCP_PORT, retries=args.tcp_timeout):
        log(f"ERROR: AgentGrasshopper TCP 未就绪（{args.tcp_timeout}s 超时）")
        log("请检查：1) AgentGrasshopper.gha 是否已部署 2) GH 窗口是否已加载 3) 端口 18792 是否被占用")
        return 1

    log("TCP ready. Verifying with ping()...")
    try:
        from agent_grasshopper_client import AgentGrasshopperClient
        client = AgentGrasshopperClient()
        resp = client.ping()
        if resp.status == "ok":
            log(f"✅ AgentGrasshopper ready! ping → {resp.result}")
            return 0
        else:
            log(f"ERROR: ping failed: {resp.message}")
            return 1
    except ImportError:
        log("WARN: 无法导入 agent_grasshopper_client（跳过 ping 验证）")
        log("✅ TCP ready (无 ping 验证)")
        return 0
    except Exception as e:
        log(f"ERROR: ping 异常：{e}")
        return 1


if __name__ == "__main__":
    sys.exit(main())
