import json
import socket
import subprocess
import threading
import time
from dataclasses import dataclass, field
from typing import Any, Callable, Optional, Union


@dataclass
class GHComponent:
    id: str
    name: str
    type: str


@dataclass
class GHResponse:
    status: str  # "ok" or "error"
    result: Any = None
    message: str = ""


class AgentGrasshopperClient:
    """Python client for AgentGrasshopper Grasshopper plugin (TCP bridge on port 18792)."""

    def _send(self, action: str, params: Optional[dict] = None) -> GHResponse:
        cmd = {"action": action}
        if params:
            cmd["params"] = params
        payload = json.dumps(cmd) + "\n"

        sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        sock.settimeout(self.timeout)
        try:
            sock.connect((self.host, self.port))
            sock.sendall(payload.encode())
            data = sock.recv(65536).decode()
        except socket.timeout:
            return GHResponse("error", message="connection timed out")
        except ConnectionRefusedError:
            return GHResponse("error", message="connection refused — is AgentGrasshopper loaded in Grasshopper?")
        except Exception as e:
            return GHResponse("error", message=str(e))
        finally:
            sock.close()

        try:
            resp = json.loads(data)
        except json.JSONDecodeError:
            return GHResponse("error", message=f"invalid JSON response: {data}")

        return GHResponse(
            status=resp.get("status", "error"),
            result=resp.get("result"),
            message=resp.get("message", ""),
        )

    def ping(self) -> GHResponse:
        """Test connectivity to the Grasshopper plugin."""
        return self._send("ping")

    def get_selection(self) -> GHResponse:
        """Return all currently selected components on the canvas."""
        return self._send("get_selection")

    def get_selection_count(self) -> GHResponse:
        """Return the number of selected components."""
        return self._send("get_selection_count")

    def select_objects(self, ids: list) -> GHResponse:
        """Select specific components by list of GUID strings."""
        return self._send("select_objects", {"commands": ids})

    def deselect_objects(self, ids: list) -> GHResponse:
        """Deselect specific components by list of GUID strings."""
        return self._send("deselect_objects", {"commands": ids})

    def select_all(self) -> GHResponse:
        """Select every component on the canvas."""
        return self._send("select_all")

    def deselect_all(self) -> GHResponse:
        """Deselect every component on the canvas."""
        return self._send("deselect_all")

    def invert_selection(self) -> GHResponse:
        """Invert the current selection."""
        return self._send("invert_selection")

    def select_by_type(self, type_query: str) -> GHResponse:
        """Select all components whose type name contains the query string."""
        return self._send("select_by_type", {"type": type_query})

    def select_by_name(self, name_query: str) -> GHResponse:
        """Select all components whose Name or NickName contains the query."""
        return self._send("select_by_name", {"name": name_query})

    def expand_selection(self) -> GHResponse:
        """Expand selection outward along wires — also select connected components."""
        return self._send("expand_selection")

    def filter_selected(self, type_query: str = "", name_query: str = "", keyword: str = "") -> GHResponse:
        """Filter current selection, deselecting non-matching objects.
        
        Args:
            type_query: Keep only components whose type name contains this string
            name_query: Keep only components whose Name/NickName contains this string
            keyword: Keep only components matching any field containing this string
        """
        params = {}
        if type_query:
            params["type"] = type_query
        if name_query:
            params["name"] = name_query
        if keyword:
            params["keyword"] = keyword
        return self._send("filter_selected", params)

    def enable_objects(self, ids: list) -> GHResponse:
        """Enable specific components by list of GUID strings."""
        return self._send("enable_objects", {"commands": ids})

    def disable_objects(self, ids: list) -> GHResponse:
        """Disable specific components by list of GUID strings."""
        return self._send("disable_objects", {"commands": ids})

    def toggle_enabled(self, ids: list) -> GHResponse:
        """Toggle enabled state for specific components."""
        return self._send("toggle_enabled", {"commands": ids})

    def get_enabled_objects(self) -> GHResponse:
        """Return all enabled components on the canvas."""
        return self._send("get_enabled_objects")

    def get_disabled_objects(self) -> GHResponse:
        """Return all disabled components on the canvas."""
        return self._send("get_disabled_objects")

    def set_enabled_flags(self, ids: list, enabled: bool) -> GHResponse:
        """Batch-set enabled state for specific components."""
        return self._send("set_enabled_flags", {"commands": ids, "enabled": enabled})

    def enable_all(self) -> GHResponse:
        """Enable every component on the canvas."""
        return self._send("enable_all")

    def disable_all(self) -> GHResponse:
        """Disable every component on the canvas."""
        return self._send("disable_all")

    def hide_objects(self, ids: list) -> GHResponse:
        """Hide specific components (set preview hidden)."""
        return self._send("hide_objects", {"commands": ids})

    def show_objects(self, ids: list) -> GHResponse:
        """Show specific components (unhide preview)."""
        return self._send("show_objects", {"commands": ids})

    def undo(self) -> GHResponse:
        """Undo the last action."""
        return self._send("undo")

    def redo(self) -> GHResponse:
        """Redo the last undone action."""
        return self._send("redo")

    def get_undo_state(self) -> GHResponse:
        """Return undo/redo counts and first action names."""
        return self._send("get_undo_state")

    def clear_undo_history(self) -> GHResponse:
        """Clear all undo and redo history."""
        return self._send("clear_undo_history")

    def create_group(self, ids: Optional[list] = None, name: Optional[str] = None) -> GHResponse:
        """Create a group containing the specified component IDs."""
        params = {}
        if ids is not None:
            params["commands"] = ids
        if name is not None:
            params["name"] = name
        return self._send("create_group", params)

    def delete_group(self, group_id: str) -> GHResponse:
        """Delete a group by its ID."""
        return self._send("delete_group", {"component_id": group_id})

    def list_groups(self) -> GHResponse:
        """List all groups on the canvas."""
        return self._send("list_groups")

    def add_to_group(self, group_id: str, ids: list) -> GHResponse:
        """Add components to a group."""
        return self._send("add_to_group", {"component_id": group_id, "commands": ids})

    def remove_from_group(self, group_id: str, ids: list) -> GHResponse:
        """Remove components from a group."""
        return self._send("remove_from_group", {"component_id": group_id, "commands": ids})

    def rename_group(self, group_id: str, name: str) -> GHResponse:
        """Rename a group."""
        return self._send("rename_group", {"component_id": group_id, "name": name})

    def set_group_color(self, group_id: str, rgb: list) -> GHResponse:
        """Set group color as [R, G, B] list."""
        return self._send("set_group_color", {"component_id": group_id, "value_raw": rgb})

    def get_group_info(self, group_id: str) -> GHResponse:
        """Get detailed info about a group."""
        return self._send("get_group_info", {"component_id": group_id})

    def get_objects_in_group_by_name(self, name: str) -> GHResponse:
        """Find a group by name and return all objects inside it.
        
        Args:
            name: The group's nickname/name to search for
        """
        return self._send("get_objects_in_group_by_name", {"name": name})

    def align_objects(self, mode: str, ids: Optional[list] = None) -> GHResponse:
        """Align objects. mode: Left, HCenter, Right, Top, VCenter, Bottom."""
        params = {"mode": mode}
        if ids is not None:
            params["commands"] = ids
        return self._send("align_objects", params)

    def distribute_objects(self, mode: str, ids: Optional[list] = None) -> GHResponse:
        """Distribute objects. mode: Horizontal, Vertical."""
        params = {"mode": mode}
        if ids is not None:
            params["commands"] = ids
        return self._send("distribute_objects", params)

    def zoom_to_group(self, group_id: str) -> GHResponse:
        """Zoom the canvas to show all objects in a group."""
        return self._send("zoom_to_group", {"component_id": group_id})

    def zoom_extents(self) -> GHResponse:
        """Zoom to fit all objects on the canvas."""
        return self._send("zoom_extents")

    def zoom_to_selection(self) -> GHResponse:
        """Zoom to fit all selected objects."""
        return self._send("zoom_to_selection")

    def zoom_to_objects(self, ids: list) -> GHResponse:
        """Zoom to fit specific objects by their IDs."""
        return self._send("zoom_to_objects", {"commands": ids})

    def pan_to(self, x: float, y: float) -> GHResponse:
        """Pan the canvas viewport to the given coordinates."""
        return self._send("pan_to", {"x": x, "y": y})

    def get_viewport(self) -> GHResponse:
        """Return current viewport state (zoom, pan, size)."""
        return self._send("get_viewport")

    def set_viewport(self, x: Optional[float] = None, y: Optional[float] = None, zoom: Optional[float] = None) -> GHResponse:
        """Set viewport position and/or zoom."""
        params = {}
        if x is not None:
            params["x"] = x
        if y is not None:
            params["y"] = y
        if zoom is not None:
            params["value"] = zoom
        return self._send("set_viewport", params)

    def invalidate_canvas(self) -> GHResponse:
        """Force the canvas to redraw."""
        return self._send("invalidate_canvas")

    def export_canvas_image(self, path: Optional[str] = None) -> GHResponse:
        """Export the canvas as an image file."""
        params = {}
        if path is not None:
            params["path"] = path
        return self._send("export_canvas_image", params)

    def get_canvas(self) -> GHResponse:
        """Return every component on the active canvas."""
        return self._send("get_canvas")

    def get_canvas_stats(self) -> GHResponse:
        """Return summary statistics about the canvas (total/enabled/disabled/hidden counts, type breakdown)."""
        return self._send("get_canvas_stats")

    def clear_canvas(self) -> GHResponse:
        """Remove ALL components from the canvas. Use with extreme care."""
        return self._send("clear_canvas")

    def add_component(self, type_name: str, x: float = 200, y: float = 200, nickname: Optional[str] = None) -> GHResponse:
        """Place a new component on the canvas by its type name."""
        params = {"type": type_name, "x": x, "y": y}
        if nickname:
            params["nickname"] = nickname
        return self._send("add_component", params)

    def delete_component(self, component_id: str) -> GHResponse:
        """Remove a component from the canvas by its GUID."""
        return self._send("delete_component", {"component_id": component_id})

    def run_solution(self) -> GHResponse:
        """Trigger the Grasshopper solver."""
        return self._send("run_solution")

    def add_component_at(self, type_name: str, x: float = 200, y: float = 200) -> GHResponse:
        """Shortcut for add_component."""
        return self.add_component(type_name, x, y)

    def list_selected_ids(self) -> list[str]:
        """Convenience: return GUIDs of selected objects."""
        resp = self.get_selection()
        if resp.status == "ok" and isinstance(resp.result, list):
            return [c["id"] for c in resp.result]
        return []

    def clear_canvas(self) -> GHResponse:
        """Remove ALL components from the canvas. Use with extreme care."""
        return self._send("clear_canvas")

    def add_wire(self, from_id: str, from_index: int, to_id: str, to_index: int) -> GHResponse:
        return self._send("add_wire", {
            "from": from_id,
            "from_index": from_index,
            "to": to_id,
            "to_index": to_index
        })

    def delete_wire(self, component_id: str, param_name: str = "", from_id: str = "", from_index: int = 0) -> GHResponse:
        """Remove wire(s) from a component's input port.

        If from_id is provided, only remove the wire from that specific source.
        Otherwise, remove all wires on the specified input port.
        """
        params = {"component_id": component_id, "param_name": param_name}
        if from_id:
            params["from"] = from_id
            params["from_index"] = from_index
        return self._send("delete_wire", params)

    def set_port_mode(self, component_id: str, mode: str, param_name: str = "") -> GHResponse:
        """Set port data-mapping mode: graft|flatten|simplify|reverse|none."""
        return self._send("set_port_mode", {
            "component_id": component_id,
            "param_name": param_name,
            "mode": mode
        })

    def get_param_value(self, component_id: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Read an output parameter value from a component.

        Returns:
        - Simple value (number/string/bool/array) for single outputs
        - Structured data_tree for multi-path/branch data
        - null when component has no output data
        """
        params = {"component_id": component_id, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("get_param_value", params)

    def set_data_tree(self, component_id: str, path: str, value: Any, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Write a single value to a specific data tree path on a component's input.
        
        Args:
            component_id: The component's GUID
            path: Data tree path string like "{0;0}" or "0;0"
            value: The value to set (number, string, bool, or list for point/vector/colour)
            param_name: Optional input parameter name
            param_index: Input parameter index (default 0)
        """
        params = {"component_id": component_id, "path": path, "value_raw": value, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("set_data_tree", params)

    def get_data_tree(self, component_id: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Read the full data tree from a component's output parameter.

        Always returns the complete tree structure with all paths and branches,
        regardless of whether there's one value or many.

        Returns:
        - component_id, param_name, param_nickname
        - data_type: The Grasshopper data type name
        - path_count: Number of unique data paths
        - total_count: Total number of data items across all branches
        - data_tree: Array of {path, indices, count} for each branch
        """
        params = {"component_id": component_id, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("get_data_tree", params)

    def get_slider_range(self, component_id: str) -> GHResponse:
        """Read a Number Slider's range (min, max, value, decimals, type, name).

        Returns:
        - component_id, min, max, value, decimals, slider_type, name
        """
        return self._send("get_slider_range", {"component_id": component_id})

    def set_slider_range(self, component_id: str, min: float = None, max: float = None,
                         value: float = None, decimals: int = None,
                         slider_type: str = None, name: str = None) -> GHResponse:
        """Modify a Number Slider's range and properties.

        All params except component_id are optional — only provided fields are updated.

        Args:
            component_id: The slider's GUID
            min: New minimum value
            max: New maximum value
            value: New current value
            decimals: Number of decimal places
            slider_type: "Number", "Integer", "Odd", or "Even"
            name: New nickname for the slider
        """
        params = {"component_id": component_id}
        if min is not None:
            params["min"] = min
        if max is not None:
            params["max"] = max
        if value is not None:
            params["value"] = value
        if decimals is not None:
            params["decimals"] = decimals
        if slider_type is not None:
            params["slider_type"] = slider_type
        if name is not None:
            params["name"] = name
        return self._send("set_slider_range", params)

    def set_param(self, component_id: str, param_name: str, value: Any) -> GHResponse:
        """Set a parameter value on a component.

        Supports types:
        - number / int → numeric inputs (Radius, Count, etc.)
        - str → text inputs (Panel, Label, etc.)
        - bool → boolean inputs (Boolean Toggle, Gate, etc.)
        - list[3] → point [x,y,z], vector [x,y,z], or colour [r,g,b]
        - list[4] → colour with alpha [a,r,g,b]
        - list[6] → line [x1,y1,z1, x2,y2,z2]
        """
        return self._send("set_param", {
            "component_id": component_id,
            "param_name": param_name,
            "value": value
        })

    def set_graph_type(self, component_id: str, curve_type: str) -> GHResponse:
        """Change a Graph Mapper's curve type.

        Available types: bezier, linear, sine, double-sine, sinc, conic,
        gaussian, perlin, power, parabola, square-root (or any GraphProxy name).
        """
        return self._send("set_graph_type", {
            "component_id": component_id,
            "type": curve_type
        })

    def get_graph_type(self, component_id: str) -> GHResponse:
        """Read a Graph Mapper's current curve type.
        
        Returns curve type name, description, and graph class name.
        """
        return self._send("get_graph_type", {"component_id": component_id})

    def get_sources(self, component_id: str, param_name: str = "") -> GHResponse:
        """Read input wire sources for a component's port."""
        params = {"component_id": component_id}
        if param_name:
            params["param_name"] = param_name
        return self._send("get_sources", params)

    def batch(self, commands: list[dict]) -> GHResponse:
        """Execute multiple commands in a single request.

        Each command is a dict like {"action": "add_component", "params": {...}}.
        Returns list of results; stops on first error.
        """
        return self._send("batch", {"commands": commands})

    def set_script_code(self, component_id: str, code: str) -> GHResponse:
        """Inject Python/C# code into a Script component."""
        return self._send("set_script_code", {
            "component_id": component_id,
            "code": code
        })

    def get_script_code(self, component_id: str) -> GHResponse:
        """Read the source code from a Script component.
        
        Returns:
        - code: The script source code string
        - type: The component's full type name
        - method/prop: How the code was accessed
        """
        return self._send("get_script_code", {"component_id": component_id})

    def list_ports(self, component_id: str) -> GHResponse:
        """List all input/output ports of a component."""
        return self._send("list_ports", {"component_id": component_id})

    def load_gh_file(self, path: str) -> GHResponse:
        """Load a .gh file into the Grasshopper canvas."""
        return self._send("load_gh_file", {"path": path})

    def open_grasshopper(self) -> GHResponse:
        """Open the Grasshopper canvas in Rhino."""
        return self._send("open_grasshopper")

    def new_gh_file(self) -> GHResponse:
        """Create a new blank Grasshopper document."""
        return self._send("new_gh_file")

    # ---- CRUD commands (Batch 9) ----

    def delete_selection(self) -> GHResponse:
        """Delete all currently selected components."""
        return self._send("delete_selection")

    def batch_delete(self, ids: list) -> GHResponse:
        """Delete multiple components by their GUIDs."""
        return self._send("batch_delete", {"commands": ids})

    def duplicate_component(self, component_id: str) -> GHResponse:
        """Duplicate a single component, offset by 50,50."""
        return self._send("duplicate_component", {"component_id": component_id})

    def duplicate_selection(self) -> GHResponse:
        """Duplicate all selected components."""
        return self._send("duplicate_selection")

    def find_component(self, name: str = "", type_name: str = "") -> GHResponse:
        """Find components by name or type (partial match)."""
        params = {}
        if name:
            params["name"] = name
        if type_name:
            params["type"] = type_name
        return self._send("find_component", params)

    def search_components(self, keyword: str) -> GHResponse:
        """Search across name, nickname, type, and full_type."""
        return self._send("search_components", {"name": keyword})

    def find_by_position(self, x: float, y: float, width: float = 50, height: float = 50) -> GHResponse:
        """Find components within a rectangular region on the canvas."""
        return self._send("find_by_position", {"x": x, "y": y, "width": width, "height": height})

    def get_component_props(self, component_id: str) -> GHResponse:
        """Read detailed properties of a component."""
        return self._send("get_component_props", {"component_id": component_id})

    def set_nickname(self, component_id: str, nickname: str) -> GHResponse:
        """Set the nickname of a component."""
        return self._send("set_nickname", {"component_id": component_id, "name": nickname})

    def set_component_name(self, component_id: str, name: str) -> GHResponse:
        """Set the Name property of a component."""
        return self._send("set_component_name", {"component_id": component_id, "name": name})

    def translate_objects(self, dx: float, dy: float, ids: Optional[list] = None) -> GHResponse:
        """Move component(s) by a delta. If no ids given, moves selected objects."""
        params = {"x": dx, "y": dy}
        if ids is not None:
            params["commands"] = ids
        return self._send("translate_objects", params)

    def bring_to_front(self, component_id: str) -> GHResponse:
        """Bring a component to the front (top of z-order)."""
        return self._send("bring_to_front", {"component_id": component_id})

    def send_to_back(self, component_id: str) -> GHResponse:
        """Send a component to the back (bottom of z-order)."""
        return self._send("send_to_back", {"component_id": component_id})

    def auto_layout(self, ids: Optional[list] = None) -> GHResponse:
        """Auto-arrange components in a grid layout. If no ids, arranges all."""
        params = {}
        if ids is not None:
            params["commands"] = ids
        return self._send("auto_layout", params)

    def get_all_instance_ids(self) -> GHResponse:
        """Get GUIDs of every component on the canvas."""
        return self._send("get_all_instance_ids")

    def create_user_object(self, name: str, x: float = 200, y: float = 200, ids: Optional[list] = None) -> GHResponse:
        """Create a GH User Object (cluster-like) containing the specified components."""
        params = {"name": name, "x": x, "y": y}
        if ids is not None:
            params["commands"] = ids
        return self._send("create_user_object", params)

    # ---- CORE commands (Batch 8: solution control + doc management) ----

    def get_solution_state(self) -> GHResponse:
        """Read the current solution state (needs_solve, solution_state, is_solving, solution_enabled)."""
        return self._send("get_solution_state")

    def enable_solutions(self) -> GHResponse:
        """Enable the Grasshopper solver for the active document."""
        return self._send("enable_solutions")

    def disable_solutions(self) -> GHResponse:
        """Disable the Grasshopper solver for the active document."""
        return self._send("disable_solutions")

    def abort_solution(self) -> GHResponse:
        """Abort the currently running solution if any."""
        return self._send("abort_solution")

    def expire_solution(self) -> GHResponse:
        """Expire (invalidate) the current solution, forcing recomputation."""
        return self._send("expire_solution")

    def schedule_solution(self, delay_ms: int = 0) -> GHResponse:
        """Schedule a solution to run after a delay (in milliseconds)."""
        return self._send("schedule_solution", {"value": delay_ms})

    def get_doc_info(self) -> GHResponse:
        """Read active document properties (name, object count, file path, modified status)."""
        return self._send("get_doc_info")

    def list_documents(self) -> GHResponse:
        """List all open Grasshopper documents."""
        return self._send("list_documents")

    def switch_document(self, document_id: str = "", name: str = "") -> GHResponse:
        """Switch to another open document by ID or name."""
        params = {}
        if document_id:
            params["component_id"] = document_id
        if name:
            params["name"] = name
        return self._send("switch_document", params)

    def save_document(self, path: str = "") -> GHResponse:
        """Save the active document to a .gh file. If path is empty, saves to current file path."""
        params = {}
        if path:
            params["path"] = path
        return self._send("save_document", params)

    def close_document(self, document_id: str = "", name: str = "") -> GHResponse:
        """Close a document by ID or name. If both empty, closes active document."""
        params = {}
        if document_id:
            params["component_id"] = document_id
        if name:
            params["name"] = name
        return self._send("close_document", params)

    def merge_document(self, path: str) -> GHResponse:
        """Merge a .gh file into the current document."""
        return self._send("merge_document", {"path": path})

    def get_gh_version(self) -> GHResponse:
        """Get Grasshopper and Rhino version info."""
        return self._send("get_gh_version")

    def get_document_path(self) -> GHResponse:
        """Get the file path of the current document."""
        return self._send("get_document_path")

    def set_document_path(self, path: str) -> GHResponse:
        """Set the file path of the current document (does not save)."""
        return self._send("set_document_path", {"path": path})

    def save_document_as(self, path: str) -> GHResponse:
        """Set document file path for saving. On GH 8 Mac, press Cmd+S to complete save."""
        return self._send("save_document_as", {"path": path})

    # ---- DATA commands (Batch 10) ----

    def get_param_persistent(self, component_id: str) -> GHResponse:
        """Read persistent (non-volatile) data from a parameter.

        Returns the full data tree stored in the parameter's persistent data,
        which is the data set directly on the component (not computed).
        """
        return self._send("get_param_persistent", {"component_id": component_id})

    def get_data_tree_paths(self, component_id: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Read only the list of data tree paths from a component's output.

        Returns path_count and paths array without the actual branch data.
        """
        params = {"component_id": component_id, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("get_data_tree_paths", params)

    def get_data_tree_branch(self, component_id: str, path: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Read data from a specific branch/path of a component's output.

        Args:
            component_id: The component's GUID
            path: Data tree path string like "{0;0}" or "0;0"
            param_name: Optional output parameter name
            param_index: Output parameter index (default 0)
        """
        params = {"component_id": component_id, "path": path, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("get_data_tree_branch", params)

    def set_slider_name(self, component_id: str, name: str) -> GHResponse:
        """Set the nickname of a Number Slider component."""
        return self._send("set_slider_name", {"component_id": component_id, "name": name})

    def set_panel_text(self, component_id: str, text: str) -> GHResponse:
        """Write text content to a Panel component."""
        return self._send("set_panel_text", {"component_id": component_id, "name": text})

    def get_panel_text(self, component_id: str) -> GHResponse:
        """Read the text content from a Panel component."""
        return self._send("get_panel_text", {"component_id": component_id})

    def get_runtime_messages(self, component_id: str, level: str = "") -> GHResponse:
        """Read runtime messages (warnings, errors, remarks) from a component.

        Args:
            component_id: The component's GUID
            level: Optional filter - "warning", "error", "remark", or "" for all
        """
        params = {"component_id": component_id}
        if level:
            params["keyword"] = level
        return self._send("get_runtime_messages", params)

    def convert_data_type(self, component_id: str, target_type: str, value: Any, param_name: str = "") -> GHResponse:
        """Convert a value to a different Grasshopper data type and set it on a component input.

        Args:
            component_id: The component's GUID
            target_type: Target type name: "number", "integer", "string", "boolean", "point", "vector", "colour", "line"
            value: The value to convert
            param_name: Optional input parameter name
        """
        params = {"component_id": component_id, "target_type": target_type, "value_raw": value}
        if param_name:
            params["param_name"] = param_name
        return self._send("convert_data_type", params)

    def data_tree_merge(self, component_id: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Merge all branches of a component's output data tree into a single branch at {0}."""
        params = {"component_id": component_id, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("data_tree_merge", params)

    def data_tree_duplicate(self, component_id: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Duplicate (deep copy) the data tree of a component's output parameter."""
        params = {"component_id": component_id, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("data_tree_duplicate", params)

    def data_tree_clear(self, component_id: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Clear all data from a component's output parameter."""
        params = {"component_id": component_id, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("data_tree_clear", params)

    def data_tree_replace_path(self, component_id: str, old_path: str, new_path: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Replace a data tree path with a new path on a component's output."""
        params = {"component_id": component_id, "path": old_path, "name": new_path, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("data_tree_replace_path", params)

    def data_tree_ensure_path(self, component_id: str, path: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Ensure a data tree path exists on a component's output, creating it if needed."""
        params = {"component_id": component_id, "path": path, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("data_tree_ensure_path", params)

    def data_tree_remove_path(self, component_id: str, path: str, param_name: str = "", param_index: int = 0) -> GHResponse:
        """Remove a specific path (branch) from a component's output data tree."""
        params = {"component_id": component_id, "path": path, "param_index": param_index}
        if param_name:
            params["param_name"] = param_name
        return self._send("data_tree_remove_path", params)

    # ---- WIRE commands (Batch 10) ----

    def get_connectivity(self) -> GHResponse:
        """Read the full connectivity topology of the entire canvas.

        Returns every component with its inputs, outputs, and all wire
        connections (source component/param for each input).
        """
        return self._send("get_connectivity")

    def get_all_wires(self) -> GHResponse:
        """Read ALL wires on the entire canvas as a flat list."""
        return self._send("get_all_wires")

    def get_wire_count(self) -> GHResponse:
        """Return total wire count on the canvas."""
        return self._send("get_wire_count")

    def get_wire_info(self, component_id: str, param_name: str = "", source_id: str = "") -> GHResponse:
        """Read detailed wire information for a component's input port.

        Args:
            component_id: The target component's GUID
            param_name: Optional input parameter name (defaults to first input)
            source_id: Optional source component GUID to filter specific wires
        """
        params = {"component_id": component_id}
        if param_name:
            params["param_name"] = param_name
        if source_id:
            params["source_id"] = source_id
        return self._send("get_wire_info", params)

    # ---- Event subscription (reverse push) ----

    def __init__(self, host: str = "127.0.0.1", port: int = 18792, timeout: float = 10.0):
        self.host = host
        self.port = port
        self.timeout = timeout
        self._event_sock: Optional[socket.socket] = None
        self._event_callbacks: dict[str, list[Callable]] = {}
        self._event_thread: Optional[threading.Thread] = None
        self._event_running = False

    def on(self, event_type: str, callback: Callable[[dict], None]):
        """Register a callback for an event type.

        Event types: selection_changed, solution_changed, object_changed
        Callback receives the full event dict.
        """
        if event_type not in self._event_callbacks:
            self._event_callbacks[event_type] = []
        self._event_callbacks[event_type].append(callback)

    def off(self, event_type: str, callback: Optional[Callable] = None):
        """Unregister callback(s) for an event type."""
        if event_type not in self._event_callbacks:
            return
        if callback is None:
            del self._event_callbacks[event_type]
        else:
            self._event_callbacks[event_type] = [
                cb for cb in self._event_callbacks[event_type] if cb is not callback
            ]

    # ---- CLUSTER commands ----

    def list_clusters(self) -> GHResponse:
        """List all clusters on the canvas."""
        return self._send("list_clusters")

    def get_cluster_contents(self, cluster_id: str) -> GHResponse:
        """Read the contents of a cluster."""
        return self._send("get_cluster_contents", {"component_id": cluster_id})

    def create_cluster(self, ids: list, name: Optional[str] = None) -> GHResponse:
        """Create a cluster from the specified component IDs."""
        params = {"commands": ids}
        if name is not None:
            params["name"] = name
        return self._send("create_cluster", params)

    def uncluster(self, cluster_id: str) -> GHResponse:
        """Dissolve a cluster, releasing its contents back to the canvas."""
        return self._send("uncluster", {"component_id": cluster_id})

    def get_cluster_hooks(self, cluster_id: str) -> GHResponse:
        """Read the input/output hooks of a cluster."""
        return self._send("get_cluster_hooks", {"component_id": cluster_id})

    def create_cluster_hooks(self, cluster_id: str, input_count: int = 1, output_count: int = 1) -> GHResponse:
        """Create input and output hooks on a cluster."""
        return self._send("create_cluster_hooks", {
            "component_id": cluster_id,
            "input_count": input_count,
            "output_count": output_count
        })

    def get_cluster_instance_count(self) -> GHResponse:
        """Return the number of cluster instances on the canvas."""
        return self._send("get_cluster_instance_count")

    # ---- PREVIEW commands ----

    def get_preview_colour(self, component_id: Optional[str] = None) -> GHResponse:
        """Get preview colour for a component (or global default)."""
        params = {}
        if component_id is not None:
            params["component_id"] = component_id
        return self._send("get_preview_colour", params)

    def set_preview_colour(self, rgb: list, component_id: Optional[str] = None) -> GHResponse:
        """Set preview colour for a component (or global default)."""
        params = {"value_raw": rgb}
        if component_id is not None:
            params["component_id"] = component_id
        return self._send("set_preview_colour", params)

    def get_preview_mode(self, component_id: Optional[str] = None) -> GHResponse:
        """Get preview mode for a component (or global)."""
        params = {}
        if component_id is not None:
            params["component_id"] = component_id
        return self._send("get_preview_mode", params)

    def set_preview_mode(self, mode: str, component_id: Optional[str] = None) -> GHResponse:
        """Set preview mode: visible, hidden, disabled, or custom mode (component or global)."""
        params = {"mode": mode}
        if component_id is not None:
            params["component_id"] = component_id
        return self._send("set_preview_mode", params)

    def expire_preview(self) -> GHResponse:
        """Expire all component previews and force redraw."""
        return self._send("expire_preview")

    def toggle_preview_all(self) -> GHResponse:
        """Toggle preview on/off for ALL components on the canvas."""
        return self._send("toggle_preview_all")

    def toggle_preview(self, component_id: Optional[str] = None) -> GHResponse:
        """Toggle preview on/off for a component (or all)."""
        params = {}
        if component_id is not None:
            params["component_id"] = component_id
        return self._send("toggle_preview", params)

    def set_force_preview(self, force: bool, component_id: Optional[str] = None) -> GHResponse:
        """Force preview on/off for a component (or all)."""
        params = {"enabled": force}
        if component_id is not None:
            params["component_id"] = component_id
        return self._send("set_force_preview", params)

    def get_preview_state(self) -> GHResponse:
        """Get global preview state (counts of on/off/hidden)."""
        return self._send("get_preview_state")

    # ---- SETTINGS commands ----

    def get_setting(self, category: str, key: str) -> GHResponse:
        """Read a Grasshopper setting value."""
        return self._send("get_setting", {"type": category, "name": key})

    def set_setting(self, category: str, key: str, value: str) -> GHResponse:
        """Write a Grasshopper setting value."""
        return self._send("set_setting", {"type": category, "name": key, "value": value})

    def list_settings_categories(self) -> GHResponse:
        """List all settings categories and their keys."""
        return self._send("list_settings_categories")

    def get_component_server_info(self) -> GHResponse:
        """Get info about the Grasshopper component server."""
        return self._send("get_component_server_info")

    def get_folders(self) -> GHResponse:
        """Get Grasshopper and Rhino folder paths."""
        return self._send("get_folders")

    # ---- BAKE commands ----

    def bake_objects(self, ids: Optional[list] = None) -> GHResponse:
        """Bake GH geometry to the active Rhino document.

        Args:
            ids: Optional list of component GUIDs. If None, bakes selected objects.
        """
        params = {}
        if ids is not None:
            params["commands"] = ids
        return self._send("bake_objects", params)

    def get_active_rhino_doc(self) -> GHResponse:
        """Get info about the active Rhino document."""
        return self._send("get_active_rhino_doc")

    def associate_with_rhino(self) -> GHResponse:
        """Associate the current GH document with the active Rhino document."""
        return self._send("associate_with_rhino")

    # ---- VIEW (remaining) ----

    def zoom_to_rectangle(self, x: float, y: float, width: float, height: float) -> GHResponse:
        """Zoom the canvas to show a specific rectangular region."""
        return self._send("zoom_to_rectangle", {
            "x": x, "y": y, "width": width, "height": height
        })

    # DEBUG commands
    def debug_reflect(self, component_id: str) -> GHResponse:
        return self._send("debug_reflect", {"component_id": component_id})

    def debug_search_types(self, keyword: str) -> GHResponse:
        return self._send("debug_search_types", {"keyword": keyword})

    def debug_find_code_api(self, component_id: str) -> GHResponse:
        return self._send("debug_find_code_api", {"component_id": component_id})

    def debug_ctors(self, typename: str) -> GHResponse:
        return self._send("debug_ctors", {"type": typename})

    def subscribe(self):
        """Open persistent connection and start listening for GH events."""
        if self._event_running:
            return

        self._event_sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        self._event_sock.settimeout(None)  # no timeout on event connection
        self._event_sock.connect((self.host, self.port))
        self._event_sock.sendall(b'{"action":"subscribe"}\n')

        # Read ack
        data = self._event_sock.recv(4096)
        try:
            resp = json.loads(data.decode())
            if resp.get("status") != "ok":
                raise RuntimeError(f"subscribe failed: {resp}")
        except json.JSONDecodeError:
            raise RuntimeError(f"invalid subscribe response: {data}")

        self._event_running = True
        self._event_thread = threading.Thread(target=self._event_listener, daemon=True)
        self._event_thread.start()

    def unsubscribe(self):
        """Close the event subscription."""
        self._event_running = False
        if self._event_sock:
            try:
                self._event_sock.close()
            except Exception:
                pass
            self._event_sock = None
        if self._event_thread:
            self._event_thread.join(timeout=2)
            self._event_thread = None

    def _event_listener(self):
        buf = b""
        while self._event_running:
            try:
                data = self._event_sock.recv(65536)
                if not data:
                    break
                buf += data
                while b"\n" in buf:
                    line, buf = buf.split(b"\n", 1)
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        event = json.loads(line)
                    except json.JSONDecodeError:
                        continue
                    self._dispatch_event(event)
            except Exception:
                break
        self._event_running = False

    def _dispatch_event(self, event: dict):
        event_type = event.get("type", "")
        callbacks = self._event_callbacks.get(event_type, []) + self._event_callbacks.get("*", [])
        for cb in callbacks:
            try:
                cb(event)
            except Exception:
                import traceback
                traceback.print_exc()

    @staticmethod
    def launch_rhino(grasshopper: bool = True, gh_file: Optional[str] = None) -> None:
        """Launch Rhino (and optionally open Grasshopper / load a .gh file).

        Args:
            grasshopper: If True, auto-open Grasshopper on startup (via -RunScript)
            gh_file: Optional .gh file path to load on startup
        """
        app_path = "/Applications/Rhino 8.app"
        args = ["open", app_path]
        if grasshopper or gh_file:
            script = ""
            if grasshopper:
                script = "_-Grasshopper"
            if gh_file:
                if script:
                    script += " "
                script += f'_-OpenDocument "{gh_file}"'
            args += ["--args", f"-RunScript={script}"]
        subprocess.Popen(args)

    @staticmethod
    def open_grasshopper(retries: int = 30, delay: float = 1.0) -> bool:
        """Open Grasshopper in a running Rhino instance via AppleScript.

        Types "Grasshopper" at Rhino's command line, dismisses the Start
        page with Escape, and waits for AgentGrasshopper TCP server to become available.

        Args:
            retries: Max retries waiting for AgentGrasshopper
            delay: Seconds between retries
        Returns:
            True if AgentGrasshopper became reachable
        """
        try:
            subprocess.run([
                "osascript", "-e",
                'tell application "Rhino 8" to activate',
                "-e", 'delay 0.5',
                "-e", 'tell application "System Events"',
                "-e", '  key code 53',  # Escape: clear command line
                "-e", '  delay 0.2',
                # Use clipboard paste to avoid Chinese input method interference
                "-e", '  set the clipboard to "_grasshopper"',
                "-e", '  delay 0.1',
                "-e", '  keystroke "v" using command down',
                "-e", '  delay 0.3',
                "-e", '  key code 36',  # Enter: run Grasshopper command
                "-e", '  delay 2',      # wait for GH to open + Start page
                "-e", '  key code 53',  # Escape: dismiss Start page
                "-e", '  delay 0.3',
                "-e", '  key code 53',  # Escape again if needed
                "-e", 'end tell'
            ], capture_output=True, timeout=15)
        except Exception as e:
            print(f"open_grasshopper AppleScript error: {e}")

        # Wait for AgentGrasshopper to become available
        for i in range(retries):
            try:
                sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
                sock.settimeout(2)
                sock.connect(("127.0.0.1", 18792))
                sock.close()
                return True
            except (ConnectionRefusedError, OSError):
                if i < retries - 1:
                    time.sleep(delay)
        return False
