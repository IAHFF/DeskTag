"""DeskTag 主窗口：桌面分类浏览器、标签管理、拖拽归档、撤销历史、占用队列与系统托盘。"""

from __future__ import annotations

import sqlite3
from datetime import datetime
from pathlib import Path
from typing import List, Optional

from PySide6.QtCore import QFileSystemWatcher, QMimeData, Qt, QTimer, QUrl
from PySide6.QtGui import QAction, QCloseEvent, QColor, QDrag, QIcon, QKeySequence, QPainter, QPixmap, QShortcut
from PySide6.QtWidgets import (
    QAbstractItemView,
    QApplication,
    QCheckBox,
    QFrame,
    QHBoxLayout,
    QHeaderView,
    QLabel,
    QLineEdit,
    QMainWindow,
    QMenu,
    QMessageBox,
    QPushButton,
    QScrollArea,
    QSplitter,
    QSystemTrayIcon,
    QTableWidget,
    QTableWidgetItem,
    QTabWidget,
    QVBoxLayout,
    QWidget,
)

from desktag import __app_name__, __version__
from desktag.classifier import format_size, scan_desktop
from desktag.database import Database
from desktag.models import DesktopItem, FileCategory, MoveMode, TagRule
from desktag.mover import BatchMoveSummary, FileMover
from desktag.shell_integration import (
    get_desktop_dir,
    is_context_menu_registered,
    open_in_explorer,
    register_context_menu,
    unregister_context_menu,
)
from desktag.ui.drop_bar import FloatingDropBar, TagDropCard
from desktag.ui.quick_tag_dialog import QuickTagDialog
from desktag.ui.tag_dialog import TagDialog


def build_app_icon() -> QIcon:
    """动态绘制简洁的 DeskTag 蓝底白签应用图标，无需外部图标资源。"""
    pixmap = QPixmap(64, 64)
    pixmap.fill(Qt.GlobalColor.transparent)
    painter = QPainter(pixmap)
    painter.setRenderHint(QPainter.RenderHint.Antialiasing)
    painter.setBrush(QColor("#2563EB"))
    painter.setPen(Qt.PenStyle.NoPen)
    painter.drawRoundedRect(4, 4, 56, 56, 14, 14)

    painter.setBrush(QColor("#FFFFFF"))
    painter.drawRoundedRect(15, 18, 34, 28, 6, 6)
    painter.setBrush(QColor("#2563EB"))
    painter.drawEllipse(21, 27, 8, 8)
    painter.end()
    return QIcon(pixmap)


