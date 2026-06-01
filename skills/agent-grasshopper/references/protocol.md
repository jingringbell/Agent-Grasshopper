# AgentGrasshopper JSON-RPC 协议

> 加载 `agent-grasshopper` skill 后，如需自定义客户端或调试协议，读本文。

## 协议总览

- **传输**：TCP，`127.0.0.1:18792`
- **格式**：JSON，UTF-8
- **终止符**：每个消息以 `\n`（LF）结束
- **连接模式**：
  - **短连接**：每个命令独立连接，收到响应后关闭
  - **长连接**：`subscribe` 命令保持连接，持续接收事件推送

## 命令格式

```json
{
  "action": "<command_name>",
  "params": { ... }
}
```

| 字段 | 必填 | 说明 |
|------|------|------|
| `action` | ✅ | 命令名（如 `add_component`） |
| `params` | ❌ | 命令参数（dict） |

## 响应格式

### 成功

```json
{
  "status": "ok",
  "result": <any>  // 命令特定的结果数据
}
```

`result` 字段因命令而异：
- 无返回值的命令 → `"result": null` 或 `"result": "ok"`
- 查询命令 → JSON 对象/数组
- 写命令 → 返回受影响对象的信息

### 失败

```json
{
  "status": "error",
  "message": "<error description>"
}
```

错误情况保留 `message` 字段供 Agent 决策重试。

## 事件推送（subscribe 模式）

建立 `subscribe` 连接后，服务器会持续推送：

```json
{"event": "objects_changed", "data": { ... }}
{"event": "solution_changed", "data": { ... }}
```

注意：事件消息**不含** `status` 字段（无成功/失败之分），而是 `event` 字段标识类型。

## batch 命令

`batch` 一次执行多个子命令：

### 请求

```json
{
  "action": "batch",
  "params": {
    "commands": [
      {"action": "add_component", "params": {"type": "Rectangle", "x": 200, "y": 600}},
      {"action": "add_component", "params": {"type": "Pipe", "x": 400, "y": 600}},
      {"action": "run_solution"}
    ]
  }
}
```

### 响应

```json
{
  "status": "ok",
  "result": {
    "succeeded_count": 3,
    "results": [
      {"status": "ok", "result": {"id": "abc-123"}},
      {"status": "ok", "result": {"id": "def-456"}},
      {"status": "ok", "result": null}
    ]
  }
}
```

### 遇错即停

如果中间某条命令失败，**立即停止**后续执行，并返回 `failed_at`：

```json
{
  "status": "ok",
  "result": {
    "succeeded_count": 1,
    "failed_at": 1,
    "results": [
      {"status": "ok", "result": {"id": "abc-123"}},
      {"status": "error", "message": "component not found"}
    ]
  }
}
```

## 数据类型约定

### 数值

JSON Number 通用。`set_param` 自动分派到 int / double。

### 字符串

JSON String，UTF-8。

### 布尔

JSON true / false。

### 几何

数组形式：

| 几何类型 | JSON 格式 | 示例 |
|----------|----------|------|
| Point | `[x, y, z]` | `[0, 0, 0]` |
| Vector | `[x, y, z]` | `[1, 0, 0]` |
| Colour (RGB) | `[r, g, b]` | `[255, 0, 0]` |
| Colour (RGBA) | `[a, r, g, b]` | `[255, 128, 64, 32]` |
| Line | `[x1,y1,z1, x2,y2,z2]` | `[0,0,0, 10,10,10]` |
| Plane | `{origin, x_axis, y_axis}` | 见命令实现 |

### ID

GUID 字符串（如 `"b45a29b1-4343-4035-989e-044e8580d9cf"`）。

## 消息边界

- **单条消息**用 `\n` 结束
- **批量**消息不含分隔符，每条用独立 `action` 字段
- **响应**总是单条 JSON + `\n`

## 完整握手示例

### Python 客户端（参考 `agent_grasshopper_client.py`）

```python
import json
import socket

def send(host="127.0.0.1", port=18792, action="", params=None, timeout=10):
    cmd = {"action": action}
    if params:
        cmd["params"] = params
    payload = json.dumps(cmd) + "\n"

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.settimeout(timeout)
    try:
        sock.connect((host, port))
        sock.sendall(payload.encode())
        data = sock.recv(65536).decode()
    finally:
        sock.close()

    resp = json.loads(data)
    return resp
```

### C# 服务端（参考 `AgentGrasshopperServer.cs`）

```csharp
using var listener = new TcpListener(IPAddress.Loopback, 18792);
listener.Start();

while (true) {
    using var client = await listener.AcceptTcpClientAsync();
    using var stream = client.GetStream();

    // 1. 读一行（直到 \n）
    var sb = new StringBuilder();
    int b;
    while ((b = stream.ReadByte()) != '\n' && b != -1) {
        sb.Append((char)b);
    }
    var json = sb.ToString();

    // 2. 解析
    var cmd = JsonSerializer.Deserialize<JsonElement>(json);
    var action = cmd.GetProperty("action").GetString();

    // 3. 派发
    var response = Dispatch(action, cmd);

    // 4. 写回
    var respJson = JsonSerializer.Serialize(response) + "\n";
    var bytes = Encoding.UTF8.GetBytes(respJson);
    await stream.WriteAsync(bytes);
}
```

## 性能特征

| 操作 | 延迟 |
|------|------|
| ping | <5ms |
| 简单命令（add_component） | ~10-30ms |
| 复杂命令（load_gh_file） | ~200-500ms |
| 批量 30 个命令 | <1s |

## 安全边界

- ✅ 仅监听 loopback（不对外暴露）
- ❌ 无身份认证（仅本地开发）
- ❌ 写操作无二次确认（Agent 需自负责任）
- ❌ 无消息加密（本地明文）
- ❌ 无速率限制

## 协议扩展

如需新增命令：

1. **服务端**：在 `AgentGrasshopperServer.cs` 的 `Dispatch` switch 中加 case
2. **Python 端**：在 `agent_grasshopper_client.py` 中加同名方法
3. **文档**：在 `references/commands.md` 中加一行
4. **测试**：在 `tests/test_commands.py` 中加测试

新增命令命名规范：
- 小写 + 下划线（`add_component` 不是 `addComponent`）
- 动宾结构（`get_canvas`, `set_param`, `run_solution`）
- 类别前缀（可选，如 `data_tree_*` 显式标识属于 DATA 类）

## 与通用 JSON-RPC 2.0 的差异

- 不使用 `jsonrpc` 字段
- 不使用 `id` 字段（短连接不维护会话）
- 不支持通知（除 subscribe 事件流外）
- 简化的错误码（仅 ok/error，无 code/data）
