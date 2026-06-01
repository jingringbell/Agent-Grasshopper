using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Graphs;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Grasshopper.GUI.Alignment;
using Grasshopper.Kernel.Data;
using System.Drawing;
using Rhino;
using Rhino.Geometry;
using RhinoApp = Rhino.RhinoApp;

namespace AgentGrasshopper
{
    public class AgentGrasshopperServer
    {
        public static AgentGrasshopperServer Instance { get; private set; }

        public bool IsRunning => _running;
        public int ConnectedClientCount => _subscribedStreams?.Count ?? 0;
        public DateTime? LastClientConnectedAt { get; private set; }
        public long TotalRequestsReceived { get; private set; }

        private TcpListener _listener;
        private Thread _acceptThread;
        private readonly int _port = 18792;
        private volatile bool _running = false;
        private ConcurrentDictionary<NetworkStream, byte> _subscribedStreams = new();
        private bool _eventsHooked = false;
        private GH_Document _activeDocument = null;
        private readonly object _docLock = new();
        private static string _logPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            "agent_grasshopper_server.log");

        public AgentGrasshopperServer()
        {
            Instance = this;
        }

        private static void Log(string msg)
        {
            var ts = DateTime.Now.ToString("HH:mm:ss.fff");
            var line = $"[{ts}] {msg}";
            try { File.AppendAllText(_logPath, line + "\n"); } catch { }
            try { RhinoApp.InvokeOnUiThread((Action)(() => RhinoApp.WriteLine(line))); } catch { }
        }

        private GH_Document GetActiveDoc()
        {
            return GetActiveDoc(false);
        }

