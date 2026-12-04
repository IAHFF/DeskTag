"""现代 Windows 11 风格 QSS 样式与预设标签色板。"""

from __future__ import annotations

PRESET_COLORS = [
    ("经典蓝", "#2563EB"),
    ("翡翠绿", "#059669"),
    ("琥珀橙", "#D97706"),
    ("紫罗兰", "#7C3AED"),
    ("珊瑚红", "#DC2626"),
    ("青碧色", "#0891B2"),
    ("玫瑰粉", "#DB2777"),
    ("石墨灰", "#475569"),
]

APP_QSS = """
QWidget {
    font-family: "Microsoft YaHei UI", "Segoe UI", sans-serif;
    font-size: 13px;
    color: #0F172A;
}

QMainWindow, QDialog {
    background-color: #F5F7FA;
}

QFrame#Sidebar {
    background-color: #FFFFFF;
    border-right: 1px solid #E2E8F0;
}

QFrame#Card {
    background-color: #FFFFFF;
    border: 1px solid #E2E8F0;
    border-radius: 10px;
}

QLabel#TitleLabel {
    font-size: 18px;
    font-weight: 700;
    color: #0F172A;
}

QLabel#SectionLabel {
    font-size: 13px;
    font-weight: 600;
    color: #475569;
}

QLabel#MutedLabel {
    font-size: 12px;
    color: #64748B;
}

QPushButton {
    background-color: #FFFFFF;
    border: 1px solid #CBD5E1;
    border-radius: 7px;
    padding: 6px 12px;
    color: #1E293B;
}

QPushButton:hover {
    background-color: #F1F5F9;
    border-color: #94A3B8;
}

QPushButton:pressed {
    background-color: #E2E8F0;
}

QPushButton#PrimaryButton {
    background-color: #2563EB;
    border: 1px solid #2563EB;
    color: #FFFFFF;
    font-weight: 600;
}

QPushButton#PrimaryButton:hover {
    background-color: #1D4ED8;
    border-color: #1D4ED8;
}

QPushButton#DangerButton {
    background-color: #FEF2F2;
    border: 1px solid #FECACA;
    color: #DC2626;
}

QPushButton#DangerButton:hover {
    background-color: #FEE2E2;
}

QPushButton[pill="true"] {
    border-radius: 14px;
    padding: 4px 12px;
    background-color: #FFFFFF;
    border: 1px solid #E2E8F0;
    color: #475569;
}

QPushButton[pill="true"]:hover {
    background-color: #EFF6FF;
    border-color: #BFDBFE;
    color: #1D4ED8;
}

QPushButton[pill="true"][checked="true"] {
    background-color: #2563EB;
    border-color: #2563EB;
    color: #FFFFFF;
    font-weight: 600;
}

QLineEdit, QComboBox {
    background-color: #FFFFFF;
    border: 1px solid #CBD5E1;
    border-radius: 7px;
    padding: 6px 10px;
    min-height: 20px;
}

QLineEdit:focus, QComboBox:focus {
    border: 1px solid #2563EB;
}

QTabWidget::pane {
    border: none;
    background: transparent;
}

QTabBar::tab {
    background: transparent;
    color: #64748B;
    padding: 8px 16px;
    font-weight: 600;
    border-bottom: 2px solid transparent;
}

QTabBar::tab:selected {
    color: #2563EB;
    border-bottom: 2px solid #2563EB;
}

QTabBar::tab:hover {
    color: #0F172A;
}

QTableWidget {
    background-color: #FFFFFF;
    border: 1px solid #E2E8F0;
    border-radius: 10px;
    gridline-color: #F1F5F9;
    selection-background-color: #DBEAFE;
    selection-color: #0F172A;
    alternate-background-color: #F8FAFC;
}

QHeaderView::section {
    background-color: #F8FAFC;
    color: #475569;
    font-weight: 600;
    padding: 8px 10px;
    border: none;
    border-bottom: 1px solid #E2E8F0;
}

QScrollArea {
    border: none;
    background: transparent;
}

QStatusBar {
    background-color: #FFFFFF;
    border-top: 1px solid #E2E8F0;
    color: #475569;
}
"""
