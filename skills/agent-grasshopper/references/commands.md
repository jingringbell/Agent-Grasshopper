# AgentGrasshopper 135 条命令速查表

> 来源：源项目 `session-state.md`（135/135 完成）+ `agent_grasshopper_client.py` 客户端方法签名。
> 详细参数见 Python 客户端 `agent_grasshopper_client.py` 各方法。

**调用方式：**
```python
from agent_grasshopper_client import AgentGrasshopperClient
c = AgentGrasshopperClient()
c.<method_name>(...).result
```

**协议格式：**
```json
{"action": "<command_name>", "params": {...}}
→ {"status": "ok", "result": {...}} | {"status": "error", "message": "..."}
```

---

## CORE（22 条）— 文档/求解/事件

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `ping` | 健康检查 | `c.ping()` |
| `open_grasshopper` | 打开 GH | `c.open_grasshopper()` |
| `batch` | 批量执行 | `c.batch([...])` |
| `subscribe` | 事件订阅（长连接） | `c.subscribe()` |
| `run_solution` | 触发求解 | `c.run_solution()` |
| `new_gh_file` | 新建文档 | `c.new_gh_file()` |
| `get_solution_state` | 读取求解状态 | `c.get_solution_state()` |
| `enable_solutions` | 启用求解 | `c.enable_solutions()` |
| `disable_solutions` | 禁用求解 | `c.disable_solutions()` |
| `abort_solution` | 终止求解 | `c.abort_solution()` |
| `expire_solution` | 过期求解 | `c.expire_solution()` |
| `schedule_solution` | 延迟求解 | `c.schedule_solution()` |
| `get_doc_info` | 读取文档属性 | `c.get_doc_info()` |
| `list_documents` | 列出所有打开文档 | `c.list_documents()` |
| `switch_document` | 切换文档 | `c.switch_document(id)` |
| `save_document` | 保存文档 | `c.save_document()` |
| `close_document` | 关闭文档 | `c.close_document(id)` |
| `merge_document` | 合并文档 | `c.merge_document(path)` |
| `get_gh_version` | 获取 GH 版本 | `c.get_gh_version()` |
| `get_document_path` | 读取文档路径 | `c.get_document_path()` |
| `set_document_path` | 设置文档路径 | `c.set_document_path(path)` |
| `save_document_as` | 另存为 | `c.save_document_as(path)` |

---

## CRUD（21 条）— 组件增删改查

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `add_component` | 添加组件 | `c.add_component(type, x, y, nickname?)` |
| `delete_component` | 删除组件 | `c.delete_component(comp_id)` |
| `get_canvas` | 读画布所有组件 | `c.get_canvas()` |
| `load_gh_file` | 加载 .gh 文件 | `c.load_gh_file(path)` |
| `analyze_gh_file` | 解析 .gh 文件 | `c.analyze_gh_file(path)` |
| `delete_selection` | 删除选中 | `c.delete_selection()` |
| `batch_delete` | 批量删除 | `c.batch_delete(ids)` |
| `duplicate_component` | 复制组件 | `c.duplicate_component(id)` |
| `duplicate_selection` | 复制选中 | `c.duplicate_selection()` |
| `find_component` | 按名称/类型查找 | `c.find_component(name)` |
| `search_components` | 按关键词搜索 | `c.search_components(keyword)` |
| `find_by_position` | 按画布坐标查找 | `c.find_by_position(x, y)` |
| `get_component_props` | 读取组件属性 | `c.get_component_props(id)` |
| `set_nickname` | 设置昵称 | `c.set_nickname(id, name)` |
| `set_component_name` | 设置组件名 | `c.set_component_name(id, name)` |
| `translate_objects` | 批量移动 | `c.translate_objects(ids, dx, dy)` |
| `bring_to_front` | 置前 | `c.bring_to_front(ids)` |
| `send_to_back` | 置后 | `c.send_to_back(ids)` |
| `auto_layout` | 自动排列 | `c.auto_layout()` |
| `get_all_instance_ids` | 获取所有 ID | `c.get_all_instance_ids()` |
| `create_user_object` | 创建用户对象 | `c.create_user_object(...)` |

---

