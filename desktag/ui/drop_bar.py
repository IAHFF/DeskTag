"""桌面悬浮拖拽栏（Drop Bar）：直接从桌面拖入文件/文件夹到标签色块即归档。"""

from __future__ import annotations

from typing import List, Optional

from PySide6.QtCore import QPoint, Qt, Signal
from PySide6.QtGui import QDragEnterEvent, QDropEvent, QMouseEvent
from PySide6.QtWidgets import (
    QApplication,
    QFrame,
    QHBoxLayout,
    QLabel,
    QPushButton,
    QScrollArea,
    QVBoxLayout,
    QWidget,
)

from desktag.models import TagRule


class TagDropCard(QFrame):
    """单个支持文件拖放的标签色块卡片。"""

    files_dropped = Signal(int, list)  # tag_id, list[str]
    tag_clicked = Signal(int)

    def __init__(self, tag: TagRule, compact: bool = False, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self.tag = tag
        self.compact = compact
        self._hovered_drag = False
        self.setAcceptDrops(True)
        self.setCursor(Qt.CursorShape.PointingHandCursor)
        self._build_ui()
        self._apply_style(dragging=False)

    def _build_ui(self) -> None:
        layout = QVBoxLayout(self)
        layout.setContentsMargins(10, 8, 10, 8)
        layout.setSpacing(2)

        top = QHBoxLayout()
        top.setSpacing(6)
        dot = QLabel("●")
        dot.setStyleSheet(f"color: {self.tag.color}; font-size: 14px; border: none; background: transparent;")
        name_lbl = QLabel(f"#{self.tag.name}")
        name_lbl.setStyleSheet("font-weight: 700; color: #0F172A; border: none; background: transparent;")
        top.addWidget(dot)
        top.addWidget(name_lbl, 1)
        layout.addLayout(top)

        if not self.compact:
            path_lbl = QLabel(self.tag.target_dir)
            path_lbl.setStyleSheet("font-size: 11px; color: #64748B; border: none; background: transparent;")
            path_lbl.setToolTip(self.tag.target_dir)
            path_lbl.setMaximumWidth(210)
            layout.addWidget(path_lbl)

        self.hint_lbl = QLabel("拖入文件/文件夹到此归档")
        self.hint_lbl.setStyleSheet("font-size: 11px; color: #94A3B8; border: none; background: transparent;")
        layout.addWidget(self.hint_lbl)

    def _apply_style(self, dragging: bool) -> None:
        if dragging:
            self.setStyleSheet(
                f"""
                TagDropCard {{
                    background-color: #EFF6FF;
                    border: 2px dashed {self.tag.color};
                    border-radius: 10px;
                }}
                """
            )
            self.hint_lbl.setText(f"松手立即移动到 #{self.tag.name}")
            self.hint_lbl.setStyleSheet(
                f"font-size: 11px; font-weight: 600; color: {self.tag.color}; border: none; background: transparent;"
            )
        else:
            self.setStyleSheet(
                f"""
                TagDropCard {{
                    background-color: #FFFFFF;
                    border: 1px solid #E2E8F0;
                    border-left: 4px solid {self.tag.color};
                    border-radius: 10px;
                }}
                TagDropCard:hover {{
                    background-color: #F8FAFC;
                    border-color: #CBD5E1;
                    border-left: 4px solid {self.tag.color};
                }}
                """
            )
            self.hint_lbl.setText("拖入文件/文件夹到此归档")
            self.hint_lbl.setStyleSheet("font-size: 11px; color: #94A3B8; border: none; background: transparent;")

    def dragEnterEvent(self, event: QDragEnterEvent) -> None:
        if event.mimeData().hasUrls():
            event.acceptProposedAction()
            self._apply_style(dragging=True)
        else:
            event.ignore()

    def dragLeaveEvent(self, event) -> None:  # type: ignore[override]
        self._apply_style(dragging=False)
        super().dragLeaveEvent(event)

    def dropEvent(self, event: QDropEvent) -> None:
        self._apply_style(dragging=False)
        if not event.mimeData().hasUrls():
            event.ignore()
            return
        paths = [u.toLocalFile() for u in event.mimeData().urls() if u.isLocalFile()]
        if paths and self.tag.id is not None:
            event.acceptProposedAction()
            self.files_dropped.emit(self.tag.id, paths)
        else:
            event.ignore()

    def mouseReleaseEvent(self, event: QMouseEvent) -> None:
        if event.button() == Qt.MouseButton.LeftButton and self.tag.id is not None:
            self.tag_clicked.emit(self.tag.id)
        super().mouseReleaseEvent(event)


class FloatingDropBar(QWidget):
    """置顶悬浮在桌面边缘的标签拖拽条，方便直接把桌面图标拖进去归档。"""

    files_dropped = Signal(int, list)
    open_main_requested = Signal()

    def __init__(self, parent: Optional[QWidget] = None) -> None:
        super().__init__(parent)
        self._drag_pos: Optional[QPoint] = None
        self._collapsed = False

        self.setWindowTitle("DeskTag 悬浮标签栏")
        self.setWindowFlags(
            Qt.WindowType.FramelessWindowHint
            | Qt.WindowType.WindowStaysOnTopHint
            | Qt.WindowType.Tool
        )
        self.setAttribute(Qt.WidgetAttribute.WA_TranslucentBackground, True)
        self.setFixedWidth(244)
        self._build_ui()
        self._dock_to_right_edge()

    def _build_ui(self) -> None:
        outer = QVBoxLayout(self)
        outer.setContentsMargins(6, 6, 6, 6)

        self.container = QFrame()
        self.container.setObjectName("DropBarContainer")
        self.container.setStyleSheet(
            """
            QFrame#DropBarContainer {
                background-color: rgba(248, 250, 252, 245);
                border: 1px solid #CBD5E1;
                border-radius: 12px;
            }
            """
        )
        inner = QVBoxLayout(self.container)
        inner.setContentsMargins(10, 8, 10, 10)
        inner.setSpacing(8)

        # 顶部拖拽把手栏
        header = QHBoxLayout()
        header.setSpacing(4)
        title = QLabel("DeskTag 拖拽归档")
        title.setStyleSheet("font-weight: 700; font-size: 12px; color: #334155; border: none; background: transparent;")
        header.addWidget(title, 1)

        # 显式清空全局 QPushButton padding，避免小图标按钮文字被内边距裁切不可见
        icon_btn_qss = """
            QPushButton {
                padding: 0px;
                font-size: 12px;
                font-weight: 600;
                border-radius: 6px;
                background-color: #FFFFFF;
                border: 1px solid #CBD5E1;
                color: #334155;
            }
            QPushButton:hover {
                background-color: #EFF6FF;
                border-color: #93C5FD;
                color: #1D4ED8;
            }
        """

        self.collapse_btn = QPushButton("−")
        self.collapse_btn.setFixedSize(24, 24)
        self.collapse_btn.setStyleSheet(icon_btn_qss)
        self.collapse_btn.setToolTip("折叠/展开悬浮栏")
        self.collapse_btn.clicked.connect(self._toggle_collapse)
        header.addWidget(self.collapse_btn)

        open_btn = QPushButton("主")
        open_btn.setFixedSize(24, 24)
        open_btn.setStyleSheet(icon_btn_qss)
        open_btn.setToolTip("打开 DeskTag 主窗口")
        open_btn.clicked.connect(self.open_main_requested.emit)
        header.addWidget(open_btn)

        hide_btn = QPushButton("×")
        hide_btn.setFixedSize(24, 24)
        hide_btn.setStyleSheet(icon_btn_qss)
        hide_btn.setToolTip("隐藏悬浮栏（可从托盘重新打开）")
        hide_btn.clicked.connect(self.hide)
        header.addWidget(hide_btn)

        inner.addLayout(header)

        # 标签卡片滚动区
        self.scroll = QScrollArea()
        self.scroll.setFrameShape(QFrame.Shape.NoFrame)
        self.scroll.setWidgetResizable(True)
        self.scroll.setMaximumHeight(420)
        self.scroll.setHorizontalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)
        self.cards_host = QWidget()
        self.cards_host.setStyleSheet("background: transparent;")
        self.cards_layout = QVBoxLayout(self.cards_host)
        self.cards_layout.setContentsMargins(0, 0, 0, 0)
        self.cards_layout.setSpacing(6)
        self.scroll.setWidget(self.cards_host)
        inner.addWidget(self.scroll)

        self.status_lbl = QLabel("把桌面文件直接拖到标签上")
        self.status_lbl.setStyleSheet("font-size: 11px; color: #64748B; border: none; background: transparent;")
        self.status_lbl.setWordWrap(True)
        inner.addWidget(self.status_lbl)

        outer.addWidget(self.container)

    def _dock_to_right_edge(self) -> None:
        screen = QApplication.primaryScreen()
        if not screen:
            return
        geo = screen.availableGeometry()
        self.move(geo.right() - self.width() - 16, geo.top() + 120)

    def _toggle_collapse(self) -> None:
        self._collapsed = not self._collapsed
        self.scroll.setVisible(not self._collapsed)
        self.status_lbl.setVisible(not self._collapsed)
        self.collapse_btn.setText("+" if self._collapsed else "−")
        self.adjustSize()

    def set_tags(self, tags: List[TagRule]) -> None:
        while self.cards_layout.count():
            item = self.cards_layout.takeAt(0)
            widget = item.widget()
            if widget:
                widget.deleteLater()

        if not tags:
            empty = QLabel("暂无标签，请在主窗口新建")
            empty.setStyleSheet("color: #94A3B8; font-size: 12px; padding: 12px; border: none;")
            self.cards_layout.addWidget(empty)
        else:
            for tag in tags:
                card = TagDropCard(tag, compact=True)
                card.files_dropped.connect(self.files_dropped.emit)
                self.cards_layout.addWidget(card)

        self.cards_layout.addStretch()
        self.adjustSize()

    def show_feedback(self, text: str) -> None:
        self.status_lbl.setText(text)

    # 允许按住悬浮窗空白区域自由拖动位置
    def mousePressEvent(self, event: QMouseEvent) -> None:
        if event.button() == Qt.MouseButton.LeftButton:
            self._drag_pos = event.globalPosition().toPoint() - self.frameGeometry().topLeft()
            event.accept()

    def mouseMoveEvent(self, event: QMouseEvent) -> None:
        if self._drag_pos is not None and event.buttons() & Qt.MouseButton.LeftButton:
            self.move(event.globalPosition().toPoint() - self._drag_pos)
            event.accept()

    def mouseReleaseEvent(self, event: QMouseEvent) -> None:
        self._drag_pos = None
        super().mouseReleaseEvent(event)