class DraggableDesktopTable(QTableWidget):
    """支持将选中的桌面文件/文件夹直接拖放到左侧标签卡片的表格控件。"""

    def __init__(self, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self.setDragEnabled(True)
        self.setDragDropMode(QAbstractItemView.DragDropMode.DragOnly)

    def startDrag(self, supportedActions) -> None:  # type: ignore[override]
        rows = sorted({idx.row() for idx in self.selectionModel().selectedRows()})
        urls: List[QUrl] = []
        for row in rows:
            item = self.item(row, 0)
            if item is not None:
                path = item.data(Qt.ItemDataRole.UserRole)
                if path:
                    urls.append(QUrl.fromLocalFile(path))
        if not urls:
            return
        mime = QMimeData()
        mime.setUrls(urls)
        drag = QDrag(self)
        drag.setMimeData(mime)
        drag.exec(Qt.DropAction.MoveAction)


class MainWindow(QMainWindow):
    """DeskTag 主界面窗口。"""

    def __init__(self, db: Database, mover: FileMover, desktop_dir: Optional[Path] = None) -> None:
        super().__init__()
        self.db = db
        self.mover = mover
        self.desktop_dir = desktop_dir or get_desktop_dir()
        self._desktop_items: List[DesktopItem] = []
        self._current_category: FileCategory = FileCategory.ALL
        self._category_buttons: dict[FileCategory, QPushButton] = {}
        self._really_quit = False

        self.setWindowTitle(f"{__app_name__} v{__version__} - Windows 桌面标签分类与归档")
        self.setWindowIcon(build_app_icon())
        self.resize(1120, 700)
        self.setMinimumSize(900, 580)

        self.drop_bar = FloatingDropBar()
        self.drop_bar.files_dropped.connect(self._on_files_dropped_to_tag)
        self.drop_bar.open_main_requested.connect(self.show_and_activate)

        self._build_ui()
        self._init_tray()
        self._init_watchers_and_timers()
        self._init_shortcuts()

        self.refresh_all()

        if self.db.get_setting("show_drop_bar", "1") == "1":
            self.drop_bar.show()

    # ---------- 界面构建 ----------

    def _build_ui(self) -> None:
        splitter = QSplitter(Qt.Orientation.Horizontal)
        splitter.setHandleWidth(1)

        # 左侧：标签管理侧边栏
        sidebar = QFrame()
        sidebar.setObjectName("Sidebar")
        sidebar.setMinimumWidth(250)
        sidebar.setMaximumWidth(320)
        side_layout = QVBoxLayout(sidebar)
        side_layout.setContentsMargins(14, 16, 14, 14)
        side_layout.setSpacing(10)

        brand_row = QHBoxLayout()
        brand_lbl = QLabel("DeskTag 标签")
        brand_lbl.setObjectName("TitleLabel")
        brand_row.addWidget(brand_lbl, 1)
        side_layout.addLayout(brand_row)

        sub_lbl = QLabel("拖入文件到任意标签，即刻移动到对应目录")
        sub_lbl.setObjectName("MutedLabel")
        sub_lbl.setWordWrap(True)
        side_layout.addWidget(sub_lbl)

        add_tag_btn = QPushButton("+ 新建标签")
        add_tag_btn.setObjectName("PrimaryButton")
        add_tag_btn.clicked.connect(self._on_add_tag)
        side_layout.addWidget(add_tag_btn)

        self.tag_scroll = QScrollArea()
        self.tag_scroll.setWidgetResizable(True)
        self.tag_scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.tag_container = QWidget()
        self.tag_container.setStyleSheet("background: transparent;")
        self.tag_layout = QVBoxLayout(self.tag_container)
        self.tag_layout.setContentsMargins(0, 4, 0, 4)
        self.tag_layout.setSpacing(8)
        self.tag_scroll.setWidget(self.tag_container)
        side_layout.addWidget(self.tag_scroll, 1)

        toggle_bar_btn = QPushButton("显示 / 隐藏桌面悬浮拖拽栏")
        toggle_bar_btn.clicked.connect(self._toggle_drop_bar)
        side_layout.addWidget(toggle_bar_btn)

        splitter.addWidget(sidebar)

        # 右侧：多标签页主工作区
        right_panel = QWidget()
        right_layout = QVBoxLayout(right_panel)
        right_layout.setContentsMargins(16, 14, 16, 12)
        right_layout.setSpacing(10)

        self.tabs = QTabWidget()
        self.tabs.addTab(self._build_desktop_tab(), "桌面收件箱")
        self.tabs.addTab(self._build_history_tab(), "归档历史与撤销")
        self.tabs.addTab(self._build_pending_tab(), "待迁移队列")
        self.tabs.addTab(self._build_settings_tab(), "系统集成与设置")
        right_layout.addWidget(self.tabs, 1)

        splitter.addWidget(right_panel)
        splitter.setSizes([270, 850])
        self.setCentralWidget(splitter)

        self.statusBar().showMessage(f"正在监测桌面：{self.desktop_dir}")

    def _build_desktop_tab(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(0, 10, 0, 0)
        layout.setSpacing(10)

        # 顶栏：搜索 + 刷新 + 快速贴标签
        top_row = QHBoxLayout()
        top_row.setSpacing(8)
        self.search_edit = QLineEdit()
        self.search_edit.setPlaceholderText("搜索桌面文件或文件夹...")
        self.search_edit.textChanged.connect(self._render_desktop_table)
        top_row.addWidget(self.search_edit, 1)

        quick_tag_btn = QPushButton("为选中项贴标签 (Ctrl+T)")
        quick_tag_btn.setObjectName("PrimaryButton")
        quick_tag_btn.clicked.connect(self._on_quick_tag_selected)
        top_row.addWidget(quick_tag_btn)

        undo_btn = QPushButton("撤销上次移动 (Ctrl+Z)")
        undo_btn.clicked.connect(self._on_undo_latest)
        top_row.addWidget(undo_btn)

        refresh_btn = QPushButton("刷新")
        refresh_btn.clicked.connect(self.refresh_desktop)
        top_row.addWidget(refresh_btn)
        layout.addLayout(top_row)

        # 分类胶囊筛选条
        cat_row = QHBoxLayout()
        cat_row.setSpacing(6)
        for cat in FileCategory:
            btn = QPushButton(cat.value)
            btn.setProperty("pill", True)
            btn.setProperty("checked", cat == FileCategory.ALL)
            btn.setCursor(Qt.CursorShape.PointingHandCursor)
            btn.clicked.connect(lambda _=False, c=cat: self._select_category(c))
            self._category_buttons[cat] = btn
            cat_row.addWidget(btn)
        cat_row.addStretch()
        layout.addLayout(cat_row)

        # 桌面文件列表
        self.desktop_table = DraggableDesktopTable()
        self.desktop_table.setColumnCount(4)
        self.desktop_table.setHorizontalHeaderLabels(["名称", "分类", "大小", "修改时间"])
        self.desktop_table.setSelectionBehavior(QAbstractItemView.SelectionBehavior.SelectRows)
        self.desktop_table.setSelectionMode(QAbstractItemView.SelectionMode.ExtendedSelection)
        self.desktop_table.setEditTriggers(QAbstractItemView.EditTrigger.NoEditTriggers)
        self.desktop_table.setAlternatingRowColors(True)
        self.desktop_table.verticalHeader().setVisible(False)
        self.desktop_table.setContextMenuPolicy(Qt.ContextMenuPolicy.CustomContextMenu)
        self.desktop_table.customContextMenuRequested.connect(self._on_desktop_table_context_menu)
        self.desktop_table.itemDoubleClicked.connect(self._on_desktop_item_double_clicked)

        header = self.desktop_table.horizontalHeader()
        header.setSectionResizeMode(0, QHeaderView.ResizeMode.Stretch)
        header.setSectionResizeMode(1, QHeaderView.ResizeMode.ResizeToContents)
        header.setSectionResizeMode(2, QHeaderView.ResizeMode.ResizeToContents)
        header.setSectionResizeMode(3, QHeaderView.ResizeMode.ResizeToContents)
        layout.addWidget(self.desktop_table, 1)

        hint = QLabel("提示：默认允许任意文件和文件夹放入桌面。选中下方条目后，可拖拽到左侧标签、右键选标签或按 Ctrl+T 立即移动归档。")
        hint.setObjectName("MutedLabel")
        layout.addWidget(hint)
        return page

    def _build_history_tab(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(0, 10, 0, 0)
        layout.setSpacing(10)

        bar = QHBoxLayout()
        lbl = QLabel("记录所有已归档的文件与文件夹，支持随时一键退回桌面原位置。")
        lbl.setObjectName("MutedLabel")
        bar.addWidget(lbl, 1)
        undo_btn = QPushButton("撤销最近一次归档")
        undo_btn.setObjectName("PrimaryButton")
        undo_btn.clicked.connect(self._on_undo_latest)
        bar.addWidget(undo_btn)
        layout.addLayout(bar)

        self.history_table = QTableWidget()
        self.history_table.setColumnCount(6)
        self.history_table.setHorizontalHeaderLabels(["时间", "文件/文件夹", "标签", "目标路径", "状态", "操作"])
        self.history_table.setSelectionBehavior(QAbstractItemView.SelectionBehavior.SelectRows)
        self.history_table.setEditTriggers(QAbstractItemView.EditTrigger.NoEditTriggers)
        self.history_table.setAlternatingRowColors(True)
        self.history_table.verticalHeader().setVisible(False)
        h = self.history_table.horizontalHeader()
        h.setSectionResizeMode(0, QHeaderView.ResizeMode.ResizeToContents)
        h.setSectionResizeMode(1, QHeaderView.ResizeMode.ResizeToContents)
        h.setSectionResizeMode(2, QHeaderView.ResizeMode.ResizeToContents)
        h.setSectionResizeMode(3, QHeaderView.ResizeMode.Stretch)
        h.setSectionResizeMode(4, QHeaderView.ResizeMode.ResizeToContents)
        h.setSectionResizeMode(5, QHeaderView.ResizeMode.ResizeToContents)
        layout.addWidget(self.history_table, 1)
        return page

    def _build_pending_tab(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(0, 10, 0, 0)
        layout.setSpacing(10)

        bar = QHBoxLayout()
        lbl = QLabel("若文件正被 Word/Excel 等程序占用，将暂存于此队列；软件每 5 秒自动重试，关闭程序后自动完成归档。")
        lbl.setObjectName("MutedLabel")
        bar.addWidget(lbl, 1)
        retry_btn = QPushButton("立即重试全部")
        retry_btn.setObjectName("PrimaryButton")
        retry_btn.clicked.connect(self._retry_pending_tasks)
        bar.addWidget(retry_btn)
        layout.addLayout(bar)

        self.pending_table = QTableWidget()
        self.pending_table.setColumnCount(5)
        self.pending_table.setHorizontalHeaderLabels(["源路径", "目标标签", "重试次数", "最近原因", "操作"])
        self.pending_table.setEditTriggers(QAbstractItemView.EditTrigger.NoEditTriggers)
        self.pending_table.verticalHeader().setVisible(False)
        h = self.pending_table.horizontalHeader()
        h.setSectionResizeMode(0, QHeaderView.ResizeMode.Stretch)
        h.setSectionResizeMode(1, QHeaderView.ResizeMode.ResizeToContents)
        h.setSectionResizeMode(2, QHeaderView.ResizeMode.ResizeToContents)
        h.setSectionResizeMode(3, QHeaderView.ResizeMode.Stretch)
        h.setSectionResizeMode(4, QHeaderView.ResizeMode.ResizeToContents)
        layout.addWidget(self.pending_table, 1)
        return page

    def _build_settings_tab(self) -> QWidget:
        page = QWidget()
        layout = QVBoxLayout(page)
        layout.setContentsMargins(0, 10, 0, 0)
        layout.setSpacing(14)

        # 卡片 1：Windows 右键菜单集成
        card1 = QFrame()
        card1.setObjectName("Card")
        c1 = QVBoxLayout(card1)
        c1.setContentsMargins(16, 14, 16, 14)
        c1.setSpacing(8)
        t1 = QLabel("Windows 右键菜单集成（无需管理员权限）")
        t1.setObjectName("SectionLabel")
        c1.addWidget(t1)
        d1 = QLabel("注册后，在桌面或任意文件夹中右键点击文件/文件夹，可直接选择“DeskTag：贴标签并归档...”。")
        d1.setObjectName("MutedLabel")
        d1.setWordWrap(True)
        c1.addWidget(d1)

        btn_row = QHBoxLayout()
        self.ctx_status_lbl = QLabel("")
        btn_row.addWidget(self.ctx_status_lbl, 1)
        self.reg_ctx_btn = QPushButton("注册右键菜单")
        self.reg_ctx_btn.setObjectName("PrimaryButton")
        self.reg_ctx_btn.clicked.connect(self._on_register_context_menu)
        self.unreg_ctx_btn = QPushButton("卸载右键菜单")
        self.unreg_ctx_btn.clicked.connect(self._on_unregister_context_menu)
        btn_row.addWidget(self.reg_ctx_btn)
        btn_row.addWidget(self.unreg_ctx_btn)
        c1.addLayout(btn_row)
        layout.addWidget(card1)

        # 卡片 2：常规行为设置
        card2 = QFrame()
        card2.setObjectName("Card")
        c2 = QVBoxLayout(card2)
        c2.setContentsMargins(16, 14, 16, 14)
        c2.setSpacing(10)
        t2 = QLabel("桌面监测与常规选项")
        t2.setObjectName("SectionLabel")
        c2.addWidget(t2)

        path_row = QHBoxLayout()
        path_lbl = QLabel(f"当前监测桌面目录：{self.desktop_dir}")
        open_desktop_btn = QPushButton("打开桌面文件夹")
        open_desktop_btn.clicked.connect(lambda: open_in_explorer(self.desktop_dir))
        path_row.addWidget(path_lbl, 1)
        path_row.addWidget(open_desktop_btn)
        c2.addLayout(path_row)

        self.show_bar_chk = QCheckBox("启动时自动显示桌面悬浮拖拽栏")
        self.show_bar_chk.setChecked(self.db.get_setting("show_drop_bar", "1") == "1")
        self.show_bar_chk.toggled.connect(self._on_show_bar_setting_changed)
        c2.addWidget(self.show_bar_chk)

        self.min_tray_chk = QCheckBox("关闭主窗口时最小化到系统托盘（推荐，保持后台运行）")
        self.min_tray_chk.setChecked(self.db.get_setting("minimize_to_tray", "1") == "1")
        self.min_tray_chk.toggled.connect(
            lambda checked: self.db.set_setting("minimize_to_tray", "1" if checked else "0")
        )
        c2.addWidget(self.min_tray_chk)

        layout.addWidget(card2)
        layout.addStretch()
        self._refresh_context_menu_status()
        return page

    # ---------- 系统托盘、监控与快捷键 ----------

    def _init_tray(self) -> None:
        self.tray = QSystemTrayIcon(build_app_icon(), self)
        self.tray.setToolTip(f"{__app_name__} - 桌面标签分类与归档")

        menu = QMenu()
        open_act = QAction("打开主窗口", self)
        open_act.triggered.connect(self.show_and_activate)
        menu.addAction(open_act)

        bar_act = QAction("显示 / 隐藏悬浮拖拽栏", self)
        bar_act.triggered.connect(self._toggle_drop_bar)
        menu.addAction(bar_act)

        undo_act = QAction("撤销最近一次归档", self)
        undo_act.triggered.connect(self._on_undo_latest)
        menu.addAction(undo_act)

        menu.addSeparator()
        quit_act = QAction("退出 DeskTag", self)
        quit_act.triggered.connect(self._quit_app)
        menu.addAction(quit_act)

        self.tray.setContextMenu(menu)
        self.tray.activated.connect(self._on_tray_activated)
        self.tray.show()

    def _init_watchers_and_timers(self) -> None:
        # 实时监听桌面目录变化，带 300ms 防抖避免批量移动时频繁重绘
        self._debounce_timer = QTimer(self)
        self._debounce_timer.setSingleShot(True)
        self._debounce_timer.setInterval(300)
        self._debounce_timer.timeout.connect(self.refresh_desktop)

        self._watcher = QFileSystemWatcher(self)
        if self.desktop_dir.exists():
            self._watcher.addPath(str(self.desktop_dir))
        self._watcher.directoryChanged.connect(lambda _p: self._debounce_timer.start())

        # 每 5 秒自动检查一次待迁移队列（文件占用释放后自动完成移动）
        self._pending_timer = QTimer(self)
        self._pending_timer.setInterval(5000)
        self._pending_timer.timeout.connect(self._retry_pending_tasks_silent)
        self._pending_timer.start()

    def _init_shortcuts(self) -> None:
        QShortcut(QKeySequence("Ctrl+Z"), self, activated=self._on_undo_latest)
        QShortcut(QKeySequence("Ctrl+T"), self, activated=self._on_quick_tag_selected)
        QShortcut(QKeySequence("F5"), self, activated=self.refresh_all)

    # ---------- 数据刷新 ----------

    def refresh_all(self) -> None:
        self.refresh_tags()
        self.refresh_desktop()
        self.refresh_history()
        self.refresh_pending()

    def refresh_tags(self) -> None:
        tags = self.db.list_tags()
        self.drop_bar.set_tags(tags)

        while self.tag_layout.count():
            item = self.tag_layout.takeAt(0)
            w = item.widget()
            if w:
                w.deleteLater()

        if not tags:
            empty = QLabel("还没有标签。\n点击上方“+ 新建标签”创建一个标签并绑定目标文件夹。")
            empty.setObjectName("MutedLabel")
            empty.setWordWrap(True)
            self.tag_layout.addWidget(empty)
        else:
            for tag in tags:
                wrapper = QWidget()
                w_layout = QVBoxLayout(wrapper)
                w_layout.setContentsMargins(0, 0, 0, 0)
                w_layout.setSpacing(4)

                card = TagDropCard(tag, compact=False)
                card.files_dropped.connect(self._on_files_dropped_to_tag)
                card.tag_clicked.connect(lambda tid, t=tag: self._on_sidebar_tag_clicked(t))
                card.setContextMenuPolicy(Qt.ContextMenuPolicy.CustomContextMenu)
                card.customContextMenuRequested.connect(
                    lambda pos, t=tag, c=card: self._show_tag_context_menu(t, c.mapToGlobal(pos))
                )
                w_layout.addWidget(card)

                # 标签下方轻量操作行
                act_row = QHBoxLayout()
                act_row.setContentsMargins(4, 0, 4, 2)
                act_row.setSpacing(6)
                mode_badge = QLabel("留快捷方式" if tag.move_mode == MoveMode.MOVE_AND_SHORTCUT else "直接移动")
                mode_badge.setStyleSheet("font-size: 11px; color: #64748B;")
                act_row.addWidget(mode_badge, 1)

                open_btn = QPushButton("打开")
                open_btn.setStyleSheet("padding: 2px 7px; font-size: 11px;")
                open_btn.clicked.connect(lambda _=False, p=tag.target_dir: open_in_explorer(p))
                edit_btn = QPushButton("编辑")
                edit_btn.setStyleSheet("padding: 2px 7px; font-size: 11px;")
                edit_btn.clicked.connect(lambda _=False, t=tag: self._on_edit_tag(t))
                del_btn = QPushButton("删除")
                del_btn.setObjectName("DangerButton")
                del_btn.setStyleSheet("padding: 2px 7px; font-size: 11px;")
                del_btn.clicked.connect(lambda _=False, t=tag: self._on_delete_tag(t))
                act_row.addWidget(open_btn)
                act_row.addWidget(edit_btn)
                act_row.addWidget(del_btn)
                w_layout.addLayout(act_row)

                self.tag_layout.addWidget(wrapper)

        self.tag_layout.addStretch()

    def refresh_desktop(self) -> None:
        self._desktop_items = scan_desktop(self.desktop_dir)
        self._update_category_counts()
        self._render_desktop_table()

    def _update_category_counts(self) -> None:
        counts: dict[FileCategory, int] = {cat: 0 for cat in FileCategory}
        counts[FileCategory.ALL] = len(self._desktop_items)
        for item in self._desktop_items:
            counts[item.category] = counts.get(item.category, 0) + 1
        for cat, btn in self._category_buttons.items():
            btn.setText(f"{cat.value} ({counts[cat]})")

    def _select_category(self, category: FileCategory) -> None:
        self._current_category = category
        for cat, btn in self._category_buttons.items():
            btn.setProperty("checked", cat == category)
            btn.style().unpolish(btn)
            btn.style().polish(btn)
        self._render_desktop_table()

    def _render_desktop_table(self) -> None:
        kw = self.search_edit.text().strip().lower()
        filtered: List[DesktopItem] = []
        for item in self._desktop_items:
            if self._current_category != FileCategory.ALL and item.category != self._current_category:
                continue
            if kw and kw not in item.name.lower():
                continue
            filtered.append(item)

        self.desktop_table.setRowCount(len(filtered))
        for row, item in enumerate(filtered):
            icon_prefix = "📁 " if item.is_dir else "📄 "
            name_cell = QTableWidgetItem(f"{icon_prefix}{item.name}")
            name_cell.setData(Qt.ItemDataRole.UserRole, item.path)
            name_cell.setToolTip(item.path)

            cat_cell = QTableWidgetItem(item.category.value)
            size_cell = QTableWidgetItem(format_size(item.size_bytes, item.is_dir))
            size_cell.setTextAlignment(Qt.AlignmentFlag.AlignRight | Qt.AlignmentFlag.AlignVCenter)
            mtime_str = datetime.fromtimestamp(item.modified_ts).strftime("%Y-%m-%d %H:%M")
            time_cell = QTableWidgetItem(mtime_str)

            self.desktop_table.setItem(row, 0, name_cell)
            self.desktop_table.setItem(row, 1, cat_cell)
            self.desktop_table.setItem(row, 2, size_cell)
            self.desktop_table.setItem(row, 3, time_cell)

    def refresh_history(self) -> None:
        records = self.db.list_move_history(limit=200)
        self.history_table.setRowCount(len(records))
        for row, rec in enumerate(records):
            self.history_table.setItem(row, 0, QTableWidgetItem(rec.created_at))
            prefix = "📁 " if rec.is_dir else "📄 "
            self.history_table.setItem(row, 1, QTableWidgetItem(f"{prefix}{rec.item_name}"))
            self.history_table.setItem(row, 2, QTableWidgetItem(f"#{rec.tag_name}"))
            dest_item = QTableWidgetItem(rec.dest_path)
            dest_item.setToolTip(rec.dest_path)
            self.history_table.setItem(row, 3, dest_item)
            self.history_table.setItem(row, 4, QTableWidgetItem("已撤销" if rec.reverted else "已归档"))

            op_widget = QWidget()
            op_layout = QHBoxLayout(op_widget)
            op_layout.setContentsMargins(4, 2, 4, 2)
            op_layout.setSpacing(6)
            if not rec.reverted and rec.id is not None:
                undo_btn = QPushButton("撤销")
                undo_btn.setStyleSheet("padding: 2px 8px; font-size: 12px;")
                undo_btn.clicked.connect(lambda _=False, rid=rec.id: self._on_undo_record(rid))
                op_layout.addWidget(undo_btn)
            loc_btn = QPushButton("定位")
            loc_btn.setStyleSheet("padding: 2px 8px; font-size: 12px;")
            target_to_open = rec.source_path if rec.reverted else rec.dest_path
            loc_btn.clicked.connect(lambda _=False, p=target_to_open: open_in_explorer(p, select_item=True))
            op_layout.addWidget(loc_btn)
            self.history_table.setCellWidget(row, 5, op_widget)

    def refresh_pending(self) -> None:
        tasks = self.db.list_pending_tasks()
        self.pending_table.setRowCount(len(tasks))
        self.tabs.setTabText(2, f"待迁移队列 ({len(tasks)})" if tasks else "待迁移队列")
        for row, task in enumerate(tasks):
            self.pending_table.setItem(row, 0, QTableWidgetItem(task.source_path))
            self.pending_table.setItem(row, 1, QTableWidgetItem(f"#{task.tag_name}"))
            self.pending_table.setItem(row, 2, QTableWidgetItem(str(task.retry_count)))
            self.pending_table.setItem(row, 3, QTableWidgetItem(task.last_error))

            cancel_btn = QPushButton("取消")
            cancel_btn.setObjectName("DangerButton")
            cancel_btn.setStyleSheet("padding: 2px 8px; font-size: 12px;")
            if task.id is not None:
                cancel_btn.clicked.connect(lambda _=False, tid=task.id: self._cancel_pending(tid))
            self.pending_table.setCellWidget(row, 4, cancel_btn)

    # ---------- 交互事件处理 ----------

    def _selected_desktop_paths(self) -> List[str]:
        rows = sorted({idx.row() for idx in self.desktop_table.selectionModel().selectedRows()})
        paths: List[str] = []
        for row in rows:
            item = self.desktop_table.item(row, 0)
            if item is not None:
                p = item.data(Qt.ItemDataRole.UserRole)
                if p:
                    paths.append(p)
        return paths

    def _on_sidebar_tag_clicked(self, tag: TagRule) -> None:
        """若桌面列表已选中项目，点击左侧标签直接归档选中项；否则打开该标签目录。"""
        selected = self._selected_desktop_paths()
        if selected and tag.id is not None:
            self._execute_move(selected, tag)
        else:
            open_in_explorer(tag.target_dir)

    def _on_files_dropped_to_tag(self, tag_id: int, paths: List[str]) -> None:
        tag = self.db.get_tag(tag_id)
        if tag is None:
            return
        self._execute_move(paths, tag)

    def _execute_move(self, paths: List[str], tag: TagRule) -> None:
        summary = self.mover.move_items(paths, tag)
        self._report_summary(summary, tag)
        self.refresh_desktop()
        self.refresh_history()
        self.refresh_pending()

    def _report_summary(self, summary: BatchMoveSummary, tag: TagRule) -> None:
        parts: List[str] = []
        if summary.succeeded:
            parts.append(f"已归档 {len(summary.succeeded)} 项到 #{tag.name}")
        if summary.queued:
            parts.append(f"{len(summary.queued)} 项被占用已入队")
        if summary.skipped:
            parts.append(f"跳过 {len(summary.skipped)} 项")
        if summary.failed:
            parts.append(f"失败 {len(summary.failed)} 项")
        msg = "，".join(parts) or "没有可处理的项目"
        self.statusBar().showMessage(msg, 6000)
        self.drop_bar.show_feedback(msg)
        if summary.failed:
            details = "\n".join(r.message for r in summary.failed[:5])
            QMessageBox.warning(self, "部分归档失败", details)

    def _on_quick_tag_selected(self) -> None:
        paths = self._selected_desktop_paths()
        if not paths:
            QMessageBox.information(self, "提示", "请先在桌面列表中选中至少一个文件或文件夹。")
            return
        dlg = QuickTagDialog(self.db, self.mover, paths, parent=self)
        if dlg.exec() == QuickTagDialog.DialogCode.Accepted:
            self.refresh_desktop()
            self.refresh_history()
            self.refresh_pending()
            self.statusBar().showMessage("快速贴标签归档完成", 4000)

    def _on_desktop_table_context_menu(self, pos) -> None:
        paths = self._selected_desktop_paths()
        if not paths:
            return
        menu = QMenu(self)
        tags = self.db.list_tags()
        if tags:
            tag_menu = menu.addMenu("贴标签并立即移动到...")
            for tag in tags:
                act = QAction(f"● #{tag.name}  →  {tag.target_dir}", self)
                act.triggered.connect(lambda _=False, t=tag, ps=paths: self._execute_move(ps, t))
                tag_menu.addAction(act)
        else:
            empty_act = QAction("（请先新建标签）", self)
            empty_act.setEnabled(False)
            menu.addAction(empty_act)

        menu.addSeparator()
        open_act = QAction("在资源管理器中定位", self)
        open_act.triggered.connect(lambda: open_in_explorer(paths[0], select_item=True))
        menu.addAction(open_act)
        menu.exec(self.desktop_table.viewport().mapToGlobal(pos))

    def _on_desktop_item_double_clicked(self, item: QTableWidgetItem) -> None:
        row_item = self.desktop_table.item(item.row(), 0)
        if row_item is not None:
            path = row_item.data(Qt.ItemDataRole.UserRole)
            if path:
                open_in_explorer(path)

    def _show_tag_context_menu(self, tag: TagRule, global_pos) -> None:
        menu = QMenu(self)
        open_act = QAction("打开目标文件夹", self)
        open_act.triggered.connect(lambda: open_in_explorer(tag.target_dir))
        edit_act = QAction("编辑标签", self)
        edit_act.triggered.connect(lambda: self._on_edit_tag(tag))
        del_act = QAction("删除标签", self)
        del_act.triggered.connect(lambda: self._on_delete_tag(tag))
        menu.addAction(open_act)
        menu.addAction(edit_act)
        menu.addSeparator()
        menu.addAction(del_act)
        menu.exec(global_pos)

    def _on_add_tag(self) -> None:
        dlg = TagDialog(self)
        if dlg.exec() == TagDialog.DialogCode.Accepted:
            rule = dlg.get_tag_rule()
            try:
                self.db.add_tag(
                    name=rule.name,
                    target_dir=rule.target_dir,
                    color=rule.color,
                    move_mode=rule.move_mode,
                    conflict_policy=rule.conflict_policy,
                )
            except sqlite3.IntegrityError:
                QMessageBox.warning(self, "名称重复", f"标签“{rule.name}”已存在，请换一个名称。")
                return
            self.refresh_tags()
            self.statusBar().showMessage(f"已创建标签 #{rule.name} → {rule.target_dir}", 5000)

    def _on_edit_tag(self, tag: TagRule) -> None:
        dlg = TagDialog(self, tag=tag)
        if dlg.exec() == TagDialog.DialogCode.Accepted:
            updated = dlg.get_tag_rule()
            try:
                self.db.update_tag(updated)
            except sqlite3.IntegrityError:
                QMessageBox.warning(self, "名称重复", f"标签“{updated.name}”已存在。")
                return
            self.refresh_tags()
            self.statusBar().showMessage(f"已更新标签 #{updated.name}", 4000)

    def _on_delete_tag(self, tag: TagRule) -> None:
        if tag.id is None:
            return
        reply = QMessageBox.question(
            self,
            "确认删除标签",
            f"确定要删除标签“#{tag.name}”吗？\n（仅删除标签配置，不会删除目标目录里已归档的文件）",
        )
        if reply == QMessageBox.StandardButton.Yes:
            self.db.delete_tag(tag.id)
            self.refresh_tags()
            self.refresh_pending()

    def _on_undo_latest(self) -> None:
        ok, msg = self.mover.undo_latest()
        self.statusBar().showMessage(msg, 5000)
        if ok:
            self.refresh_desktop()
            self.refresh_history()
        else:
            QMessageBox.information(self, "撤销提示", msg)

    def _on_undo_record(self, record_id: int) -> None:
        ok, msg = self.mover.undo_record(record_id)
        self.statusBar().showMessage(msg, 5000)
        if ok:
            self.refresh_desktop()
            self.refresh_history()
        else:
            QMessageBox.warning(self, "撤销失败", msg)

    def _retry_pending_tasks(self) -> None:
        results = self.mover.process_pending_tasks()
        self.refresh_desktop()
        self.refresh_history()
        self.refresh_pending()
        ok_cnt = sum(1 for r in results if r.ok)
        self.statusBar().showMessage(f"队列重试完成：成功归档 {ok_cnt} 项", 4000)

    def _retry_pending_tasks_silent(self) -> None:
        if not self.db.list_pending_tasks():
            return
        results = self.mover.process_pending_tasks()
        if any(r.ok for r in results):
            self.refresh_desktop()
            self.refresh_history()
            self.refresh_pending()
            ok_cnt = sum(1 for r in results if r.ok)
            self.statusBar().showMessage(f"后台队列自动完成 {ok_cnt} 项归档", 5000)

    def _cancel_pending(self, task_id: int) -> None:
        self.db.remove_pending_task(task_id)
        self.refresh_pending()

    def _refresh_context_menu_status(self) -> None:
        registered = is_context_menu_registered()
        if registered:
            self.ctx_status_lbl.setText("当前状态：✅ 已注册到 Windows 右键菜单")
            self.ctx_status_lbl.setStyleSheet("color: #059669; font-weight: 600;")
        else:
            self.ctx_status_lbl.setText("当前状态：未注册")
            self.ctx_status_lbl.setStyleSheet("color: #64748B;")

    def _on_register_context_menu(self) -> None:
        ok, msg = register_context_menu()
        self._refresh_context_menu_status()
        QMessageBox.information(self, "右键菜单集成", msg) if ok else QMessageBox.warning(self, "失败", msg)

    def _on_unregister_context_menu(self) -> None:
        ok, msg = unregister_context_menu()
        self._refresh_context_menu_status()
        QMessageBox.information(self, "右键菜单集成", msg) if ok else QMessageBox.warning(self, "失败", msg)

    def _on_show_bar_setting_changed(self, checked: bool) -> None:
        self.db.set_setting("show_drop_bar", "1" if checked else "0")
        if checked:
            self.drop_bar.show()
        else:
            self.drop_bar.hide()

    def _toggle_drop_bar(self) -> None:
        if self.drop_bar.isVisible():
            self.drop_bar.hide()
        else:
            self.drop_bar.show()
            self.drop_bar.raise_()

    def show_and_activate(self) -> None:
        self.showNormal()
        self.raise_()
        self.activateWindow()

    def _on_tray_activated(self, reason: QSystemTrayIcon.ActivationReason) -> None:
        if reason in (
            QSystemTrayIcon.ActivationReason.Trigger,
            QSystemTrayIcon.ActivationReason.DoubleClick,
        ):
            self.show_and_activate()

    def _quit_app(self) -> None:
        self._really_quit = True
        self.drop_bar.close()
        self.tray.hide()
        QApplication.quit()

    def closeEvent(self, event: QCloseEvent) -> None:
        if not self._really_quit and self.db.get_setting("minimize_to_tray", "1") == "1":
            event.ignore()
            self.hide()
            self.tray.showMessage(
                __app_name__,
                "DeskTag 已最小化到系统托盘，桌面悬浮栏与右键归档继续有效。",
                QSystemTrayIcon.MessageIcon.Information,
                2500,
            )
            return
        self.drop_bar.close()
        self.tray.hide()
        super().closeEvent(event)
