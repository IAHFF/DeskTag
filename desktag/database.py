"""SQLite 本地持久化层：管理标签、移动历史、待迁移队列与用户配置。"""

from __future__ import annotations

import os
import sqlite3
from datetime import datetime
from pathlib import Path
from typing import List, Optional

from desktag.models import ConflictPolicy, MoveMode, MoveRecord, PendingTask, TagRule


def default_db_path() -> Path:
    """返回默认数据库路径（位于当前用户 AppData\\Local\\DeskTag）。"""
    local_app_data = os.environ.get("LOCALAPPDATA")
    if local_app_data:
        base = Path(local_app_data) / "DeskTag"
    else:
        base = Path.home() / ".desktag"
    base.mkdir(parents=True, exist_ok=True)
    return base / "desktag.db"


def _now_str() -> str:
    return datetime.now().strftime("%Y-%m-%d %H:%M:%S")


class Database:
    """轻量级 SQLite 封装，每次操作使用独立短连接以兼容多进程/右键唤起场景。"""

    def __init__(self, db_path: str | Path | None = None) -> None:
        self.db_path = Path(db_path) if db_path is not None else default_db_path()
        self.db_path.parent.mkdir(parents=True, exist_ok=True)
        self._init_schema()

    def _connect(self) -> sqlite3.Connection:
        conn = sqlite3.connect(str(self.db_path), timeout=5.0)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys = ON;")
        return conn

    def _init_schema(self) -> None:
        with self._connect() as conn:
            conn.executescript(
                """
                CREATE TABLE IF NOT EXISTS tags (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL UNIQUE,
                    target_dir TEXT NOT NULL,
                    color TEXT NOT NULL DEFAULT '#2563EB',
                    move_mode TEXT NOT NULL DEFAULT 'move',
                    conflict_policy TEXT NOT NULL DEFAULT 'rename',
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS move_history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    tag_id INTEGER,
                    tag_name TEXT NOT NULL,
                    item_name TEXT NOT NULL,
                    is_dir INTEGER NOT NULL DEFAULT 0,
                    source_path TEXT NOT NULL,
                    dest_path TEXT NOT NULL,
                    shortcut_path TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    reverted INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS pending_tasks (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    source_path TEXT NOT NULL UNIQUE,
                    tag_id INTEGER NOT NULL,
                    tag_name TEXT NOT NULL,
                    last_error TEXT NOT NULL DEFAULT '',
                    retry_count INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    FOREIGN KEY (tag_id) REFERENCES tags(id) ON DELETE CASCADE
                );

                CREATE TABLE IF NOT EXISTS settings (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """
            )

    # ---------- 标签 CRUD ----------

    def list_tags(self) -> List[TagRule]:
        with self._connect() as conn:
            rows = conn.execute(
                "SELECT * FROM tags ORDER BY sort_order ASC, id ASC"
            ).fetchall()
        return [self._row_to_tag(r) for r in rows]

    def get_tag(self, tag_id: int) -> Optional[TagRule]:
        with self._connect() as conn:
            row = conn.execute("SELECT * FROM tags WHERE id = ?", (tag_id,)).fetchone()
        return self._row_to_tag(row) if row else None

    def get_tag_by_name(self, name: str) -> Optional[TagRule]:
        with self._connect() as conn:
            row = conn.execute("SELECT * FROM tags WHERE name = ?", (name,)).fetchone()
        return self._row_to_tag(row) if row else None

    def add_tag(
        self,
        name: str,
        target_dir: str,
        color: str = "#2563EB",
        move_mode: MoveMode = MoveMode.MOVE,
        conflict_policy: ConflictPolicy = ConflictPolicy.RENAME,
    ) -> TagRule:
        clean_name = name.strip()
        clean_dir = os.path.normpath(target_dir.strip())
        if not clean_name:
            raise ValueError("标签名称不能为空")
        if not clean_dir:
            raise ValueError("目标路径不能为空")

        now = _now_str()
        with self._connect() as conn:
            max_order = conn.execute("SELECT COALESCE(MAX(sort_order), -1) FROM tags").fetchone()[0]
            cur = conn.execute(
                """
                INSERT INTO tags (name, target_dir, color, move_mode, conflict_policy, sort_order, created_at)
                VALUES (?, ?, ?, ?, ?, ?, ?)
                """,
                (clean_name, clean_dir, color, move_mode.value, conflict_policy.value, max_order + 1, now),
            )
            tag_id = cur.lastrowid
        return TagRule(
            id=tag_id,
            name=clean_name,
            target_dir=clean_dir,
            color=color,
            move_mode=move_mode,
            conflict_policy=conflict_policy,
            sort_order=max_order + 1,
            created_at=now,
        )

    def update_tag(self, tag: TagRule) -> None:
        if tag.id is None:
            raise ValueError("更新标签时缺少 tag.id")
        clean_name = tag.name.strip()
        clean_dir = os.path.normpath(tag.target_dir.strip())
        if not clean_name or not clean_dir:
            raise ValueError("标签名称和目标路径不能为空")

        with self._connect() as conn:
            conn.execute(
                """
                UPDATE tags
                SET name = ?, target_dir = ?, color = ?, move_mode = ?, conflict_policy = ?, sort_order = ?
                WHERE id = ?
                """,
                (
                    clean_name,
                    clean_dir,
                    tag.color,
                    tag.move_mode.value,
                    tag.conflict_policy.value,
                    tag.sort_order,
                    tag.id,
                ),
            )

    def delete_tag(self, tag_id: int) -> None:
        with self._connect() as conn:
            conn.execute("DELETE FROM tags WHERE id = ?", (tag_id,))

    def ensure_default_tags(self) -> None:
        """首次启动时提供 3 个开箱即用的示例标签，用户可随时修改路径或删除。"""
        if self.list_tags():
            return
        if self.get_setting("initialized_defaults") == "1":
            return

        docs_root = Path.home() / "Documents" / "DeskTag归档"
        presets = [
            ("工作文档", str(docs_root / "工作文档"), "#2563EB"),
            ("学习资料", str(docs_root / "学习资料"), "#059669"),
            ("临时暂存", str(docs_root / "临时暂存"), "#D97706"),
        ]
        for name, target_dir, color in presets:
            try:
                self.add_tag(name=name, target_dir=target_dir, color=color)
            except sqlite3.IntegrityError:
                pass
        self.set_setting("initialized_defaults", "1")

    # ---------- 移动历史 ----------

    def add_move_record(self, record: MoveRecord) -> MoveRecord:
        now = record.created_at or _now_str()
        with self._connect() as conn:
            cur = conn.execute(
                """
                INSERT INTO move_history
                    (tag_id, tag_name, item_name, is_dir, source_path, dest_path, shortcut_path, created_at, reverted)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (
                    record.tag_id,
                    record.tag_name,
                    record.item_name,
                    1 if record.is_dir else 0,
                    record.source_path,
                    record.dest_path,
                    record.shortcut_path,
                    now,
                    1 if record.reverted else 0,
                ),
            )
            record.id = cur.lastrowid
            record.created_at = now
        return record

    def list_move_history(self, limit: int = 200) -> List[MoveRecord]:
        with self._connect() as conn:
            rows = conn.execute(
                "SELECT * FROM move_history ORDER BY id DESC LIMIT ?", (limit,)
            ).fetchall()
        return [self._row_to_record(r) for r in rows]

    def get_move_record(self, record_id: int) -> Optional[MoveRecord]:
        with self._connect() as conn:
            row = conn.execute("SELECT * FROM move_history WHERE id = ?", (record_id,)).fetchone()
        return self._row_to_record(row) if row else None

    def get_latest_undoable_record(self) -> Optional[MoveRecord]:
        with self._connect() as conn:
            row = conn.execute(
                "SELECT * FROM move_history WHERE reverted = 0 ORDER BY id DESC LIMIT 1"
            ).fetchone()
        return self._row_to_record(row) if row else None

    def mark_record_reverted(self, record_id: int) -> None:
        with self._connect() as conn:
            conn.execute("UPDATE move_history SET reverted = 1 WHERE id = ?", (record_id,))

    # ---------- 待迁移队列（处理文件占用） ----------

    def upsert_pending_task(self, source_path: str, tag_id: int, tag_name: str, error: str) -> None:
        norm_path = os.path.normpath(source_path)
        now = _now_str()
        with self._connect() as conn:
            existing = conn.execute(
                "SELECT id, retry_count FROM pending_tasks WHERE source_path = ?", (norm_path,)
            ).fetchone()
            if existing:
                conn.execute(
                    """
                    UPDATE pending_tasks
                    SET tag_id = ?, tag_name = ?, last_error = ?, retry_count = ?
                    WHERE id = ?
                    """,
                    (tag_id, tag_name, error, existing["retry_count"] + 1, existing["id"]),
                )
            else:
                conn.execute(
                    """
                    INSERT INTO pending_tasks (source_path, tag_id, tag_name, last_error, retry_count, created_at)
                    VALUES (?, ?, ?, ?, 0, ?)
                    """,
                    (norm_path, tag_id, tag_name, error, now),
                )

    def list_pending_tasks(self) -> List[PendingTask]:
        with self._connect() as conn:
            rows = conn.execute("SELECT * FROM pending_tasks ORDER BY id ASC").fetchall()
        return [
            PendingTask(
                id=r["id"],
                source_path=r["source_path"],
                tag_id=r["tag_id"],
                tag_name=r["tag_name"],
                last_error=r["last_error"],
                retry_count=r["retry_count"],
                created_at=r["created_at"],
            )
            for r in rows
        ]

    def remove_pending_task(self, task_id: int) -> None:
        with self._connect() as conn:
            conn.execute("DELETE FROM pending_tasks WHERE id = ?", (task_id,))

    # ---------- 键值配置 ----------

    def get_setting(self, key: str, default: str = "") -> str:
        with self._connect() as conn:
            row = conn.execute("SELECT value FROM settings WHERE key = ?", (key,)).fetchone()
        return row["value"] if row else default

    def set_setting(self, key: str, value: str) -> None:
        with self._connect() as conn:
            conn.execute(
                """
                INSERT INTO settings (key, value) VALUES (?, ?)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """,
                (key, value),
            )

    @staticmethod
    def _row_to_tag(row: sqlite3.Row) -> TagRule:
        return TagRule(
            id=row["id"],
            name=row["name"],
            target_dir=row["target_dir"],
            color=row["color"],
            move_mode=MoveMode(row["move_mode"]),
            conflict_policy=ConflictPolicy(row["conflict_policy"]),
            sort_order=row["sort_order"],
            created_at=row["created_at"],
        )

    @staticmethod
    def _row_to_record(row: sqlite3.Row) -> MoveRecord:
        return MoveRecord(
            id=row["id"],
            tag_id=row["tag_id"],
            tag_name=row["tag_name"],
            item_name=row["item_name"],
            is_dir=bool(row["is_dir"]),
            source_path=row["source_path"],
            dest_path=row["dest_path"],
            shortcut_path=row["shortcut_path"],
            created_at=row["created_at"],
            reverted=bool(row["reverted"]),
        )
