"""AgentGrasshopper 135 条命令测试骨架。

运行：
    python tests/test_commands.py

前提：
    - Rhino + Grasshopper 已启动
    - AgentGrasshopper.gha 已部署
    - python skills/agent-grasshopper/scripts/launch_with_check.py 已成功

完整测试覆盖：
    - ping
    - 12 类命令（每类至少 1 条）
    - batch
    - subscribe (单独测试)
"""
from __future__ import annotations

import sys
import time
from pathlib import Path

# 添加 agent_grasshopper_client.py 到路径
SCRIPT_DIR = Path(__file__).resolve().parents[1] / "skills" / "agent-grasshopper" / "scripts"
sys.path.insert(0, str(SCRIPT_DIR))

from agent_grasshopper_client import AgentGrasshopperClient, GHResponse  # noqa: E402

# ============================================================
# 测试工具
# ============================================================

PASS = 0
FAIL = 0


def check(label: str, resp: GHResponse, expected_status: str = "ok") -> bool:
    global PASS, FAIL
    ok = resp.status == expected_status
    marker = "✅" if ok else "❌"
    print(f"  {marker} {label}: status={resp.status} result={str(resp.result)[:80]}")
    if ok:
        PASS += 1
    else:
        FAIL += 1
        print(f"     message: {resp.message}")
    return ok


def section(title: str) -> None:
    print(f"\n--- {title} ---")


# ============================================================
# 测试
# ============================================================

def test_core(client: AgentGrasshopperClient) -> None:
    section("CORE")
    check("ping", client.ping())
    check("get_gh_version", client.get_gh_version())
    check("get_solution_state", client.get_solution_state())
    check("get_doc_info", client.get_doc_info())


def test_crud(client: AgentGrasshopperClient) -> None:
    section("CRUD")
    check("new_gh_file", client.new_gh_file())
    check("get_canvas (empty)", client.get_canvas())
    check("add_component (Rectangle)", client.add_component("Rectangle", 200, 600))
    check("get_canvas (1 comp)", client.get_canvas())
    check("find_component", client.find_component("Rectangle"))
    check("search_components", client.search_components("Rect"))


def test_data(client: AgentGrasshopperClient) -> None:
    section("DATA")
    # 找一个 Number Slider 测试
    canvas = client.get_canvas().result or []
    if canvas:
        comp_id = canvas[0]["id"]
        check("list_ports", client.list_ports(comp_id))
        check("get_slider_range", client.get_slider_range(comp_id))


def test_select(client: AgentGrasshopperClient) -> None:
    section("SELECT")
    check("get_selection", client.get_selection())
    check("select_all", client.select_all())
    check("get_selection_count", client.get_selection_count())
    check("deselect_all", client.deselect_all())
    check("invert_selection", client.invert_selection())
    check("deselect_all (cleanup)", client.deselect_all())


def test_wire(client: AgentGrasshopperClient) -> None:
    section("WIRE")
    check("get_all_wires", client.get_all_wires())
    check("get_wire_count", client.get_wire_count())
    check("get_connectivity", client.get_connectivity())


def test_edit(client: AgentGrasshopperClient) -> None:
    section("EDIT")
    check("get_enabled_objects", client.get_enabled_objects())
    check("get_disabled_objects", client.get_disabled_objects())
    check("list_groups", client.list_groups())
    check("get_undo_state", client.get_undo_state())


def test_view(client: AgentGrasshopperClient) -> None:
    section("VIEW")
    check("zoom_extents", client.zoom_extents())
    check("get_viewport", client.get_viewport())
    check("get_canvas_stats", client.get_canvas_stats())
    check("invalidate_canvas", client.invalidate_canvas())


def test_cluster(client: AgentGrasshopperClient) -> None:
    section("CLUSTER")
    check("list_clusters", client.list_clusters())


def test_preview(client: AgentGrasshopperClient) -> None:
    section("PREVIEW")
    check("get_preview_mode", client.get_preview_mode())
    check("get_preview_colour", client.get_preview_colour())


def test_settings(client: AgentGrasshopperClient) -> None:
    section("SETTINGS")
    check("list_settings_categories", client.list_settings_categories())
    check("get_folders", client.get_folders())
    check("get_component_server_info", client.get_component_server_info())


def test_bake(client: AgentGrasshopperClient) -> None:
    section("BAKE")
    check("get_active_rhino_doc", client.get_active_rhino_doc())


def test_debug(client: AgentGrasshopperClient) -> None:
    section("DEBUG")
    check("debug_search_types", client.debug_search_types("Slider"))


def test_batch(client: AgentGrasshopperClient) -> None:
    section("BATCH")
    resp = client.batch([
        {"action": "ping"},
        {"action": "get_gh_version"},
    ])
    check("batch (ping + version)", resp)


# ============================================================
# 主入口
# ============================================================

def main() -> int:
    global PASS, FAIL
    print("=" * 60)
    print("AgentGrasshopper 135 命令测试")
    print("=" * 60)

    try:
        client = AgentGrasshopperClient()
    except Exception as e:
        print(f"FATAL: 无法连接 AgentGrasshopper: {e}")
        print("请先运行：python skills/agent-grasshopper/scripts/launch_with_check.py")
        return 1

    # 1. ping 必须先成功
    if client.ping().status != "ok":
        print("FATAL: AgentGrasshopper TCP 不可达")
        return 1

    # 2. 跑所有类
    test_core(client)
    test_crud(client)
    test_data(client)
    test_select(client)
    test_wire(client)
    test_edit(client)
    test_view(client)
    test_cluster(client)
    test_preview(client)
    test_settings(client)
    test_bake(client)
    test_debug(client)
    test_batch(client)

    # 3. 总结
    total = PASS + FAIL
    print("\n" + "=" * 60)
    print(f"结果: {PASS}/{total} 通过, {FAIL} 失败")
    print("=" * 60)

    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
