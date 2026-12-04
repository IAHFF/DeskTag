"""快速贴标签归档弹窗：供 Windows 右键菜单与快捷键直接唤起。"""

from __future__ import annotations

from pathlib import Path
from typing import List, Optional

from PySide6.QtCore import Qt
from PySide6.QtWidgets import (
    QDialog,
    QHBoxLayout,
    QLabel,
    QLineEdit,
    QListWidget,
    QListWidgetItem,
    QMessageBox,
    QPushButton,
    QVBoxLayout,
    QWidget,
)

from desktag.database import Database
from desktag.models import TagRule
from desktag.mover import BatchMoveSummary, FileMover


class QuickTagDialog(QDialog):
    """极简快速打标面板：选中标签回车或单击，立即将文件/文件夹移动到对应路径。"""

    def __init__(
        self,
        db: Database,
        mover: FileMover,
        file_paths: List[str],
        parent: Optional[QWidget] = None,
    ) -> None:
        super().__init__(parent)
        self.db = db
        self.mover = mover
        self.file_paths = file_paths
        self.last_summary: Optional[BatchMoveSummary] = None
        self._all_tags: List[TagRule] = self.db.list_tags()

        self.setWindowTitle("DeskTag - 选择标签并归档")
        self.setWindowFlag(Qt.WindowType.WindowStaysOnTopHint, True)
        self.setMinimumSize(420, 380)
        self._build_ui()
        self._populate_list("")

    def _build_ui(self) -> None:
        root = QVBoxLayout(self)
        root.setContentsMargins(16, 16, 16, 16)
        root.setSpacing(10)

        if len(self.file_paths) == 1:
            target_text = f"待归档：{Path(self.file_paths[0]).name}"
        else:
            target_text = f"待归档：共 {len(self.file_paths)} 个文件/文件夹"

        header = QLabel(target_text)
        header.setObjectName("TitleLabel")
        header.setWordWrap(True)
        root.addWidget(header)

        self.search_edit = QLineEdit()
        self.search_edit.setPlaceholderText("输入标签名快速筛选，按 Enter 立即移动...")
        self.search_edit.textChanged.connect(self._populate_list)
        self.search_edit.returnPressed.connect(self._apply_selected)
        root.addWidget(self.search_edit)

        self.tag_list = QListWidget()
        self.tag_list.setStyleSheet(
            """
            QListWidget {
                background: #FFFFFF;
                border: 1px solid #E2E8F0;
                border-radius: 8px;
                padding: 4px;
            }
            QListWidget::item {
                padding: 10px 12px;
                border-radius: 6px;
                margin: 2px 0;
            }
            QListWidget::item:selected {
                background: #DBEAFE;
                color: #0F172A;
            }
            QListWidget::item:hover {
                background: #F1F5F9;
            }
            """
        )
        self.tag_list.itemActivated.connect(lambda _item: self._apply_selected())
        root.addWidget(self.tag_list, 1)

        btn_row = QHBoxLayout()
        btn_row.addStretch()
        cancel_btn = QPushButton("取消")
        cancel_btn.clicked.connect(self.reject)
        ok_btn = QPushButton("立即归档")
        ok_btn.setObjectName("PrimaryButton")
        ok_btn.clicked.connect(self._apply_selected)
        btn_row.addWidget(cancel_btn)
        btn_row.addWidget(ok_btn)
        root.addLayout(btn_row)

        self.search_edit.setFocus()

    def _populate_list(self, keyword: str) -> None:
        self.tag_list.clear()
        kw = keyword.strip().lower()
        for tag in self._all_tags:
            if kw and kw not in tag.name.lower() and kw not in tag.target_dir.lower():
                continue
            item = QListWidgetItem(f"●  #{tag.name}\n     → {tag.target_dir}")
            item.setData(Qt.ItemDataRole.UserRole, tag)
            self.tag_list.addItem(item)

        if self.tag_list.count() > 0:
            self.tag_list.setCurrentRow(0)

    def _apply_selected(self) -> None:
        current = self.tag_list.currentItem()
        if current is None:
            QMessageBox.information(self, "提示", "请先在主界面创建至少一个标签。")
            return
        tag: TagRule = current.data(Qt.ItemDataRole.UserRole)
        summary = self.mover.move_items(self.file_paths, tag)
        self.last_summary = summary

        if summary.failed:
            errors = "\n".join(r.message for r in summary.failed[:3])
            QMessageBox.warning(self, "部分文件移动失败", errors)
        elif summary.queued and not summary.succeeded:
            QMessageBox.information(
                self,
                "已加入待迁移队列",
                f"{len(summary.queued)} 个文件当前正被占用，关闭后将自动移动到 #{tag.name}。",
            )
        self.accept()
