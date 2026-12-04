"""核心文件归档引擎：安全移动、跨盘兼容、冲突处理、快捷方式保留、占用队列与一键撤销。"""

from __future__ import annotations

import errno
import os
import shutil
from dataclasses import dataclass, field
from pathlib import Path
from typing import Iterable, List, Optional

from desktag.classifier import should_ignore_entry
from desktag.database import Database
from desktag.models import ConflictPolicy, MoveMode, MoveRecord, TagRule
from desktag.shell_integration import create_shortcut

# Windows 常见文件被占用错误码：
# 32 = ERROR_SHARING_VIOLATION, 33 = ERROR_LOCK_VIOLATION, 5 = ERROR_ACCESS_DENIED
WINDOWS_LOCK_WINERRORS = {5, 32, 33}


@dataclass
class MoveResult:
    """单个文件或文件夹的归档结果。"""

    source_path: str
    ok: bool = False
    queued: bool = False
    skipped: bool = False
    message: str = ""
    record: Optional[MoveRecord] = None


@dataclass
class BatchMoveSummary:
    """批量归档结果汇总。"""

    succeeded: List[MoveResult] = field(default_factory=list)
    queued: List[MoveResult] = field(default_factory=list)
    skipped: List[MoveResult] = field(default_factory=list)
    failed: List[MoveResult] = field(default_factory=list)

    @property
    def total(self) -> int:
        return len(self.succeeded) + len(self.queued) + len(self.skipped) + len(self.failed)


def _is_subpath(child: Path, parent: Path) -> bool:
    """判断 child 是否等于 parent 或位于 parent 内部，避免将文件夹移入自身。"""
    try:
        child_res = child.resolve()
        parent_res = parent.resolve()
        return child_res == parent_res or parent_res in child_res.parents
    except OSError:
        return False


def _resolve_unique_dest(dest: Path, is_dir: bool) -> Path:
    """当目标路径已存在时，自动生成不冲突的新名称，如 报告 (1).docx。"""
    if not dest.exists():
        return dest
    parent = dest.parent
    stem = dest.name if is_dir else dest.stem
    suffix = "" if is_dir else dest.suffix
    index = 1
    while True:
        candidate = parent / f"{stem} ({index}){suffix}"
        if not candidate.exists():
            return candidate
        index += 1


def _is_lock_error(exc: BaseException) -> bool:
    """判断异常是否由目标/源文件被其他程序占用导致。"""
    if isinstance(exc, PermissionError):
        return True
    if isinstance(exc, OSError):
        winerr = getattr(exc, "winerror", None)
        if winerr in WINDOWS_LOCK_WINERRORS:
            return True
        if exc.errno in (errno.EACCES, errno.EBUSY, errno.EPERM):
            return True
    return False