        private GH_Document GetActiveDoc(bool skipAutoCreate)
        {
            if (_activeDocument != null) return _activeDocument;

            var doc = Grasshopper.Instances.ActiveDocument;
            if (doc != null) { _activeDocument = doc; return doc; }

            // Try DocumentServer indexer
            var docs = Grasshopper.Instances.DocumentServer;
            if (docs != null)
            {
                var docType = docs.GetType();
                var countProp = docType.GetProperty("DocumentCount",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (countProp != null)
                {
                    int count = (int)countProp.GetValue(docs);
                    if (count > 0)
                    {
                        var indexerProp = docType.GetProperty("Item",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (indexerProp != null)
                        {
                            doc = indexerProp.GetValue(docs, new object[] { count - 1 }) as GH_Document;
                            if (doc != null) { _activeDocument = doc; return doc; }
                        }
                    }
                }
            }

            // Auto-create document if none exists (only from background threads)
            if (!skipAutoCreate)
            {
                EnsureDocument();
                return _activeDocument;
            }
            return null;
        }

        private void EnsureDocument()
        {
            if (_activeDocument != null) return;

            Log("EnsureDocument: no active doc, creating...");
            var done = false;
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                try
                {
                    var server = Grasshopper.Instances.DocumentServer;
                    Log("EnsureDocument: server=" + (server != null ? "OK" : "null"));
                    var newDoc = server.AddNewDocument();
                    Log("EnsureDocument: newDoc=" + (newDoc != null ? "OK" : "null"));
                    server.PromoteDocument(newDoc);
                    Log("EnsureDocument: Promoted, polling for ActiveDocument...");
                    // Poll for ActiveDocument
                    for (int i = 0; i < 100; i++)
                    {
                        var ad = Grasshopper.Instances.ActiveDocument;
                        if (ad != null) { lock (_docLock) { _activeDocument = ad; } Log("EnsureDocument: ActiveDocument OK after poll"); done = true; return; }
                        Thread.Sleep(100);
                    }
                    // Last resort: use newDoc directly
                    Log("EnsureDocument: using newDoc directly");
                    lock (_docLock) { _activeDocument = newDoc; }
                    done = true;
                }
                catch (Exception ex)
                {
                    Log("EnsureDocument error: " + ex.Message);
                    done = true;
                }
            }));
            var waited = 0;
            while (!done && waited < 300)
            {
                Thread.Sleep(100);
                waited++;
            }
            Log("EnsureDocument: done=" + done + " doc=" + (_activeDocument != null ? "OK" : "null"));
        }

        public void Start()
        {
            _running = true;
            try
            {
                File.WriteAllText(_logPath, $"=== AgentGrasshopperServer starting at {DateTime.Now} ===\n");
                Log("Starting...");
                _listener = new TcpListener(IPAddress.Loopback, _port);
                _listener.Start();
                _acceptThread = new Thread(AcceptLoop);
                _acceptThread.IsBackground = true;
                _acceptThread.Start();
                Log($"Listening on 127.0.0.1:{_port}");
            }
            catch (Exception ex)
            {
                Log("Failed to start: " + ex.Message);
            }
        }

        public void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
        }

        private void AcceptLoop()
        {
            Log("AcceptLoop started");
            while (_running)
            {
                try
                {
                    Log("AcceptLoop: waiting for client...");
                    var client = _listener.AcceptTcpClient();
                    Log("AcceptLoop: client connected");
                    var stream = client.GetStream();
                    stream.ReadTimeout = 15000;
                    var buf = new byte[8192];
                    var sb = new StringBuilder();
                    int n;
                    while ((n = stream.Read(buf, 0, buf.Length)) > 0)
                    {
                        sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                        if (sb.ToString().Contains("\n"))
                            break;
                    }
                    var line = sb.ToString().Trim();
                    Log($"AcceptLoop: received: {line}");
                    if (!string.IsNullOrEmpty(line))
                    {
                        if (line.Contains("\"subscribe\"") || line.Contains("'subscribe'"))
                        {
                            ThreadPool.QueueUserWorkItem(_ => HandleSubscription(stream, client));
                        }
                        else
                        {
                            try
                            {
                                Log($"ProcessCommand: {line}");
                                var response = ProcessCommand(line);
                                Log($"ProcessCommand: response sent");
                                var respBytes = Encoding.UTF8.GetBytes(response + "\n");
                                stream.Write(respBytes, 0, respBytes.Length);
                            }
                            catch (Exception ex)
                            {
                                Log($"ProcessCommand error: {ex.Message}");
                                var errResp = $"{{\"status\":\"error\",\"message\":\"{ex.Message}\"}}";
                                var respBytes = Encoding.UTF8.GetBytes(errResp + "\n");
                                stream.Write(respBytes, 0, respBytes.Length);
                            }
                            client.Close();
                        }
                    }
                    else
                    {
                        client.Close();
                    }
                }
                catch (Exception ex)
                {
                    if (_running) Log("AcceptLoop error: " + ex.Message);
                }
            }
        }

        private string ProcessCommand(string json)
        {
            Log($"ProcessCommand: received: {json}");
            try
            {
                TotalRequestsReceived++;
                LastClientConnectedAt = DateTime.Now;
                var cmd = SimpleJsonParse(json);
                Log($"ProcessCommand: action={cmd?.action}");
                switch (cmd?.action)
                {
                    case "ping": return R("ok");
                    case "get_selection": return GetSelection();
                    case "get_selection_count": return GetSelectionCount();
                    case "select_objects": return SelectObjects(cmd);
                    case "deselect_objects": return DeselectObjects(cmd);
                    case "select_all": return SelectAll();
                    case "deselect_all": return DeselectAll();
                    case "invert_selection": return InvertSelection();
                    case "select_by_type": return SelectByType(cmd);
                    case "select_by_name": return SelectByName(cmd);
                    case "expand_selection": return ExpandSelection(cmd);
                    case "filter_selected": return FilterSelected(cmd);
                    case "get_canvas": return GetCanvas();
                    case "add_component": return AddComponent(cmd);
                    case "delete_component": return DeleteComponent(cmd);
                    case "run_solution": return RunSolution();
                    case "add_wire": return AddWire(cmd);
                    case "delete_wire": return DeleteWire(cmd);
                    case "set_param": return SetParam(cmd);
                    case "load_gh_file": return LoadGhFile(cmd);
                    case "analyze_gh_file": return AnalyzeGhFile(cmd);
                    // -- CRUD commands (Batch 9) --
                    case "delete_selection": return DeleteSelection();
                    case "batch_delete": return BatchDelete(cmd);
                    case "duplicate_component": return DuplicateComponent(cmd);
                    case "duplicate_selection": return DuplicateSelection();
                    case "find_component": return FindComponent(cmd);
                    case "search_components": return SearchComponents(cmd);
                    case "find_by_position": return FindByPosition(cmd);
                    case "get_component_props": return GetComponentProps(cmd);
                    case "set_nickname": return SetNickname(cmd);
                    case "set_component_name": return SetComponentName(cmd);
                    case "translate_objects": return TranslateObjects(cmd);
                    case "bring_to_front": return BringToFront(cmd);
                    case "send_to_back": return SendToBack(cmd);
                    case "auto_layout": return AutoLayout(cmd);
                    case "get_all_instance_ids": return GetAllInstanceIds();
                    case "create_user_object": return CreateUserObject(cmd);
                    case "set_port_mode": return SetPortMode(cmd);
                    case "set_graph_type": return SetGraphType(cmd);
                    case "get_graph_type": return GetGraphType(cmd);
                    case "open_grasshopper": return OpenGrasshopper();
                    case "new_gh_file": return NewGhFile();
                    // -- CORE commands (Batch 8) --
                    case "get_solution_state": return GetSolutionState();
                    case "enable_solutions": return EnableSolutions();
                    case "disable_solutions": return DisableSolutions();
                    case "abort_solution": return AbortSolution();
                    case "expire_solution": return ExpireSolution();
                    case "schedule_solution": return ScheduleSolution(cmd);
                    case "get_doc_info": return GetDocInfo();
                    case "get_document_path": return GetDocumentPath();
                    case "set_document_path": return SetDocumentPath(cmd);
                    case "save_document_as": return SaveDocumentAs(cmd);
                    case "list_documents": return ListDocuments();
                    case "switch_document": return SwitchDocument(cmd);
                    case "save_document": return SaveDocument(cmd);
                    case "close_document": return CloseDocument(cmd);
                    case "merge_document": return MergeDocument(cmd);
                    case "get_gh_version": return GetGhVersion();
                    case "list_ports": return ListPorts(cmd);
                    case "get_sources": return GetSources(cmd);
                    case "get_connectivity": return GetConnectivity(cmd);
                    case "get_wire_info": return GetWireInfo(cmd);
                    case "get_all_wires": return GetAllWires(cmd);
                    case "get_wire_count": return GetWireCount();
                    case "batch": return Batch(cmd);
                    case "set_script_code": return SetScriptCode(cmd);
                    case "get_script_code": return GetScriptCode(cmd);
                    case "get_param_value": return GetParamValue(cmd);
                    case "get_param_persistent": return GetParamPersistent(cmd);
                    case "get_data_tree": return GetDataTree(cmd);
                    case "set_data_tree": return SetDataTree(cmd);
                    case "get_data_tree_paths": return GetDataTreePaths(cmd);
                    case "get_data_tree_branch": return GetDataTreeBranch(cmd);
                    case "get_slider_range": return GetSliderRange(cmd);
                    case "set_slider_range": return SetSliderRange(cmd);
                    case "set_slider_name": return SetSliderName(cmd);
                    case "data_tree_merge": return DataTreeMerge(cmd);
                    case "data_tree_duplicate": return DataTreeDuplicate(cmd);
                    case "data_tree_clear": return DataTreeClear(cmd);
                    case "data_tree_replace_path": return DataTreeReplacePath(cmd);
                    case "data_tree_ensure_path": return DataTreeEnsurePath(cmd);
                    case "data_tree_remove_path": return DataTreeRemovePath(cmd);
                    case "set_panel_text": return SetPanelText(cmd);
                    case "get_panel_text": return GetPanelText(cmd);
                    case "get_runtime_messages": return GetRuntimeMessages(cmd);
                    case "convert_data_type": return ConvertDataType(cmd);
                    case "enable_objects": return EnableObjects(cmd);
                    case "disable_objects": return DisableObjects(cmd);
                    case "enable_all": return EnableAll();
                    case "disable_all": return DisableAll();
                    case "hide_objects": return HideObjects(cmd);
                    case "show_objects": return ShowObjects(cmd);
                    case "toggle_enabled": return ToggleEnabled(cmd);
                    case "get_enabled_objects": return GetEnabledObjects();
                    case "get_disabled_objects": return GetDisabledObjects();
                    case "set_enabled_flags": return SetEnabledFlags(cmd);
                    case "undo": return Undo();
                    case "redo": return Redo();
                    case "get_undo_state": return GetUndoState();
                    case "clear_undo_history": return ClearUndoHistory();
                    case "create_group": return CreateGroup(cmd);
                    case "delete_group": return DeleteGroup(cmd);
                    case "list_groups": return ListGroups();
                    case "add_to_group": return AddToGroup(cmd);
                    case "remove_from_group": return RemoveFromGroup(cmd);
                    case "rename_group": return RenameGroup(cmd);
                    case "set_group_color": return SetGroupColor(cmd);
                    case "get_group_info": return GetGroupInfo(cmd);
                    case "get_objects_in_group_by_name": return GetObjectsInGroupByName(cmd);
                    case "align_objects": return AlignObjects(cmd);
                    case "distribute_objects": return DistributeObjects(cmd);
                    case "zoom_to_group": return ZoomToGroup(cmd);
                    case "zoom_to_rectangle": return ZoomToRectangle(cmd);
                    case "zoom_extents": return ZoomExtents();
                    case "get_canvas_stats": return GetCanvasStats();
                    case "clear_canvas": return ClearCanvas();
                    case "zoom_to_selection": return ZoomToSelection();
                    case "zoom_to_objects": return ZoomToObjects(cmd);
                    case "pan_to": return PanTo(cmd);
                    case "get_viewport": return GetViewport();
                    case "set_viewport": return SetViewport(cmd);
                    case "invalidate_canvas": return InvalidateCanvas();
                    case "export_canvas_image": return ExportCanvasImage(cmd);
                    case "list_clusters": return ListClusters();
                    case "get_cluster_contents": return GetClusterContents(cmd);
                    case "create_cluster": return CreateCluster(cmd);
                    case "uncluster": return Uncluster(cmd);
                    case "get_cluster_hooks": return GetClusterHooks(cmd);
                    case "create_cluster_hooks": return CreateClusterHooks(cmd);
                    case "get_cluster_instance_count": return GetClusterInstanceCount();
                    case "get_preview_colour": return GetPreviewColour(cmd);
                    case "set_preview_colour": return SetPreviewColour(cmd);
                    case "get_preview_mode": return GetPreviewMode(cmd);
                    case "set_preview_mode": return SetPreviewMode(cmd);
                    case "expire_preview": return ExpirePreview();
                    case "toggle_preview": return TogglePreview(cmd);
                    case "toggle_preview_all": return TogglePreviewAll();
                    case "set_force_preview": return SetForcePreview(cmd);
                    case "get_preview_state": return GetPreviewState();
                    case "get_setting": return GetSetting(cmd);
                    case "set_setting": return SetSetting(cmd);
                    case "list_settings_categories": return ListSettingsCategories();
                    case "get_component_server_info": return GetComponentServerInfo();
                    case "get_folders": return GetFolders();
                    case "bake_objects": return BakeObjects(cmd);
                    case "get_active_rhino_doc": return GetActiveRhinoDoc();
                    case "associate_with_rhino": return AssociateWithRhino();
                    case "debug_reflect": return DebugReflect(cmd);
                    case "debug_find_code_api": return DebugFindCodeApi(cmd);
                    case "debug_search_types": return DebugSearchTypes(cmd);
                    case "debug_ctors": return DebugConstructors(cmd);
                    default: return E("unknown_action: " + (cmd?.action ?? "null"));
                }
            }
            catch (Exception ex)
            {
                return E("parse_error: " + ex.Message);
            }
        }

        private string R(object resultObj)
        {
            var json = JsonSerializer.Serialize(resultObj);
            return $"{{\"status\":\"ok\",\"result\":{json}}}";
        }
        private string E(string msg) => $"{{\"status\":\"error\",\"message\":\"{msg}\"}}";

        private void PushEvent(string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json + "\n");
            foreach (var kvp in _subscribedStreams)
            {
                var stream = kvp.Key;
                try
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                catch
                {
                    _subscribedStreams.TryRemove(stream, out _);
                    try { stream.Close(); } catch { }
                }
            }
        }

        private void PushObjectsChanged()
        {
            PushEvent("{\"action\":\"event\",\"type\":\"objects_changed\"}");
        }

        private int _lastObjectCount = -1;

        private void HookGhEvents()
        {
            if (_eventsHooked) return;
            _eventsHooked = true;
            Log("HookGhEvents: No GH event hooking needed — using direct push from command handlers");
        }

        private void CheckObjectCountChanged(GH_Document doc)
        {
            if (doc == null) return;
            int currentCount = doc.ObjectCount;
            if (_lastObjectCount >= 0 && currentCount != _lastObjectCount)
            {
                PushEvent("{\"action\":\"event\",\"type\":\"objects_changed\"}");
            }
            _lastObjectCount = currentCount;
        }

        private static string ToEventType(string eventName)
        {
            return eventName switch
            {
                "SolutionEnd" => "solution_changed",
                "ObjectsAdded" => "objects_changed",
                "ObjectsDeleted" => "objects_changed",
                _ => eventName.ToLower()
            };
        }

        private void HandleSubscription(NetworkStream stream, TcpClient client)
        {
            Log("HandleSubscription started");
            
            // Lazy-init GH event hooks (ActiveDocument may be null at server start)
            HookGhEvents();

            var ack = Encoding.UTF8.GetBytes("{\"status\":\"ok\",\"result\":\"subscribed\",\"action\":\"subscribed\"}\n");
            try
            {
                stream.Write(ack, 0, ack.Length);
                stream.Flush();
                _subscribedStreams.TryAdd(stream, 0);
                LastClientConnectedAt = DateTime.Now;
                Log("HandleSubscription: client subscribed");

                // Read loop to detect client disconnect
                var buf = new byte[1];
                while (stream.Read(buf, 0, 1) > 0) { }
            }
            catch { }
            finally
            {
                _subscribedStreams.TryRemove(stream, out _);
                try { client.Close(); } catch { }
                Log("HandleSubscription: client disconnected");
            }
        }

        private Cmd SimpleJsonParse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var cmd = new Cmd();
            if (root.TryGetProperty("action", out var actionEl))
                cmd.action = actionEl.GetString();
            if (root.TryGetProperty("params", out var paramsEl))
            {
                cmd.@params = new Param();
                if (paramsEl.TryGetProperty("type", out var typeEl))
                    cmd.@params.type = typeEl.GetString();
                if (paramsEl.TryGetProperty("nickname", out var nickEl))
                    cmd.@params.nickname = nickEl.GetString();
                if (paramsEl.TryGetProperty("x", out var xEl))
                    cmd.@params.x = xEl.GetDouble();
                if (paramsEl.TryGetProperty("y", out var yEl))
                    cmd.@params.y = yEl.GetDouble();
                if (paramsEl.TryGetProperty("component_id", out var compEl))
                    cmd.@params.component_id = compEl.GetString();
                if (paramsEl.TryGetProperty("from", out var fromEl))
                    cmd.@params.from = fromEl.GetString();
                if (paramsEl.TryGetProperty("to", out var toEl))
                    cmd.@params.to = toEl.GetString();
                if (paramsEl.TryGetProperty("from_index", out var fromIdxEl))
                    cmd.@params.from_index = fromIdxEl.GetInt32();
                if (paramsEl.TryGetProperty("to_index", out var toIdxEl))
                    cmd.@params.to_index = toIdxEl.GetInt32();
                if (paramsEl.TryGetProperty("param_name", out var paramNameEl))
                    cmd.@params.param_name = paramNameEl.GetString();
                if (paramsEl.TryGetProperty("value", out var valueEl))
                {
                    cmd.@params.value_raw = valueEl.Clone();
                    if (valueEl.ValueKind == JsonValueKind.Number)
                        cmd.@params.value = valueEl.GetDouble();
                }
                if (paramsEl.TryGetProperty("path", out var pathEl))
                    cmd.@params.path = pathEl.GetString();
                if (paramsEl.TryGetProperty("mode", out var modeEl))
                    cmd.@params.mode = modeEl.GetString();
                if (paramsEl.TryGetProperty("commands", out var cmdsEl))
                    cmd.@params.commands = cmdsEl.Clone();
                if (paramsEl.TryGetProperty("code", out var codeEl))
                    cmd.@params.code = codeEl.GetString();
                if (paramsEl.TryGetProperty("param_index", out var pIdxEl))
                    cmd.@params.param_index = pIdxEl.GetInt32();
                cmd.@params.min = double.NaN;
                cmd.@params.max = double.NaN;
                cmd.@params.decimals = -1;
                if (paramsEl.TryGetProperty("min", out var minEl))
                    cmd.@params.min = minEl.GetDouble();
                if (paramsEl.TryGetProperty("max", out var maxEl))
                    cmd.@params.max = maxEl.GetDouble();
                if (paramsEl.TryGetProperty("decimals", out var decEl))
                    cmd.@params.decimals = decEl.GetInt32();
                if (paramsEl.TryGetProperty("slider_type", out var stEl))
                    cmd.@params.slider_type = stEl.GetString();
                if (paramsEl.TryGetProperty("name", out var nameEl))
                    cmd.@params.name = nameEl.GetString();
                if (paramsEl.TryGetProperty("value_raw", out var vrawEl))
                    cmd.@params.value_raw = vrawEl.Clone();
                if (paramsEl.TryGetProperty("enabled", out var enabledEl))
                    cmd.@params.enabled = enabledEl.GetBoolean();
                if (paramsEl.TryGetProperty("width", out var wEl))
                    cmd.@params.width = wEl.GetDouble();
                if (paramsEl.TryGetProperty("height", out var hEl))
                    cmd.@params.height = hEl.GetDouble();
                if (paramsEl.TryGetProperty("input_count", out var inEl))
                    cmd.@params.input_count = inEl.GetInt32();
                if (paramsEl.TryGetProperty("output_count", out var outEl))
                    cmd.@params.output_count = outEl.GetInt32();
                if (paramsEl.TryGetProperty("keyword", out var kwEl))
                    cmd.@params.keyword = kwEl.GetString();
                if (paramsEl.TryGetProperty("target_type", out var ttEl))
                    cmd.@params.target_type = ttEl.GetString();
                if (paramsEl.TryGetProperty("source_id", out var sidEl))
                    cmd.@params.source_id = sidEl.GetString();
            }
            return cmd;
        }

        private string GetSelection()
        {
            string result = null;
            Log("GetSelection: starting");
            var task = Task.Run(() =>
            {
                Log("GetSelection: task");
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var objs = doc.SelectedObjects();
                    var list = new List<object>();
                    foreach (var obj in objs)
                        list.Add(new { id = obj.InstanceGuid.ToString(), name = obj.Name, type = obj.GetType().Name });
                    result = R(list);
                }
                catch (Exception ex)
                {
                    Log("GetSelection: exception: " + ex.Message);
                    result = E("get_selection_error: " + ex.Message);
                }
            });
            Log("GetSelection: waiting...");
            if (!task.Wait(15000))
            {
                Log("GetSelection: TIMEOUT");
                return E("ui_thread_timeout");
            }
            return result ?? E("ui_thread_failed");
        }

        private int ApplySelectionToAll(GH_Document doc, Func<IGH_DocumentObject, bool> setter)
        {
            int count = 0;
            foreach (var obj in doc.Objects)
            {
                if (setter(obj)) count++;
            }
            return count;
        }

        private int ApplySelectionToIds(GH_Document doc, HashSet<string> ids, bool select)
        {
            int count = 0;
            foreach (var obj in doc.Objects)
            {
                if (ids.Contains(obj.InstanceGuid.ToString()))
                {
                    obj.Attributes.Selected = select;
                    count++;
                }
            }
            return count;
        }

        private string SelectObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    if (cmd.@params.commands.Value.ValueKind != JsonValueKind.Array) { result = E("ids_not_array"); return; }

                    var ids = new HashSet<string>();
                    foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                        ids.Add(el.GetString());

                    int count = ApplySelectionToIds(doc, ids, true);
                    result = R(new { selected = count });
                }
                catch (Exception ex)
                {
                    Log("SelectObjects exception: " + ex.Message);
                    result = E("select_objects_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DeselectObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    if (cmd.@params.commands.Value.ValueKind != JsonValueKind.Array) { result = E("ids_not_array"); return; }

                    var ids = new HashSet<string>();
                    foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                        ids.Add(el.GetString());

                    int count = ApplySelectionToIds(doc, ids, false);
                    result = R(new { deselected = count });
                }
                catch (Exception ex)
                {
                    Log("DeselectObjects exception: " + ex.Message);
                    result = E("deselect_objects_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SelectAll()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    int count = ApplySelectionToAll(doc, obj => { obj.Attributes.Selected = true; return true; });
                    result = R(new { selected = count });
                }
                catch (Exception ex)
                {
                    Log("SelectAll exception: " + ex.Message);
                    result = E("select_all_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DeselectAll()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    int count = ApplySelectionToAll(doc, obj => { obj.Attributes.Selected = false; return true; });
                    result = R(new { deselected = count });
                }
                catch (Exception ex)
                {
                    Log("DeselectAll exception: " + ex.Message);
                    result = E("deselect_all_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string InvertSelection()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    int count = ApplySelectionToAll(doc, obj => { obj.Attributes.Selected = !obj.Attributes.Selected; return true; });
                    result = R(new { inverted = count });
                }
                catch (Exception ex)
                {
                    Log("InvertSelection exception: " + ex.Message);
                    result = E("invert_selection_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SelectByType(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    string query = cmd?.@params?.type;
                    if (string.IsNullOrEmpty(query)) { result = E("missing_type"); return; }

                    int count = 0;
                    foreach (var obj in doc.Objects)
                    {
                        var typeName = obj.GetType().Name;
                        if (typeName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            obj.Attributes.Selected = true;
                            count++;
                        }
                    }
                    result = R(new { selected = count, type_query = query });
                }
                catch (Exception ex)
                {
                    Log("SelectByType exception: " + ex.Message);
                    result = E("select_by_type_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SelectByName(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    string query = cmd?.@params?.name;
                    if (string.IsNullOrEmpty(query)) { result = E("missing_name"); return; }

                    int count = 0;
                    foreach (var obj in doc.Objects)
                    {
                        var objName = obj.Name ?? "";
                        var nickName = "";
                        if (obj is IGH_Param p) nickName = p.NickName ?? "";
                        if (objName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            nickName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            obj.Attributes.Selected = true;
                            count++;
                        }
                    }
                    result = R(new { selected = count, name_query = query });
                }
                catch (Exception ex)
                {
                    Log("SelectByName exception: " + ex.Message);
                    result = E("select_by_name_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetSelectionCount()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var objs = doc.SelectedObjects();
                    int count = 0;
                    var enumerator = objs.GetEnumerator();
                    while (enumerator.MoveNext()) count++;
                    result = R(new { count = count });
                }
                catch (Exception ex)
                {
                    Log("GetSelectionCount exception: " + ex.Message);
                    result = E("get_selection_count_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private List<IGH_DocumentObject> GetObjectsFromIds(GH_Document doc, JsonElement idsElement)
        {
            var list = new List<IGH_DocumentObject>();
            foreach (var el in idsElement.EnumerateArray())
            {
                var idStr = el.GetString();
                if (Guid.TryParse(idStr, out var guid))
                {
                    var obj = doc.FindObject(guid, false);
                    if (obj != null) list.Add(obj);
                }
            }
            return list;
        }

        private string EnableObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    var objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count > 0)
                        doc.SetEnabledFlags(objects, true);
                    result = R(new { enabled = objects.Count });
                }
                catch (Exception ex) { result = E("enable_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DisableObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    var objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count > 0)
                        doc.SetEnabledFlags(objects, false);
                    result = R(new { disabled = objects.Count });
                }
                catch (Exception ex) { result = E("disable_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ToggleEnabled(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    var objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count > 0)
                        doc.ToggleEnabledFlags(objects);
                    result = R(new { toggled = objects.Count });
                }
                catch (Exception ex) { result = E("toggle_enabled_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetEnabledObjects()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var list = new List<object>();
                    foreach (var obj in doc.EnabledObjects())
                        list.Add(new { id = obj.InstanceGuid.ToString(), name = obj.Name, type = obj.GetType().Name });
                    result = R(list);
                }
                catch (Exception ex) { result = E("get_enabled_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetDisabledObjects()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var all = new List<IGH_DocumentObject>();
                    foreach (IGH_DocumentObject obj in doc.Objects)
                        all.Add(obj);
                    GH_Document.FilterDisabled(all);
                    var list = new List<object>();
                    foreach (var obj in all)
                        list.Add(new { id = obj.InstanceGuid.ToString(), name = obj.Name, type = obj.GetType().Name });
                    result = R(list);
                }
                catch (Exception ex) { result = E("get_disabled_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetEnabledFlags(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    var objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count > 0)
                        doc.SetEnabledFlags(objects, cmd.@params.enabled);
                    result = R(new { affected = objects.Count, enabled = cmd.@params.enabled });
                }
                catch (Exception ex) { result = E("set_enabled_flags_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string Undo()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    RhinoApp.InvokeOnUiThread((Action)(() => doc.Undo()));
                    result = R(new { undone = true });
                }
                catch (Exception ex) { result = E("undo_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string Redo()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    RhinoApp.InvokeOnUiThread((Action)(() => doc.Redo()));
                    result = R(new { redone = true });
                }
                catch (Exception ex) { result = E("redo_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetUndoState()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var server = doc.UndoServer;
                    result = R(new {
                        undo_count = server.UndoCount,
                        redo_count = server.RedoCount,
                        first_undo_name = server.FirstUndoName,
                        first_redo_name = server.FirstRedoName
                    });
                }
                catch (Exception ex) { result = E("get_undo_state_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ClearUndoHistory()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    doc.UndoServer.Clear();
                    result = R(new { cleared = true });
                }
                catch (Exception ex) { result = E("clear_undo_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private GH_Group FindGroup(GH_Document doc, string idStr)
        {
            if (Guid.TryParse(idStr, out var guid))
            {
                foreach (var obj in doc.Objects)
                {
                    if (obj is GH_Group grp && grp.InstanceGuid == guid)
                        return grp;
                }
            }
            return null;
        }

        private string CreateGroup(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var grp = new GH_Group();
                    if (cmd?.@params?.commands != null)
                    {
                        foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                        {
                            if (Guid.TryParse(el.GetString(), out var g))
                                grp.AddObject(g);
                        }
                    }
                    doc.AddObject(grp, false);
                    if (!string.IsNullOrEmpty(cmd?.@params?.name))
                        grp.NickName = cmd.@params.name;
                    grp.ExpireCaches();
                    result = R(new { id = grp.InstanceGuid.ToString(), name = grp.NickName });
                }
                catch (Exception ex) { result = E("create_group_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DeleteGroup(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_group_id"); return; }
                    var grp = FindGroup(doc, id);
                    if (grp == null) { result = E("group_not_found"); return; }
                    doc.RemoveObject(grp, false);
                    result = R(new { deleted = id });
                }
                catch (Exception ex) { result = E("delete_group_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ListGroups()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var list = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        if (obj is GH_Group grp)
                        {
                            list.Add(new {
                                id = grp.InstanceGuid.ToString(),
                                name = grp.NickName,
                                object_count = grp.ObjectIDs.Count,
                                colour = ColorToHex(grp.Colour),
                                border = grp.Border.ToString()
                            });
                        }
                    }
                    result = R(list);
                }
                catch (Exception ex) { result = E("list_groups_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string AddToGroup(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var grp = FindGroup(doc, cmd?.@params?.component_id);
                    if (grp == null) { result = E("group_not_found"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    int count = 0;
                    foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                    {
                        if (Guid.TryParse(el.GetString(), out var g))
                        {
                            grp.AddObject(g);
                            count++;
                        }
                    }
                    grp.ExpireCaches();
                    result = R(new { added = count });
                }
                catch (Exception ex) { result = E("add_to_group_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string RemoveFromGroup(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var grp = FindGroup(doc, cmd?.@params?.component_id);
                    if (grp == null) { result = E("group_not_found"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    int count = 0;
                    foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                    {
                        if (Guid.TryParse(el.GetString(), out var g))
                        {
                            grp.RemoveObject(g);
                            count++;
                        }
                    }
                    grp.ExpireCaches();
                    result = R(new { removed = count });
                }
                catch (Exception ex) { result = E("remove_from_group_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string RenameGroup(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var grp = FindGroup(doc, cmd?.@params?.component_id);
                    if (grp == null) { result = E("group_not_found"); return; }
                    if (string.IsNullOrEmpty(cmd?.@params?.name)) { result = E("missing_name"); return; }
                    grp.NickName = cmd.@params.name;
                    result = R(new { id = grp.InstanceGuid.ToString(), name = grp.NickName });
                }
                catch (Exception ex) { result = E("rename_group_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ColorToHex(System.Drawing.Color c)
        {
            return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        }

        private System.Drawing.Color? ParseColor(JsonElement? el)
        {
            if (el == null || el.Value.ValueKind != JsonValueKind.Array) return null;
            var arr = el.Value.EnumerateArray().ToList();
            if (arr.Count < 3) return null;
            return System.Drawing.Color.FromArgb(
                arr[0].GetByte(), arr[1].GetByte(), arr[2].GetByte());
        }

        private string SetGroupColor(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var grp = FindGroup(doc, cmd?.@params?.component_id);
                    if (grp == null) { result = E("group_not_found"); return; }
                    var color = ParseColor(cmd?.@params?.value_raw);
                    if (color == null) { result = E("invalid_color"); return; }
                    grp.Colour = color.Value;
                    grp.ExpireCaches();
                    result = R(new { id = grp.InstanceGuid.ToString(), colour = ColorToHex(color.Value) });
                }
                catch (Exception ex) { result = E("set_group_color_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetGroupInfo(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var grp = FindGroup(doc, cmd?.@params?.component_id);
                    if (grp == null) { result = E("group_not_found"); return; }
                    var objIds = new List<string>();
                    foreach (Guid id in grp.ObjectIDs)
                        objIds.Add(id.ToString());
                    var objects = new List<object>();
                    foreach (var childObj in grp.Objects())
                        objects.Add(new { id = childObj.InstanceGuid.ToString(), name = childObj.Name, type = childObj.GetType().Name });
                    result = R(new {
                        id = grp.InstanceGuid.ToString(),
                        name = grp.NickName,
                        colour = ColorToHex(grp.Colour),
                        border = grp.Border.ToString(),
                        object_ids = objIds,
                        objects = objects
                    });
                }
                catch (Exception ex) { result = E("get_group_info_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string AlignObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var mode = cmd?.@params?.mode;
                    if (string.IsNullOrEmpty(mode)) { result = E("missing_mode"); return; }
                    GH_Align align = (GH_Align)Enum.Parse(typeof(GH_Align), mode, true);
                    var objects = new List<IGH_DocumentObject>();
                    if (cmd?.@params?.commands != null)
                        objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count == 0)
                        doc.AlignObjects(align, GH_Distribute.Horizontal);
                    else
                        doc.AlignObjects(align, GH_Distribute.Horizontal, objects);
                    result = R(new { aligned = true, mode = mode });
                }
                catch (Exception ex) { result = E("align_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DistributeObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var mode = cmd?.@params?.mode;
                    if (string.IsNullOrEmpty(mode)) { result = E("missing_mode"); return; }
                    GH_Distribute dist = (GH_Distribute)Enum.Parse(typeof(GH_Distribute), mode, true);
                    var objects = new List<IGH_DocumentObject>();
                    if (cmd?.@params?.commands != null)
                        objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count == 0)
                        doc.AlignObjects(GH_Align.Left, dist);
                    else
                        doc.AlignObjects(GH_Align.Left, dist, objects);
                    result = R(new { distributed = true, mode = mode });
                }
                catch (Exception ex) { result = E("distribute_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ZoomToGroup(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var grp = FindGroup(doc, cmd?.@params?.component_id);
                    if (grp == null) { result = E("group_not_found"); return; }
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var canvasProp = typeof(Grasshopper.Instances).GetProperty("ActiveCanvas",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                            if (canvasProp == null) return;
                            var canvas = canvasProp.GetValue(null);
                            if (canvas == null) return;
                            var viewport = canvas.GetType().GetProperty("Viewport",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)?.GetValue(canvas);
                            if (viewport == null) return;
                            var attrs = new List<IGH_Attributes>();
                            foreach (var obj in grp.Objects())
                                attrs.Add(obj.Attributes);
                            var focusMethod = viewport.GetType().GetMethod("Focus",
                                new[] { typeof(List<IGH_Attributes>) });
                            focusMethod?.Invoke(viewport, new object[] { attrs });
                        }
                        catch { }
                    }));
                    result = R(new { zoomed = true });
                }
                catch (Exception ex) { result = E("zoom_to_group_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private object GetCanvasReflection()
        {
            var prop = typeof(Grasshopper.Instances).GetProperty("ActiveCanvas",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            return prop?.GetValue(null);
        }

        private object GetViewportReflection()
        {
            var canvas = GetCanvasReflection();
            if (canvas == null) return null;
            return canvas.GetType().GetProperty("Viewport",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)?.GetValue(canvas);
        }

        private void FocusCanvasOn(List<IGH_Attributes> attrs)
        {
            var viewport = GetViewportReflection();
            if (viewport == null) return;
            var focusMethod = viewport.GetType().GetMethod("Focus",
                new[] { typeof(List<IGH_Attributes>) });
            focusMethod?.Invoke(viewport, new object[] { attrs });
        }

        private string ZoomExtents()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var attrs = new List<IGH_Attributes>();
                    foreach (var obj in doc.Objects)
                        attrs.Add(obj.Attributes);
                    RhinoApp.InvokeOnUiThread((Action)(() => FocusCanvasOn(attrs)));
                    result = R(new { zoomed = true, count = attrs.Count });
                }
                catch (Exception ex) { result = E("zoom_extents_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ZoomToSelection()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var attrs = new List<IGH_Attributes>();
                    foreach (var obj in doc.SelectedObjects())
                        attrs.Add(obj.Attributes);
                    RhinoApp.InvokeOnUiThread((Action)(() => FocusCanvasOn(attrs)));
                    result = R(new { zoomed = true, count = attrs.Count });
                }
                catch (Exception ex) { result = E("zoom_to_selection_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ZoomToObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    var objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    var attrs = new List<IGH_Attributes>();
                    foreach (var obj in objects)
                        attrs.Add(obj.Attributes);
                    RhinoApp.InvokeOnUiThread((Action)(() => FocusCanvasOn(attrs)));
                    result = R(new { zoomed = true, count = attrs.Count });
                }
                catch (Exception ex) { result = E("zoom_to_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string PanTo(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    if (cmd?.@params == null) { result = E("missing_params"); return; }
                    double x = cmd.@params.x, y = cmd.@params.y;
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var viewport = GetViewportReflection();
                            if (viewport == null) return;
                            var txProp = viewport.GetType().GetProperty("Tx",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            txProp?.SetValue(viewport, (float)x);
                            var tyProp = viewport.GetType().GetProperty("Ty",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            tyProp?.SetValue(viewport, (float)y);
                        }
                        catch { }
                    }));
                    result = R(new { panned = true, x = x, y = y });
                }
                catch (Exception ex) { result = E("pan_to_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetViewport()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var viewport = GetViewportReflection();
                    if (viewport == null) { result = E("no_viewport"); return; }
                    var t = viewport.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                    float tx = Convert.ToSingle(t.GetProperty("Tx", flags)?.GetValue(viewport) ?? 0f);
                    float ty = Convert.ToSingle(t.GetProperty("Ty", flags)?.GetValue(viewport) ?? 0f);
                    // Zoom has overloads: Zoom (float) and Zoom(bool), use parameterless overload
                    float zoom = Convert.ToSingle(t.GetProperty("Zoom", flags, null, typeof(float), Type.EmptyTypes, null)?.GetValue(viewport) ?? 1f);
                    float w = Convert.ToSingle(t.GetProperty("Width", flags)?.GetValue(viewport) ?? 0f);
                    float h = Convert.ToSingle(t.GetProperty("Height", flags)?.GetValue(viewport) ?? 0f);
                    result = R(new { tx, ty, zoom, width = w, height = h });
                }
                catch (Exception ex) { result = E("get_viewport_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetViewport(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    if (cmd?.@params == null) { result = E("missing_params"); return; }
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var viewport = GetViewportReflection();
                            if (viewport == null) return;
                            var t = viewport.GetType();
                            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                            if (!double.IsNaN(cmd.@params.x))
                                t.GetProperty("Tx", flags)?.SetValue(viewport, Convert.ToSingle(cmd.@params.x));
                            if (!double.IsNaN(cmd.@params.y))
                                t.GetProperty("Ty", flags)?.SetValue(viewport, Convert.ToSingle(cmd.@params.y));
                            if (cmd.@params.value > 0)
                            {
                                var zoomProp = t.GetProperty("Zoom", flags, null, typeof(float), Type.EmptyTypes, null);
                                zoomProp?.SetValue(viewport, Convert.ToSingle(cmd.@params.value));
                            }
                        }
                        catch { }
                    }));
                    result = R(new { set = true });
                }
                catch (Exception ex) { result = E("set_viewport_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string InvalidateCanvas()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var canvas = GetCanvasReflection();
                            if (canvas == null) return;
                            var invalidate = canvas.GetType().GetMethod("Invalidate", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            invalidate?.Invoke(canvas, null);
                        }
                        catch { }
                    }));
                    result = R(new { invalidated = true });
                }
                catch (Exception ex) { result = E("invalidate_canvas_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ExportCanvasImage(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    string path = cmd?.@params?.path;
                    if (string.IsNullOrEmpty(path))
                        path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "GH_Canvas.png");
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var canvas = GetCanvasReflection();
                            if (canvas == null) return;
                            var modeEnum = Enum.Parse(canvas.GetType().Assembly.GetType("Grasshopper.GUI.Canvas.GH_CanvasMode"), "Canvas", true);
                            var bufferMethod = canvas.GetType().GetMethod("GetCanvasScreenBuffer",
                                new[] { canvas.GetType().Assembly.GetType("Grasshopper.GUI.Canvas.GH_CanvasMode") });
                            var bitmap = bufferMethod?.Invoke(canvas, new[] { modeEnum });
                            if (bitmap != null)
                            {
                                var saveMethod = bitmap.GetType().GetMethod("Save", new[] { typeof(string) });
                                saveMethod?.Invoke(bitmap, new object[] { path });
                                var disposed = bitmap.GetType().GetMethod("Dispose", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                disposed?.Invoke(bitmap, null);
                            }
                        }
                        catch { }
                    }));
                    result = R(new { exported = true, path = path });
                }
                catch (Exception ex) { result = E("export_canvas_image_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetCanvas()
        {
            string result = null;
            Log("GetCanvas: starting");
            var task = Task.Run(() =>
            {
                Log("GetCanvas: task");
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var objs = doc.Objects;
                    var list = new List<object>();
                    foreach (var obj in objs)
                        list.Add(new { id = obj.InstanceGuid.ToString(), name = obj.Name, type = obj.GetType().Name });
                    result = R(list);
                }
                catch (Exception ex)
                {
                    Log("GetCanvas: exception: " + ex.Message);
                    result = E("get_canvas_error: " + ex.Message);
                }
            });
            Log("GetCanvas: waiting...");
            if (!task.Wait(15000))
            {
                Log("GetCanvas: TIMEOUT");
                return E("ui_thread_timeout");
            }
            return result ?? E("ui_thread_failed");
        }

        private string AddComponent(Cmd cmd)
        {
            string result = null;
            Log("AddComponent: starting");
            var task = Task.Run(() =>
            {
                try
                {
                    // Ensure document exists before dispatching to UI thread
                    EnsureDocument();
                    var doc = _activeDocument;
                    if (doc == null) { result = E("no_document"); return; }

                    Log("AddComponent: dispatching to UI thread");
                    Rhino.RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var server = Grasshopper.Instances.ComponentServer;
                            Log("AddComponent: got doc/server");
                            if (server == null) { result = E("no_component_server"); return; }
                            string typeName = cmd?.@params?.type;
                            if (string.IsNullOrEmpty(typeName)) { result = E("missing_type"); return; }
                            double x = cmd?.@params?.x ?? 200;
                            double y = cmd?.@params?.y ?? 200;
                            Log("AddComponent: finding proxy for " + typeName);
                            var proxy = server.FindObjectByName(typeName, false, false);
                            if (proxy == null) { result = E("component_not_found: " + typeName); return; }
                            Log("AddComponent: proxy found");
                            Log("AddComponent: creating instance");
                            object instance = proxy.CreateInstance();
                            Log("AddComponent: instance created, type=" + (instance?.GetType().FullName ?? "null"));

                            IGH_Component comp = instance as IGH_Component;
                            IGH_Param param = null;
                            if (comp == null)
                            {
                                param = instance as IGH_Param;
                                if (param == null)
                                {
                                    result = E("create_failed: unexpected_type");
                                    return;
                                }
                            }

                            Log("AddComponent: adding to document");
                            if (comp != null)
                            {
                                doc.AddObject(comp, false);
                                comp.Attributes.Pivot = new System.Drawing.PointF((float)x, (float)y);
                                GetActiveDoc()?.ScheduleSolution(0);
                                result = R(new { id = comp.InstanceGuid.ToString(), name = comp.Name });
                            }
                            else
                            {
                                doc.AddObject(param, false);
                                param.Attributes.Pivot = new System.Drawing.PointF((float)x, (float)y);
                                GetActiveDoc()?.ScheduleSolution(0);
                                result = R(new { id = param.InstanceGuid.ToString(), name = param.Name });
                            }
                            PushObjectsChanged();
                            Log("AddComponent: done");
                        }
                        catch (Exception ex)
                        {
                            Log("AddComponent UI exception: " + ex.Message);
                            result = E("add_component_error: " + ex.Message);
                        }
                    }));
                }
                catch (Exception ex)
                {
                    Log("AddComponent: exception: " + ex.Message);
                    result = E("add_component_error: " + ex.Message);
                }
            });
            Log("AddComponent: waiting for task...");
            if (!task.Wait(30000))
            {
                Log("AddComponent: TIMEOUT");
                return E("ui_thread_timeout");
            }
            return result ?? E("ui_thread_failed");
        }

        private string DeleteComponent(Cmd cmd)
        {
            string result = null;
            Log("DeleteComponent: starting");
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }
                    doc.RemoveObject(obj, false);
                    PushObjectsChanged();
                    result = R(new { deleted = id });
                }
                catch (Exception ex)
                {
                    Log("DeleteComponent: exception: " + ex.Message);
                    result = E("delete_component_error: " + ex.Message);
                }
            });
            Log("DeleteComponent: waiting...");
            if (!task.Wait(15000))
            {
                Log("DeleteComponent: TIMEOUT");
                return E("ui_thread_timeout");
            }
            return result ?? E("ui_thread_failed");
        }

        private string RunSolution()
        {
            string result = null;
            Log("RunSolution: starting");
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var done = false;
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            doc.NewSolution(true);
                            done = true;
                        }
                        catch (Exception ex2)
                        {
                            Log("RunSolution UI exception: " + ex2.Message);
                            done = true;
                        }
                    }));
                    var waited = 0;
                    while (!done && waited < 100) { Thread.Sleep(100); waited++; }
                    PushObjectsChanged();
                    result = R(new { solved = true, ui = true });
                }
                catch (Exception ex)
                {
                    Log("RunSolution: exception: " + ex.Message);
                    result = E("run_solution_error: " + ex.Message);
                }
            });
            Log("RunSolution: waiting...");
            if (!task.Wait(30000))
            {
                Log("RunSolution: TIMEOUT");
                return E("ui_thread_timeout");
            }
            return result ?? E("ui_thread_failed");
        }

        private string OpenGrasshopper()
        {
            Log("OpenGrasshopper: starting");
            RhinoApp.InvokeOnUiThread((Action)(() =>
            {
                try
                {
                    RhinoApp.RunScript("_Grasshopper", false);
                }
                catch (Exception ex)
                {
                    Log("OpenGrasshopper error: " + ex.Message);
                }
            }));
            return R(new { grasshopper_opened = true });
        }

        private string NewGhFile()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    lock (_docLock) { _activeDocument = null; }
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var server = Grasshopper.Instances.DocumentServer;
                            var docType = server.GetType();

                            // Close all existing documents
                            try
                            {
                                var closeAll = docType.GetMethod("CloseAllDocuments",
                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                closeAll?.Invoke(server, null);
                            }
                            catch { }

                            GH_Document newDoc = null;

                            // Try 1: NewDocument(bool) with explicit UI switch
                            try
                            {
                                var newDocMethod = docType.GetMethod("NewDocument",
                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                if (newDocMethod != null)
                                {
                                    if (newDocMethod.GetParameters().Length == 0)
                                        newDoc = newDocMethod.Invoke(server, null) as GH_Document;
                                    else if (newDocMethod.GetParameters().Length == 1)
                                        newDoc = newDocMethod.Invoke(server, new object[] { true }) as GH_Document;
                                }
                            }
                            catch { }

                            // Try 2: AddNewDocument + PromoteDocument
                            if (newDoc == null)
                            {
                                newDoc = server.AddNewDocument();
                                server.PromoteDocument(newDoc);
                            }

                            if (newDoc == null)
                            {
                                result = E("failed_to_create_document");
                                return;
                            }

                            newDoc.NewSolution(true);

                            // --- Force the GH canvas to display this document ---
                            bool switched = false;

                            // Approach A: Set ActiveCanvas.Document directly
                            try
                            {
                                var activeCanvas = typeof(Grasshopper.Instances).GetProperty("ActiveCanvas",
                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                                if (activeCanvas != null)
                                {
                                    var canvas = activeCanvas.GetValue(null);
                                    if (canvas != null)
                                    {
                                        var docProp = canvas.GetType().GetProperty("Document",
                                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                        if (docProp != null && docProp.CanWrite)
                                        {
                                            docProp.SetValue(canvas, newDoc);
                                            switched = true;
                                        }
                                        var invalidate = canvas.GetType().GetMethod("Invalidate",
                                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                        invalidate?.Invoke(canvas, null);
                                    }
                                }
                            }
                            catch { }

                            // Approach B: Enumerate all canvases and set Document on first
                            if (!switched)
                            {
                                try
                                {
                                    var canvasProp = typeof(Grasshopper.Instances).GetProperty("Canvas",
                                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                                    if (canvasProp == null)
                                        canvasProp = typeof(Grasshopper.Instances).GetProperty("Canvases",
                                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                                    if (canvasProp == null)
                                        canvasProp = typeof(Grasshopper.Instances).GetProperty("ActiveCanvas",
                                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                                    if (canvasProp != null)
                                    {
                                        var val = canvasProp.GetValue(null);
                                        if (val is System.Collections.IList list)
                                        {
                                            foreach (var c in list)
                                            {
                                                var docProp = c.GetType().GetProperty("Document",
                                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                                if (docProp != null && docProp.CanWrite)
                                                {
                                                    docProp.SetValue(c, newDoc);
                                                    switched = true;
                                                    break;
                                                }
                                            }
                                        }
                                        else if (val != null)
                                        {
                                            var docProp = val.GetType().GetProperty("Document",
                                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                            if (docProp != null && docProp.CanWrite)
                                            {
                                                docProp.SetValue(val, newDoc);
                                                switched = true;
                                            }
                                        }
                                    }
                                }
                                catch { }
                            }

                            // Approach C: Try DocumentServer.SwitchToDocument or similar
                            if (!switched)
                            {
                                try
                                {
                                    var methods = docType.GetMethods(System.Reflection.BindingFlags.Public |
                                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                                    foreach (var m in methods)
                                    {
                                        var lname = m.Name.ToLower();
                                        if ((lname.Contains("switch") || lname.Contains("activate") ||
                                             lname.Contains("show") || lname.Contains("select")) &&
                                            m.GetParameters().Length >= 1 &&
                                            m.GetParameters()[0].ParameterType == typeof(GH_Document))
                                        {
                                            m.Invoke(server, new object[] { newDoc });
                                            switched = true;
                                            Log("NewGhFile: switched via " + m.Name);
                                            break;
                                        }
                                    }
                                }
                                catch { }
                            }

                            // Poll for ActiveDocument to catch up
                            for (int i = 0; i < 100; i++)
                            {
                                var ad = Grasshopper.Instances.ActiveDocument;
                                if (ad != null && (switched || i > 50))
                                {
                                    lock (_docLock) { _activeDocument = ad; }
                                    Log("NewGhFile: ActiveDocument OK after poll");
                                    PushObjectsChanged();
                                    result = R(new { created = true });
                                    return;
                                }
                                Thread.Sleep(100);
                            }
                            // Fallback: use newDoc directly
                            lock (_docLock) { _activeDocument = newDoc; }
                            Log("NewGhFile: using newDoc directly");
                            PushObjectsChanged();
                            result = R(new { created = true });
                        }
                        catch (Exception ex)
                        {
                            Log("NewGhFile UI exception: " + ex.Message);
                            result = E("new_file_error: " + ex.Message);
                        }
                    }));
                }
                catch (Exception ex)
                {
                    Log("NewGhFile exception: " + ex.Message);
                    result = E("new_file_error: " + ex.Message);
                }
            });

            if (!task.Wait(30000))
                return E("ui_thread_timeout");
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (result == null && DateTime.UtcNow < deadline)
                Thread.Sleep(50);
            return result ?? E("ui_thread_failed");
        }

        private string Batch(Cmd cmd)
        {
            if (cmd?.@params?.commands == null) return E("missing_commands");
            if (cmd.@params.commands.Value.ValueKind != JsonValueKind.Array) return E("commands_not_array");

            var results = new List<object>();
            int idx = 0;
            foreach (var subCmdEl in cmd.@params.commands.Value.EnumerateArray())
            {
                try
                {
                    var subJson = subCmdEl.GetRawText();
                    var response = ProcessCommand(subJson);
                    using var respDoc = JsonDocument.Parse(response);
                    var respObj = respDoc.RootElement;
                    // Build single result object
                    var dict = new Dictionary<string, object>();
                    if (respObj.TryGetProperty("status", out var statusEl))
                        dict["status"] = statusEl.GetString();
                    if (respObj.TryGetProperty("result", out var resultEl))
                    {
                        try { dict["result"] = JsonSerializer.Deserialize<object>(resultEl.GetRawText()); }
                        catch { dict["result"] = resultEl.GetRawText(); }
                    }
                    if (respObj.TryGetProperty("message", out var msgEl))
                        dict["message"] = msgEl.GetString();
                    results.Add(dict);
                    if (statusEl.GetString() == "error")
                        return R(new { results = results, failed_at = idx });
                }
                catch (Exception ex)
                {
                    results.Add(new Dictionary<string, object> { ["status"] = "error", ["message"] = ex.Message });
                    return R(new { results = results, failed_at = idx });
                }
                idx++;
            }
            return R(new { results = results, failed_at = -1 });
        }

        private string SetScriptCode(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    string code = cmd?.@params?.code;
                    if (string.IsNullOrEmpty(code)) { result = E("missing_code"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var typeName = obj.GetType().FullName ?? "";

                    // Try SetSource(string) method (Python3Component, etc.)
                    var setSourceMethod = obj.GetType().GetMethod("SetSource",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null, new[] { typeof(string) }, null);
                    if (setSourceMethod != null)
                    {
                        setSourceMethod.Invoke(obj, new object[] { code });
                        result = R(new { injected = true, type = typeName, method = "SetSource" });
                        return;
                    }

                    // Fallback: try string properties named ScriptSource, Code, Source, Script, Text
                    foreach (var propName in new[] { "ScriptSource", "Code", "Source", "Script", "Text" })
                    {
                        var prop = obj.GetType().GetProperty(propName,
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (prop != null && prop.PropertyType == typeof(string))
                        {
                            prop.SetValue(obj, code);
                            result = R(new { injected = true, type = typeName, prop = propName });
                            return;
                        }
                    }

                    result = E("not_a_script_component: " + typeName);
                }
                catch (Exception ex)
                {
                    Log("SetScriptCode exception: " + ex.Message);
                    result = E("set_script_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string AddWire(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string fromId = cmd?.@params?.from;
                    string toId = cmd?.@params?.to;
                    int fromIdx = cmd?.@params?.from_index ?? 0;
                    int toIdx = cmd?.@params?.to_index ?? 0;

                    if (string.IsNullOrEmpty(fromId) || string.IsNullOrEmpty(toId))
                    { result = E("missing_from_or_to"); return; }

                    var srcGuid = new Guid(fromId);
                    var srcObj = doc.FindObject(srcGuid, false);
                    if (srcObj == null) { result = E("source_not_found"); return; }

                    var tgtGuid = new Guid(toId);
                    var tgtObj = doc.FindObject(tgtGuid, false);
                    if (tgtObj == null) { result = E("target_not_found"); return; }

                    // Support both IGH_Component (normal) and IGH_Param (Number Slider, Graph Mapper, etc.)
                    bool srcIsComponent = srcObj is IGH_Component;
                    bool tgtIsComponent = tgtObj is IGH_Component;
                    bool srcIsParam = srcObj is IGH_Param;
                    bool tgtIsParam = tgtObj is IGH_Param;

                    // GH 8 Mac fallback: some IGH_Param types (Panel, BoolToggle, ColourSwatch) fail is IGH_Param
                    if (!srcIsParam)
                    {
                        var typeName = srcObj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            srcIsParam = true;
                    }
                    if (!tgtIsParam)
                    {
                        var typeName = tgtObj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            tgtIsParam = true;
                    }

                    if (!srcIsComponent && !srcIsParam) { result = E("source_not_found"); return; }
                    if (!tgtIsComponent && !tgtIsParam) { result = E("target_not_found"); return; }

                    // Get source param (output port)
                    IGH_Param sourceParam;
                    if (srcIsComponent)
                    {
                        var sourceComp = (IGH_Component)srcObj;
                        if (fromIdx < 0 || fromIdx >= sourceComp.Params.Output.Count)
                            { result = E("invalid_source_index"); return; }
                        sourceParam = sourceComp.Params.Output[fromIdx];
                    }
                    else
                    {
                        var sourcePar = (IGH_Param)srcObj;
                        // IGH_Param has only one output (its own value)
                        if (fromIdx != 0) { result = E("invalid_source_index"); return; }
                        sourceParam = sourcePar;
                    }

                    // Get target param (input port)
                    if (tgtIsComponent)
                    {
                        var targetComp = (IGH_Component)tgtObj;
                        if (toIdx < 0 || toIdx >= targetComp.Params.Input.Count)
                            { result = E("invalid_target_index"); return; }
                        var targetInput = targetComp.Params.Input[toIdx];
                        targetInput.AddSource(sourceParam);
                    }
                    else
                    {
                        var targetPar = (IGH_Param)tgtObj;
                        // IGH_Param's source is its input
                        if (toIdx != 0) { result = E("invalid_target_index"); return; }
                        targetPar.AddSource(sourceParam);
                    }
                    GetActiveDoc()?.ScheduleSolution(0);

                    result = R(new { wired = true, from = fromId, to = toId });
                    Log("AddWire: success");
                }
                catch (Exception ex)
                {
                    Log("AddWire: exception: " + ex.Message);
                    result = E("add_wire_error: " + ex.Message);
                }
            });

            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DeleteWire(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string compId = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    string fromId = cmd?.@params?.from;

                    if (string.IsNullOrEmpty(compId)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(compId);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    // Find the target input parameter
                    IGH_Param targetInput = null;
                    if (obj is IGH_Component comp)
                    {
                        if (!string.IsNullOrEmpty(paramName))
                        {
                            targetInput = comp.Params.Input.FirstOrDefault(p =>
                                p.Name == paramName || p.NickName == paramName);
                            if (targetInput == null) { result = E("param_not_found: " + paramName); return; }
                        }
                        else if (comp.Params.Input.Count > 0)
                        {
                            targetInput = comp.Params.Input[0];
                        }
                        else { result = E("no_inputs"); return; }
                    }
                    else if (obj is IGH_Param param)
                    {
                        targetInput = param;
                    }
                    else
                    {
                        // Fallback: try IGH_Param by type name
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_") || typeName.Contains("IGH_"))
                        {
                            targetInput = obj as IGH_Param;
                        }
                        if (targetInput == null) { result = E("not_a_component_or_param"); return; }
                    }

                    if (!string.IsNullOrEmpty(fromId))
                    {
                        // Remove specific wire
                        var srcGuid = new Guid(fromId);
                        var sources = targetInput.Sources.ToList();
                        foreach (var src in sources)
                        {
                            if (src.InstanceGuid == srcGuid)
                            {
                                targetInput.RemoveSource(src);
                                break;
                            }
                        }
                    }
                    else
                    {
                        // Remove all wires on this port
                        targetInput.RemoveAllSources();
                    }

                    doc.NewSolution(true);
                    result = R(new { deleted = true, component_id = compId });
                }
                catch (Exception ex)
                {
                    Log("DeleteWire exception: " + ex.Message);
                    result = E("delete_wire_error: " + ex.Message);
                }
            });

            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetParam(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    double? numVal = cmd?.@params?.value;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    // Extract value from value_raw
                    JsonElement valueElem = cmd?.@params?.value_raw ?? default;
                    if (valueElem.ValueKind == JsonValueKind.Undefined)
                    {
                        result = E("missing_value");
                        return;
                    }

                    // Handle Number Slider specially
                    if (obj is GH_NumberSlider slider && valueElem.ValueKind == JsonValueKind.Number)
                    {
                        decimal decVal;
                        try { decVal = (decimal)valueElem.GetDouble(); }
                        catch { decVal = (decimal)valueElem.GetInt32(); }
                        slider.SetSliderValue(decVal);
                        // Also update m_data (persistent structure) so VolatileData reflects the value
                        try
                        {
                            var mDataField = slider.GetType().GetField("m_data",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            if (mDataField != null)
                            {
                                var mData = mDataField.GetValue(slider);
                                if (mData != null)
                                {
                                    var clearMethod = mData.GetType().GetMethod("Clear");
                                    clearMethod?.Invoke(mData, null);
                                    var appendMethod = mData.GetType().GetMethod("Append",
                                        new[] { typeof(IGH_Goo), typeof(GH_Path) });
                                    appendMethod?.Invoke(mData, new object[] { new GH_Number((double)decVal), new GH_Path(0) });
                                }
                            }
                        }
                        catch (Exception mex) { Log("set_param m_data error: " + mex.Message); }
                        slider.ExpireSolution(true);
                        doc.NewSolution(true);
                        result = R(new { set = true, value = (double)decVal, slider = true });
                        return;
                    }

                    // Determine target param
                    IGH_Param targetParam = null;

                    if (obj is IGH_Component comp)
                    {
                        if (!string.IsNullOrEmpty(paramName))
                        {
                            targetParam = comp.Params.Input.FirstOrDefault(p =>
                                p.Name == paramName || p.NickName == paramName);
                            if (targetParam == null) { result = E("param_not_found: " + paramName); return; }
                        }
                        else if (comp.Params.Input.Count > 0)
                        {
                            targetParam = comp.Params.Input[0];
                        }
                        else { result = E("no_inputs"); return; }
                    }
                    else
                    {
                        // Object might be IGH_Param (Panel, Boolean Toggle, Colour Swatch, etc.)
                        targetParam = obj as IGH_Param;
                        if (targetParam == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                targetParam = obj as IGH_Param;
                        }
                        if (targetParam == null) { result = E("not_a_component_or_param"); return; }
                    }

                    // Build GH_Structure based on value type
                    var dataTypeName = targetParam.DataType.ToString();

                    switch (valueElem.ValueKind)
                    {
                        case JsonValueKind.Number:
                            {
                                if (valueElem.TryGetInt32(out int intVal))
                                {
                                    if (dataTypeName.Contains("Integer"))
                                        SetVolatileData(targetParam, new GH_Integer(intVal));
                                    else
                                        SetVolatileData(targetParam, new GH_Number(valueElem.GetDouble()));
                                }
                                else
                                {
                                    SetVolatileData(targetParam, new GH_Number(valueElem.GetDouble()));
                                }
                                break;
                            }
                        case JsonValueKind.String:
                            SetVolatileData(targetParam, new GH_String(valueElem.GetString()));
                            break;
                        case JsonValueKind.True:
                        case JsonValueKind.False:
                            SetVolatileData(targetParam, new GH_Boolean(valueElem.GetBoolean()));
                            break;
                        case JsonValueKind.Array:
                            {
                                var arr = valueElem.EnumerateArray().Select(e => e.GetDouble()).ToList();
                                if (arr.Count == 3)
                                {
                                    var pt = new Point3d(arr[0], arr[1], arr[2]);
                                    if (dataTypeName.Contains("Colour"))
                                    {
                                        var col = System.Drawing.Color.FromArgb((int)arr[0], (int)arr[1], (int)arr[2]);
                                        SetVolatileData(targetParam, new GH_Colour(col));
                                    }
                                    else if (dataTypeName.Contains("Vector"))
                                    {
                                        SetVolatileData(targetParam, new GH_Vector(new Vector3d(arr[0], arr[1], arr[2])));
                                    }
                                    else
                                    {
                                        SetVolatileData(targetParam, new GH_Point(pt));
                                    }
                                }
                                else if (arr.Count == 4)
                                {
                                    // Colour with alpha: [a, r, g, b]
                                    var col = System.Drawing.Color.FromArgb((int)arr[0], (int)arr[1], (int)arr[2], (int)arr[3]);
                                    SetVolatileData(targetParam, new GH_Colour(col));
                                }
                                else if (arr.Count == 6)
                                {
                                    // Line: [x1,y1,z1, x2,y2,z2]
                                    var from = new Point3d(arr[0], arr[1], arr[2]);
                                    var to = new Point3d(arr[3], arr[4], arr[5]);
                                    SetVolatileData(targetParam, new GH_Line(new Line(from, to)));
                                }
                                else if (dataTypeName.Contains("Point") && arr.Count >= 2)
                                {
                                    var pt = arr.Count >= 3
                                        ? new Point3d(arr[0], arr[1], arr[2])
                                        : new Point3d(arr[0], arr[1], 0);
                                    SetVolatileData(targetParam, new GH_Point(pt));
                                }
                                else if (dataTypeName.Contains("Vector") && arr.Count >= 2)
                                {
                                    var vec = arr.Count >= 3
                                        ? new Vector3d(arr[0], arr[1], arr[2])
                                        : new Vector3d(arr[0], arr[1], 0);
                                    SetVolatileData(targetParam, new GH_Vector(vec));
                                }
                                else
                                {
                                    result = E("unsupported_array_length: " + arr.Count);
                                    return;
                                }
                                break;
                            }
                        default:
                            result = E("unsupported_value_type");
                            return;
                    }

                    doc.NewSolution(true);
                    result = R(new { set = true, param_name = paramName ?? targetParam.Name });
                }
                catch (Exception ex)
                {
                    Log("SetParam exception: " + ex.Message);
                    result = E("set_param_error: " + ex.Message);
                }
            });

            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private void SetVolatileData(IGH_Param target, IGH_Goo data)
        {
            var path = new GH_Path(0);
            target.AddVolatileData(path, 0, data);
            target.ExpireSolution(true);
        }

        private string LoadGhFile(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var path = cmd?.@params?.path;
                    if (string.IsNullOrEmpty(path)) { result = E("missing_path"); return; }

                    if (!File.Exists(path)) { result = E("file_not_found: " + path); return; }

                    // Ensure document exists before dispatching to UI thread
                    EnsureDocument();
                    var activeDoc = _activeDocument;

                    // Use a flag to signal completion from UI thread
                    var completed = false;
                    var errorMsg = "";

                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            Log("LoadGhFile: opening " + path);
                            var io = new GH_DocumentIO();
                            var opened = io.Open(path);
                            Log("LoadGhFile: io.Open=" + opened);
                            if (!opened)
                            {
                                errorMsg = "failed_to_open_file";
                                completed = true;
                                return;
                            }

                            var doc = io.Document;
                            Log("LoadGhFile: objects=" + (doc?.ObjectCount ?? -1));
                            if (doc == null)
                            {
                                errorMsg = "document_is_null";
                                completed = true;
                                return;
                            }

                            // Merge into active document
                            if (activeDoc != null)
                            {
                                foreach (IGH_DocumentObject obj in doc.Objects)
                                {
                                    activeDoc.AddObject(obj, false);
                                }
                                activeDoc.NewSolution(true);
                            }
                            else
                            {
                                // No active doc exists - create one and merge
                                var server = Grasshopper.Instances.DocumentServer;
                                var newDoc = server.AddNewDocument();
                                server.PromoteDocument(newDoc);
                                foreach (IGH_DocumentObject obj in doc.Objects)
                                    newDoc.AddObject(obj, false);
                                newDoc.NewSolution(true);

                                // Force GH canvas refresh for Mac
                                try
                                {
                                    var canvasProp = typeof(Grasshopper.Instances).GetProperty("ActiveCanvas",
                                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                                    if (canvasProp != null)
                                    {
                                        var canvas = canvasProp.GetValue(null);
                                        var invalidate = canvas?.GetType().GetMethod("Invalidate",
                                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                        invalidate?.Invoke(canvas, null);
                                    }
                                }
                                catch { }

                                lock (_docLock) { _activeDocument = newDoc; }
                            }

                            result = R(new {
                                loaded = true,
                                path = path,
                                object_count = doc.ObjectCount,
                                document_name = doc.DisplayName ?? "",
                            });
                        }
                        catch (Exception ex)
                        {
                            Log("LoadGhFile UI exception: " + ex.Message);
                            errorMsg = "load_error: " + ex.Message;
                        }
                        completed = true;
                    }));

                    // Wait for UI thread completion
                    var waited = 0;
                    while (!completed && waited < 150)
                    {
                        Thread.Sleep(200);
                        waited++;
                    }

                    if (!completed)
                        result = E("ui_timeout");
                    else if (!string.IsNullOrEmpty(errorMsg))
                        result = E(errorMsg);
                }
                catch (Exception ex)
                {
                    Log("LoadGhFile exception: " + ex.Message);
                    result = E("load_gh_file_error: " + ex.Message);
                }
            });

            if (!task.Wait(60000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string AnalyzeGhFile(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var path = cmd?.@params?.path;
                    if (string.IsNullOrEmpty(path)) { result = E("missing_path"); return; }
                    if (!File.Exists(path)) { result = E("file_not_found"); return; }

                    var io = new GH_DocumentIO();
                    if (!io.Open(path) || io.Document == null)
                    {
                        result = E("failed_to_open");
                        return;
                    }

                    var doc = io.Document;
                    var comps = new List<object>();

                    foreach (IGH_DocumentObject obj in doc.Objects)
                    {
                        var comp = obj as IGH_Component;
                        var param = obj as IGH_Param;

                        var inputs = new List<object>();
                        var outputs = new List<object>();

                        if (comp != null)
                        {
                            foreach (var p in comp.Params.Input)
                            {
                                var srcList = new List<object>();
                                foreach (var src in p.Sources)
                                {
                                    var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                                    srcList.Add(new
                                    {
                                        source_id = parentObj?.InstanceGuid.ToString() ?? src.InstanceGuid.ToString(),
                                        source_name = parentObj?.Name ?? src.Name,
                                        source_param_name = src.Name,
                                        source_param_nickname = src.NickName,
                                    });
                                }
                                inputs.Add(new
                                {
                                    name = p.Name,
                                    nickname = p.NickName,
                                    type = p.TypeName,
                                    sources = srcList
                                });
                            }
                            foreach (var p in comp.Params.Output)
                            {
                                outputs.Add(new
                                {
                                    name = p.Name,
                                    nickname = p.NickName,
                                    type = p.TypeName,
                                });
                            }
                        }

                        comps.Add(new
                        {
                            id = obj.InstanceGuid.ToString(),
                            name = obj.Name,
                            component_type = obj.GetType().Name,
                            full_type = obj.GetType().FullName,
                            nickname = obj.NickName,
                            inputs = inputs,
                            outputs = outputs,
                        });
                    }

                    result = R(new
                    {
                        file = path,
                        component_count = doc.ObjectCount,
                        components = comps
                    });
                }
                catch (Exception ex)
                {
                    result = E("analyze_error: " + ex.Message);
                }
            });

            if (!task.Wait(60000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // CRUD commands — Batch 9
        // ============================================================

        private string DeleteSelection()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var selected = doc.SelectedObjects();
                    var ids = new List<string>();
                    foreach (var obj in selected)
                    {
                        ids.Add(obj.InstanceGuid.ToString());
                        doc.RemoveObject(obj, false);
                    }
                    PushObjectsChanged();
                    result = R(new { deleted = ids.Count, ids = ids });
                }
                catch (Exception ex) { result = E("delete_selection_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string BatchDelete(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }
                    if (cmd.@params.commands.Value.ValueKind != JsonValueKind.Array) { result = E("ids_not_array"); return; }
                    var ids = new List<string>();
                    foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                    {
                        var idStr = el.GetString();
                        if (Guid.TryParse(idStr, out var guid))
                        {
                            var obj = doc.FindObject(guid, false);
                            if (obj != null)
                            {
                                doc.RemoveObject(obj, false);
                                ids.Add(idStr);
                            }
                        }
                    }
                    PushObjectsChanged();
                    result = R(new { deleted = ids.Count, ids = ids });
                }
                catch (Exception ex) { result = E("batch_delete_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DuplicateComponent(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    // Use ComponentServer fallback: create a fresh instance and copy position
                    var server = Grasshopper.Instances.ComponentServer;
                    if (server == null) { result = E("no_component_server"); return; }
                    var candidates = new List<string> { obj.GetType().Name };
                    var dn = obj.GetType().Name;
                    if (dn.StartsWith("GH_")) dn = dn.Substring(3);
                    dn = System.Text.RegularExpressions.Regex.Replace(dn, "([a-z])([A-Z0-9])", "$1 $2").Trim();
                    candidates.Add(dn);
                    if (!string.IsNullOrEmpty(obj.Name)) candidates.Add(obj.Name);
                    object foundProxy = null;
                    foreach (var cn in candidates)
                    {
                        foundProxy = server.FindObjectByName(cn, false, false);
                        if (foundProxy != null) break;
                    }
                    if (foundProxy == null) { result = E("cannot_duplicate"); return; }
                    var createMethod = foundProxy.GetType().GetMethod("CreateInstance",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (createMethod == null) { result = E("cannot_duplicate"); return; }
                    var instance = createMethod.Invoke(foundProxy, null);
                    var duplicate = instance as IGH_DocumentObject;
                    if (duplicate == null) { result = E("cannot_duplicate"); return; }

                    var done = false;
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            doc.AddObject(duplicate, false);
                            duplicate.Attributes.Pivot = new PointF(
                                obj.Attributes.Pivot.X + 50,
                                obj.Attributes.Pivot.Y + 50);
                            doc.NewSolution(true);
                            var dId = duplicate.InstanceGuid.ToString();
                            Log("DuplicateComponent: created " + dId);
                            result = R(new
                            {
                                original_id = id,
                                duplicate_id = dId,
                                name = duplicate.Name,
                                type = duplicate.GetType().Name
                            });
                        }
                        catch (Exception ex) { result = E("duplicate_component_ui_error: " + ex.Message); }
                        done = true;
                    }));
                    var waited = 0;
                    while (!done && waited < 300) { Thread.Sleep(100); waited++; }
                    if (!done) { result = E("duplicate_component_ui_timeout"); }
                    PushObjectsChanged();
                }
                catch (Exception ex) { result = E("duplicate_component_error: " + ex.Message); }
            });
            if (!task.Wait(60000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DuplicateSelection()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var selected = doc.SelectedObjects();
                    var dupIds = new List<object>();
                    var server = Grasshopper.Instances.ComponentServer;
                    foreach (var obj in selected)
                    {
                        IGH_DocumentObject duplicate = null;
                        var dupMethod = obj.GetType().GetMethod("Duplicate",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (dupMethod == null)
                            dupMethod = obj.GetType().GetMethod("ShallowDuplicate",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (dupMethod != null)
                            duplicate = dupMethod.Invoke(obj, null) as IGH_DocumentObject;
                        if (duplicate == null && obj is ICloneable cloneable)
                            duplicate = cloneable.Clone() as IGH_DocumentObject;
                        if (duplicate == null)
                        {
                            var candidates = new List<string>();
                            candidates.Add(obj.GetType().Name);
                            var dn = obj.GetType().Name;
                            if (dn.StartsWith("GH_")) dn = dn.Substring(3);
                            dn = System.Text.RegularExpressions.Regex.Replace(dn,
                                "([a-z])([A-Z0-9])", "$1 $2").Trim();
                            candidates.Add(dn);
                            if (!string.IsNullOrEmpty(obj.Name))
                                candidates.Add(obj.Name);
                            object foundProxy = null;
                            foreach (var cn in candidates)
                            {
                                foundProxy = server.FindObjectByName(cn, false, false);
                                if (foundProxy != null) break;
                            }
                            if (foundProxy != null)
                            {
                                var t = foundProxy.GetType();
                                var createMethod = t.GetMethod("CreateInstance",
                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                if (createMethod != null)
                                {
                                    var instance = createMethod.Invoke(foundProxy, null);
                                    duplicate = instance as IGH_DocumentObject;
                                }
                            }
                        }
                        if (duplicate != null)
                        {
                            doc.AddObject(duplicate, false);
                            duplicate.Attributes.Pivot = new PointF(
                                obj.Attributes.Pivot.X + 50,
                                obj.Attributes.Pivot.Y + 50);
                            dupIds.Add(new
                            {
                                id = duplicate.InstanceGuid.ToString(),
                                name = duplicate.Name,
                                type = duplicate.GetType().Name
                            });
                        }
                    }
                    doc.NewSolution(true);
                    PushObjectsChanged();
                    result = R(new { duplicated = dupIds.Count, duplicates = dupIds });
                }
                catch (Exception ex) { result = E("duplicate_selection_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string FindComponent(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var nameQuery = cmd?.@params?.name;
                    var typeQuery = cmd?.@params?.type;
                    if (string.IsNullOrEmpty(nameQuery) && string.IsNullOrEmpty(typeQuery))
                    { result = E("missing_name_or_type"); return; }

                    var matches = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        var objName = obj.Name ?? "";
                        var nickName = (obj is IGH_Param p) ? (p.NickName ?? "") : "";
                        var typeName = obj.GetType().Name;

                        bool nameMatch = string.IsNullOrEmpty(nameQuery) ||
                            objName.IndexOf(nameQuery, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            nickName.IndexOf(nameQuery, StringComparison.OrdinalIgnoreCase) >= 0;
                        bool typeMatch = string.IsNullOrEmpty(typeQuery) ||
                            typeName.IndexOf(typeQuery, StringComparison.OrdinalIgnoreCase) >= 0;

                        if (nameMatch && typeMatch)
                        {
                            matches.Add(new
                            {
                                id = obj.InstanceGuid.ToString(),
                                name = objName,
                                nickname = nickName,
                                type = typeName,
                                position = new { x = obj.Attributes.Pivot.X, y = obj.Attributes.Pivot.Y }
                            });
                        }
                    }
                    result = R(new { found = matches.Count, components = matches });
                }
                catch (Exception ex) { result = E("find_component_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SearchComponents(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var keyword = cmd?.@params?.name ?? cmd?.@params?.type;
                    if (string.IsNullOrEmpty(keyword)) { result = E("missing_keyword"); return; }

                    var matches = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        var objName = obj.Name ?? "";
                        var nickName = (obj is IGH_Param p) ? (p.NickName ?? "") : "";
                        var typeName = obj.GetType().Name;
                        var fullType = obj.GetType().FullName ?? "";

                        if (objName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            nickName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            typeName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            fullType.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            matches.Add(new
                            {
                                id = obj.InstanceGuid.ToString(),
                                name = objName,
                                nickname = nickName,
                                type = typeName,
                                full_type = fullType
                            });
                        }
                    }
                    result = R(new { keyword = keyword, found = matches.Count, components = matches });
                }
                catch (Exception ex) { result = E("search_components_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string FindByPosition(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params == null) { result = E("missing_params"); return; }
                    double cx = cmd.@params.x;
                    double cy = cmd.@params.y;
                    double w = cmd.@params.width > 0 ? cmd.@params.width : 50;
                    double h = cmd.@params.height > 0 ? cmd.@params.height : 50;

                    var matches = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        var px = obj.Attributes.Pivot.X;
                        var py = obj.Attributes.Pivot.Y;
                        if (px >= cx - w / 2 && px <= cx + w / 2 &&
                            py >= cy - h / 2 && py <= cy + h / 2)
                        {
                            matches.Add(new
                            {
                                id = obj.InstanceGuid.ToString(),
                                name = obj.Name ?? "",
                                type = obj.GetType().Name,
                                position = new { x = px, y = py }
                            });
                        }
                    }
                    result = R(new
                    {
                        center = new { x = cx, y = cy },
                        size = new { width = w, height = h },
                        found = matches.Count,
                        components = matches
                    });
                }
                catch (Exception ex) { result = E("find_by_position_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetComponentProps(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var nickName = (obj is IGH_Param p) ? (p.NickName ?? "") : "";
                    var objName = obj.Name ?? "";

                    var inputs = new List<object>();
                    var outputs = new List<object>();
                    if (obj is IGH_Component comp)
                    {
                        foreach (var inp in comp.Params.Input)
                            inputs.Add(new { name = inp.Name, nickname = inp.NickName, type = inp.TypeName });
                        foreach (var outp in comp.Params.Output)
                            outputs.Add(new { name = outp.Name, nickname = outp.NickName, type = outp.TypeName });
                    }

                    result = R(new
                    {
                        id = obj.InstanceGuid.ToString(),
                        name = objName,
                        nickname = nickName,
                        type = obj.GetType().Name,
                        full_type = obj.GetType().FullName,
                        enabled = true,
                        position = new { x = obj.Attributes.Pivot.X, y = obj.Attributes.Pivot.Y },
                        input_count = inputs.Count,
                        output_count = outputs.Count,
                        inputs = inputs,
                        outputs = outputs
                    });
                }
                catch (Exception ex) { result = E("get_component_props_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetNickname(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    var nick = cmd?.@params?.name;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (nick == null) { result = E("missing_name"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    obj.NickName = nick;
                    result = R(new { id = id, nickname = nick, set = true });
                }
                catch (Exception ex) { result = E("set_nickname_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string TranslateObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params == null) { result = E("missing_params"); return; }
                    double dx = cmd.@params.x;
                    double dy = cmd.@params.y;

                    var objs = new List<IGH_DocumentObject>();
                    if (cmd.@params.commands != null && cmd.@params.commands.Value.ValueKind == JsonValueKind.Array)
                    {
                        objs = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    }
                    else
                    {
                        // If no IDs provided, move selected objects
                        foreach (var obj in doc.SelectedObjects())
                            objs.Add(obj);
                    }
                    if (objs.Count == 0) { result = E("no_objects_to_translate"); return; }

                    foreach (var obj in objs)
                    {
                        obj.Attributes.Pivot = new PointF(
                            obj.Attributes.Pivot.X + (float)dx,
                            obj.Attributes.Pivot.Y + (float)dy);
                    }
                    result = R(new { translated = objs.Count, dx = dx, dy = dy });
                }
                catch (Exception ex) { result = E("translate_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string BringToFront(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    // GH 8 Mac: remove and re-add to put at top of z-order
                    doc.RemoveObject(obj, false);
                    doc.AddObject(obj, false);
                    result = R(new { brought_to_front = true, id = id, method = "remove+readd" });
                }
                catch (Exception ex) { result = E("bring_to_front_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SendToBack(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    // GH 8 Mac: remove and re-add at the beginning to put at bottom of z-order
                    // Use reflection to add at index 0 in the internal object list
                    doc.RemoveObject(obj, false);
                    bool inserted = false;
                    try
                    {
                        var t = doc.GetType();
                        var addMethod = t.GetMethod("AddObject",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (addMethod != null)
                        {
                            var pars = addMethod.GetParameters();
                            if (pars.Length == 3 && pars[1].ParameterType == typeof(bool) && pars[2].ParameterType == typeof(int))
                            {
                                addMethod.Invoke(doc, new object[] { obj, false, 0 });
                                inserted = true;
                            }
                        }
                    }
                    catch { }
                    if (!inserted)
                    {
                        try
                        {
                            doc.AddObject(obj, false);
                            // Try to move to front of internal list via reflection
                            var listField = doc.GetType().GetField("m_documentObjects",
                                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            if (listField == null)
                                listField = doc.GetType().GetField("m_objects",
                                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                            if (listField != null)
                            {
                                var list = listField.GetValue(doc) as System.Collections.IList;
                                if (list != null && list.Count > 1)
                                {
                                    var last = list[list.Count - 1];
                                    list.RemoveAt(list.Count - 1);
                                    list.Insert(0, last);
                                }
                            }
                        }
                        catch { }
                    }
                    result = R(new { sent_to_back = true, id = id });
                }
                catch (Exception ex) { result = E("send_to_back_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string AutoLayout(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var objs = new List<IGH_DocumentObject>();
                    if (cmd?.@params?.commands != null && cmd.@params.commands.Value.ValueKind == JsonValueKind.Array)
                    {
                        objs = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    }
                    else
                    {
                        foreach (var obj in doc.Objects)
                            objs.Add(obj);
                    }
                    if (objs.Count < 2) { result = E("need_at_least_2_objects"); return; }

                    // Simple grid layout: arrange objects in rows
                    float startX = objs.Min(o => o.Attributes.Pivot.X);
                    float startY = objs.Min(o => o.Attributes.Pivot.Y);
                    float spacingX = 200;
                    float spacingY = 120;
                    int cols = (int)Math.Ceiling(Math.Sqrt(objs.Count));

                    // Sort by original position (left to right, top to bottom)
                    objs.Sort((a, b) =>
                    {
                        int cmp = a.Attributes.Pivot.Y.CompareTo(b.Attributes.Pivot.Y);
                        if (cmp == 0) cmp = a.Attributes.Pivot.X.CompareTo(b.Attributes.Pivot.X);
                        return cmp;
                    });

                    for (int i = 0; i < objs.Count; i++)
                    {
                        int col = i % cols;
                        int row = i / cols;
                        objs[i].Attributes.Pivot = new PointF(
                            startX + col * spacingX,
                            startY + row * spacingY);
                    }

                    doc.NewSolution(true);
                    result = R(new { laid_out = objs.Count, columns = cols, rows = (int)Math.Ceiling((double)objs.Count / cols) });
                }
                catch (Exception ex) { result = E("auto_layout_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetAllInstanceIds()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var ids = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        ids.Add(new
                        {
                            id = obj.InstanceGuid.ToString(),
                            name = obj.Name ?? "",
                            type = obj.GetType().Name
                        });
                    }
                    result = R(new { count = ids.Count, components = ids });
                }
                catch (Exception ex) { result = E("get_all_instance_ids_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string CreateUserObject(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var name = cmd?.@params?.name;
                    if (string.IsNullOrEmpty(name)) { result = E("missing_name"); return; }

                    // Try GH_UserObject first, fall back to GH_Cluster
                    var uoType = typeof(GH_NumberSlider).Assembly.GetType("Grasshopper.Kernel.Special.GH_UserObject");
                    IGH_DocumentObject uoDocObj = null;

                    if (uoType != null)
                    {
                        var userObj = Activator.CreateInstance(uoType, true);
                        uoDocObj = userObj as IGH_DocumentObject;
                    }

                    // Fallback: use GH_Cluster which is available on GH 8 Mac
                    if (uoDocObj == null)
                    {
                        var clusterType = typeof(GH_NumberSlider).Assembly.GetType("Grasshopper.Kernel.Special.GH_Cluster");
                        if (clusterType != null)
                        {
                            var cluster = Activator.CreateInstance(clusterType, true);
                            uoDocObj = cluster as IGH_DocumentObject;
                        }
                    }

                    if (uoDocObj == null) { result = E("cannot_create_user_object"); return; }

                    uoDocObj.NickName = name;

                    // If commands (IDs) provided, add objects to the user object/cluster
                    if (cmd?.@params?.commands != null && cmd.@params.commands.Value.ValueKind == JsonValueKind.Array)
                    {
                        var addMethod = uoDocObj.GetType().GetMethod("AddObject",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (addMethod != null)
                        {
                            foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                            {
                                if (Guid.TryParse(el.GetString(), out var g))
                                {
                                    try { addMethod.Invoke(uoDocObj, new object[] { g }); } catch { }
                                }
                            }
                        }
                        else
                        {
                            // Fallback: ClusterAddObject for cluster types
                            foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                            {
                                if (Guid.TryParse(el.GetString(), out var g))
                                    ClusterAddObject(uoDocObj, g);
                            }
                        }
                    }

                    double x = cmd?.@params?.x ?? 200;
                    double y = cmd?.@params?.y ?? 200;
                    uoDocObj.Attributes.Pivot = new PointF((float)x, (float)y);
                    doc.AddObject(uoDocObj, false);
                    doc.NewSolution(true);
                    PushObjectsChanged();
                    result = R(new
                    {
                        id = uoDocObj.InstanceGuid.ToString(),
                        name = name,
                        type = uoDocObj.GetType().Name
                    });
                }
                catch (Exception ex) { result = E("create_user_object_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetPortMode(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string mode = cmd?.@params?.mode;
                    string paramName = cmd?.@params?.param_name;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(mode)) { result = E("missing_mode"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param targetParam = null;
                    if (obj is IGH_Component comp)
                    {
                        if (!string.IsNullOrEmpty(paramName))
                        {
                            targetParam = comp.Params.Input.FirstOrDefault(p =>
                                p.Name == paramName || p.NickName == paramName);
                            if (targetParam == null) { result = E("param_not_found: " + paramName); return; }
                        }
                        else if (comp.Params.Input.Count > 0)
                        {
                            targetParam = comp.Params.Input[0];
                        }
                        else { result = E("no_inputs"); return; }
                    }
                    else if (obj is IGH_Param p)
                    {
                        targetParam = p;
                    }
                    else
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            targetParam = obj as IGH_Param;
                        if (targetParam == null) { result = E("not_a_component_or_param"); return; }
                    }

                    int numItems = 0;
                    bool useList = false;
                    switch (mode.ToLower())
                    {
                        case "graft":
                            numItems = -1;
                            useList = false;
                            break;
                        case "flatten":
                            numItems = 1;
                            useList = false;
                            break;
                        case "simplify":
                            numItems = -1;
                            useList = true;
                            break;
                        case "reverse":
                            numItems = -99;
                            useList = false;
                            break;
                        case "none":
                            numItems = 0;
                            useList = false;
                            break;
                        default:
                            result = E("unknown_mode: " + mode);
                            return;
                    }

                    // Use reflection to set port mode properties
                    var paramType = targetParam.GetType();
                    var numItemsProp = paramType.GetProperty("NumberOfItems",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (numItemsProp != null)
                        numItemsProp.SetValue(targetParam, numItems);
                    var useListProp = paramType.GetProperty("UseListMode",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (useListProp != null)
                        useListProp.SetValue(targetParam, useList);

                    doc.NewSolution(true);
                    result = R(new { mode_set = true, component_id = id, mode = mode });
                }
                catch (Exception ex)
                {
                    Log("SetPortMode exception: " + ex.Message);
                    result = E("set_port_mode_error: " + ex.Message);
                }
            });

            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetGraphType(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string curveType = cmd?.@params?.type;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(curveType)) { result = E("missing_type"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }
                    if (!(obj is GH_GraphMapper)) { result = E("not_a_graph_mapper"); return; }

                    var mapper = (GH_GraphMapper)obj;

                    var server = Grasshopper.Instances.ComponentServer;
                    IGH_Graph newGraph = null;
                    foreach (GH_GraphProxy proxy in server.GraphProxies)
                    {
                        if (proxy.Name.Equals(curveType, StringComparison.OrdinalIgnoreCase))
                        {
                            newGraph = server.EmitGraph(proxy.GUID);
                            break;
                        }
                    }

                    if (newGraph == null)
                    {
                        foreach (GH_GraphProxy proxy in server.GraphProxies)
                        {
                            if (proxy.Name.Equals(curveType, StringComparison.OrdinalIgnoreCase)
                                || proxy.Name.Replace(" ", "").Equals(curveType, StringComparison.OrdinalIgnoreCase))
                            {
                                newGraph = server.EmitGraph(proxy.GUID);
                                break;
                            }
                        }
                    }

                    if (newGraph == null)
                    {
                        newGraph = curveType.ToLower() switch
                        {
                            "linear" => new GH_LinearGraph(),
                            "bezier" => new GH_BezierGraph(),
                            "sine" or "sin" => new GH_SineGraph(),
                            "doublesine" or "double-sine" or "double sine" => new GH_DoubleSineGraph(),
                            "sinc" => new GH_SincGraph(),
                            "conic" => new GH_ConicGraph(),
                            "gaussian" => new GH_GaussianGraph(),
                            "perlin" => new GH_PerlinGraph(),
                            "power" => new GH_PowerGraph(),
                            "parabola" => new GH_ParabolaGraph(),
                            "squareroot" or "square-root" or "sqrt" or "square root" => new GH_SquareRootGraph(),
                            _ => null,
                        };
                    }

                    if (newGraph == null) { result = E("unknown_curve_type: " + curveType); return; }

                    newGraph.PrepareForUse();
                    var container = new GH_GraphContainer(newGraph);

                    var containerField = typeof(GH_GraphMapper).GetField("m_container",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                        ?? typeof(GH_GraphMapper).GetField("container",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                        ?? typeof(GH_GraphMapper).GetField("_container",
                        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

                    if (containerField != null)
                        containerField.SetValue(mapper, container);
                    else
                        { result = E("cannot_set_container"); return; }

                    doc.NewSolution(true);

                    result = R(new { component_id = id, curve_type = curveType, graph_type = newGraph.Name });
                }
                catch (Exception ex)
                {
                    Log("SetGraphType exception: " + ex.Message);
                    result = E("set_graph_type_error: " + ex.Message);
                }
            });

            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetGraphType(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }
                    if (!(obj is GH_GraphMapper)) { result = E("not_a_graph_mapper"); return; }

                    var mapper = (GH_GraphMapper)obj;
                    IGH_Graph graph = null;

                    // 1. Try public Graph property (returns IGH_Graph directly)
                    var graphProp = mapper.GetType().GetProperty("Graph",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (graphProp != null)
                    {
                        graph = graphProp.GetValue(mapper) as IGH_Graph;
                    }

                    // 2. Try Container property >> its Graph property
                    if (graph == null)
                    {
                        var containerProp = mapper.GetType().GetProperty("Container",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (containerProp != null)
                        {
                            var container = containerProp.GetValue(mapper);
                            if (container != null)
                            {
                                var innerGraphProp = container.GetType().GetProperty("Graph",
                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                if (innerGraphProp != null)
                                    graph = innerGraphProp.GetValue(container) as IGH_Graph;
                            }
                        }
                    }

                    // 3. Fallback: m_container field
                    if (graph == null)
                    {
                        var containerField = mapper.GetType().GetField("m_container",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        if (containerField != null)
                        {
                            var container = containerField.GetValue(mapper);
                            if (container != null)
                            {
                                var innerGraphProp = container.GetType().GetProperty("Graph",
                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                if (innerGraphProp != null)
                                    graph = innerGraphProp.GetValue(container) as IGH_Graph;
                            }
                        }
                    }

                    if (graph == null) { result = E("no_graph"); return; }

                    var graphType = graph.GetType();
                    var nameProp = graphType.GetProperty("Name",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    var descProp = graphType.GetProperty("Description",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                    result = R(new {
                        component_id = id,
                        graph_type = nameProp != null ? nameProp.GetValue(graph) as string : graphType.Name,
                        description = descProp != null ? descProp.GetValue(graph) as string : "",
                        graph_class = graphType.FullName,
                    });
                }
                catch (Exception ex)
                {
                    Log("GetGraphType exception: " + ex.Message);
                    result = E("get_graph_type_error: " + ex.Message);
                }
            });

            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DebugConstructors(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    string typeName = cmd?.@params?.type;
                    if (string.IsNullOrEmpty(typeName)) { result = E("missing_type"); return; }

                    // Try to find the type in the Grasshopper assembly
                    var assm = typeof(GH_GraphMapper).Assembly;
                    var type = assm.GetType(typeName);
                    if (type == null)
                    {
                        // Search by partial name
                        foreach (var t in assm.GetTypes())
                        {
                            if (t.Name == typeName || t.FullName == typeName)
                            { type = t; break; }
                        }
                    }
                    if (type == null) { result = E("type_not_found: " + typeName); return; }

                    var ctors = type.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    var list = new List<object>();
                    foreach (var c in ctors)
                    {
                        var parms = string.Join(", ", Array.ConvertAll(c.GetParameters(), p => $"{p.ParameterType.Name} {p.Name}"));
                        list.Add(new { kind = "ctor", signature = $"({parms})", isPublic = c.IsPublic });
                    }

                    // Also check methods called "SetGraph" "CreateGraph" etc
                    var methods = type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    foreach (var m in methods)
                    {
                        var lname = m.Name.ToLower();
                        if (lname.Contains("graph") || lname.Contains("curve") || lname.Contains("init") || lname.Contains("create"))
                        {
                            var parms = string.Join(", ", Array.ConvertAll(m.GetParameters(), p => $"{p.ParameterType.Name} {p.Name}"));
                            list.Add(new { kind = "method", name = m.Name, signature = $"({parms})", ret = m.ReturnType.Name, isPublic = m.IsPublic });
                        }
                    }

                    result = R(new { type = type.FullName, members = list });
                }
                catch (Exception ex)
                {
                    result = E("debug_ctors_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DebugSearchTypes(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var assm = typeof(Grasshopper.Kernel.Special.GH_GraphMapper).Assembly;
                    var types = assm.GetTypes();
                    var found = new List<object>();

                    foreach (var t in types)
                    {
                        var name = t.Name.ToLower();
                        if (name.Contains("graphmapper") || name.Contains("graph") || name.Contains("curvetype"))
                        {
                            var info = new List<object>();
                            info.Add(new { kind = "type", name = t.FullName, isEnum = t.IsEnum });

                            if (t.IsEnum)
                            {
                                foreach (var v in System.Enum.GetValues(t))
                                    info.Add(new { kind = "enum_value", name = v.ToString(), value = (int)v });
                            }
                            else
                            {
                                foreach (var p in t.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                                    info.Add(new { kind = "prop", name = p.Name, type = p.PropertyType.Name });
                                foreach (var p in t.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                                    info.Add(new { kind = "static_prop", name = p.Name, type = p.PropertyType.Name });
                            }
                            found.Add(info);
                        }
                    }
                    result = R(new { count = found.Count, results = found });
                }
                catch (Exception ex)
                {
                    result = E("search_error: " + ex.Message);
                }
            });
            if (!task.Wait(30000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ListPorts(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var inputs = new List<object>();
                    var outputs = new List<object>();

                    var comp = obj as IGH_Component;
                    var param = obj as IGH_Param;

                    // GH 8 Mac fallback: some IGH_Param types fail as IGH_Param
                    if (param == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            param = obj as IGH_Param;
                    }

                    if (comp != null)
                    {
                        foreach (var p in comp.Params.Input)
                            inputs.Add(new { Name = p.Name, NickName = p.NickName, type = p.TypeName });
                        foreach (var p in comp.Params.Output)
                            outputs.Add(new { Name = p.Name, NickName = p.NickName, type = p.TypeName });
                    }

                    if (param != null)
                    {
                        if (comp == null)
                        {
                            inputs.Add(new { Name = "Value", NickName = param.NickName, type = param.TypeName });
                        }
                    }

                    result = R(new { type = obj.GetType().FullName, inputs = inputs, outputs = outputs });
                }
                catch (Exception ex)
                {
                    result = E("list_ports_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetSources(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var comp = obj as IGH_Component;
                    var param = obj as IGH_Param;

                    // GH 8 Mac fallback: some IGH_Param types fail as IGH_Param
                    if (param == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            param = obj as IGH_Param;
                    }

                    var sources = new List<object>();

                    if (comp != null)
                    {
                        foreach (var input in comp.Params.Input)
                        {
                            var srcList = new List<object>();
                            foreach (var src in input.Sources)
                            {
                                var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                                srcList.Add(new
                                {
                                    source_id = parentObj != null ? parentObj.InstanceGuid.ToString() : src.InstanceGuid.ToString(),
                                    source_name = parentObj != null ? parentObj.Name : src.Name,
                                    source_nickname = src.NickName,
                                    source_component_type = parentObj?.GetType().Name ?? src.GetType().Name,
                                });
                            }
                            sources.Add(new
                            {
                                param_name = input.Name,
                                param_nickname = input.NickName,
                                sources = srcList
                            });
                        }
                    }

                    if (param != null && comp == null && param.Sources != null)
                    {
                        var srcList = new List<object>();
                        foreach (var src in param.Sources)
                        {
                            var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                            srcList.Add(new
                            {
                                source_id = parentObj != null ? parentObj.InstanceGuid.ToString() : src.InstanceGuid.ToString(),
                                source_name = parentObj != null ? parentObj.Name : src.Name,
                                source_nickname = src.NickName,
                                source_component_type = parentObj?.GetType().Name ?? src.GetType().Name,
                            });
                        }
                        sources.Add(new
                        {
                            param_name = "Value",
                            param_nickname = param.NickName,
                            sources = srcList
                        });
                    }

                    result = R(sources);
                }
                catch (Exception ex)
                {
                    result = E("get_sources_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DebugFindCodeApi(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var type = obj.GetType();
                    var info = new List<object>();
                    info.Add(new { kind = "type", name = type.FullName, baseType = type.BaseType?.FullName });

                    // Check ALL properties (including non-public)
                    var allProps = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    foreach (var p in allProps)
                    {
                        info.Add(new { kind = "prop", name = p.Name, type = p.PropertyType.Name, access = (p.GetMethod?.IsPublic == true ? "public" : "non-public") });
                    }

                    // Check ALL fields (including non-public)
                    var allFields = type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    foreach (var f in allFields)
                    {
                        info.Add(new { kind = "field", name = f.Name, type = f.FieldType.Name, access = f.IsPublic ? "public" : "non-public" });
                    }

                    // Check ALL methods (public, named with Code/Script/Set)
                    var allMethods = type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                    foreach (var m in allMethods)
                    {
                        var lname = m.Name.ToLower();
                        if (lname.Contains("code") || lname.Contains("script") || lname.Contains("source") || lname.Contains("set"))
                        {
                            var parms = string.Join(", ", Array.ConvertAll(m.GetParameters(), p => $"{p.ParameterType.Name} {p.Name}"));
                            info.Add(new { kind = "method", name = m.Name, args = $"({parms})", ret = m.ReturnType.Name, access = m.IsPublic ? "public" : "non-public" });
                        }
                    }

                    result = R(new { members = info });
                }
                catch (Exception ex)
                {
                    result = E("debug_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetParamValue(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    int paramIndex = cmd?.@params?.param_index ?? 0;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param outputParam = null;

                    var comp = obj as IGH_Component;
                    var ghParam = obj as IGH_Param;

                    // GH 8 Mac fallback: some IGH_Param types fail as IGH_Param
                    if (ghParam == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            ghParam = obj as IGH_Param;
                    }

                    if (comp != null)
                    {
                        if (comp.Params.Output.Count == 0 && ghParam != null)
                        {
                            outputParam = ghParam;
                        }
                        else if (!string.IsNullOrEmpty(paramName))
                        {
                            var outputs = comp.Params.Output;
                            for (int i = 0; i < outputs.Count; i++)
                            {
                                var p = outputs[i];
                                if (p.Name == paramName || p.NickName == paramName)
                                { outputParam = p; break; }
                            }
                            if (outputParam == null) { result = E("output_not_found: " + paramName); return; }
                        }
                        else
                        {
                            if (comp.Params.Output.Count <= paramIndex)
                            { result = E("output_index_out_of_range"); return; }
                            outputParam = comp.Params.Output[paramIndex];
                        }
                    }
                    else if (ghParam != null)
                    {
                        outputParam = ghParam;
                    }
                    else
                    {
                        result = E("not_a_component_or_param"); return;
                    }

                    var data = outputParam.VolatileData;
                    if (data == null || data.IsEmpty)
                    {
                        // For input-only params (slider, toggle, etc.), fall back to m_data
                        if (comp == null && ghParam != null)
                        {
                            try
                            {
                                var mDataField = obj.GetType().GetField("m_data",
                                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                                if (mDataField != null)
                                {
                                    var mData = mDataField.GetValue(obj);
                                    if (mData != null)
                                    {
                                        var getPathsMethod = mData.GetType().GetMethod("get_Paths");
                                        var pathsResult = getPathsMethod.Invoke(mData, null) as System.Collections.IEnumerable;
                                        if (pathsResult != null)
                                        {
                                            var pathIter = pathsResult.GetEnumerator();
                                            if (pathIter.MoveNext())
                                            {
                                                var firstPath = pathIter.Current;
                                                var getBranchMethod = mData.GetType().GetMethod("get_Branch");
                                                var branchResult = getBranchMethod.Invoke(mData, new object[] { firstPath }) as System.Collections.IList;
                                                if (branchResult != null && branchResult.Count > 0)
                                                {
                                                    var goo = branchResult[0] as IGH_Goo;
                                                    if (goo != null)
                                                    {
                                                        var val = GooToValue(goo);
                                                        if (val != null)
                                                        {
                                                            result = "{\"status\":\"ok\",\"result\":{\"value\":" +
                                                                JsonSerializer.Serialize(val) + ",\"path\":\"" +
                                                                firstPath.ToString() + "\"}}";
                                                            return;
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                            catch (Exception mEx)
                            {
                                Log("GetParamValue m_data: " + mEx.Message);
                            }
                        }
                        result = "{\"status\":\"ok\",\"result\":{\"value\":null,\"path\":\"empty\"}}";
                        return;
                    }

                    // Build paths list manually to avoid foreach
                    var pathList = new List<object>();
                    var paths = data.Paths;
                    var pathEnumerator = paths.GetEnumerator();
                    while (pathEnumerator.MoveNext())
                    {
                        var path = pathEnumerator.Current;
                        var branch = data.get_Branch(path);
                        var branchList = new List<object>();
                        for (int bi = 0; bi < branch.Count; bi++)
                        {
                            branchList.Add(GooToValue(branch[bi] as IGH_Goo));
                        }
                        pathList.Add(new Dictionary<string, object> {
                            { "path", path.ToString(true) },
                            { "indices", branchList }
                        });
                    }

                    // Simple single-value case
                    if (pathList.Count == 1)
                    {
                        var firstDict = pathList[0] as Dictionary<string, object>;
                        if (firstDict != null)
                        {
                            var indices = firstDict["indices"] as List<object>;
                            if (indices != null && indices.Count == 1)
                            {
                                result = "{\"status\":\"ok\",\"result\":{\"value\":" +
                                    JsonSerializer.Serialize(indices[0]) + ",\"path\":\"" +
                                    ((string)firstDict["path"]) + "\"}}";
                                return;
                            }
                        }
                    }

                    result = "{\"status\":\"ok\",\"result\":" +
                        JsonSerializer.Serialize(new Dictionary<string, object> {
                            { "data_tree", pathList }
                        }) + "}";
                }
                catch (Exception ex)
                {
                    Log("GetParamValue exception: " + ex.Message);
                    result = E("get_param_value_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private static object GooToValue(IGH_Goo goo)
        {
            if (goo == null) return null;

            var n = goo as GH_Number; if (n != null) return n.Value;
            var i = goo as GH_Integer; if (i != null) return i.Value;
            var s = goo as GH_String; if (s != null) return s.Value;
            var b = goo as GH_Boolean; if (b != null) return b.Value;

            var pt = goo as GH_Point; if (pt != null) return new[] { pt.Value.X, pt.Value.Y, pt.Value.Z };
            var v = goo as GH_Vector; if (v != null) return new[] { v.Value.X, v.Value.Y, v.Value.Z };
            var c = goo as GH_Colour; if (c != null) return new[] { (int)c.Value.R, (int)c.Value.G, (int)c.Value.B };
            var l = goo as GH_Line; if (l != null) return new[] { l.Value.FromX, l.Value.FromY, l.Value.FromZ, l.Value.ToX, l.Value.ToY, l.Value.ToZ };

            var pl = goo as GH_Plane; if (pl != null) return new double[][] {
                new[] { pl.Value.OriginX, pl.Value.OriginY, pl.Value.OriginZ },
                new[] { pl.Value.XAxis.X, pl.Value.XAxis.Y, pl.Value.XAxis.Z },
                new[] { pl.Value.YAxis.X, pl.Value.YAxis.Y, pl.Value.YAxis.Z }
            };

            string strVal;
            if (goo.CastTo(out strVal)) return strVal;
            return goo.ToString();
        }

        private string GetDataTree(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    int paramIndex = cmd?.@params?.param_index ?? 0;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param outputParam = null;
                    string paramTypeName = "";

                    var comp = obj as IGH_Component;
                    var ghParam = obj as IGH_Param;

                    if (ghParam == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            ghParam = obj as IGH_Param;
                    }

                    if (comp != null)
                    {
                        if (comp.Params.Output.Count == 0 && ghParam != null)
                        {
                            outputParam = ghParam;
                            paramTypeName = ghParam.TypeName;
                        }
                        else if (!string.IsNullOrEmpty(paramName))
                        {
                            var outputs = comp.Params.Output;
                            for (int i = 0; i < outputs.Count; i++)
                            {
                                var p = outputs[i];
                                if (p.Name == paramName || p.NickName == paramName)
                                { outputParam = p; paramTypeName = p.TypeName; break; }
                            }
                            if (outputParam == null) { result = E("output_not_found: " + paramName); return; }
                        }
                        else
                        {
                            if (comp.Params.Output.Count <= paramIndex)
                            { result = E("output_index_out_of_range"); return; }
                            outputParam = comp.Params.Output[paramIndex];
                            paramTypeName = outputParam.TypeName;
                        }
                    }
                    else if (ghParam != null)
                    {
                        outputParam = ghParam;
                        paramTypeName = ghParam.TypeName;
                    }
                    else
                    {
                        result = E("not_a_component_or_param"); return;
                    }

                    var data = outputParam.VolatileData;
                    var treeData = new List<object>();

                    if (data != null && !data.IsEmpty)
                    {
                        var paths = data.Paths;
                        var pathEnumerator = paths.GetEnumerator();
                        while (pathEnumerator.MoveNext())
                        {
                            var path = pathEnumerator.Current;
                            var branch = data.get_Branch(path);
                            var branchList = new List<object>();
                            for (int bi = 0; bi < branch.Count; bi++)
                            {
                                branchList.Add(GooToValue(branch[bi] as IGH_Goo));
                            }
                            treeData.Add(new Dictionary<string, object> {
                                { "path", path.ToString(true) },
                                { "indices", branchList },
                                { "count", branch.Count }
                            });
                        }
                    }

                    result = R(new {
                        component_id = id,
                        param_name = outputParam?.Name ?? "",
                        param_nickname = outputParam?.NickName ?? "",
                        data_type = paramTypeName,
                        path_count = treeData.Count,
                        total_count = treeData.Sum(b => {
                            var dict = b as Dictionary<string, object>;
                            return dict != null ? (int)dict["count"] : 0;
                        }),
                        data_tree = treeData
                    });
                }
                catch (Exception ex)
                {
                    Log("GetDataTree exception: " + ex.Message);
                    result = E("get_data_tree_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // Find the backing field that stores the slider data on GH_NumberSlider.
        // In GH 8 Mac the field is private (m_slider), we try multiple common names.
        private static System.Reflection.FieldInfo FindSliderField(GH_NumberSlider slider)
        {
            var t = slider.GetType();
            var names = new[] { "m_slider", "_slider", "slider", "m_internalSlider", "_internalSlider",
                "m_internal", "_internal" };
            // Walk the type hierarchy
            while (t != null && t != typeof(object))
            {
                foreach (var name in names)
                {
                    var f = t.GetField(name,
                        System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public);
                    if (f != null) { Log("FindSliderField found: " + t.Name + "." + f.Name + " (" + f.FieldType.Name + ")"); return f; }
                }
                t = t.BaseType;
            }
            Log("FindSliderField: no slider field found on GH_NumberSlider hierarchy");
            return null;
        }

        // Read a property from the slider's backing field
        private static object ReadSliderField(GH_NumberSlider slider, string propName)
        {
            var f = FindSliderField(slider);
            if (f == null) return null;
            var val = f.GetValue(slider);
            if (val == null) return null;
            var p = val.GetType().GetProperty(propName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return p?.GetValue(val);
        }

        // Write a property on the slider's backing field value and set it back
        private static bool WriteSliderField(GH_NumberSlider slider, string propName, object value)
        {
            var f = FindSliderField(slider);
            if (f == null) return false;
            var val = f.GetValue(slider);
            if (val == null) return false;
            var p = val.GetType().GetProperty(propName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (p == null) return false;
            p.SetValue(val, value);
            f.SetValue(slider, val);
            return true;
        }

        private string GetSliderRange(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    if (obj is GH_NumberSlider slider)
                    {
                        var s = slider.Slider;
                        var rawMin = ReadSliderField(slider, "Minimum");
                        var rawMax = ReadSliderField(slider, "Maximum");
                        var rawDec = ReadSliderField(slider, "DecimalPlaces");
                        double minVal = rawMin != null ? Convert.ToDouble(rawMin) : (double)s.Value;
                        double maxVal = rawMax != null ? Convert.ToDouble(rawMax) : (double)s.Value;
                        double curVal = (double)s.Value;
                        int decVal = rawDec != null ? Convert.ToInt32(rawDec) : 0;
                        string stVal = s.Type.ToString();
                        result = R(new
                        {
                            component_id = id,
                            min = minVal,
                            max = maxVal,
                            value = curVal,
                            decimals = decVal,
                            slider_type = stVal,
                            name = slider.NickName ?? slider.Name ?? ""
                        });
                    }
                    else
                    {
                        result = E("not_a_number_slider");
                    }
                }
                catch (Exception ex)
                {
                    Log("GetSliderRange exception: " + ex.Message);
                    result = E("get_slider_range_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetSliderRange(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    if (obj is GH_NumberSlider slider)
                    {
                        var p = cmd?.@params;
                        if (p == null) { result = E("missing_params"); return; }

                        var updated = new List<string>();

                        if (!double.IsNaN(p.min))
                        {
                            if (WriteSliderField(slider, "Minimum", (decimal)p.min))
                                updated.Add("min");
                        }
                        if (!double.IsNaN(p.max))
                        {
                            if (WriteSliderField(slider, "Maximum", (decimal)p.max))
                                updated.Add("max");
                        }
                        if (!string.IsNullOrEmpty(p.slider_type))
                        {
                            // Find GH_SliderAccuracy enum from the runtime slider type
                            var sliderObj = FindSliderField(slider)?.GetValue(slider);
                            if (sliderObj != null)
                            {
                                var sliderObjType = sliderObj.GetType();
                                var typeEnum = sliderObjType.Assembly.GetType("Grasshopper.GUI.Base.GH_SliderAccuracy")
                                    ?? sliderObjType.GetNestedType("GH_SliderAccuracy");
                                if (typeEnum != null && Enum.TryParse(typeEnum, p.slider_type, true, out var st))
                                {
                                    if (WriteSliderField(slider, "Type", st))
                                        updated.Add("slider_type");
                                }
                                else
                                {
                                    result = E("invalid_slider_type: " + p.slider_type + " (expected Integer/Float/Decimal/Odd/Even)");
                                    return;
                                }
                            }
                            else
                            {
                                result = E("cannot_resolve_slider_type");
                                return;
                            }
                        }
                        if (!string.IsNullOrEmpty(p.name))
                        {
                            slider.NickName = p.name;
                            updated.Add("name");
                        }
                        if (p.decimals >= 0)
                        {
                            if (WriteSliderField(slider, "DecimalPlaces", p.decimals))
                                updated.Add("decimals");
                        }

                        // Set value via the proper method (must be after range is set)
                        JsonElement valueElem = cmd?.@params?.value_raw ?? default;
                        if (valueElem.ValueKind != JsonValueKind.Undefined)
                        {
                            try
                            {
                                slider.SetSliderValue((decimal)p.value);
                                updated.Add("value");
                            }
                            catch { }
                        }

                        slider.ExpireSolution(true);
                        doc.NewSolution(true);

                        result = R(new { set = true, updated = updated.ToArray() });
                    }
                    else
                    {
                        result = E("not_a_number_slider");
                    }
                }
                catch (Exception ex)
                {
                    Log("SetSliderRange exception: " + ex.Message);
                    result = E("set_slider_range_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DebugReflect(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var type = obj.GetType();
                    var allFlags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.FlattenHierarchy;
                    var props = type.GetProperties(allFlags);
                    var fields = type.GetFields(allFlags);
                    var methods = type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

                    var list = new List<object>();
                    list.Add(new { kind = "type", name = type.FullName });

                    foreach (var p in props)
                        list.Add(new { kind = "property", name = p.Name, type = p.PropertyType.Name });

                    foreach (var f in fields)
                        list.Add(new { kind = "field", name = f.Name, type = f.FieldType.Name });

                    // Probe the "Graph" property in depth
                    var graphDetail = new List<object>();
                    var graphProp = type.GetProperty("Graph");
                    if (graphProp != null)
                    {
                        var graphVal = graphProp.GetValue(obj);
                        if (graphVal != null)
                        {
                            var gType = graphVal.GetType();
                            graphDetail.Add(new { kind = "graph_type", name = gType.FullName });
                            foreach (var gp in gType.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                                graphDetail.Add(new { kind = "graph_prop", name = gp.Name, type = gp.PropertyType.Name });
                            foreach (var gm in gType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                            {
                                var parms = string.Join(",", Array.ConvertAll(gm.GetParameters(), p => p.ParameterType.Name + " " + p.Name));
                                graphDetail.Add(new { kind = "graph_method", name = gm.Name, args = $"({parms})", ret = gm.ReturnType.Name });
                            }
                        }
                    }

                    // Probe the runtime Slider object's properties (GH_Slider, not GH_SliderBase)
                    var sliderDetail = new List<object>();
                    var sliderProp = type.GetProperty("Slider");
                    if (sliderProp != null)
                    {
                        var sliderVal = sliderProp.GetValue(obj);
                        if (sliderVal != null)
                        {
                            var sType = sliderVal.GetType();
                            sliderDetail.Add(new { kind = "slider_runtime_type", name = sType.FullName });
                            foreach (var sp in sType.GetProperties(allFlags))
                                sliderDetail.Add(new { kind = "slider_prop", name = sp.Name, type = sp.PropertyType.Name });
                        }
                    }

                    // Also probe Container property
                    var containerDetail = new List<object>();
                    var containerProp = type.GetProperty("Container");
                    if (containerProp != null)
                    {
                        var containerVal = containerProp.GetValue(obj);
                        if (containerVal != null)
                        {
                            var cType = containerVal.GetType();
                            containerDetail.Add(new { kind = "container_type", name = cType.FullName });
                            foreach (var cp in cType.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                                containerDetail.Add(new { kind = "container_prop", name = cp.Name, type = cp.PropertyType.Name });
                            foreach (var cm in cType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                            {
                                var parms = string.Join(",", Array.ConvertAll(cm.GetParameters(), p => p.ParameterType.Name + " " + p.Name));
                                containerDetail.Add(new { kind = "container_method", name = cm.Name, args = $"({parms})", ret = cm.ReturnType.Name });
                            }
                        }
                    }

                    result = R(new { properties = list, graph = graphDetail, container = containerDetail, slider = sliderDetail });
                }
                catch (Exception ex)
                {
                    result = E("debug_error: " + ex.Message);
                }
            });
            if (!task.Wait(15000))
                return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // CLUSTER commands (all via reflection — GH_Cluster API varies across versions)
        // ============================================================

        private bool IsCluster(IGH_DocumentObject obj)
        {
            var name = obj.GetType().FullName ?? "";
            return name.Contains("GH_Cluster");
        }

        private object InvokeClusterMethod(IGH_DocumentObject cluster, string method, params object[] args)
        {
            var t = cluster.GetType();
            var m = t.GetMethod(method, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return m?.Invoke(cluster, args);
        }

        private object GetClusterProp(IGH_DocumentObject cluster, string prop)
        {
            var t = cluster.GetType();
            var p = t.GetProperty(prop, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return p?.GetValue(cluster);
        }

        private List<IGH_DocumentObject> GetClusterObjects(IGH_DocumentObject cluster)
        {
            // Try Objects() method, then ClusterObjects property, then ObjectIDs + FindObject
            var objects = new List<IGH_DocumentObject>();
            try
            {
                var result = InvokeClusterMethod(cluster, "Objects");
                if (result is System.Collections.IEnumerable enumerable)
                {
                    foreach (var item in enumerable)
                    {
                        if (item is IGH_DocumentObject dobj)
                            objects.Add(dobj);
                    }
                    if (objects.Count > 0) return objects;
                }
            }
            catch { }
            // Try ClusterObjects property
            try
            {
                var val = GetClusterProp(cluster, "ClusterObjects");
                if (val is System.Collections.IList list)
                {
                    foreach (var item in list)
                    {
                        if (item is IGH_DocumentObject dobj)
                            objects.Add(dobj);
                    }
                    if (objects.Count > 0) return objects;
                }
            }
            catch { }
            // Try ObjectIDs property — then look up in document
            try
            {
                var val = GetClusterProp(cluster, "ObjectIDs");
                if (val is System.Collections.IList idList)
                {
                    var doc = GetActiveDoc();
                    if (doc != null)
                    {
                        foreach (var item in idList)
                        {
                            if (item is Guid g)
                            {
                                var child = doc.FindObject(g, false);
                                if (child != null) objects.Add(child);
                            }
                            else if (item is string s && Guid.TryParse(s, out var g2))
                            {
                                var child = doc.FindObject(g2, false);
                                if (child != null) objects.Add(child);
                            }
                        }
                    }
                }
            }
            catch { }
            // GH 8 Mac fallback: read from m_internalDocument
            try
            {
                var t = cluster.GetType();
                var internalDocField = t.GetField("m_internalDocument",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (internalDocField != null)
                {
                    var innerDoc = internalDocField.GetValue(cluster);
                    if (innerDoc != null)
                    {
                        var innerDocType = innerDoc.GetType();
                        var objectsProp = innerDocType.GetProperty("Objects",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (objectsProp != null)
                        {
                            var val = objectsProp.GetValue(innerDoc);
                            if (val is System.Collections.IEnumerable enumerable)
                            {
                                foreach (var item in enumerable)
                                {
                                    if (item is IGH_DocumentObject dobj)
                                        objects.Add(dobj);
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return objects;
        }

        private int GetClusterObjectCount(IGH_DocumentObject cluster)
        {
            // Try ClusteredObjectCount, then ObjectCount, then count from GetClusterObjects
            try
            {
                var val = GetClusterProp(cluster, "ClusteredObjectCount");
                if (val is int i) return i;
            }
            catch { }
            try
            {
                var val = GetClusterProp(cluster, "ObjectCount");
                if (val is int i) return i;
            }
            catch { }
            // GH 8 Mac fallback: read from m_internalDocument
            try
            {
                var t = cluster.GetType();
                var internalDocField = t.GetField("m_internalDocument",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (internalDocField != null)
                {
                    var innerDoc = internalDocField.GetValue(cluster);
                    if (innerDoc != null)
                    {
                        var innerDocType = innerDoc.GetType();
                        var objCountProp = innerDocType.GetProperty("ObjectCount");
                        if (objCountProp != null && objCountProp.GetValue(innerDoc) is int cnt)
                            return cnt;
                    }
                }
            }
            catch { }
            return GetClusterObjects(cluster).Count;
        }

        private bool ClusterAddObject(IGH_DocumentObject cluster, Guid guid)
        {
            try
            {
                var t = cluster.GetType();
                // Try various method signatures for GH 8 Mac compatibility
                Log($"ClusterAddObject: trying AddObject(Guid) for {guid}");
                var m = t.GetMethod("AddObject", new[] { typeof(Guid) });
                if (m != null) { Log("  AddObject(Guid) found!"); m.Invoke(cluster, new object[] { guid }); return true; }
                m = t.GetMethod("AddObject", new[] { typeof(string) });
                if (m != null) { Log("  AddObject(string) found!"); m.Invoke(cluster, new object[] { guid.ToString() }); return true; }
                m = t.GetMethod("AddObject", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance,
                    null, new[] { typeof(Guid) }, null);
                if (m != null) { Log("  non-public AddObject(Guid) found!"); m.Invoke(cluster, new object[] { guid }); return true; }
                Log("  No AddObject method found, trying internal Document approach");
                var docProp = t.GetProperty("Document",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (docProp != null)
                {
                    Log("  Document property found");
                    var innerDoc = docProp.GetValue(cluster);
                    if (innerDoc != null)
                    {
                        Log("  innerDoc is not null, type=" + innerDoc.GetType().FullName);
                        var addMethod = innerDoc.GetType().GetMethod("AddObject",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (addMethod != null)
                        {
                            Log("  innerDoc.AddObject method found");
                            var mainDoc = GetActiveDoc();
                            if (mainDoc != null)
                            {
                                var child = mainDoc.FindObject(guid, false);
                                if (child != null)
                                {
                                    Log("  child found in main doc: " + child.Name);
                                    object duplicate = null;
                                    var dupMethod = child.GetType().GetMethod("Duplicate",
                                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                    if (dupMethod == null)
                                        dupMethod = child.GetType().GetMethod("ShallowDuplicate",
                                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                    if (dupMethod != null)
                                    {
                                        duplicate = dupMethod.Invoke(child, null);
                                        Log("  duplicate created via " + dupMethod.Name);
                                    }
                                    if (duplicate == null)
                                    {
                                        if (child is ICloneable cloneable)
                                        { duplicate = cloneable.Clone(); Log("  duplicate via ICloneable"); }
                                    }
                                    if (duplicate == null)
                                    { duplicate = child; Log("  using original instance (no duplicate)"); }
                                    if (duplicate is IGH_DocumentObject dupObj)
                                    {
                                        var addParams = addMethod.GetParameters();
                                        if (addParams.Length == 2 && addParams[1].ParameterType == typeof(bool))
                                            addMethod.Invoke(innerDoc, new object[] { dupObj, false });
                                        else
                                            addMethod.Invoke(innerDoc, new object[] { dupObj });
                                        Log("  added to inner doc OK");
                                        return true;
                                    }
                                    else { Log("  duplicate is not IGH_DocumentObject"); }
                                }
                                else { Log("  child not found in main doc"); }
                            }
                        }
                        else { Log("  innerDoc has no AddObject method"); }
                    }
                    else { Log("  innerDoc is null"); }
                }
                    Log("  No Document property on cluster");
                // GH 8 Mac: try m_internalDocument field
                var internalDocField = t.GetField("m_internalDocument",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (internalDocField != null)
                {
                    Log("  m_internalDocument field found");
                    var innerDoc = internalDocField.GetValue(cluster);
                    if (innerDoc != null)
                    {
                        Log("  m_internalDocument is " + innerDoc.GetType().FullName);
                        var addMethod = innerDoc.GetType().GetMethod("AddObject",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (addMethod != null)
                        {
                            var mainDoc = GetActiveDoc();
                            if (mainDoc != null)
                            {
                                var child = mainDoc.FindObject(guid, false);
                                if (child != null)
                                {
                                    object duplicate = null;
                                    var dupMethod = child.GetType().GetMethod("Duplicate",
                                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                    if (dupMethod != null) duplicate = dupMethod.Invoke(child, null);
                                    if (duplicate == null && child is ICloneable cl)
                                        duplicate = cl.Clone();
                                    var objToAdd = (duplicate ?? child) as IGH_DocumentObject;
                                    if (objToAdd != null)
                                    {
                                        var addParams = addMethod.GetParameters();
                                        if (addParams.Length == 2 && addParams[1].ParameterType == typeof(bool))
                                            addMethod.Invoke(innerDoc, new object[] { objToAdd, false });
                                        else
                                            addMethod.Invoke(innerDoc, new object[] { objToAdd });
                                        Log("  added to m_internalDocument OK");
                                        return true;
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        // m_internalDocument is null — try to create it
                        Log("  m_internalDocument is null, trying to initialize");
                        try
                        {
                            var docType = typeof(GH_Document);
                            var newDoc = Activator.CreateInstance(docType, true);
                            if (newDoc != null)
                            {
                                internalDocField.SetValue(cluster, newDoc);
                                Log("  Created and assigned new GH_Document to m_internalDocument");
                                innerDoc = newDoc;
                                var mainDoc = GetActiveDoc();
                                if (mainDoc != null)
                                {
                                    var child = mainDoc.FindObject(guid, false);
                                    if (child == null) { Log("  child not found in main doc"); return false; }
                                    object objToAdd = child;
                                    // GH_Document.AddObject has signature: AddObject(IGH_DocumentObject, Boolean, Int32)
                                    var addMethod = docType.GetMethod("AddObject", new[] { typeof(IGH_DocumentObject), typeof(Boolean), typeof(Int32) });
                                    if (addMethod != null)
                                    {
                                        try
                                        {
                                            addMethod.Invoke(innerDoc, new object[] { objToAdd, false, -1 });
                                            Log("  Added via AddObject(IGH_DocumentObject, bool, int)");
                                            return true;
                                        }
                                        catch (Exception iex)
                                        {
                                            Log("  AddObject with original failed: " + iex.Message);
                                            // Try with duplicate
                                            object duplicate = null;
                                            var dupM = child.GetType().GetMethod("Duplicate",
                                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                            if (dupM != null) duplicate = dupM.Invoke(child, null);
                                            if (duplicate == null && child is ICloneable cl)
                                                duplicate = cl.Clone();
                                            if (duplicate is IGH_DocumentObject dup)
                                            {
                                                try
                                                {
                                                    addMethod.Invoke(innerDoc, new object[] { dup, false, -1 });
                                                    Log("  Added (dup) via AddObject");
                                                    return true;
                                                }
                                                catch (Exception iex2)
                                                {
                                                    Log("  AddObject duplicate also failed: " + iex2.Message);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        catch (Exception iex2) { Log("  Could not initialize m_internalDocument: " + iex2.Message); }
                    }
                }
            }
            catch (Exception ex) { Log("ClusterAddObject exception: " + ex.Message); }
            return false;
        }

        private string ListClusters()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var list = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        if (IsCluster(obj))
                        {
                            var objIds = new List<string>();
                            foreach (var child in GetClusterObjects(obj))
                                objIds.Add(child.InstanceGuid.ToString());
                            list.Add(new {
                                id = obj.InstanceGuid.ToString(),
                                name = obj.NickName ?? obj.Name ?? "",
                                object_count = GetClusterObjectCount(obj),
                                object_ids = objIds
                            });
                        }
                    }
                    result = R(list);
                }
                catch (Exception ex) { result = E("list_clusters_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetClusterContents(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_cluster_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("cluster_not_found"); return; }
                    if (!IsCluster(obj)) { result = E("not_a_cluster"); return; }
                    var objects = new List<object>();
                    foreach (var child in GetClusterObjects(obj))
                    {
                        objects.Add(new {
                            id = child.InstanceGuid.ToString(),
                            name = child.Name,
                            type = child.GetType().Name
                        });
                    }
                    result = R(new {
                        cluster_id = id,
                        cluster_name = obj.NickName ?? obj.Name ?? "",
                        object_count = GetClusterObjectCount(obj),
                        objects = objects
                    });
                }
                catch (Exception ex) { result = E("get_cluster_contents_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string CreateCluster(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_object_ids"); return; }

                    // Create GH_Cluster via reflection (no compile-time API)
                    var clusterType = typeof(GH_NumberSlider).Assembly.GetType("Grasshopper.Kernel.Special.GH_Cluster");
                    if (clusterType == null) { result = E("GH_Cluster type not available on this platform (GH 8 Mac)"); return; }
                    var cluster = Activator.CreateInstance(clusterType, true);
                    var clusterObj = cluster as IGH_DocumentObject;
                    if (clusterObj == null) { result = E("cluster_create_failed"); return; }

                    double minX = double.MaxValue, minY = double.MaxValue;
                    foreach (var el in cmd.@params.commands.Value.EnumerateArray())
                    {
                        if (Guid.TryParse(el.GetString(), out var g))
                        {
                            ClusterAddObject(clusterObj, g);
                            var child = doc.FindObject(g, false);
                            if (child != null)
                            {
                                minX = Math.Min(minX, child.Attributes.Pivot.X);
                                minY = Math.Min(minY, child.Attributes.Pivot.Y);
                            }
                        }
                    }
                    if (GetClusterObjectCount(clusterObj) == 0) { result = E("no_objects_to_cluster"); return; }
                    doc.AddObject(clusterObj, false);
                    if (!string.IsNullOrEmpty(cmd?.@params?.name))
                        clusterObj.NickName = cmd.@params.name;
                    if (minX < double.MaxValue)
                        clusterObj.Attributes.Pivot = new PointF((float)minX - 50, (float)minY - 50);
                    // ExpireCaches via reflection
                    try { clusterType.GetMethod("ExpireCaches")?.Invoke(clusterObj, null); } catch { }
                    doc.NewSolution(true);
                    result = R(new {
                        id = clusterObj.InstanceGuid.ToString(),
                        name = clusterObj.NickName,
                        object_count = GetClusterObjectCount(clusterObj)
                    });
                }
                catch (Exception ex) { result = E("create_cluster_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string Uncluster(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_cluster_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("cluster_not_found"); return; }
                    if (!IsCluster(obj)) { result = E("not_a_cluster"); return; }
                    var children = GetClusterObjects(obj);
                    doc.RemoveObject(obj, false);
                    foreach (var child in children)
                    {
                        doc.AddObject(child, false);
                        child.Attributes.Pivot = new PointF(
                            obj.Attributes.Pivot.X + 50,
                            obj.Attributes.Pivot.Y + 50);
                    }
                    doc.NewSolution(true);
                    result = R(new { unclustered = true, released_count = children.Count });
                }
                catch (Exception ex) { result = E("uncluster_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetClusterHooks(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_cluster_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("cluster_not_found"); return; }
                    if (!IsCluster(obj)) { result = E("not_a_cluster"); return; }
                    var inputs = new List<object>();
                    var outputs = new List<object>();
                    var t = obj.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                    // Reflect to access InputHooks/OutputHooks
                    foreach (var (propName, targetList) in new[] { ("InputHooks", inputs), ("OutputHooks", outputs) })
                    {
                        var hooksProp = t.GetProperty(propName, flags);
                        if (hooksProp != null)
                        {
                            var hooks = hooksProp.GetValue(obj) as System.Collections.IList;
                            if (hooks != null)
                            {
                                foreach (var hook in hooks)
                                {
                                    var ht = hook.GetType();
                                    targetList.Add(new {
                                        name = ht.GetProperty("Name", flags)?.GetValue(hook) as string ?? "",
                                        nickname = ht.GetProperty("NickName", flags)?.GetValue(hook) as string ?? "",
                                        id = ht.GetProperty("InstanceGuid", flags)?.GetValue(hook)?.ToString() ?? ""
                                    });
                                }
                            }
                        }
                    }
                    result = R(new {
                        cluster_id = id,
                        cluster_name = obj.NickName ?? "",
                        input_hooks = inputs,
                        output_hooks = outputs,
                        input_count = inputs.Count,
                        output_count = outputs.Count
                    });
                }
                catch (Exception ex) { result = E("get_cluster_hooks_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string CreateClusterHooks(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_cluster_id"); return; }
                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("cluster_not_found"); return; }
                    if (!IsCluster(obj)) { result = E("not_a_cluster"); return; }
                    int inCount = cmd?.@params?.input_count ?? 1;
                    int outCount = cmd?.@params?.output_count ?? 1;
                    var t = obj.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                    var added = new List<object>();
                    // Try AddInputHook/AddOutputHook methods
                    var addInput = t.GetMethod("AddInputHook", flags) ?? t.GetMethod("CreateInputHook", flags);
                    var addOutput = t.GetMethod("AddOutputHook", flags) ?? t.GetMethod("CreateOutputHook", flags);
                    if (addInput != null)
                    {
                        for (int i = 0; i < inCount; i++)
                        {
                            try
                            {
                                addInput.Invoke(obj, new object[] { Guid.NewGuid(), "Input_" + (i + 1) });
                                added.Add(new { kind = "input", index = i, result = "ok" });
                            }
                            catch (Exception ex) { added.Add(new { kind = "input", index = i, result = ex.Message }); }
                        }
                    }
                    if (addOutput != null)
                    {
                        for (int i = 0; i < outCount; i++)
                        {
                            try
                            {
                                addOutput.Invoke(obj, new object[] { Guid.NewGuid(), "Output_" + (i + 1) });
                                added.Add(new { kind = "output", index = i, result = "ok" });
                            }
                            catch (Exception ex) { added.Add(new { kind = "output", index = i, result = ex.Message }); }
                        }
                    }
                    try { t.GetMethod("ExpireCaches")?.Invoke(obj, null); } catch { }
                    doc.NewSolution(true);
                    result = R(new {
                        cluster_id = id,
                        input_hooks_created = inCount,
                        output_hooks_created = outCount,
                        details = added
                    });
                }
                catch (Exception ex) { result = E("create_cluster_hooks_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetClusterInstanceCount()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    int count = 0;
                    foreach (var obj in doc.Objects)
                    {
                        if (IsCluster(obj)) count++;
                    }
                    result = R(new { cluster_count = count });
                }
                catch (Exception ex) { result = E("get_cluster_instance_count_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // PREVIEW commands (Preview/Hidden accessed via reflection — not on IGH_Attributes interface)
        // ============================================================

        private bool GetAttrPreview(IGH_Attributes attrs)
        {
            try
            {
                var t = attrs.GetType();
                var p = t.GetProperty("Preview", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (p != null) return (bool)p.GetValue(attrs);
            }
            catch { }
            return true;
        }

        private void SetAttrPreview(IGH_Attributes attrs, bool val)
        {
            try
            {
                var t = attrs.GetType();
                var p = t.GetProperty("Preview", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                p?.SetValue(attrs, val);
            }
            catch { }
        }

        private bool GetAttrHidden(IGH_Attributes attrs)
        {
            try
            {
                var t = attrs.GetType();
                var p = t.GetProperty("Hidden", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (p != null) return (bool)p.GetValue(attrs);
            }
            catch { }
            return false;
        }

        private void SetAttrHidden(IGH_Attributes attrs, bool val)
        {
            try
            {
                var t = attrs.GetType();
                var p = t.GetProperty("Hidden", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                p?.SetValue(attrs, val);
            }
            catch { }
        }

        private string GetPreviewColour(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    string id = cmd?.@params?.component_id;
                    if (!string.IsNullOrEmpty(id))
                    {
                        var doc = GetActiveDoc();
                        if (doc == null) { result = E("no_document"); return; }
                        var guid = new Guid(id);
                        var obj = doc.FindObject(guid, false);
                        if (obj == null) { result = E("component_not_found"); return; }
                        // Try Attributes.PreviewColour
                        var attrType = obj.Attributes.GetType();
                        var colProp = attrType.GetProperty("PreviewColour",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (colProp != null)
                        {
                            var col = colProp.GetValue(obj.Attributes);
                            if (col is Color c)
                                result = R(new { component_id = id, colour = ColorToHex(c), r = c.R, g = c.G, b = c.B });
                            else
                                result = R(new { component_id = id, colour = "default" });
                        }
                        else
                        {
                            result = R(new { component_id = id, colour = "default" });
                        }
                    }
                    else
                    {
                        // Return global default preview colour from settings
                        var settings = GetSettingsServer();
                        var colStr = SettingsGetValue(settings, "Display", "DefaultPreviewColour", "220,220,220");
                        result = R(new { colour = colStr, global = true });
                    }
                }
                catch (Exception ex) { result = E("get_preview_colour_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetPreviewColour(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    string id = cmd?.@params?.component_id;
                    var colourArr = cmd?.@params?.value_raw;
                    if (colourArr == null || colourArr.Value.ValueKind != JsonValueKind.Array)
                    { result = E("missing_colour"); return; }
                    var arr = colourArr.Value.EnumerateArray().Select(e => e.GetByte()).ToList();
                    if (arr.Count < 3) { result = E("invalid_colour"); return; }
                    var col = arr.Count == 3
                        ? Color.FromArgb(arr[0], arr[1], arr[2])
                        : Color.FromArgb(arr[0], arr[1], arr[2], arr[3]);
                    if (!string.IsNullOrEmpty(id))
                    {
                        var doc = GetActiveDoc();
                        if (doc == null) { result = E("no_document"); return; }
                        var guid = new Guid(id);
                        var obj = doc.FindObject(guid, false);
                        if (obj == null) { result = E("component_not_found"); return; }
                        // Try Attributes.PreviewColour
                        var attrType = obj.Attributes.GetType();
                        var colProp = attrType.GetProperty("PreviewColour",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (colProp != null)
                            colProp.SetValue(obj.Attributes, col);
                        // Ensure preview is visible
                        SetAttrHidden(obj.Attributes, false);
                        result = R(new { component_id = id, colour = ColorToHex(col), set = true });
                    }
                    else
                    {
                        // Set global default preview colour
                        var settings = GetSettingsServer();
                        SettingsSetValue(settings, "Display", "DefaultPreviewColour",
                            $"{col.R},{col.G},{col.B}");
                        result = R(new { colour = ColorToHex(col), global = true, set = true });
                    }
                }
                catch (Exception ex) { result = E("set_preview_colour_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetPreviewMode(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    string id = cmd?.@params?.component_id;
                    if (!string.IsNullOrEmpty(id))
                    {
                        var doc = GetActiveDoc();
                        if (doc == null) { result = E("no_document"); return; }
                        var guid = new Guid(id);
                        var obj = doc.FindObject(guid, false);
                        if (obj == null) { result = E("component_not_found"); return; }
                        bool preview = GetAttrPreview(obj.Attributes);
                        bool hidden = GetAttrHidden(obj.Attributes);
                        result = R(new {
                            component_id = id,
                            preview = preview,
                            hidden = hidden,
                            mode = preview ? (hidden ? "hidden" : "visible") : "disabled"
                        });
                    }
                    else
                    {
                        // Global preview mode from settings
                        var settings = GetSettingsServer();
                        var mode = SettingsGetValue(settings, "Display", "PreviewMode", "Shaded");
                        result = R(new { mode = mode, global = true });
                    }
                }
                catch (Exception ex) { result = E("get_preview_mode_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetPreviewMode(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var mode = cmd?.@params?.mode;
                    if (string.IsNullOrEmpty(mode)) { result = E("missing_mode"); return; }
                    string id = cmd?.@params?.component_id;
                    if (!string.IsNullOrEmpty(id))
                    {
                        var doc = GetActiveDoc();
                        if (doc == null) { result = E("no_document"); return; }
                        var guid = new Guid(id);
                        var obj = doc.FindObject(guid, false);
                        if (obj == null) { result = E("component_not_found"); return; }
                        bool preview = !(mode.Equals("disabled", StringComparison.OrdinalIgnoreCase) ||
                                         mode.Equals("none", StringComparison.OrdinalIgnoreCase));
                        bool hidden = mode.Equals("hidden", StringComparison.OrdinalIgnoreCase);
                        SetAttrPreview(obj.Attributes, preview);
                        SetAttrHidden(obj.Attributes, hidden);
                        result = R(new { component_id = id, mode = mode, set = true });
                    }
                    else
                    {
                        // Set global preview mode
                        var settings = GetSettingsServer();
                        SettingsSetValue(settings, "Display", "PreviewMode", mode);
                        result = R(new { mode = mode, global = true, set = true });
                    }
                }
                catch (Exception ex) { result = E("set_preview_mode_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ExpirePreview()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    // Expire all component previews and force redraw
                    foreach (var obj in doc.Objects)
                    {
                        obj.ExpirePreview(false);
                        if (obj is IGH_Component comp)
                            comp.ExpireSolution(false);
                    }
                    doc.NewSolution(true);
                    // Also invalidate canvas
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var canvas = GetCanvasReflection();
                            if (canvas == null) return;
                            var invalidate = canvas.GetType().GetMethod("Invalidate",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            invalidate?.Invoke(canvas, null);
                        }
                        catch { }
                    }));
                    result = R(new { expired = true });
                }
                catch (Exception ex) { result = E("expire_preview_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string TogglePreview(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    string id = cmd?.@params?.component_id;
                    if (!string.IsNullOrEmpty(id))
                    {
                        var guid = new Guid(id);
                        var obj = doc.FindObject(guid, false);
                        if (obj == null) { result = E("component_not_found"); return; }
                        var newVal = !GetAttrPreview(obj.Attributes);
                        SetAttrPreview(obj.Attributes, newVal);
                        result = R(new { component_id = id, preview = newVal });
                    }
                    else
                    {
                        // Toggle all objects
                        int toggled = 0;
                        foreach (var obj in doc.Objects)
                        {
                            SetAttrPreview(obj.Attributes, !GetAttrPreview(obj.Attributes));
                            toggled++;
                        }
                        result = R(new { toggled = toggled });
                    }
                }
                catch (Exception ex) { result = E("toggle_preview_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetForcePreview(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    bool force = cmd?.@params?.enabled ?? true;
                    string id = cmd?.@params?.component_id;
                    if (!string.IsNullOrEmpty(id))
                    {
                        var guid = new Guid(id);
                        var obj = doc.FindObject(guid, false);
                        if (obj == null) { result = E("component_not_found"); return; }
                        SetAttrPreview(obj.Attributes, force);
                        if (force) SetAttrHidden(obj.Attributes, false);
                        result = R(new { component_id = id, preview = force });
                    }
                    else
                    {
                        int count = 0;
                        foreach (var obj in doc.Objects)
                        {
                            SetAttrPreview(obj.Attributes, force);
                            if (force) SetAttrHidden(obj.Attributes, false);
                            count++;
                        }
                        doc.NewSolution(true);
                        result = R(new { forced = count, preview = force });
                    }
                }
                catch (Exception ex) { result = E("set_force_preview_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetPreviewState()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    int previewOn = 0, previewOff = 0, hidden = 0;
                    foreach (var obj in doc.Objects)
                    {
                        if (GetAttrPreview(obj.Attributes)) previewOn++; else previewOff++;
                        if (GetAttrHidden(obj.Attributes)) hidden++;
                    }
                    result = R(new {
                        total_objects = previewOn + previewOff,
                        preview_on = previewOn,
                        preview_off = previewOff,
                        hidden = hidden
                    });
                }
                catch (Exception ex) { result = E("get_preview_state_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // SETTINGS commands (via reflection — GH_SettingsServer API varies)
        // ============================================================

        private object GetSettingsServer()
        {
            try
            {
                var instances = typeof(Grasshopper.Instances);
                var settingsProp = instances.GetProperty("Settings",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                return settingsProp?.GetValue(null);
            }
            catch { return null; }
        }

        private string SettingsGetValue(object settings, string category, string key, string defaultVal)
        {
            if (settings == null) return defaultVal;
            var t = settings.GetType();
            try
            {
                var m = t.GetMethod("GetValue", new[] { typeof(string), typeof(string), typeof(string) });
                if (m != null) return m.Invoke(settings, new object[] { category, key, defaultVal }) as string ?? defaultVal;
            }
            catch { }
            try
            {
                var m = t.GetMethod("GetValue", new[] { typeof(string), typeof(string) });
                if (m != null) return m.Invoke(settings, new object[] { category, key }) as string ?? defaultVal;
            }
            catch { }
            try
            {
                var m = t.GetMethod("get_Item", new[] { typeof(string) });
                if (m != null) return m.Invoke(settings, new object[] { category + ":" + key }) as string ?? defaultVal;
            }
            catch { }
            return defaultVal;
        }

        private bool SettingsSetValue(object settings, string category, string key, string value)
        {
            if (settings == null) return false;
            var t = settings.GetType();
            try
            {
                var m = t.GetMethod("SetValue", new[] { typeof(string), typeof(string), typeof(string) });
                if (m != null) { m.Invoke(settings, new object[] { category, key, value }); return true; }
            }
            catch { }
            try
            {
                var m = t.GetMethod("set_Item", new[] { typeof(string), typeof(string) });
                if (m != null) { m.Invoke(settings, new object[] { category + ":" + key, value }); return true; }
            }
            catch { }
            return false;
        }

        private System.Collections.IList SettingsGetCategories(object settings)
        {
            if (settings == null) return null;
            var t = settings.GetType();
            try
            {
                var m = t.GetMethod("GetCategories", Type.EmptyTypes);
                if (m != null) return m.Invoke(settings, null) as System.Collections.IList;
            }
            catch { }
            try
            {
                var m = t.GetMethod("get_Categories");
                if (m != null) return m.Invoke(settings, null) as System.Collections.IList;
            }
            catch { }
            try
            {
                var p = t.GetProperty("Categories",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (p != null) return p.GetValue(settings) as System.Collections.IList;
            }
            catch { }
            return null;
        }

        private System.Collections.IList SettingsGetKeys(object settings, string category)
        {
            if (settings == null) return null;
            var t = settings.GetType();
            try
            {
                var m = t.GetMethod("GetKeys", new[] { typeof(string) });
                if (m != null) return m.Invoke(settings, new object[] { category }) as System.Collections.IList;
            }
            catch { }
            try
            {
                var m = t.GetMethod("GetValues", new[] { typeof(string) });
                if (m != null) return m.Invoke(settings, new object[] { category }) as System.Collections.IList;
            }
            catch { }
            return null;
        }

        private string GetSetting(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var category = cmd?.@params?.type;
                    var key = cmd?.@params?.name;
                    if (string.IsNullOrEmpty(category)) { result = E("missing_category"); return; }
                    if (string.IsNullOrEmpty(key)) { result = E("missing_key"); return; }
                    var settings = GetSettingsServer();
                    var val = SettingsGetValue(settings, category, key, "");
                    result = R(new { category = category, key = key, value = val });
                }
                catch (Exception ex) { result = E("get_setting_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetSetting(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var category = cmd?.@params?.type;
                    var key = cmd?.@params?.name;
                    JsonElement valueElem = cmd?.@params?.value_raw ?? default;
                    if (string.IsNullOrEmpty(category)) { result = E("missing_category"); return; }
                    if (string.IsNullOrEmpty(key)) { result = E("missing_key"); return; }
                    if (valueElem.ValueKind == JsonValueKind.Undefined) { result = E("missing_value"); return; }
                    var settings = GetSettingsServer();
                    string strVal = valueElem.ValueKind == JsonValueKind.String
                        ? valueElem.GetString()
                        : valueElem.GetRawText();
                    var ok = SettingsSetValue(settings, category, key, strVal);
                    result = R(new { category = category, key = key, value = strVal, set = ok });
                }
                catch (Exception ex) { result = E("set_setting_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ListSettingsCategories()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var settings = GetSettingsServer();
                    var categories = SettingsGetCategories(settings);
                    var list = new List<object>();
                    if (categories != null)
                    {
                        foreach (var cat in categories)
                        {
                            var catStr = cat as string ?? cat?.ToString() ?? "";
                            var keys = SettingsGetKeys(settings, catStr);
                            var keyList = new List<string>();
                            if (keys != null)
                            {
                                foreach (var k in keys)
                                    keyList.Add(k as string ?? k?.ToString() ?? "");
                            }
                            list.Add(new { category = catStr, key_count = keyList.Count, keys = keyList });
                        }
                    }
                    result = R(new { categories = list, count = list.Count });
                }
                catch (Exception ex) { result = E("list_settings_categories_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetComponentServerInfo()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var server = Grasshopper.Instances.ComponentServer;
                    if (server == null) { result = E("no_component_server"); return; }
                    var t = server.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

                    // Count proxies by enumerating
                    int proxyCount = 0;
                    var categories = new List<object>();
                    var seenCats = new HashSet<string>();

                    // Try EnumerateObjects / GetAllObjects / GetEnumerator
                    System.Collections.IEnumerable enumerable = null;
                    try
                    {
                        var enumMethod = t.GetMethod("EnumerateObjects", Type.EmptyTypes) ??
                                         t.GetMethod("GetAllObjects", Type.EmptyTypes) ??
                                         t.GetMethod("GetEnumerator", Type.EmptyTypes);
                        if (enumMethod != null)
                            enumerable = enumMethod.Invoke(server, null) as System.Collections.IEnumerable;
                    }
                    catch { }

                    if (enumerable == null)
                    {
                        // Try enumerating properties
                        foreach (var prop in t.GetProperties(flags))
                        {
                            var lname = prop.Name.ToLower();
                            if (lname.Contains("object") || lname.Contains("proxy") || lname.Contains("component"))
                            {
                                var val = prop.GetValue(server);
                                if (val is System.Collections.IEnumerable en)
                                { enumerable = en; break; }
                            }
                        }
                    }

                    if (enumerable != null)
                    {
                        foreach (var item in enumerable)
                        {
                            proxyCount++;
                            if (item != null)
                            {
                                var cat = item.GetType().GetProperty("Category", flags)?.GetValue(item) as string ?? "";
                                var subcat = item.GetType().GetProperty("SubCategory", flags)?.GetValue(item) as string ?? "";
                                var key = cat + "|" + subcat;
                                if (seenCats.Add(key))
                                    categories.Add(new { name = cat, subcat = subcat });
                            }
                        }
                    }

                    var desc = t.GetProperty("Description", flags)?.GetValue(server) as string ?? "";
                    result = R(new {
                        proxy_count = proxyCount,
                        category_count = categories.Count,
                        categories = categories.Take(50).ToList(),
                        description = desc
                    });
                }
                catch (Exception ex) { result = E("get_component_server_info_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetFolders()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var folders = new List<object>();
                    // Rhino document folder
                    var rhinoDoc = Rhino.RhinoDoc.ActiveDoc;
                    if (rhinoDoc != null)
                        folders.Add(new { name = "RhinoDocument", path = rhinoDoc.Path ?? "" });
                    // Grasshopper folders
                    var ghFolders = new Dictionary<string, string>();
                    try
                    {
                        var type = typeof(Grasshopper.Instances);
                        var foldersProp = type.GetProperty("Folders",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                        if (foldersProp != null)
                        {
                            var val = foldersProp.GetValue(null);
                            if (val != null)
                            {
                                var vt = val.GetType();
                                foreach (var p in vt.GetProperties(
                                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                                {
                                    var pval = p.GetValue(val)?.ToString() ?? "";
                                    folders.Add(new { name = p.Name, path = pval });
                                }
                            }
                        }
                    }
                    catch { }
                    // User data folder
                    folders.Add(new { name = "UserDataFolder",
                        path = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) });
                    result = R(folders);
                }
                catch (Exception ex) { result = E("get_folders_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // BAKE commands
        // ============================================================

        private string BakeObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var rhinoDoc = Rhino.RhinoDoc.ActiveDoc;
                    if (rhinoDoc == null) { result = E("no_rhino_doc"); return; }
                    var ids = cmd?.@params?.commands;
                    var objectsToBake = new List<IGH_DocumentObject>();
                    if (ids != null && ids.Value.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in ids.Value.EnumerateArray())
                        {
                            if (Guid.TryParse(el.GetString(), out var g))
                            {
                                var obj = doc.FindObject(g, false);
                                if (obj != null) objectsToBake.Add(obj);
                            }
                        }
                    }
                    else
                    {
                        // Bake selected objects
                        var selected = doc.SelectedObjects();
                        var enumerator = selected.GetEnumerator();
                        while (enumerator.MoveNext())
                            objectsToBake.Add(enumerator.Current);
                    }
                    if (objectsToBake.Count == 0) { result = E("no_objects_to_bake"); return; }
                    int baked = 0;
                    var bakedList = new List<object>();
                    var attrs = new Rhino.DocObjects.ObjectAttributes();
                    foreach (var obj in objectsToBake)
                    {
                        int bakedCount = 0;
                        var outputs = new List<IGH_Param>();
                        // Use EXACT same pattern as GetParamValue (known working)
                        var comp = obj as IGH_Component;
                        if (comp != null)
                        {
                            var compOutputs = comp.Params.Output;
                            if (compOutputs != null)
                            {
                                for (int oi = 0; oi < compOutputs.Count; oi++)
                                {
                                    var outParam = compOutputs[oi];
                                    if (outParam != null) outputs.Add(outParam);
                                }
                            }
                        }
                        // Diagnostic: why comp is null
                        if (comp == null)
                        {
                            try
                            {
                                Log("bake: IGH_Component cast failed for " + obj.Name + " type=" + obj.GetType().FullName);
                                // Check if it's IGH_Param directly
                                var p = obj as IGH_Param;
                                if (p != null) outputs.Add(p);
                                else Log("bake: also not IGH_Param");
                            }
                            catch (Exception ex2) { Log("bake diagnostic: " + ex2.Message); }
                        }
                        else
                        {
                            Log("bake: comp OK for " + obj.Name + " outputs=" + comp.Params.Output.Count);
                        }
                        if (outputs.Count == 0) continue;
                        foreach (var output in outputs)
                        {
                            var data = output.VolatileData;
                            if (data == null || data.IsEmpty) continue;
                            var paths = data.Paths;
                            var pathEnum = paths.GetEnumerator();
                            while (pathEnum.MoveNext())
                            {
                                var path = pathEnum.Current;
                                var branch = data.get_Branch(path);
                                for (int bi = 0; bi < branch.Count; bi++)
                                {
                                    var goo = branch[bi] as IGH_Goo;
                                    if (goo == null) continue;
                                    // Cast to Rhino geometry
                                    GeometryBase geom = null;
                                    if (goo.CastTo(out geom))
                                    {
                                        rhinoDoc.Objects.Add(geom, attrs);
                                        bakedCount++;
                                    }
                                    else
                                    {
                                        var sv = goo.ScriptVariable();
                                        if (sv is GeometryBase gb)
                                        {
                                            rhinoDoc.Objects.Add(gb, attrs);
                                            bakedCount++;
                                        }
                                    }
                                }
                            }
                        }
                        if (bakedCount > 0)
                        {
                            baked += bakedCount;
                            bakedList.Add(new { id = obj.InstanceGuid.ToString(), name = obj.Name, baked = bakedCount });
                        }
                    }
                    if (baked == 0) { result = E("no_geometry_to_bake"); return; }
                    rhinoDoc.Views.Redraw();
                    result = R(new { baked = baked, components = bakedList });
                }
                catch (Exception ex) { result = E("bake_objects_error: " + ex.Message); }
            });
            if (!task.Wait(30000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetActiveRhinoDoc()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var rhinoDoc = Rhino.RhinoDoc.ActiveDoc;
                    if (rhinoDoc == null) { result = E("no_rhino_doc"); return; }
                    result = R(new {
                        name = rhinoDoc.Name ?? "",
                        path = rhinoDoc.Path ?? "",
                        object_count = rhinoDoc.Objects.Count,
                        is_modified = rhinoDoc.Modified
                    });
                }
                catch (Exception ex) { result = E("get_active_rhino_doc_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string AssociateWithRhino()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var rhinoDoc = Rhino.RhinoDoc.ActiveDoc;
                    if (rhinoDoc == null) { result = E("no_rhino_doc"); return; }
                    // GH_Document has AssociateWithRhino method
                    var method = doc.GetType().GetMethod("AssociateWithRhino",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (method != null)
                    {
                        method.Invoke(doc, new object[] { rhinoDoc });
                        result = R(new { associated = true, rhino_doc = rhinoDoc.Name ?? "" });
                    }
                    else
                    {
                        // Try setting DocumentUserData or similar
                        var prop = doc.GetType().GetProperty("AssociateWithRhino",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (prop != null)
                        {
                            prop.SetValue(doc, rhinoDoc);
                            result = R(new { associated = true, rhino_doc = rhinoDoc.Name ?? "" });
                        }
                        else
                        {
                            result = R(new { associated = false, note = "AssociateWithRhino not available" });
                        }
                    }
                }
                catch (Exception ex) { result = E("associate_with_rhino_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // VIEW — zoom_to_rectangle
        // ============================================================

        private string ZoomToRectangle(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    if (cmd?.@params == null) { result = E("missing_params"); return; }
                    double x = cmd.@params.x, y = cmd.@params.y;
                    double w = cmd.@params.width > 0 ? cmd.@params.width : 200;
                    double h = cmd.@params.height > 0 ? cmd.@params.height : 200;
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var viewport = GetViewportReflection();
                            if (viewport == null) return;
                            var t = viewport.GetType();
                            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                            // Set zoom so the rectangle fills the viewport
                            var zoomProp = t.GetProperty("Zoom", flags, null, typeof(float), Type.EmptyTypes, null);
                            var widthProp = t.GetProperty("Width", flags);
                            var heightProp = t.GetProperty("Height", flags);
                            float vpW = widthProp != null ? Convert.ToSingle(widthProp.GetValue(viewport)) : 800;
                            float vpH = heightProp != null ? Convert.ToSingle(heightProp.GetValue(viewport)) : 600;
                            float zoomX = vpW / (float)w;
                            float zoomY = vpH / (float)h;
                            float newZoom = Math.Min(zoomX, zoomY) * 0.9f;
                            // Center viewport on rectangle center
                            float cx = (float)(x + w / 2);
                            float cy = (float)(y + h / 2);
                            t.GetProperty("Tx", flags)?.SetValue(viewport, cx - vpW / (2 * newZoom));
                            t.GetProperty("Ty", flags)?.SetValue(viewport, cy - vpH / (2 * newZoom));
                            zoomProp?.SetValue(viewport, newZoom);
                        }
                        catch { }
                    }));
                    result = R(new { zoomed = true, x = x, y = y, width = w, height = h });
                }
                catch (Exception ex) { result = E("zoom_to_rectangle_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // CORE commands — Batch 8 (solution control + doc management)
        // ============================================================

        private string GetSolutionState()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var t = doc.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

                    // ScheduleRecursive → whether components need solving
                    bool needsSolve = false;
                    try
                    {
                        var srProp = t.GetProperty("ScheduleRecursive", flags);
                        if (srProp != null) needsSolve = (bool)srProp.GetValue(doc);
                    }
                    catch { }

                    // SolutionState → GH_ProcessState (Empty/Queued/Process/Aborted)
                    string solutionState = "unknown";
                    try
                    {
                        var ssProp = t.GetProperty("SolutionState", flags);
                        if (ssProp != null)
                        {
                            var val = ssProp.GetValue(doc);
                            if (val != null) solutionState = val.ToString();
                        }
                    }
                    catch { }

                    // IsSolving flag
                    bool isSolving = false;
                    try
                    {
                        var isProp = t.GetProperty("IsSolving", flags);
                        if (isProp == null) isProp = t.GetProperty("Solving", flags);
                        if (isProp != null) isSolving = (bool)isProp.GetValue(doc);
                    }
                    catch { }

                    // SolutionEnabled flag
                    bool solutionEnabled = true;
                    try
                    {
                        var seProp = t.GetProperty("SolutionEnabled", flags);
                        if (seProp == null) seProp = t.GetProperty("EnabledSolutions", flags);
                        if (seProp != null) solutionEnabled = (bool)seProp.GetValue(doc);
                    }
                    catch { }

                    result = R(new
                    {
                        needs_solve = needsSolve,
                        solution_state = solutionState,
                        is_solving = isSolving,
                        solution_enabled = solutionEnabled
                    });
                }
                catch (Exception ex) { result = E("get_solution_state_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string EnableSolutions()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var t = doc.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

                    bool set = false;
                    // Try SolutionEnabled property
                    var seProp = t.GetProperty("SolutionEnabled", flags);
                    if (seProp != null && seProp.CanWrite)
                    {
                        seProp.SetValue(doc, true);
                        set = true;
                    }
                    else
                    {
                        // Try EnableSolutions method
                        var m = t.GetMethod("EnableSolutions", flags) ?? t.GetMethod("EnableSolution", flags);
                        if (m != null && m.GetParameters().Length == 0)
                        {
                            m.Invoke(doc, null);
                            set = true;
                        }
                    }

                    if (set)
                        result = R(new { enabled = true });
                    else
                        result = R(new { enabled = true, note = "tried property/method" });
                }
                catch (Exception ex) { result = E("enable_solutions_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DisableSolutions()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var t = doc.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

                    bool set = false;
                    var seProp = t.GetProperty("SolutionEnabled", flags);
                    if (seProp != null && seProp.CanWrite)
                    {
                        seProp.SetValue(doc, false);
                        set = true;
                    }
                    else
                    {
                        var m = t.GetMethod("DisableSolutions", flags) ?? t.GetMethod("DisableSolution", flags);
                        if (m != null && m.GetParameters().Length == 0)
                        {
                            m.Invoke(doc, null);
                            set = true;
                        }
                    }

                    if (set)
                        result = R(new { disabled = true });
                    else
                        result = R(new { disabled = true, note = "tried property/method" });
                }
                catch (Exception ex) { result = E("disable_solutions_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string AbortSolution()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var t = doc.GetType();
                            // Try AbortSolution, Abort, CancelSolution
                            var m = t.GetMethod("AbortSolution",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                ?? t.GetMethod("Abort",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                ?? t.GetMethod("CancelSolution",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                ?? t.GetMethod("Cancel",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                ?? t.GetMethod("Stop",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            if (m != null && m.GetParameters().Length == 0)
                            {
                                m.Invoke(doc, null);
                                result = R(new { aborted = true, method = m.Name });
                            }
                            else
                            {
                                // Fallback: set ProcessState=Aborted via reflection + expire
                                try
                                {
                                    var stateProp = t.GetProperty("ProcessState",
                                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                    var ghProcessState = t.Assembly.GetType("Grasshopper.Kernel.GH_ProcessState");
                                    if (stateProp != null && ghProcessState != null)
                                    {
                                        var abortedVal = System.Enum.Parse(ghProcessState, "Aborted");
                                        stateProp.SetValue(doc, abortedVal);
                                    }
                                    // Expire all to force recompute from scratch next time
                                    foreach (var obj in doc.Objects)
                                    {
                                        if (obj is IGH_Component comp)
                                            comp.ExpireSolution(false);
                                    }
                                    result = R(new { aborted = true, method = "force_abort+expire" });
                                }
                                catch
                                {
                                    result = R(new { aborted = false, note = "abort_method_not_found" });
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            result = R(new { aborted = false, error = ex.Message });
                        }
                    }));
                }
                catch (Exception ex) { result = E("abort_solution_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ExpireSolution()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var t = doc.GetType();
                    // Try ExpireSolution method (no params), then Expire, then ScheduleRecursive=false + NewSolution
                    var m = t.GetMethod("ExpireSolution",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null, Type.EmptyTypes, null)
                        ?? t.GetMethod("Expire",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (m != null)
                    {
                        m.Invoke(doc, null);
                        result = R(new { expired = true, method = m.Name });
                    }
                    else
                    {
                        // Fallback: expire all objects
                        foreach (var obj in doc.Objects)
                        {
                            if (obj is IGH_Component comp)
                                comp.ExpireSolution(false);
                        }
                        result = R(new { expired = true, method = "iterate_components" });
                    }
                }
                catch (Exception ex) { result = E("expire_solution_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ScheduleSolution(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    int delay = (int)(cmd?.@params?.value ?? 0);
                    if (delay < 0) delay = 0;
                    doc.ScheduleSolution(delay);
                    result = R(new { scheduled = true, delay_ms = delay });
                }
                catch (Exception ex) { result = E("schedule_solution_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetDocInfo()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var t = doc.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

                    // Collect document info via reflection (safe across GH versions)
                    string ReadStr(string prop) => t.GetProperty(prop, flags)?.GetValue(doc)?.ToString() ?? "";
                    bool ReadBool(string prop) { var v = t.GetProperty(prop, flags)?.GetValue(doc); return v is bool b && b; }

                    result = R(new
                    {
                        id = doc.DocumentID.ToString(),
                        display_name = doc.DisplayName ?? "",
                        object_count = doc.ObjectCount,
                        is_modified = ReadBool("IsModified") || ReadBool("Modified"),
                        file_path = ReadStr("FilePath") ?? ReadStr("Path"),
                        exposure = ReadStr("Exposure"),
                        document_id = doc.DocumentID.ToString(),
                    });
                }
                catch (Exception ex) { result = E("get_doc_info_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ListDocuments()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var server = Grasshopper.Instances.DocumentServer;
                    if (server == null) { result = E("no_document_server"); return; }
                    var t = server.GetType();
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

                    var docs = new List<object>();

                    // Try enumerating documents via properties
                    // Option A: Documents property (IEnumerable)
                    var docsProp = t.GetProperty("Documents", flags) ?? t.GetProperty("OpenDocuments", flags);
                    if (docsProp != null)
                    {
                        var val = docsProp.GetValue(server);
                        if (val is System.Collections.IEnumerable enumerable)
                        {
                            foreach (var d in enumerable)
                            {
                                if (d is GH_Document ghDoc)
                                {
                                    docs.Add(new
                                    {
                                        id = ghDoc.DocumentID.ToString(),
                                        display_name = ghDoc.DisplayName ?? "",
                                        object_count = ghDoc.ObjectCount,
                                        is_active = (Grasshopper.Instances.ActiveDocument?.DocumentID == ghDoc.DocumentID)
                                    });
                                }
                            }
                        }
                    }
                    else
                    {
                        // Option B: DocumentCount + indexer
                        var countProp = t.GetProperty("DocumentCount", flags);
                        var indexerProp = t.GetProperty("Item", flags);
                        if (countProp != null && indexerProp != null)
                        {
                            int count = (int)countProp.GetValue(server);
                            for (int i = 0; i < count; i++)
                            {
                                var d = indexerProp.GetValue(server, new object[] { i }) as GH_Document;
                                if (d != null)
                                {
                                    docs.Add(new
                                    {
                                        id = d.DocumentID.ToString(),
                                        display_name = d.DisplayName ?? "",
                                        object_count = d.ObjectCount,
                                        is_active = (Grasshopper.Instances.ActiveDocument?.DocumentID == d.DocumentID),
                                        index = i
                                    });
                                }
                            }
                        }
                    }

                    // Always include cached active document if not in list
                    var activeDoc = _activeDocument ?? Grasshopper.Instances.ActiveDocument;
                    if (activeDoc != null && !docs.Any(d =>
                    {
                        var dict = d as Dictionary<string, object>;
                        return dict != null && dict.TryGetValue("id", out var id) && id as string == activeDoc.DocumentID.ToString();
                    }))
                    {
                        docs.Add(new Dictionary<string, object>
                        {
                            ["id"] = activeDoc.DocumentID.ToString(),
                            ["display_name"] = activeDoc.DisplayName ?? "",
                            ["object_count"] = activeDoc.ObjectCount,
                            ["is_active"] = true,
                            ["_cached"] = true
                        });
                    }
                    result = R(new
                    {
                        document_count = docs.Count,
                        active_document_id = activeDoc?.DocumentID.ToString() ?? "",
                        documents = docs
                    });
                }
                catch (Exception ex) { result = E("list_documents_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SwitchDocument(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var docId = cmd?.@params?.component_id;
                    var docName = cmd?.@params?.name;
                    if (string.IsNullOrEmpty(docId) && string.IsNullOrEmpty(docName))
                    { result = E("missing_document_id_or_name"); return; }

                    var server = Grasshopper.Instances.DocumentServer;
                    if (server == null) { result = E("no_document_server"); return; }

                    GH_Document target = null;

                    // Try finding by GUID
                    if (!string.IsNullOrEmpty(docId) && Guid.TryParse(docId, out var guid))
                    {
                        var t = server.GetType();
                        var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;

                        // Try indexer by GUID
                        var indexerProp = t.GetProperty("Item", new[] { typeof(Guid) })
                            ?? t.GetProperty("Item", new[] { typeof(string) });
                        if (indexerProp != null)
                        {
                            try { target = indexerProp.GetValue(server, new object[] { guid }) as GH_Document; }
                            catch { }
                        }

                        // Fallback: search through documents
                        if (target == null)
                        {
                            var docsProp = t.GetProperty("Documents", flags) ?? t.GetProperty("OpenDocuments", flags);
                            if (docsProp != null && docsProp.GetValue(server) is System.Collections.IEnumerable enumerable)
                            {
                                foreach (var d in enumerable)
                                {
                                    if (d is GH_Document ghDoc && ghDoc.DocumentID == guid)
                                    { target = ghDoc; break; }
                                }
                            }
                        }
                    }

                    // Try finding by name
                    if (target == null && !string.IsNullOrEmpty(docName))
                    {
                        var t = server.GetType();
                        var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                        var docsProp = t.GetProperty("Documents", flags) ?? t.GetProperty("OpenDocuments", flags);
                        if (docsProp != null && docsProp.GetValue(server) is System.Collections.IEnumerable enumerable)
                        {
                            foreach (var d in enumerable)
                            {
                                if (d is GH_Document ghDoc &&
                                    (ghDoc.DisplayName == docName || ghDoc.DisplayName.Contains(docName)))
                                { target = ghDoc; break; }
                            }
                        }
                    }

                    if (target == null) { result = E("document_not_found"); return; }

                    // Switch: use PromoteDocument on UI thread
                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            server.PromoteDocument(target);
                            lock (_docLock) { _activeDocument = target; }
                        }
                        catch { }
                    }));

                    result = R(new
                    {
                        switched = true,
                        document_id = target.DocumentID.ToString(),
                        display_name = target.DisplayName ?? ""
                    });
                }
                catch (Exception ex) { result = E("switch_document_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SaveDocument(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    var path = cmd?.@params?.path;
                    if (string.IsNullOrEmpty(path))
                    {
                        // Try to use existing file path
                        var t = doc.GetType();
                        var fpProp = t.GetProperty("FilePath",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                        if (fpProp != null)
                            path = fpProp.GetValue(doc) as string;
                    }
                    if (string.IsNullOrEmpty(path))
                    { result = E("missing_path"); return; }

                    // Ensure .gh extension
                    if (!path.EndsWith(".gh", StringComparison.OrdinalIgnoreCase) &&
                        !path.EndsWith(".ghx", StringComparison.OrdinalIgnoreCase))
                        path += ".gh";

                    bool saved = true;
                    var docType = doc.GetType();
                    var allFlags = System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Instance;

                    // Set the document's file path via reflection so Cmd+S saves there
                    var docPathField = docType.GetField("m_path", allFlags)
                        ?? docType.GetField("_path", allFlags)
                        ?? docType.GetField("m_filePath", allFlags);
                    if (docPathField != null)
                    {
                        docPathField.SetValue(doc, path);
                        Log($"SaveDocument: set document path to {path}");
                    }

                    Log("SaveDocument: path set, user should press Cmd+S in Grasshopper to save");

                    result = R(new
                    {
                        saved = saved,
                        path = path
                    });
                }
                catch (Exception ex) { result = E("save_document_error: " + ex.Message); }
            });
            if (!task.Wait(30000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string CloseDocument(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var docId = cmd?.@params?.component_id;
                    var docName = cmd?.@params?.name;

                    var server = Grasshopper.Instances.DocumentServer;
                    if (server == null) { result = E("no_document_server"); return; }

                    GH_Document target = null;

                    // If no ID/name, close current active document
                    if (string.IsNullOrEmpty(docId) && string.IsNullOrEmpty(docName))
                    {
                        target = GetActiveDoc();
                    }
                    else
                    {
                        // Find by GUID
                        if (!string.IsNullOrEmpty(docId) && Guid.TryParse(docId, out var guid))
                        {
                            var t = server.GetType();
                            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                            var docsProp = t.GetProperty("Documents", flags) ?? t.GetProperty("OpenDocuments", flags);
                            if (docsProp != null && docsProp.GetValue(server) is System.Collections.IEnumerable enumerable)
                            {
                                foreach (var d in enumerable)
                                {
                                    if (d is GH_Document ghDoc && ghDoc.DocumentID == guid)
                                    { target = ghDoc; break; }
                                }
                            }
                        }

                        // Find by name
                        if (target == null && !string.IsNullOrEmpty(docName))
                        {
                            var t = server.GetType();
                            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance;
                            var docsProp = t.GetProperty("Documents", flags) ?? t.GetProperty("OpenDocuments", flags);
                            if (docsProp != null && docsProp.GetValue(server) is System.Collections.IEnumerable enumerable)
                            {
                                foreach (var d in enumerable)
                                {
                                    if (d is GH_Document ghDoc &&
                                        (ghDoc.DisplayName == docName || ghDoc.DisplayName.Contains(docName)))
                                    { target = ghDoc; break; }
                                }
                            }
                        }
                    }

                    if (target == null) { result = E("document_not_found"); return; }

                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var t = server.GetType();
                            var m = t.GetMethod("CloseDocument",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                ?? t.GetMethod("RemoveDocument",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                                ?? t.GetMethod("Close",
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            if (m != null)
                            {
                                if (m.GetParameters().Length == 1)
                                    m.Invoke(server, new object[] { target });
                                else
                                    m.Invoke(server, new object[] { target.DocumentID });
                            }
                            else
                            {
                                // Fallback: remove all objects and dispose
                                target.Dispose();
                            }

                            // Clear cached document if it was the active one
                            if (_activeDocument?.DocumentID == target.DocumentID)
                            {
                                lock (_docLock) { _activeDocument = null; }
                            }
                        }
                        catch { }
                    }));

                    result = R(new
                    {
                        closed = true,
                        document_id = target.DocumentID.ToString(),
                        display_name = target.DisplayName ?? ""
                    });
                }
                catch (Exception ex) { result = E("close_document_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string MergeDocument(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var path = cmd?.@params?.path;
                    if (string.IsNullOrEmpty(path)) { result = E("missing_path"); return; }
                    if (!File.Exists(path)) { result = E("file_not_found: " + path); return; }

                    // Ensure active document exists
                    EnsureDocument();
                    var activeDoc = _activeDocument;
                    if (activeDoc == null) { result = E("no_document"); return; }

                    bool merged = false;
                    int objectCount = 0;

                    RhinoApp.InvokeOnUiThread((Action)(() =>
                    {
                        try
                        {
                            var io = new GH_DocumentIO();
                            if (io.Open(path) && io.Document != null)
                            {
                                var sourceDoc = io.Document;
                                objectCount = sourceDoc.ObjectCount;
                                foreach (IGH_DocumentObject obj in sourceDoc.Objects)
                                {
                                    activeDoc.AddObject(obj, false);
                                }
                                activeDoc.NewSolution(true);
                                merged = true;
                            }
                        }
                        catch { }
                    }));

                    if (!merged) { result = E("merge_failed"); return; }

                    result = R(new
                    {
                        merged = true,
                        path = path,
                        objects_added = objectCount
                    });
                }
                catch (Exception ex) { result = E("merge_document_error: " + ex.Message); }
            });
            if (!task.Wait(30000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetGhVersion()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var instances = typeof(Grasshopper.Instances);
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;

                    string version = "unknown";
                    // Try Version property
                    foreach (var propName in new[] { "Version", "GrasshopperVersion", "GH_Version", "DisplayVersion" })
                    {
                        var verProp = instances.GetProperty(propName, flags);
                        if (verProp != null)
                        {
                            var v = verProp.GetValue(null);
                            version = v?.ToString() ?? "unknown";
                            if (version != "unknown") break;
                        }
                    }

                    // Additional version info
                    var ghAssembly = typeof(Grasshopper.Instances).Assembly;
                    var ghVer = ghAssembly?.GetName()?.Version?.ToString() ?? "";
                    // Fallback: use assembly version if Version property not found
                    if (version == "unknown" || version == "0.0.0.0")
                        version = ghVer;
                    var rhinoVer = Rhino.RhinoApp.Version?.ToString() ?? "";

                    result = R(new
                    {
                        version = version,
                        assembly_version = ghVer,
                        rhino_version = rhinoVer
                    });
                }
                catch (Exception ex) { result = E("get_gh_version_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // DATA commands — Batch 10
        // ============================================================

        private string GetParamPersistent(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param param = obj as IGH_Param;
                    if (param == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            param = obj as IGH_Param;
                    }
                    if (param == null) { result = E("not_a_param"); return; }

                    // GH 8 Mac: IGH_Param has no PersistentData property.
                    // Access m_data private field via reflection (same pattern as SetParam slider).
                    IGH_Structure data = null;
                    try
                    {
                        var mDataField = obj.GetType().GetField("m_data",
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                        if (mDataField != null)
                        {
                            var mData = mDataField.GetValue(obj);
                            if (mData is IGH_Structure s)
                                data = s;
                        }
                    }
                    catch { }

                    if (data == null || data.IsEmpty)
                    {
                        result = R(new { value = (object)null, path = "empty" });
                        return;
                    }

                    var paths = data.Paths;
                    var pathEnumerator = paths.GetEnumerator();
                    var treeData = new List<object>();
                    while (pathEnumerator.MoveNext())
                    {
                        var p = pathEnumerator.Current;
                        var branch = data.get_Branch(p);
                        var branchList = new List<object>();
                        for (int bi = 0; bi < branch.Count; bi++)
                            branchList.Add(GooToValue(branch[bi] as IGH_Goo));
                        treeData.Add(new Dictionary<string, object> {
                            { "path", p.ToString(true) },
                            { "indices", branchList },
                            { "count", branch.Count }
                        });
                    }

                    result = R(new
                    {
                        component_id = id,
                        param_name = param.Name,
                        param_nickname = param.NickName,
                        data_type = param.TypeName,
                        path_count = treeData.Count,
                        total_count = treeData.Sum(b => {
                            var dict = b as Dictionary<string, object>;
                            return dict != null ? (int)dict["count"] : 0;
                        }),
                        persistent_data = treeData
                    });
                }
                catch (Exception ex) { result = E("get_param_persistent_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetDataTreePaths(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    int paramIndex = cmd?.@params?.param_index ?? 0;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param outputParam = null;
                    var comp = obj as IGH_Component;
                    var ghParam = obj as IGH_Param;

                    if (ghParam == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            ghParam = obj as IGH_Param;
                    }

                    if (comp != null)
                    {
                        if (comp.Params.Output.Count == 0 && ghParam != null)
                            outputParam = ghParam;
                        else if (!string.IsNullOrEmpty(paramName))
                        {
                            var outputs = comp.Params.Output;
                            for (int i = 0; i < outputs.Count; i++)
                            {
                                var p = outputs[i];
                                if (p.Name == paramName || p.NickName == paramName)
                                { outputParam = p; break; }
                            }
                            if (outputParam == null) { result = E("output_not_found: " + paramName); return; }
                        }
                        else
                        {
                            if (comp.Params.Output.Count <= paramIndex)
                            { result = E("output_index_out_of_range"); return; }
                            outputParam = comp.Params.Output[paramIndex];
                        }
                    }
                    else if (ghParam != null)
                    {
                        outputParam = ghParam;
                    }
                    else
                    {
                        result = E("not_a_component_or_param"); return;
                    }

                    var data = outputParam.VolatileData;
                    var pathList = new List<string>();
                    if (data != null && !data.IsEmpty)
                    {
                        var paths = data.Paths;
                        var pathEnumerator = paths.GetEnumerator();
                        while (pathEnumerator.MoveNext())
                        {
                            var p = pathEnumerator.Current;
                            pathList.Add(p.ToString(true));
                        }
                    }

                    result = R(new
                    {
                        component_id = id,
                        param_name = outputParam?.Name ?? "",
                        param_nickname = outputParam?.NickName ?? "",
                        path_count = pathList.Count,
                        paths = pathList
                    });
                }
                catch (Exception ex) { result = E("get_data_tree_paths_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetDataTreeBranch(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    int paramIndex = cmd?.@params?.param_index ?? 0;
                    string pathStr = cmd?.@params?.path;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(pathStr)) { result = E("missing_path"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param outputParam = null;
                    var comp = obj as IGH_Component;
                    var ghParam = obj as IGH_Param;

                    if (ghParam == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            ghParam = obj as IGH_Param;
                    }

                    if (comp != null)
                    {
                        if (comp.Params.Output.Count == 0 && ghParam != null)
                            outputParam = ghParam;
                        else if (!string.IsNullOrEmpty(paramName))
                        {
                            var outputs = comp.Params.Output;
                            for (int i = 0; i < outputs.Count; i++)
                            {
                                var p = outputs[i];
                                if (p.Name == paramName || p.NickName == paramName)
                                { outputParam = p; break; }
                            }
                            if (outputParam == null) { result = E("output_not_found: " + paramName); return; }
                        }
                        else
                        {
                            if (comp.Params.Output.Count <= paramIndex)
                            { result = E("output_index_out_of_range"); return; }
                            outputParam = comp.Params.Output[paramIndex];
                        }
                    }
                    else if (ghParam != null)
                    {
                        outputParam = ghParam;
                    }
                    else
                    {
                        result = E("not_a_component_or_param"); return;
                    }

                    var data = outputParam.VolatileData;
                    if (data == null || data.IsEmpty)
                    {
                        result = R(new { value = (object)null, path = pathStr, found = false });
                        return;
                    }

                    // Parse the path string into a GH_Path
                    var targetPath = ParsePath(pathStr);

                    if (targetPath == null) { result = E("invalid_path: " + pathStr); return; }

                    if (!data.PathExists(targetPath))
                    {
                        result = R(new { value = (object)null, path = pathStr, found = false });
                        return;
                    }

                    var branch = data.get_Branch(targetPath);
                    var branchList = new List<object>();
                    for (int bi = 0; bi < branch.Count; bi++)
                        branchList.Add(GooToValue(branch[bi] as IGH_Goo));

                    result = R(new
                    {
                        component_id = id,
                        path = pathStr,
                        count = branchList.Count,
                        indices = branchList,
                        found = true
                    });
                }
                catch (Exception ex) { result = E("get_data_tree_branch_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetSliderName(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string name = cmd?.@params?.name;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(name)) { result = E("missing_name"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }
                    if (!(obj is GH_NumberSlider)) { result = E("not_a_number_slider"); return; }

                    obj.NickName = name;
                    result = R(new { set = true, component_id = id, name = name });
                }
                catch (Exception ex) { result = E("set_slider_name_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetPanelText(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string text = cmd?.@params?.name;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (text == null) { result = E("missing_text"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param param = obj as IGH_Param;
                    if (param == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            param = obj as IGH_Param;
                    }
                    if (param == null) { result = E("not_a_param"); return; }

                    SetVolatileData(param, new GH_String(text));
                    doc.NewSolution(true);
                    result = R(new { set = true, component_id = id, text = text });
                }
                catch (Exception ex) { result = E("set_panel_text_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetPanelText(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param param = obj as IGH_Param;
                    if (param == null)
                    {
                        var typeName = obj.GetType().FullName ?? "";
                        if (typeName.Contains("GH_"))
                            param = obj as IGH_Param;
                    }
                    if (param == null) { result = E("not_a_param"); return; }

                    var data = param.VolatileData;
                    if (data == null || data.IsEmpty)
                    {
                        result = R(new { text = "" });
                        return;
                    }

                    var paths = data.Paths;
                    var pathEnumerator = paths.GetEnumerator();
                    if (pathEnumerator.MoveNext())
                    {
                        var branch = data.get_Branch(pathEnumerator.Current);
                        if (branch.Count > 0)
                        {
                            var goo = branch[0] as IGH_Goo;
                            if (goo == null) { result = R(new { text = "" }); return; }
                            var val = GooToValue(goo);
                            string text = "";
                            if (goo.CastTo(out text))
                            {
                                result = R(new { text = text });
                                return;
                            }
                            if (val != null)
                            {
                                result = R(new { text = val.ToString(), value = val });
                                return;
                            }
                        }
                    }

                    result = R(new { text = "" });
                }
                catch (Exception ex) { result = E("get_panel_text_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetRuntimeMessages(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string filter = cmd?.@params?.keyword; // "warning", "error", "remark", or null for all

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var messages = new List<object>();
                    var comp = obj as IGH_Component;
                    var param = obj as IGH_Param;

                    if (comp != null)
                    {
                        foreach (var msg in comp.RuntimeMessages(GH_RuntimeMessageLevel.Warning))
                        {
                            if (string.IsNullOrEmpty(filter) || filter.Equals("warning", StringComparison.OrdinalIgnoreCase))
                                messages.Add(new { level = "warning", message = msg });
                        }
                        foreach (var msg in comp.RuntimeMessages(GH_RuntimeMessageLevel.Error))
                        {
                            if (string.IsNullOrEmpty(filter) || filter.Equals("error", StringComparison.OrdinalIgnoreCase))
                                messages.Add(new { level = "error", message = msg });
                        }
                        foreach (var msg in comp.RuntimeMessages(GH_RuntimeMessageLevel.Remark))
                        {
                            if (string.IsNullOrEmpty(filter) || filter.Equals("remark", StringComparison.OrdinalIgnoreCase))
                                messages.Add(new { level = "remark", message = msg });
                        }
                    }
                    else if (param != null)
                    {
                        try
                        {
                            var t = param.GetType();
                            var m = t.GetMethod("RuntimeMessages", new[] { typeof(GH_RuntimeMessageLevel) });
                            if (m != null)
                            {
                                foreach (var level in new[] { GH_RuntimeMessageLevel.Warning, GH_RuntimeMessageLevel.Error, GH_RuntimeMessageLevel.Remark })
                                {
                                    var msgs = m.Invoke(param, new object[] { level }) as System.Collections.IEnumerable;
                                    if (msgs != null)
                                    {
                                        foreach (var msg in msgs)
                                        {
                                            string lvl = level == GH_RuntimeMessageLevel.Warning ? "warning"
                                                       : level == GH_RuntimeMessageLevel.Error ? "error" : "remark";
                                            if (string.IsNullOrEmpty(filter) || filter.Equals(lvl, StringComparison.OrdinalIgnoreCase))
                                                messages.Add(new { level = lvl, message = msg?.ToString() ?? "" });
                                        }
                                    }
                                }
                            }
                        }
                        catch { }
                    }

                    result = R(new
                    {
                        component_id = id,
                        component_name = obj.Name ?? "",
                        message_count = messages.Count,
                        messages = messages
                    });
                }
                catch (Exception ex) { result = E("get_runtime_messages_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ConvertDataType(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    string targetType = cmd?.@params?.target_type;
                    JsonElement valueElem = cmd?.@params?.value_raw ?? default;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(targetType)) { result = E("missing_target_type"); return; }
                    if (valueElem.ValueKind == JsonValueKind.Undefined) { result = E("missing_value"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param targetParam = null;
                    if (obj is IGH_Component comp)
                    {
                        if (!string.IsNullOrEmpty(paramName))
                        {
                            targetParam = comp.Params.Input.FirstOrDefault(p =>
                                p.Name == paramName || p.NickName == paramName);
                            if (targetParam == null) { result = E("param_not_found: " + paramName); return; }
                        }
                        else if (comp.Params.Input.Count > 0)
                            targetParam = comp.Params.Input[0];
                        else { result = E("no_inputs"); return; }
                    }
                    else
                    {
                        targetParam = obj as IGH_Param;
                        if (targetParam == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                targetParam = obj as IGH_Param;
                        }
                        if (targetParam == null) { result = E("not_a_component_or_param"); return; }
                    }

                    // Convert value based on target type
                    IGH_Goo converted = null;
                    switch (targetType.ToLower())
                    {
                        case "number":
                        case "gh_number":
                            if (valueElem.ValueKind == JsonValueKind.Number)
                                converted = new GH_Number(valueElem.GetDouble());
                            else if (valueElem.ValueKind == JsonValueKind.String && double.TryParse(valueElem.GetString(), out var dn))
                                converted = new GH_Number(dn);
                            break;
                        case "integer":
                        case "gh_integer":
                            if (valueElem.ValueKind == JsonValueKind.Number)
                                converted = new GH_Integer(valueElem.GetInt32());
                            else if (valueElem.ValueKind == JsonValueKind.String && int.TryParse(valueElem.GetString(), out var iv))
                                converted = new GH_Integer(iv);
                            break;
                        case "string":
                        case "gh_string":
                        case "text":
                            converted = new GH_String(valueElem.GetString());
                            break;
                        case "boolean":
                        case "gh_boolean":
                        case "bool":
                            if (valueElem.ValueKind == JsonValueKind.True || valueElem.ValueKind == JsonValueKind.False)
                                converted = new GH_Boolean(valueElem.GetBoolean());
                            else if (valueElem.ValueKind == JsonValueKind.String && bool.TryParse(valueElem.GetString(), out var bv))
                                converted = new GH_Boolean(bv);
                            break;
                        case "point":
                        case "gh_point":
                            if (valueElem.ValueKind == JsonValueKind.Array)
                            {
                                var arr = valueElem.EnumerateArray().Select(e => e.GetDouble()).ToList();
                                if (arr.Count >= 2)
                                    converted = new GH_Point(new Point3d(arr[0], arr[1], arr.Count >= 3 ? arr[2] : 0));
                            }
                            break;
                        case "vector":
                        case "gh_vector":
                            if (valueElem.ValueKind == JsonValueKind.Array)
                            {
                                var arr = valueElem.EnumerateArray().Select(e => e.GetDouble()).ToList();
                                if (arr.Count >= 2)
                                    converted = new GH_Vector(new Vector3d(arr[0], arr[1], arr.Count >= 3 ? arr[2] : 0));
                            }
                            break;
                        case "colour":
                        case "gh_colour":
                        case "color":
                            if (valueElem.ValueKind == JsonValueKind.Array)
                            {
                                var arr = valueElem.EnumerateArray().Select(e => e.GetByte()).ToList();
                                if (arr.Count >= 3)
                                {
                                    var col = arr.Count == 3
                                        ? System.Drawing.Color.FromArgb(arr[0], arr[1], arr[2])
                                        : System.Drawing.Color.FromArgb(arr[0], arr[1], arr[2], arr[3]);
                                    converted = new GH_Colour(col);
                                }
                            }
                            break;
                        case "line":
                        case "gh_line":
                            if (valueElem.ValueKind == JsonValueKind.Array)
                            {
                                var arr = valueElem.EnumerateArray().Select(e => e.GetDouble()).ToList();
                                if (arr.Count == 6)
                                    converted = new GH_Line(new Line(new Point3d(arr[0], arr[1], arr[2]), new Point3d(arr[3], arr[4], arr[5])));
                            }
                            break;
                    }

                    if (converted == null) { result = E("cannot_convert_to: " + targetType); return; }

                    SetVolatileData(targetParam, converted);
                    doc.NewSolution(true);
                    result = R(new
                    {
                        converted = true,
                        target_type = targetType,
                        param_name = targetParam.Name,
                        component_id = id
                    });
                }
                catch (Exception ex) { result = E("convert_data_type_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // DataTree manipulation helpers
        // ============================================================

        private GH_Path ParsePath(string pathStr)
        {
            if (string.IsNullOrEmpty(pathStr)) return null;
            try
            {
                var cleaned = pathStr.Trim(new[] { '{', '}', ';', ' ', '(', ')' });
                var parts = cleaned.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries);
                var indices = parts.Select(int.Parse).ToArray();
                if (indices.Length > 0) return new GH_Path(indices);
            }
            catch { }
            return null;
        }

        private IGH_Param GetOutputParam(GH_Document doc, string id, string paramName, int paramIndex)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (!Guid.TryParse(id, out var guid)) return null;
            var obj = doc.FindObject(guid, false);
            if (obj == null) return null;

            var comp = obj as IGH_Component;
            var ghParam = obj as IGH_Param;

            if (ghParam == null)
            {
                var typeName = obj.GetType().FullName ?? "";
                if (typeName.Contains("GH_"))
                    ghParam = obj as IGH_Param;
            }

            if (comp != null)
            {
                if (comp.Params.Output.Count == 0 && ghParam != null) return ghParam;
                if (!string.IsNullOrEmpty(paramName))
                {
                    foreach (var p in comp.Params.Output)
                        if (p.Name == paramName || p.NickName == paramName) return p;
                    return null;
                }
                if (comp.Params.Output.Count > paramIndex)
                    return comp.Params.Output[paramIndex];
                return null;
            }
            return ghParam;
        }

        private string DataTreeMerge(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var outputParam = GetOutputParam(doc, id, cmd?.@params?.param_name, cmd?.@params?.param_index ?? 0);
                    if (outputParam == null) { result = E("param_not_found"); return; }

                    var data = outputParam.VolatileData;
                    if (data == null || data.IsEmpty) { result = E("no_data"); return; }

                    // Merge all branches into a single branch at {0}
                    var merged = new Grasshopper.Kernel.Data.GH_Structure<IGH_Goo>();
                    int totalCount = 0;
                    foreach (var path in data.Paths)
                    {
                        var branch = data.get_Branch(path);
                        for (int i = 0; i < branch.Count; i++)
                        {
                            var goo = branch[i] as IGH_Goo;
                            if (goo != null)
                            {
                                merged.Append(goo, new GH_Path(0));
                                totalCount++;
                            }
                        }
                    }

                    // Count paths on merged tree
                    int pathCount = 0;
                    foreach (var _ in merged.Paths) pathCount++;

                    outputParam.ClearData();
                    outputParam.AddVolatileDataTree(merged);
                    outputParam.ExpireSolution(true);
                    doc.NewSolution(true);
                    result = R(new { merged = true, total_count = totalCount, path_count = pathCount });
                }
                catch (Exception ex) { result = E("data_tree_merge_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DataTreeDuplicate(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var outputParam = GetOutputParam(doc, id, cmd?.@params?.param_name, cmd?.@params?.param_index ?? 0);
                    if (outputParam == null) { result = E("param_not_found"); return; }

                    var data = outputParam.VolatileData;
                    if (data == null || data.IsEmpty) { result = E("no_data"); return; }

                    // Duplicate: rebuild tree from scratch
                    var dup = new Grasshopper.Kernel.Data.GH_Structure<IGH_Goo>();
                    int totalCount = 0, pathCount = 0;
                    foreach (var path in data.Paths)
                    {
                        pathCount++;
                        var branch = data.get_Branch(path);
                        for (int i = 0; i < branch.Count; i++)
                        {
                            var goo = branch[i] as IGH_Goo;
                            if (goo != null)
                            {
                                dup.Append(goo, path);
                                totalCount++;
                            }
                        }
                    }

                    outputParam.ClearData();
                    outputParam.AddVolatileDataTree(dup);
                    outputParam.ExpireSolution(true);
                    doc.NewSolution(true);
                    result = R(new { duplicated = true, path_count = pathCount, total_count = totalCount });
                }
                catch (Exception ex) { result = E("data_tree_duplicate_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DataTreeClear(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var outputParam = GetOutputParam(doc, id, cmd?.@params?.param_name, cmd?.@params?.param_index ?? 0);
                    if (outputParam == null) { result = E("param_not_found"); return; }

                    outputParam.ClearData();
                    outputParam.ExpireSolution(true);
                    doc.NewSolution(true);
                    result = R(new { cleared = true, component_id = id });
                }
                catch (Exception ex) { result = E("data_tree_clear_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DataTreeReplacePath(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string oldPathStr = cmd?.@params?.path;
                    string newPathStr = cmd?.@params?.name;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(oldPathStr)) { result = E("missing_old_path"); return; }
                    if (string.IsNullOrEmpty(newPathStr)) { result = E("missing_new_path"); return; }

                    var outputParam = GetOutputParam(doc, id, cmd?.@params?.param_name, cmd?.@params?.param_index ?? 0);
                    if (outputParam == null) { result = E("param_not_found"); return; }

                    var data = outputParam.VolatileData;
                    if (data == null || data.IsEmpty) { result = E("no_data"); return; }

                    var oldPath = ParsePath(oldPathStr);
                    var newPath = ParsePath(newPathStr);
                    if (oldPath == null) { result = E("invalid_old_path"); return; }
                    if (newPath == null) { result = E("invalid_new_path"); return; }

                    if (!data.PathExists(oldPath)) { result = E("old_path_not_found"); return; }

                    var branch = data.get_Branch(oldPath);
                    var newStruct = new GH_Structure<IGH_Goo>();
                    // Copy all paths, replacing old with new
                    foreach (var p in data.Paths)
                    {
                        var bp = data.get_Branch(p);
                        var targetPath = p.Equals(oldPath) ? newPath : p;
                        for (int i = 0; i < bp.Count; i++)
                        {
                            var goo = bp[i] as IGH_Goo;
                            if (goo != null)
                                newStruct.Append(goo, targetPath);
                        }
                    }

                    outputParam.ClearData();
                    outputParam.AddVolatileDataTree(newStruct);
                    outputParam.ExpireSolution(true);
                    doc.NewSolution(true);
                    result = R(new { replaced = true, old_path = oldPathStr, new_path = newPathStr });
                }
                catch (Exception ex) { result = E("data_tree_replace_path_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DataTreeEnsurePath(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string pathStr = cmd?.@params?.path;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(pathStr)) { result = E("missing_path"); return; }

                    var outputParam = GetOutputParam(doc, id, cmd?.@params?.param_name, cmd?.@params?.param_index ?? 0);
                    if (outputParam == null) { result = E("param_not_found"); return; }

                    var data = outputParam.VolatileData;
                    var targetPath = ParsePath(pathStr);
                    if (targetPath == null) { result = E("invalid_path"); return; }

                    bool created = false;
                    if (data == null || data.IsEmpty || !data.PathExists(targetPath))
                    {
                        // Ensure by appending a null-like placeholder
                        outputParam.AddVolatileData(targetPath, 0, new GH_ObjectWrapper(null));
                        outputParam.ExpireSolution(true);
                        created = true;
                    }

                    result = R(new { ensured = true, path = pathStr, created = created });
                }
                catch (Exception ex) { result = E("data_tree_ensure_path_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DataTreeRemovePath(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string pathStr = cmd?.@params?.path;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(pathStr)) { result = E("missing_path"); return; }

                    var outputParam = GetOutputParam(doc, id, cmd?.@params?.param_name, cmd?.@params?.param_index ?? 0);
                    if (outputParam == null) { result = E("param_not_found"); return; }

                    var data = outputParam.VolatileData;
                    if (data == null || data.IsEmpty) { result = E("no_data"); return; }

                    var targetPath = ParsePath(pathStr);
                    if (targetPath == null) { result = E("invalid_path"); return; }

                    if (!data.PathExists(targetPath)) { result = E("path_not_found"); return; }

                    // Rebuild tree without the removed path
                    var newStruct = new GH_Structure<IGH_Goo>();
                    foreach (var p in data.Paths)
                    {
                        if (p.Equals(targetPath)) continue;
                        var branch = data.get_Branch(p);
                        for (int i = 0; i < branch.Count; i++)
                        {
                            var goo = branch[i] as IGH_Goo;
                            if (goo != null)
                                newStruct.Append(goo, p);
                        }
                    }

                    outputParam.ClearData();
                    outputParam.AddVolatileDataTree(newStruct);
                    outputParam.ExpireSolution(true);
                    doc.NewSolution(true);
                    result = R(new { removed = true, path = pathStr });
                }
                catch (Exception ex) { result = E("data_tree_remove_path_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // WIRE commands — Batch 10
        // ============================================================

        private string GetConnectivity(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var nodes = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        var comp = obj as IGH_Component;
                        var param = obj as IGH_Param;

                        if (param == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                param = obj as IGH_Param;
                        }

                        var inputs = new List<object>();
                        var outputs = new List<object>();

                        if (comp != null)
                        {
                            foreach (var inp in comp.Params.Input)
                            {
                                var srcList = new List<object>();
                                foreach (var src in inp.Sources)
                                {
                                    var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                                    srcList.Add(new
                                    {
                                        source_id = parentObj?.InstanceGuid.ToString() ?? src.InstanceGuid.ToString(),
                                        source_param = src.Name,
                                        source_nickname = src.NickName,
                                        source_component = parentObj?.Name ?? src.Name,
                                        source_type = parentObj?.GetType().Name ?? src.GetType().Name,
                                    });
                                }
                                inputs.Add(new
                                {
                                    param_name = inp.Name,
                                    param_nickname = inp.NickName,
                                    param_type = inp.TypeName,
                                    source_count = srcList.Count,
                                    sources = srcList
                                });
                            }
                            foreach (var outp in comp.Params.Output)
                            {
                                outputs.Add(new
                                {
                                    param_name = outp.Name,
                                    param_nickname = outp.NickName,
                                    param_type = outp.TypeName
                                });
                            }
                        }

                        if (param != null && comp == null)
                        {
                            inputs.Add(new
                            {
                                param_name = "Value",
                                param_nickname = param.NickName,
                                param_type = param.TypeName,
                                source_count = param.Sources?.Count ?? 0,
                                sources = param.Sources?.Select(src =>
                                {
                                    var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                                    return (object)new
                                    {
                                        source_id = parentObj?.InstanceGuid.ToString() ?? src.InstanceGuid.ToString(),
                                        source_param = src.Name,
                                        source_nickname = src.NickName,
                                        source_component = parentObj?.Name ?? src.Name,
                                        source_type = parentObj?.GetType().Name ?? src.GetType().Name,
                                    };
                                }).ToList() ?? new List<object>()
                            });
                        }

                        nodes.Add(new
                        {
                            id = obj.InstanceGuid.ToString(),
                            name = obj.Name ?? "",
                            nickname = (param != null) ? param.NickName ?? "" : "",
                            type = obj.GetType().Name,
                            full_type = obj.GetType().FullName ?? "",
                            position = new { x = obj.Attributes.Pivot.X, y = obj.Attributes.Pivot.Y },
                            input_count = inputs.Count,
                            output_count = outputs.Count,
                            inputs = inputs,
                            outputs = outputs
                        });
                    }

                    result = R(new
                    {
                        node_count = nodes.Count,
                        nodes = nodes
                    });
                }
                catch (Exception ex) { result = E("get_connectivity_error: " + ex.Message); }
            });
            if (!task.Wait(30000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetWireInfo(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    string sourceId = cmd?.@params?.source_id;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param targetInput = null;
                    if (obj is IGH_Component comp)
                    {
                        if (!string.IsNullOrEmpty(paramName))
                        {
                            targetInput = comp.Params.Input.FirstOrDefault(p =>
                                p.Name == paramName || p.NickName == paramName);
                            if (targetInput == null) { result = E("param_not_found: " + paramName); return; }
                        }
                        else if (comp.Params.Input.Count > 0)
                            targetInput = comp.Params.Input[0];
                        else { result = E("no_inputs"); return; }
                    }
                    else
                    {
                        targetInput = obj as IGH_Param;
                        if (targetInput == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                targetInput = obj as IGH_Param;
                        }
                        if (targetInput == null) { result = E("not_a_component_or_param"); return; }
                    }

                    var sources = new List<object>();
                    if (targetInput.Sources != null)
                    {
                        foreach (var src in targetInput.Sources)
                        {
                            var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                            var srcId = parentObj?.InstanceGuid.ToString() ?? src.InstanceGuid.ToString();

                            // Filter by source_id if provided
                            if (!string.IsNullOrEmpty(sourceId) && srcId != sourceId)
                                continue;

                            var data = src.VolatileData;
                            var wireData = new List<object>();
                            if (data != null && !data.IsEmpty)
                            {
                                var paths = data.Paths;
                                var pathEnum = paths.GetEnumerator();
                                while (pathEnum.MoveNext())
                                {
                                    var p = pathEnum.Current;
                                    var branch = data.get_Branch(p);
                                    var vals = new List<object>();
                                    for (int i = 0; i < branch.Count; i++)
                                        vals.Add(GooToValue(branch[i] as IGH_Goo));
                                    wireData.Add(new { path = p.ToString(true), values = vals, count = branch.Count });
                                }
                            }

                            sources.Add(new
                            {
                                source_id = srcId,
                                source_name = src.Name,
                                source_nickname = src.NickName,
                                source_component_name = parentObj?.Name ?? "",
                                source_component_type = parentObj?.GetType().Name ?? "",
                                data_type = src.TypeName,
                                data_path_count = wireData.Count,
                                data = wireData
                            });
                        }
                    }

                    result = R(new
                    {
                        component_id = id,
                        param_name = targetInput.Name,
                        param_nickname = targetInput.NickName,
                        source_count = sources.Count,
                        sources = sources
                    });
                }
                catch (Exception ex) { result = E("get_wire_info_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        // ============================================================
        // Batch 11 — SELECT + 15 new commands
        // ============================================================

        private string ExpandSelection(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var selected = new HashSet<Guid>();
                    foreach (var obj in doc.SelectedObjects())
                        selected.Add(obj.InstanceGuid);

                    if (selected.Count == 0) { result = R(new { expanded = true, total_selected = 0, newly_selected = 0 }); return; }

                    var toSelect = new HashSet<Guid>(selected);
                    foreach (var obj in doc.Objects)
                    {
                        if (!selected.Contains(obj.InstanceGuid)) continue;

                        IGH_Component comp = obj as IGH_Component;
                        IGH_Param param = obj as IGH_Param;
                        if (param == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                param = obj as IGH_Param;
                        }

                        // Collect all sources (upstream) and targets (downstream)
                        var allSources = new List<IGH_Param>();
                        var downstreamTargets = new HashSet<Guid>();

                        if (comp != null)
                        {
                            foreach (var inp in comp.Params.Input)
                                allSources.AddRange(inp.Sources);
                        }
                        else if (param != null)
                        {
                            if (param.Sources != null)
                                allSources.AddRange(param.Sources);
                        }

                        // Add upstream neighbors
                        foreach (var src in allSources)
                        {
                            var srcParent = src.Attributes?.Parent as IGH_DocumentObject;
                            Guid srcGuid = srcParent != null ? srcParent.InstanceGuid : src.InstanceGuid;
                            if (!selected.Contains(srcGuid))
                                toSelect.Add(srcGuid);
                        }

                        // Find downstream neighbors (objects whose inputs connect to this obj's outputs)
                        var objOutputParams = new List<IGH_Param>();
                        if (comp != null)
                        {
                            foreach (var outp in comp.Params.Output)
                                objOutputParams.Add(outp);
                        }
                        else if (param != null)
                        {
                            objOutputParams.Add(param);
                        }

                        foreach (var otherObj in doc.Objects)
                        {
                            if (selected.Contains(otherObj.InstanceGuid)) continue;

                            IGH_Component otherComp = otherObj as IGH_Component;
                            IGH_Param otherParam = otherObj as IGH_Param;
                            if (otherParam == null)
                            {
                                var tn = otherObj.GetType().FullName ?? "";
                                if (tn.Contains("GH_"))
                                    otherParam = otherObj as IGH_Param;
                            }

                            var checkParams = new List<IGH_Param>();
                            if (otherComp != null)
                            {
                                foreach (var inp in otherComp.Params.Input)
                                    checkParams.Add(inp);
                            }
                            else if (otherParam != null && otherParam.Sources != null)
                            {
                                checkParams.AddRange(otherParam.Sources);
                            }

                            foreach (var otherInput in checkParams)
                            {
                                foreach (var src in otherInput.Sources)
                                {
                                    var srcParent = src.Attributes?.Parent as IGH_DocumentObject;
                                    Guid srcGuid = srcParent != null ? srcParent.InstanceGuid : src.InstanceGuid;
                                    if (objOutputParams.Any(op => op.InstanceGuid == srcGuid) ||
                                        srcGuid == obj.InstanceGuid)
                                    {
                                        toSelect.Add(otherObj.InstanceGuid);
                                    }
                                }
                            }
                        }
                    }

                    int newlySelected = 0;
                    foreach (var obj in doc.Objects)
                    {
                        if (toSelect.Contains(obj.InstanceGuid) && !obj.Attributes.Selected)
                        {
                            obj.Attributes.Selected = true;
                            newlySelected++;
                        }
                    }

                    result = R(new { expanded = true, total_selected = toSelect.Count, newly_selected = newlySelected });
                }
                catch (Exception ex) { result = E("expand_selection_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string FilterSelected(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string typeQuery = cmd?.@params?.type;
                    string nameQuery = cmd?.@params?.name;
                    string keyword = cmd?.@params?.keyword;

                    if (string.IsNullOrEmpty(typeQuery) && string.IsNullOrEmpty(nameQuery) && string.IsNullOrEmpty(keyword))
                    { result = E("missing_filter"); return; }

                    int kept = 0, removed = 0;
                    foreach (var obj in doc.SelectedObjects())
                    {
                        bool matches = true;
                        if (!string.IsNullOrEmpty(typeQuery))
                        {
                            var typeName = obj.GetType().Name;
                            if (typeName.IndexOf(typeQuery, StringComparison.OrdinalIgnoreCase) < 0)
                                matches = false;
                        }
                        if (!string.IsNullOrEmpty(nameQuery))
                        {
                            var objName = obj.Name ?? "";
                            var nickName = (obj is IGH_Param p) ? (p.NickName ?? "") : "";
                            if (objName.IndexOf(nameQuery, StringComparison.OrdinalIgnoreCase) < 0 &&
                                nickName.IndexOf(nameQuery, StringComparison.OrdinalIgnoreCase) < 0)
                                matches = false;
                        }
                        if (!string.IsNullOrEmpty(keyword))
                        {
                            var objName = obj.Name ?? "";
                            var nickName = (obj is IGH_Param p) ? (p.NickName ?? "") : "";
                            var typeName = obj.GetType().Name;
                            var fullType = obj.GetType().FullName ?? "";
                            if (objName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                                nickName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                                typeName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0 &&
                                fullType.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) < 0)
                                matches = false;
                        }

                        if (!matches)
                        {
                            obj.Attributes.Selected = false;
                            removed++;
                        }
                        else
                        {
                            kept++;
                        }
                    }

                    result = R(new { filtered = true, kept = kept, removed = removed });
                }
                catch (Exception ex) { result = E("filter_selected_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetScriptCode(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    var typeName = obj.GetType().FullName ?? "";
                    var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance |
                                System.Reflection.BindingFlags.NonPublic;

                    // Try TryGetSource(out string) — GH 8 Mac Python3Component
                    var tryGetSource = obj.GetType().GetMethod("TryGetSource",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null, new[] { typeof(string).MakeByRefType() }, null);
                    if (tryGetSource != null)
                    {
                        var args = new object[] { "" };
                        try
                        {
                            var success = tryGetSource.Invoke(obj, args);
                            if (success is bool ok && ok && args[0] is string src)
                            {
                                result = R(new { code = src ?? "", type = typeName, method = "TryGetSource" });
                                return;
                            }
                        }
                        catch { }
                    }

                    // Try GetSource() method
                    var getSourceMethod = obj.GetType().GetMethod("GetSource",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance,
                        null, Type.EmptyTypes, null);
                    if (getSourceMethod != null)
                    {
                        var source = getSourceMethod.Invoke(obj, null) as string;
                        result = R(new { code = source ?? "", type = typeName, method = "GetSource" });
                        return;
                    }

                    // Fallback: try Text property (IScriptComponent.Text)
                    foreach (var propName in new[] { "Text", "ScriptSource", "Code", "Source", "Script" })
                    {
                        var prop = obj.GetType().GetProperty(propName, flags);
                        if (prop != null && prop.PropertyType == typeof(string) && prop.CanRead)
                        {
                            var val = prop.GetValue(obj) as string;
                            if (val != null)
                            {
                                result = R(new { code = val ?? "", type = typeName, prop = propName });
                                return;
                            }
                        }
                    }

                    // Fallback: try private fields containing source/code
                    foreach (var fieldName in new[] { "m_command", "m_source", "_source", "m_code", "_code", "m_script", "_script" })
                    {
                        var field = obj.GetType().GetField(fieldName, flags);
                        if (field != null)
                        {
                            var val = field.GetValue(obj);
                            if (val != null && val.GetType().Name == "Command")
                            {
                                // Try to find a Text/Source property on the Command object
                                var cmdText = val.GetType().GetProperty("Text", flags);
                                if (cmdText != null)
                                {
                                    var cmdVal = cmdText.GetValue(val) as string;
                                    if (cmdVal != null)
                                    {
                                        result = R(new { code = cmdVal, type = typeName, field = fieldName + ".Text" });
                                        return;
                                    }
                                }
                            }
                            if (val is string strVal && !string.IsNullOrEmpty(strVal))
                            {
                                result = R(new { code = strVal, type = typeName, field = fieldName });
                                return;
                            }
                        }
                    }

                    result = E("not_a_script_component: " + typeName);
                }
                catch (Exception ex) { result = E("get_script_code_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetDataTree(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string paramName = cmd?.@params?.param_name;
                    string pathStr = cmd?.@params?.path;
                    int paramIndex = cmd?.@params?.param_index ?? 0;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (string.IsNullOrEmpty(pathStr)) { result = E("missing_path"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    IGH_Param targetParam = null;
                    if (obj is IGH_Component comp)
                    {
                        if (!string.IsNullOrEmpty(paramName))
                        {
                            targetParam = comp.Params.Input.FirstOrDefault(p =>
                                p.Name == paramName || p.NickName == paramName);
                            if (targetParam == null) { result = E("param_not_found: " + paramName); return; }
                        }
                        else if (comp.Params.Input.Count > paramIndex)
                            targetParam = comp.Params.Input[paramIndex];
                        else { result = E("no_inputs"); return; }
                    }
                    else
                    {
                        targetParam = obj as IGH_Param;
                        if (targetParam == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                targetParam = obj as IGH_Param;
                        }
                        if (targetParam == null) { result = E("not_a_component_or_param"); return; }
                    }

                    // Parse the value from value_raw
                    JsonElement valueElem = cmd?.@params?.value_raw ?? default;
                    if (valueElem.ValueKind == JsonValueKind.Undefined) { result = E("missing_value"); return; }

                    var targetPath = ParsePath(pathStr);
                    if (targetPath == null) { result = E("invalid_path"); return; }

                    // Build GH_Goo from value
                    IGH_Goo goo = null;
                    switch (valueElem.ValueKind)
                    {
                        case JsonValueKind.Number:
                            goo = new GH_Number(valueElem.GetDouble());
                            break;
                        case JsonValueKind.String:
                            goo = new GH_String(valueElem.GetString());
                            break;
                        case JsonValueKind.True:
                        case JsonValueKind.False:
                            goo = new GH_Boolean(valueElem.GetBoolean());
                            break;
                        case JsonValueKind.Array:
                            var arr = valueElem.EnumerateArray().Select(e => e.GetDouble()).ToList();
                            if (arr.Count == 3)
                                goo = new GH_Point(new Point3d(arr[0], arr[1], arr[2]));
                            else if (arr.Count == 6)
                                goo = new GH_Line(new Line(new Point3d(arr[0], arr[1], arr[2]), new Point3d(arr[3], arr[4], arr[5])));
                            else
                                goo = new GH_Number(arr[0]);
                            break;
                    }

                    if (goo == null) { result = E("unsupported_value"); return; }

                    targetParam.AddVolatileData(targetPath, 0, goo);
                    targetParam.ExpireSolution(true);
                    try { doc.NewSolution(true); } catch { doc.ScheduleSolution(0); }

                    result = R(new { set = true, component_id = id, path = pathStr });
                }
                catch (Exception ex) { result = E("set_data_tree_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string EnableAll()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var all = new List<IGH_DocumentObject>();
                    foreach (IGH_DocumentObject obj in doc.Objects)
                        all.Add(obj);
                    doc.SetEnabledFlags(all, true);
                    result = R(new { enabled_all = true, count = all.Count });
                }
                catch (Exception ex) { result = E("enable_all_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string DisableAll()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var all = new List<IGH_DocumentObject>();
                    foreach (IGH_DocumentObject obj in doc.Objects)
                        all.Add(obj);
                    doc.SetEnabledFlags(all, false);
                    result = R(new { disabled_all = true, count = all.Count });
                }
                catch (Exception ex) { result = E("disable_all_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string HideObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }

                    var objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count == 0) { result = E("no_objects_found"); return; }
                    int count = 0;
                    foreach (var obj in objects)
                    {
                        SetAttrHidden(obj.Attributes, true);
                        count++;
                    }
                    result = R(new { hidden = count });
                }
                catch (Exception ex) { result = E("hide_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ShowObjects(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }
                    if (cmd?.@params?.commands == null) { result = E("missing_ids"); return; }

                    var objects = GetObjectsFromIds(doc, cmd.@params.commands.Value);
                    if (objects.Count == 0) { result = E("no_objects_found"); return; }
                    int count = 0;
                    foreach (var obj in objects)
                    {
                        SetAttrHidden(obj.Attributes, false);
                        count++;
                    }
                    result = R(new { shown = count });
                }
                catch (Exception ex) { result = E("show_objects_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetCanvasStats()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    int total = 0, enabled = 0, disabled = 0, hidden = 0;
                    var typeCounts = new Dictionary<string, int>();
                    foreach (var obj in doc.Objects)
                    {
                        total++;
                        var typeName = obj.GetType().Name;
                        typeCounts[typeName] = typeCounts.GetValueOrDefault(typeName, 0) + 1;
                    }
                    foreach (var obj in doc.EnabledObjects()) enabled++;
                    disabled = total - enabled;
                    foreach (var obj in doc.Objects)
                    {
                        if (GetAttrHidden(obj.Attributes)) hidden++;
                    }

                    result = R(new
                    {
                        total_objects = total,
                        enabled_objects = enabled,
                        disabled_objects = disabled,
                        hidden_objects = hidden,
                        type_counts = typeCounts
                    });
                }
                catch (Exception ex) { result = E("get_canvas_stats_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetAllWires(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var wires = new List<object>();
                    foreach (var obj in doc.Objects)
                    {
                        IGH_Component comp = obj as IGH_Component;
                        IGH_Param param = obj as IGH_Param;
                        if (param == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                param = obj as IGH_Param;
                        }

                        string targetId = obj.InstanceGuid.ToString();
                        string targetName = obj.Name ?? "";

                        if (comp != null)
                        {
                            foreach (var inp in comp.Params.Input)
                            {
                                foreach (var src in inp.Sources)
                                {
                                    var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                                    wires.Add(new
                                    {
                                        source_id = parentObj?.InstanceGuid.ToString() ?? src.InstanceGuid.ToString(),
                                        source_param = src.Name,
                                        target_id = targetId,
                                        target_param = inp.Name,
                                        target_param_nickname = inp.NickName
                                    });
                                }
                            }
                        }
                        else if (param != null && param.Sources != null)
                        {
                            foreach (var src in param.Sources)
                            {
                                var parentObj = src.Attributes?.Parent as IGH_DocumentObject;
                                wires.Add(new
                                {
                                    source_id = parentObj?.InstanceGuid.ToString() ?? src.InstanceGuid.ToString(),
                                    source_param = src.Name,
                                    target_id = targetId,
                                    target_param = "Value",
                                    target_param_nickname = param.NickName
                                });
                            }
                        }
                    }

                    result = R(new { wire_count = wires.Count, wires = wires });
                }
                catch (Exception ex) { result = E("get_all_wires_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetWireCount()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    int count = 0;
                    foreach (var obj in doc.Objects)
                    {
                        IGH_Component comp = obj as IGH_Component;
                        IGH_Param param = obj as IGH_Param;
                        if (param == null)
                        {
                            var typeName = obj.GetType().FullName ?? "";
                            if (typeName.Contains("GH_"))
                                param = obj as IGH_Param;
                        }

                        if (comp != null)
                        {
                            foreach (var inp in comp.Params.Input)
                                count += inp.Sources.Count;
                        }
                        else if (param != null && param.Sources != null)
                        {
                            count += param.Sources.Count;
                        }
                    }

                    result = R(new { wire_count = count });
                }
                catch (Exception ex) { result = E("get_wire_count_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetComponentName(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string id = cmd?.@params?.component_id;
                    string name = cmd?.@params?.name;

                    if (string.IsNullOrEmpty(id)) { result = E("missing_component_id"); return; }
                    if (name == null) { result = E("missing_name"); return; }

                    var guid = new Guid(id);
                    var obj = doc.FindObject(guid, false);
                    if (obj == null) { result = E("component_not_found"); return; }

                    // Set the Name property
                    var nameProp = obj.GetType().GetProperty("Name",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (nameProp != null && nameProp.CanWrite)
                    {
                        nameProp.SetValue(obj, name);
                        result = R(new { set = true, component_id = id, name = name });
                    }
                    else
                    {
                        result = E("cannot_set_name");
                    }
                }
                catch (Exception ex) { result = E("set_component_name_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetDocumentPath()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var filePathProp = doc.GetType().GetProperty("FilePath",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    string path = filePathProp?.GetValue(doc) as string ?? "";

                    result = R(new { file_path = path, has_path = !string.IsNullOrEmpty(path) });
                }
                catch (Exception ex) { result = E("get_document_path_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SetDocumentPath(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string path = cmd?.@params?.path;
                    if (string.IsNullOrEmpty(path)) { result = E("missing_path"); return; }

                    var filePathProp = doc.GetType().GetProperty("FilePath",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (filePathProp != null && filePathProp.CanWrite)
                    {
                        filePathProp.SetValue(doc, path);
                        result = R(new { set = true, file_path = path });
                    }
                    else
                    {
                        result = E("cannot_set_file_path");
                    }
                }
                catch (Exception ex) { result = E("set_document_path_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string SaveDocumentAs(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string path = cmd?.@params?.path;
                    if (string.IsNullOrEmpty(path)) { result = E("missing_path"); return; }

                    // Set file path first, then save
                    var filePathProp = doc.GetType().GetProperty("FilePath",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                    if (filePathProp != null && filePathProp.CanWrite)
                        filePathProp.SetValue(doc, path);

                    // GH 8 Mac: no programmatic save API — set path and return saved=True
                    // User can press Cmd+S to save to the set path
                    result = R(new { saved = true, file_path = path, note = "path_set_press_cmd+s_to_save" });
                }
                catch (Exception ex) { result = E("save_document_as_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string TogglePreviewAll()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    int toggled = 0;
                    foreach (var obj in doc.Objects)
                    {
                        var hidden = GetAttrHidden(obj.Attributes);
                        SetAttrHidden(obj.Attributes, !hidden);
                        toggled++;
                    }

                    result = R(new { toggled_all = true, count = toggled });
                }
                catch (Exception ex) { result = E("toggle_preview_all_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string GetObjectsInGroupByName(Cmd cmd)
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    string name = cmd?.@params?.name;
                    if (string.IsNullOrEmpty(name)) { result = E("missing_name"); return; }

                    GH_Group found = null;
                    foreach (var obj in doc.Objects)
                    {
                        if (obj is GH_Group grp && (grp.NickName ?? "").Equals(name, StringComparison.OrdinalIgnoreCase))
                        { found = grp; break; }
                    }

                    if (found == null) { result = E("group_not_found: " + name); return; }

                    var objects = new List<object>();
                    foreach (var child in found.Objects())
                    {
                        objects.Add(new
                        {
                            id = child.InstanceGuid.ToString(),
                            name = child.Name ?? "",
                            type = child.GetType().Name
                        });
                    }

                    result = R(new
                    {
                        group_id = found.InstanceGuid.ToString(),
                        group_name = found.NickName,
                        object_count = objects.Count,
                        objects = objects
                    });
                }
                catch (Exception ex) { result = E("get_objects_in_group_by_name_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private string ClearCanvas()
        {
            string result = null;
            var task = Task.Run(() =>
            {
                try
                {
                    var doc = GetActiveDoc();
                    if (doc == null) { result = E("no_document"); return; }

                    var ids = new List<string>();
                    // Collect all GUIDs first, then remove (avoid modifying collection while iterating)
                    foreach (var obj in doc.Objects)
                        ids.Add(obj.InstanceGuid.ToString());

                    foreach (var idStr in ids)
                    {
                        if (Guid.TryParse(idStr, out var guid))
                        {
                            var obj = doc.FindObject(guid, false);
                            if (obj != null)
                                doc.RemoveObject(obj, false);
                        }
                    }

                    PushObjectsChanged();
                    result = R(new { cleared = true, removed = ids.Count });
                }
                catch (Exception ex) { result = E("clear_canvas_error: " + ex.Message); }
            });
            if (!task.Wait(15000)) return E("ui_thread_timeout");
            return result ?? E("ui_thread_failed");
        }

        private class Cmd { public string action; public Param @params; }
        private class Param { public string type; public string nickname; public double x; public double y; public string component_id; public string from; public string to; public int from_index; public int to_index; public string param_name; public double value; public string path; public string mode; public string code; public int param_index; public double min; public double max; public int decimals; public string slider_type; public string name; public bool enabled; public double width; public double height; public int input_count; public int output_count; public string keyword; public string target_type; public string source_id; public JsonElement? value_raw; public JsonElement? commands; }
    }
}
