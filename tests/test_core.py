"""DeskTag 核心引擎自动化测试：分类器、数据库、安全移动、快捷方式、占用队列与一键撤销。"""

from __future__ import annotations

from pathlib import Path
from unittest.mock import patch

import pytest

from desktag.classifier import scan_desktop, should_ignore_entry
from desktag.database import Database
from desktag.models import ConflictPolicy, FileCategory, MoveMode
from desktag.mover import FileMover


@pytest.fixture
def env(tmp_path: Path):
    desktop = tmp_path / "Desktop"
    desktop.mkdir()
    archive_root = tmp_path / "Archive"
    archive_root.mkdir()
    db = Database(tmp_path / "test.db")
    mover = FileMover(db)
    return desktop, archive_root, db, mover


def test_classifier_scans_and_ignores_temp_files(env):
    desktop, _, _, _ = env
    (desktop / "报告.docx").write_text("hello", encoding="utf-8")
    (desktop / "照片.png").write_bytes(b"png")
    (desktop / "项目文件夹").mkdir()
    (desktop / "desktop.ini").write_text("sys", encoding="utf-8")
    (desktop / "downloading.crdownload").write_text("tmp", encoding="utf-8")
    (desktop / "~$报告.docx").write_text("lock", encoding="utf-8")

    items = scan_desktop(desktop)
    names = [i.name for i in items]
    assert "项目文件夹" in names
    assert "报告.docx" in names
    assert "照片.png" in names
    assert "desktop.ini" not in names
    assert "downloading.crdownload" not in names
    assert "~$报告.docx" not in names

    by_name = {i.name: i for i in items}
    assert by_name["项目文件夹"].category == FileCategory.FOLDER
    assert by_name["报告.docx"].category == FileCategory.DOCUMENT
    assert by_name["照片.png"].category == FileCategory.IMAGE
    assert should_ignore_entry("Thumbs.db")


def test_move_file_and_folder_then_undo(env):
    desktop, archive_root, db, mover = env
    target_dir = archive_root / "Work"
    tag = db.add_tag("工作", str(target_dir))

    # 1. 移动文件
    src_file = desktop / "周报.txt"
    src_file.write_text("weekly report", encoding="utf-8")
    res = mover.move_item(src_file, tag)
    assert res.ok
    assert not src_file.exists()
    assert (target_dir / "周报.txt").read_text(encoding="utf-8") == "weekly report"

    # 2. 移动文件夹（含子文件）
    src_folder = desktop / "需求资料"
    src_folder.mkdir()
    (src_folder / "spec.md").write_text("# spec", encoding="utf-8")
    res_dir = mover.move_item(src_folder, tag)
    assert res_dir.ok
    assert not src_folder.exists()
    assert (target_dir / "需求资料" / "spec.md").exists()

    # 3. 连续一键撤销，文件夹和文件均应回到桌面
    ok1, _ = mover.undo_latest()
    assert ok1
    assert (desktop / "需求资料" / "spec.md").exists()
    assert not (target_dir / "需求资料").exists()

    ok2, _ = mover.undo_latest()
    assert ok2
    assert (desktop / "周报.txt").read_text(encoding="utf-8") == "weekly report"
    assert not (target_dir / "周报.txt").exists()


def test_conflict_policies_rename_and_skip(env):
    desktop, archive_root, db, mover = env
    target_dir = archive_root / "Docs"
    target_dir.mkdir()
    (target_dir / "dup.txt").write_text("old", encoding="utf-8")

    # RENAME 策略自动生成 dup (1).txt
    tag_rename = db.add_tag("自动重命名", str(target_dir), conflict_policy=ConflictPolicy.RENAME)
    f1 = desktop / "dup.txt"
    f1.write_text("new1", encoding="utf-8")
    r1 = mover.move_item(f1, tag_rename)
    assert r1.ok
    assert (target_dir / "dup (1).txt").read_text(encoding="utf-8") == "new1"

    # SKIP 策略跳过不移动
    tag_skip = db.add_tag("跳过冲突", str(target_dir), conflict_policy=ConflictPolicy.SKIP)
    f2 = desktop / "dup.txt"
    f2.write_text("new2", encoding="utf-8")
    r2 = mover.move_item(f2, tag_skip)
    assert r2.skipped
    assert f2.exists()


def test_prevent_moving_folder_into_itself(env):
    desktop, _, db, mover = env
    folder = desktop / "Project"
    folder.mkdir()
    sub = folder / "Sub"
    tag = db.add_tag("子目录", str(sub))

    res = mover.move_item(folder, tag)
    assert res.skipped
    assert folder.exists()


def test_move_with_shortcut_and_undo_cleans_shortcut(env):
    desktop, archive_root, db, mover = env
    target_dir = archive_root / "Pinned"
    tag = db.add_tag("常用", str(target_dir), move_mode=MoveMode.MOVE_AND_SHORTCUT)

    src_file = desktop / "合同.txt"
    src_file.write_text("contract", encoding="utf-8")
    res = mover.move_item(src_file, tag)
    assert res.ok
    assert res.record is not None
    assert (target_dir / "合同.txt").exists()
    assert res.record.shortcut_path
    assert Path(res.record.shortcut_path).exists()

    # 撤销后应自动清理桌面上的快捷方式并恢复原文件
    ok, _ = mover.undo_record(res.record.id)
    assert ok
    assert src_file.exists()
    assert not Path(res.record.shortcut_path).exists()


def test_locked_file_enters_pending_queue_and_retries(env):
    desktop, archive_root, db, mover = env
    target_dir = archive_root / "Finance"
    tag = db.add_tag("财务", str(target_dir))

    src_file = desktop / "报销单.xlsx"
    src_file.write_text("locked", encoding="utf-8")

    # 模拟文件被 Excel 占用抛出 PermissionError
    with patch("desktag.mover.shutil.move", side_effect=PermissionError("being used")):
        res = mover.move_item(src_file, tag)
    assert res.queued
    assert len(db.list_pending_tasks()) == 1

    # 模拟占用释放后后台队列自动重试成功
    results = mover.process_pending_tasks()
    assert len(results) == 1
    assert results[0].ok
    assert not db.list_pending_tasks()
    assert (target_dir / "报销单.xlsx").exists()
