#!/usr/bin/env python3
"""session-state.md 读写助手。

为 agent 提供一个轻量的 session 状态持久化层。
不依赖外部包，文件锁用 fcntl（仅 Unix/Mac）。

使用：
    from session_helper import SessionState

    s = SessionState("/path/to/session-state.md")
    s.append("【2026-06-01】做了 X")
    s.tasks.add("新任务", priority="high")
    s.tasks.complete("新任务")
    s.save()
"""
from __future__ import annotations

import fcntl
import re
from dataclasses import dataclass, field
from datetime import datetime
from pathlib import Path
from typing import Optional


@dataclass
class TaskList:
    """管理 markdown 中的 `- [ ]` / `- [x]` 任务列表。"""

    pending: list[str] = field(default_factory=list)
    done: list[str] = field(default_factory=list)

    def add(self, text: str, priority: str = "medium") -> None:
        prefix = {"high": "🔥", "medium": "•", "low": "·"}.get(priority, "•")
        self.pending.append(f"- [ ] {prefix} {text}")

    def complete(self, text_substr: str) -> bool:
        """标记第一个包含 text_substr 的 pending 任务为完成。"""
        for i, t in enumerate(self.pending):
            if text_substr in t:
                completed = t.replace("- [ ]", "- [x]")
                self.pending.pop(i)
                self.done.append(completed)
                return True
        return False

    def to_markdown(self) -> str:
        lines = []
        lines.extend(self.done)
        lines.extend(self.pending)
        return "\n".join(lines)


class SessionState:
    """session-state.md 读写助手（轻量，仅追加/标记完成）。"""

    SECTION_RE = re.compile(r"^(#{1,6})\s+(.+?)\s*$", re.MULTILINE)

    def __init__(self, path: str | Path):
        self.path = Path(path)
        self._lock_handle = None
        self._added_notes: list[str] = []
        self.tasks = TaskList()

    def __enter__(self) -> "SessionState":
        self._lock_handle = open(self.path, "a+", encoding="utf-8")
        fcntl.flock(self._lock_handle.fileno(), fcntl.LOCK_EX)
        return self

    def __exit__(self, exc_type, exc_val, exc_tb) -> None:
        self.save()
        if self._lock_handle:
            fcntl.flock(self._lock_handle.fileno(), fcntl.LOCK_UN)
            self._lock_handle.close()

    def append(self, note: str) -> None:
        """记录一条笔记（带时间戳，保存时统一写入）。"""
        ts = datetime.now().strftime("%Y-%m-%d %H:%M")
        self._added_notes.append(f"\n### {ts}\n\n{note}\n")

    def save(self) -> None:
        """把所有暂存的笔记和任务追加到文件末尾。"""
        if not self.path.parent.exists():
            self.path.parent.mkdir(parents=True, exist_ok=True)
        with open(self.path, "a", encoding="utf-8") as f:
            if self._added_notes:
                f.write("\n---\n")
                f.write("".join(self._added_notes))
                self._added_notes.clear()
            task_md = self.tasks.to_markdown()
            if task_md:
                f.write("\n" + task_md + "\n")
                self.tasks.pending.clear()
                self.tasks.done.clear()

    @staticmethod
    def quick_log(path: str | Path, note: str) -> None:
        """便捷函数：加锁 → 追加 → 解锁。"""
        with SessionState(path) as s:
            s.append(note)


if __name__ == "__main__":
    import sys
    if len(sys.argv) < 3:
        print("Usage: session_helper.py <path> <note>")
        sys.exit(1)
    SessionState.quick_log(sys.argv[1], sys.argv[2])