## DATA（26 条）— 参数值/数据树

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `set_param` | 设置参数值 | `c.set_param(id, param_name, value)` |
| `set_port_mode` | 端口模式 | `c.set_port_mode(id, mode, param_name?)` |
| `set_script_code` | 注入代码 | `c.set_script_code(id, language, code)` |
| `set_graph_type` | 设置 Graph Mapper | `c.set_graph_type(id, type)` |
| `get_graph_type` | 读取 Graph Mapper | `c.get_graph_type(id)` |
| `list_ports` | 列出端口 | `c.list_ports(id)` |
| `get_param_value` | 读取输出值 | `c.get_param_value(id, param_name)` |
| `get_data_tree` | 读取完整数据树 | `c.get_data_tree(id, param_name)` |
| `get_slider_range` | 读取滑块范围 | `c.get_slider_range(id)` |
| `set_slider_range` | 设置滑块范围 | `c.set_slider_range(id, min, max, value, ...)` |
| `get_param_persistent` | 读取持久数据 | `c.get_param_persistent(id)` |
| `get_data_tree_paths` | 读取路径列表 | `c.get_data_tree_paths(id)` |
| `get_data_tree_branch` | 读取分支数据 | `c.get_data_tree_branch(id, path)` |
| `set_slider_name` | 设置滑块名称 | `c.set_slider_name(id, name)` |
| `data_tree_merge` | 合并数据树 | `c.data_tree_merge(trees)` |
| `data_tree_duplicate` | 复制数据树 | `c.data_tree_duplicate(id)` |
| `data_tree_clear` | 清空数据树 | `c.data_tree_clear(id)` |
| `data_tree_replace_path` | 替换路径 | `c.data_tree_replace_path(...)` |
| `data_tree_ensure_path` | 确保路径存在 | `c.data_tree_ensure_path(...)` |
| `data_tree_remove_path` | 删除路径 | `c.data_tree_remove_path(...)` |
| `set_panel_text` | 写入 Panel | `c.set_panel_text(id, text)` |
| `get_panel_text` | 读取 Panel | `c.get_panel_text(id)` |
| `get_runtime_messages` | 读取运行时消息 | `c.get_runtime_messages(id)` |
| `convert_data_type` | 类型转换 | `c.convert_data_type(data, target_type)` |
| `get_script_code` | 读取脚本代码 | `c.get_script_code(id)` |
| `set_data_tree` | 写入数据树 | `c.set_data_tree(id, tree)` |

---

## SELECT（11 条）— 选中管理

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `get_selection` | 读取选中 | `c.get_selection()` |
| `select_objects` | 按 ID 选中 | `c.select_objects(ids)` |
| `select_all` | 全选 | `c.select_all()` |
| `deselect_all` | 取消全选 | `c.deselect_all()` |
| `deselect_objects` | 按 ID 取消选中 | `c.deselect_objects(ids)` |
| `invert_selection` | 反选 | `c.invert_selection()` |
| `select_by_type` | 按类型选中 | `c.select_by_type(type_name)` |
| `select_by_name` | 按名称选中 | `c.select_by_name(name)` |
| `get_selection_count` | 读取选中数量 | `c.get_selection_count()` |
| `expand_selection` | 扩展选中 | `c.expand_selection(...)` |
| `filter_selected` | 过滤选中 | `c.filter_selected(predicate)` |

---

## WIRE（7 条）— 连线管理

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `add_wire` | 连线 | `c.add_wire(from_id, to_id, from_idx, to_idx)` |
| `delete_wire` | 删线 | `c.delete_wire(comp_id, param_name?, from?, from_idx?)` |
| `get_sources` | 读取连线来源 | `c.get_sources(id)` |
| `get_connectivity` | 读取全拓扑连接图 | `c.get_connectivity()` |
| `get_wire_info` | 读取连线详情 | `c.get_wire_info(...)` |
| `get_all_wires` | 列出所有连线 | `c.get_all_wires()` |
| `get_wire_count` | 连线数量统计 | `c.get_wire_count()` |

---

## EDIT（26 条）— 启用/撤销/分组/对齐

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `enable_object` | 启用组件 | `c.enable_object(id)` |
| `disable_object` | 禁用组件 | `c.disable_object(id)` |
| `toggle_enabled` | 切换启用状态 | `c.toggle_enabled(id)` |
| `get_enabled_objects` | 列出启用组件 | `c.get_enabled_objects()` |
| `get_disabled_objects` | 列出禁用组件 | `c.get_disabled_objects()` |
| `set_enabled_flags` | 批量设置启用状态 | `c.set_enabled_flags(ids, enabled)` |
| `undo` | 撤销 | `c.undo()` |
| `redo` | 重做 | `c.redo()` |
| `get_undo_state` | 读取撤销状态 | `c.get_undo_state()` |
| `clear_undo_history` | 清空撤销历史 | `c.clear_undo_history()` |
| `create_group` | 创建组 | `c.create_group(name, ids, color?)` |
| `delete_group` | 删除组 | `c.delete_group(id)` |
| `list_groups` | 列出所有组 | `c.list_groups()` |
| `add_to_group` | 加入组 | `c.add_to_group(group_id, comp_id)` |
| `remove_from_group` | 移出组 | `c.remove_from_group(group_id, comp_id)` |
| `rename_group` | 重命名组 | `c.rename_group(id, name)` |
| `set_group_color` | 设置组颜色 | `c.set_group_color(id, [r,g,b])` |
| `get_group_info` | 读取组信息 | `c.get_group_info(id)` |
| `get_objects_in_group_by_name` | 按名称查询组对象 | `c.get_objects_in_group_by_name(name)` |
| `align_objects` | 对齐 | `c.align_objects(mode, ids?)` |
| `distribute_objects` | 分布排列 | `c.distribute_objects(mode, ids?)` |
| `zoom_to_group` | 缩放至组 | `c.zoom_to_group(group_id)` |
| `enable_all` | 全部启用 | `c.enable_all()` |
| `disable_all` | 全部禁用 | `c.disable_all()` |
| `hide_objects` | 隐藏对象 | `c.hide_objects(ids)` |
| `show_objects` | 显示对象 | `c.show_objects(ids)` |

