"""新建与编辑标签对话框。"""

from __future__ import annotations

import os
from typing import Optional

from PySide6.QtCore import Qt
from PySide6.QtWidgets import (
    QComboBox,
    QDialog,
    QFileDialog,
    QFormLayout,
    QHBoxLayout,
    QLabel,
    QLineEdit,
    QMessageBox,
    QPushButton,
    QVBoxLayout,
    QWidget,
)

from desktag.models import ConflictPolicy, MoveMode, TagRule
from desktag.ui.styles import PRESET_COLORS


class TagDialog(QDialog):
    """用于创建或修改标签及其绑定的目标文件夹路径。"""

    def __init__(self, parent: Optional[QWidget] = None, tag: Optional[TagRule] = None) -> None:
        super().__init__(parent)
        self._existing = tag
        self._selected_color = tag.color if tag else PRESET_COLORS[0][1]
        self._color_buttons: dict[str, QPushButton] = {}

        self.setWindowTitle("编辑标签" if tag else "新建标签")
        self.setMinimumWidth(460)
        self._build_ui()
        if tag:
            self._load_tag(tag)

    def _build_ui(self) -> None:
        root = QVBoxLayout(self)
        root.setContentsMargins(20, 18, 20, 18)
        root.setSpacing(14)

        form = QFormLayout()
        form.setSpacing(12)
        form.setLabelAlignment(Qt.AlignmentFlag.AlignRight)

        self.name_edit = QLineEdit()
        self.name_edit.setPlaceholderText("例如：工作文档、发票、项目A")
        form.addRow("标签名称：", self.name_edit)

        dir_row = QHBoxLayout()
        dir_row.setSpacing(8)
        self.dir_edit = QLineEdit()
        self.dir_edit.setPlaceholderText("选择该标签对应的文件系统文件夹")
        browse_btn = QPushButton("浏览...")
        browse_btn.clicked.connect(self._browse_dir)
        dir_row.addWidget(self.dir_edit, 1)
        dir_row.addWidget(browse_btn)
        form.addRow("目标位置：", dir_row)

        color_row = QHBoxLayout()
        color_row.setSpacing(8)
        for label, hex_color in PRESET_COLORS:
            btn = QPushButton()
            btn.setFixedSize(26, 26)
            btn.setToolTip(label)
            btn.setCursor(Qt.CursorShape.PointingHandCursor)
            btn.clicked.connect(lambda _=False, c=hex_color: self._select_color(c))
            self._color_buttons[hex_color] = btn
            color_row.addWidget(btn)
        color_row.addStretch()
        form.addRow("标签颜色：", color_row)

        self.mode_combo = QComboBox()
        self.mode_combo.addItem("直接移动到目标位置（桌面保持整洁）", MoveMode.MOVE.value)
        self.mode_combo.addItem("移动并在桌面保留快捷方式 (.lnk)", MoveMode.MOVE_AND_SHORTCUT.value)
        form.addRow("归档方式：", self.mode_combo)

        self.conflict_combo = QComboBox()
        self.conflict_combo.addItem("自动重命名（例如 文件 (1).docx）", ConflictPolicy.RENAME.value)
        self.conflict_combo.addItem("跳过不移动", ConflictPolicy.SKIP.value)
        self.conflict_combo.addItem("覆盖目标同名项", ConflictPolicy.OVERWRITE.value)
        form.addRow("重名处理：", self.conflict_combo)

        root.addLayout(form)

        tip = QLabel("提示：若目标文件夹尚不存在，在首次贴标签归档时会自动创建。")
        tip.setObjectName("MutedLabel")
        root.addWidget(tip)

        btn_row = QHBoxLayout()
        btn_row.addStretch()
        cancel_btn = QPushButton("取消")
        cancel_btn.clicked.connect(self.reject)
        save_btn = QPushButton("保存标签")
        save_btn.setObjectName("PrimaryButton")
        save_btn.clicked.connect(self._on_save)
        btn_row.addWidget(cancel_btn)
        btn_row.addWidget(save_btn)
        root.addLayout(btn_row)

        self._refresh_color_styles()

    def _load_tag(self, tag: TagRule) -> None:
        self.name_edit.setText(tag.name)
        self.dir_edit.setText(tag.target_dir)
        self._select_color(tag.color)
        mode_idx = self.mode_combo.findData(tag.move_mode.value)
        if mode_idx >= 0:
            self.mode_combo.setCurrentIndex(mode_idx)
        conflict_idx = self.conflict_combo.findData(tag.conflict_policy.value)
        if conflict_idx >= 0:
            self.conflict_combo.setCurrentIndex(conflict_idx)

    def _browse_dir(self) -> None:
        start_dir = self.dir_edit.text().strip() or os.path.expanduser("~")
        selected = QFileDialog.getExistingDirectory(self, "选择标签绑定的目标文件夹", start_dir)
        if selected:
            self.dir_edit.setText(os.path.normpath(selected))

    def _select_color(self, hex_color: str) -> None:
        self._selected_color = hex_color
        self._refresh_color_styles()

    def _refresh_color_styles(self) -> None:
        for hex_color, btn in self._color_buttons.items():
            if hex_color == self._selected_color:
                btn.setStyleSheet(
                    f"background-color: {hex_color}; border: 3px solid #0F172A; border-radius: 13px;"
                )
            else:
                btn.setStyleSheet(
                    f"background-color: {hex_color}; border: 2px solid #FFFFFF; border-radius: 13px;"
                )

    def _on_save(self) -> None:
        if not self.name_edit.text().strip():
            QMessageBox.warning(self, "提示", "请输入标签名称。")
            return
        if not self.dir_edit.text().strip():
            QMessageBox.warning(self, "提示", "请选择或输入目标文件夹路径。")
            return
        self.accept()

    def get_tag_rule(self) -> TagRule:
        return TagRule(
            id=self._existing.id if self._existing else None,
            name=self.name_edit.text().strip(),
            target_dir=os.path.normpath(self.dir_edit.text().strip()),
            color=self._selected_color,
            move_mode=MoveMode(self.mode_combo.currentData()),
            conflict_policy=ConflictPolicy(self.conflict_combo.currentData()),
            sort_order=self._existing.sort_order if self._existing else 0,
            created_at=self._existing.created_at if self._existing else "",
        )
