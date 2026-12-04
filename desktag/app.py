"""DeskTag 应用启动入口：支持主窗口模式与 Windows 右键菜单快速打标模式。"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path
from typing import List, Optional

from PySide6.QtWidgets import QApplication

from desktag import __app_name__
from desktag.database import Database
from desktag.mover import FileMover
from desktag.ui.main_window import MainWindow, build_app_icon
from desktag.ui.quick_tag_dialog import QuickTagDialog
from desktag.ui.styles import APP_QSS


def parse_args(argv: Optional[List[str]] = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(prog=__app_name__, description="Windows 桌面标签分类与归档工具")
    parser.add_argument(
        "--tag-files",
        nargs="+",
        metavar="PATH",
        help="快速贴标签模式：对指定文件或文件夹弹出标签选择框并立即移动到对应目录",
    )
    parser.add_argument(
        "--db",
        default=None,
        help="指定 SQLite 数据库路径（可选，默认保存在 AppData\\Local\\DeskTag）",
    )
    return parser.parse_args(argv)


def run_app(argv: Optional[List[str]] = None) -> int:
    args = parse_args(argv)

    app = QApplication(sys.argv)
    app.setApplicationName(__app_name__)
    app.setWindowIcon(build_app_icon())
    app.setStyleSheet(APP_QSS)

    db = Database(args.db)
    db.ensure_default_tags()
    mover = FileMover(db)

    # 右键菜单唤起模式：仅弹出极简快速打标弹窗，选完即走
    if args.tag_files:
        valid_paths = [str(Path(p)) for p in args.tag_files if Path(p).exists()]
        if not valid_paths:
            return 0
        dlg = QuickTagDialog(db, mover, valid_paths)
        dlg.exec()
        return 0

    app.setQuitOnLastWindowClosed(False)
    window = MainWindow(db, mover)
    window.show()
    return app.exec()