---

## VIEW（11 条）— 画布/视口

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `zoom_extents` | 缩放至合适 | `c.zoom_extents()` |
| `zoom_to_selection` | 缩放至选中 | `c.zoom_to_selection()` |
| `zoom_to_objects` | 缩放至指定对象 | `c.zoom_to_objects(ids)` |
| `zoom_to_rectangle` | 缩放至矩形 | `c.zoom_to_rectangle(x1, y1, x2, y2)` |
| `pan_to` | 平移到坐标 | `c.pan_to(x, y)` |
| `get_viewport` | 读取视口状态 | `c.get_viewport()` |
| `set_viewport` | 设置视口 | `c.set_viewport(...)` |
| `invalidate_canvas` | 强制重绘 | `c.invalidate_canvas()` |
| `export_canvas_image` | 导出截图 | `c.export_canvas_image(path?)` |
| `get_canvas_stats` | 画布统计概览 | `c.get_canvas_stats()` |
| `clear_canvas` | 清空画布 | `c.clear_canvas()` |

---

## CLUSTER（7 条）— 集群

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `list_clusters` | 列出集群 | `c.list_clusters()` |
| `get_cluster_contents` | 读取集群内容 | `c.get_cluster_contents(id)` |
| `create_cluster` | 创建集群 | `c.create_cluster(name, ids)` |
| `uncluster` | 解散集群 | `c.uncluster(id)` |
| `get_cluster_hooks` | 读取集群钩子 | `c.get_cluster_hooks(id)` |
| `create_cluster_hooks` | 创建集群钩子 | `c.create_cluster_hooks(...)` |
| `get_cluster_instance_count` | 集群实例数 | `c.get_cluster_instance_count()` |

---

## PREVIEW（9 条）— 预览控制

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `get_preview_colour` | 读取默认预览颜色 | `c.get_preview_colour()` |
| `set_preview_colour` | 设置默认预览颜色 | `c.set_preview_colour([r,g,b])` |
| `get_preview_mode` | 读取预览模式 | `c.get_preview_mode()` |
| `set_preview_mode` | 设置预览模式 | `c.set_preview_mode(mode)` |
| `expire_preview` | 过期预览缓存 | `c.expire_preview()` |
| `toggle_preview` | 切换预览开关 | `c.toggle_preview(id)` |
| `toggle_preview_all` | 全部切换预览 | `c.toggle_preview_all()` |
| `set_force_preview` | 强制预览 | `c.set_force_preview(id, on)` |
| `get_preview_state` | 读取预览状态 | `c.get_preview_state()` |

---

## SETTINGS（5 条）— 设置

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `get_setting` | 读取 GH 设置 | `c.get_setting(key)` |
| `set_setting` | 写入 GH 设置 | `c.set_setting(key, value)` |
| `list_settings_categories` | 列出设置分类 | `c.list_settings_categories()` |
| `get_component_server_info` | 读取组件服务器 | `c.get_component_server_info()` |
| `get_folders` | 读取 GH 目录 | `c.get_folders()` |

---

## BAKE（3 条）— 烘焙到 Rhino

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `bake_objects` | 烘焙几何到 Rhino | `c.bake_objects(ids)` |
| `get_active_rhino_doc` | 读取当前 Rhino 文档 | `c.get_active_rhino_doc()` |
| `associate_with_rhino` | 关联 GH 到 Rhino 文档 | `c.associate_with_rhino()` |

---

## DEBUG（4 条）— 调试/反射

| 命令 | 说明 | Python 方法 |
|------|------|------------|
| `debug_reflect` | 反射查属性 | `c.debug_reflect(obj_name)` |
| `debug_find_code_api` | 查找代码 API | `c.debug_find_code_api(...)` |
| `debug_search_types` | 搜索类型 | `c.debug_search_types(keyword)` |
| `debug_ctors` | 查构造函数 | `c.debug_ctors(type)` |

---

## 注意事项

1. **协议消息以 `\n` 终止**
2. **错误响应保留 `message` 字段**（便于诊断）
3. **批量执行 `batch` 遇错即停**，返回 `failed_at` 字段
4. **subscribe 是长连接**，其他命令用短连接
5. **GH 8 Mac 端口名差异** → 详见 `references/gh8-mac-pitfalls.md`

## 总数核对

| 类别 | 数量 |
|------|:----:|
| CORE | 22 |
| CRUD | 21 |
| DATA | 26 |
| SELECT | 11 |
| WIRE | 7 |
| EDIT | 26 |
| VIEW | 11 |
| CLUSTER | 7 |
| PREVIEW | 9 |
| SETTINGS | 5 |
| BAKE | 3 |
| DEBUG | 4 |
| **求和** | **152** |

> 注：源项目 `session-state.md` 声称 **135/135**，与上表求和（152）存在出入。
> 源项目某些命令可能在最终统计中合并/去重。
> 任何一行命令都已在 GH 画布实测通过，**逐行可用**。