class FileMover:
    """负责将桌面文件/文件夹按标签规则物理迁移到目标文件系统位置。"""

    def __init__(self, db: Database) -> None:
        self.db = db

    def move_item(self, source_path: str | Path, tag: TagRule, from_queue: bool = False) -> MoveResult:
        src = Path(source_path)
        src_str = os.path.normpath(str(src))

        if not src.exists():
            return MoveResult(source_path=src_str, skipped=True, message=f"源文件不存在：{src.name}")

        if should_ignore_entry(src.name, src):
            return MoveResult(source_path=src_str, skipped=True, message=f"已跳过系统或临时文件：{src.name}")

        target_dir = Path(os.path.normpath(tag.target_dir))
        try:
            target_dir.mkdir(parents=True, exist_ok=True)
        except OSError as exc:
            return MoveResult(source_path=src_str, message=f"无法创建目标目录 {target_dir}：{exc}")

        is_dir = src.is_dir()

        # 防止把文件夹移入自己或其子目录，导致递归损坏
        if is_dir and _is_subpath(target_dir, src):
            return MoveResult(
                source_path=src_str,
                skipped=True,
                message=f"不能将文件夹“{src.name}”移动到其自身内部",
            )

        # 如果文件已经在目标目录中，无需重复移动
        try:
            if src.parent.resolve() == target_dir.resolve():
                return MoveResult(
                    source_path=src_str,
                    skipped=True,
                    message=f"“{src.name}”已在目标目录中",
                )
        except OSError:
            pass

        dest = target_dir / src.name
        if dest.exists():
            if tag.conflict_policy == ConflictPolicy.SKIP:
                return MoveResult(
                    source_path=src_str,
                    skipped=True,
                    message=f"目标目录已存在“{src.name}”，已按策略跳过",
                )
            elif tag.conflict_policy == ConflictPolicy.RENAME:
                dest = _resolve_unique_dest(dest, is_dir=is_dir)
            elif tag.conflict_policy == ConflictPolicy.OVERWRITE:
                try:
                    if dest.is_dir():
                        shutil.rmtree(dest)
                    else:
                        dest.unlink()
                except OSError as exc:
                    if _is_lock_error(exc) and tag.id is not None:
                        self.db.upsert_pending_task(src_str, tag.id, tag.name, f"目标被占用：{exc}")
                        return MoveResult(
                            source_path=src_str,
                            queued=True,
                            message=f"目标“{dest.name}”被占用，已加入待迁移队列",
                        )
                    return MoveResult(source_path=src_str, message=f"覆盖目标失败：{exc}")

        # 执行物理移动（shutil.move 同盘走原子 rename，跨盘自动复制并删除源文件）
        try:
            final_dest_str = shutil.move(str(src), str(dest))
        except Exception as exc:
            if _is_lock_error(exc) and tag.id is not None:
                self.db.upsert_pending_task(src_str, tag.id, tag.name, str(exc))
                return MoveResult(
                    source_path=src_str,
                    queued=True,
                    message=f"“{src.name}”正在被其他程序使用，已加入待迁移队列，关闭后将自动移动",
                )
            return MoveResult(source_path=src_str, message=f"移动“{src.name}”失败：{exc}")

        final_dest = Path(final_dest_str)
        shortcut_str = ""
        if tag.move_mode == MoveMode.MOVE_AND_SHORTCUT:
            try:
                lnk_target = src.parent / f"{src.stem if not is_dir else src.name}.lnk"
                lnk_target = _resolve_unique_dest(lnk_target, is_dir=False)
                created = create_shortcut(final_dest, lnk_target)
                shortcut_str = str(created)
            except Exception:
                # 快捷方式创建失败不应回滚已完成的归档，仅保持空记录
                shortcut_str = ""

        record = self.db.add_move_record(
            MoveRecord(
                id=None,
                tag_id=tag.id,
                tag_name=tag.name,
                item_name=src.name,
                is_dir=is_dir,
                source_path=src_str,
                dest_path=os.path.normpath(str(final_dest)),
                shortcut_path=shortcut_str,
            )
        )
        prefix = "队列重试成功：" if from_queue else ""
        return MoveResult(
            source_path=src_str,
            ok=True,
            message=f"{prefix}已将“{src.name}”移动到 #{tag.name} ({final_dest.parent})",
            record=record,
        )

    def move_items(self, source_paths: Iterable[str | Path], tag: TagRule) -> BatchMoveSummary:
        summary = BatchMoveSummary()
        for path in source_paths:
            res = self.move_item(path, tag)
            if res.ok:
                summary.succeeded.append(res)
            elif res.queued:
                summary.queued.append(res)
            elif res.skipped:
                summary.skipped.append(res)
            else:
                summary.failed.append(res)
        return summary

    def undo_record(self, record_id: int) -> tuple[bool, str]:
        """将指定历史记录中的文件/文件夹退回原位置（通常为桌面）。"""
        record = self.db.get_move_record(record_id)
        if record is None:
            return False, "未找到对应的移动记录"
        if record.reverted:
            return False, "该记录已经撤销过了"

        dest = Path(record.dest_path)
        if not dest.exists():
            return False, f"目标文件已不存在，无法撤销：{dest}"

        orig = Path(record.source_path)
        orig.parent.mkdir(parents=True, exist_ok=True)

        # 若归档时在桌面留下了快捷方式，先移除该快捷方式再恢复原文件
        if record.shortcut_path:
            lnk = Path(record.shortcut_path)
            if lnk.exists():
                try:
                    lnk.unlink()
                except OSError:
                    pass

        restore_target = _resolve_unique_dest(orig, is_dir=record.is_dir)
        try:
            shutil.move(str(dest), str(restore_target))
        except Exception as exc:
            return False, f"撤销失败（文件可能正在被占用）：{exc}"

        self.db.mark_record_reverted(record_id)
        return True, f"已将“{record.item_name}”恢复到：{restore_target}"

    def undo_latest(self) -> tuple[bool, str]:
        """撤销最近一次未撤销的归档操作。"""
        latest = self.db.get_latest_undoable_record()
        if latest is None or latest.id is None:
            return False, "当前没有可撤销的归档记录"
        return self.undo_record(latest.id)

    def process_pending_tasks(self) -> List[MoveResult]:
        """重试待迁移队列中的任务（文件被释放后自动完成移动）。"""
        results: List[MoveResult] = []
        for task in self.db.list_pending_tasks():
            if task.id is None:
                continue
            src = Path(task.source_path)
            if not src.exists():
                self.db.remove_pending_task(task.id)
                continue

            tag = self.db.get_tag(task.tag_id)
            if tag is None:
                self.db.remove_pending_task(task.id)
                continue

            res = self.move_item(src, tag, from_queue=True)
            results.append(res)
            if res.ok or res.skipped:
                self.db.remove_pending_task(task.id)
        return results
