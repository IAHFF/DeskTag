"""桌面文件扫描、安全过滤与自动分类模块。"""

from __future__ import annotations

import os
from pathlib import Path
from typing import Iterable, List

from desktag.models import DesktopItem, FileCategory

# 系统保留文件或浏览器/下载器临时文件，严禁自动或误触迁移
IGNORED_EXACT_NAMES = {
    "desktop.ini",
    "thumbs.db",
    ".ds_store",
}

IGNORED_TEMP_SUFFIXES = {
    ".tmp",
    ".crdownload",
    ".part",
    ".download",
    ".partial",
}

CATEGORY_EXTENSIONS: dict[FileCategory, set[str]] = {
    FileCategory.DOCUMENT: {
        ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".pdf",
        ".txt", ".md", ".csv", ".rtf", ".wps", ".et", ".dps",
        ".json", ".xml", ".yaml", ".yml", ".ini", ".log",
    },
    FileCategory.IMAGE: {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg",
        ".ico", ".tif", ".tiff", ".psd", ".ai", ".heic",
    },
    FileCategory.MEDIA: {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".webm",
        ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a",
    },
    FileCategory.ARCHIVE: {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".iso",
    },
    FileCategory.APP: {
        ".exe", ".msi", ".bat", ".cmd", ".ps1", ".lnk", ".url", ".appref-ms",
    },
}


def should_ignore_entry(name: str, full_path: str | Path | None = None) -> bool:
    """判断条目是否应被桌面分类视图忽略（保护系统文件与未完成下载）。"""
    lower = name.lower()
    if lower in IGNORED_EXACT_NAMES:
        return True
    # Office 编辑时生成的隐藏临时锁文件（如 ~$report.docx）
    if name.startswith("~$"):
        return True
    suffix = Path(name).suffix.lower()
    if suffix in IGNORED_TEMP_SUFFIXES:
        return True
    if full_path is not None:
        try:
            # 过滤 Windows 隐藏 + 系统属性文件，避免误移系统配置
            st = os.stat(full_path)
            attrs = getattr(st, "st_file_attributes", 0)
            FILE_ATTRIBUTE_HIDDEN = 0x2
            FILE_ATTRIBUTE_SYSTEM = 0x4
            if (attrs & FILE_ATTRIBUTE_HIDDEN) and (attrs & FILE_ATTRIBUTE_SYSTEM):
                return True
        except OSError:
            return True
    return False


def classify_path(path: Path) -> FileCategory:
    """根据路径类型和扩展名归类。"""
    if path.is_dir():
        return FileCategory.FOLDER
    ext = path.suffix.lower()
    for category, exts in CATEGORY_EXTENSIONS.items():
        if ext in exts:
            return category
    return FileCategory.OTHER


def scan_desktop(desktop_dir: str | Path) -> List[DesktopItem]:
    """扫描指定桌面目录，返回排序后的文件与文件夹列表（文件夹优先，按修改时间倒序）。"""
    root = Path(desktop_dir)
    if not root.exists() or not root.is_dir():
        return []

    items: List[DesktopItem] = []
    try:
        entries: Iterable[os.DirEntry[str]] = os.scandir(root)
    except OSError:
        return []

    with entries:
        for entry in entries:
            if should_ignore_entry(entry.name, entry.path):
                continue
            try:
                stat_info = entry.stat(follow_symlinks=False)
                is_dir = entry.is_dir(follow_symlinks=False)
            except OSError:
                continue

            entry_path = Path(entry.path)
            items.append(
                DesktopItem(
                    name=entry.name,
                    path=str(entry_path),
                    is_dir=is_dir,
                    category=classify_path(entry_path),
                    size_bytes=0 if is_dir else stat_info.st_size,
                    modified_ts=stat_info.st_mtime,
                    extension="" if is_dir else entry_path.suffix.lower(),
                )
            )

    items.sort(key=lambda x: (not x.is_dir, -x.modified_ts, x.name.lower()))
    return items


def format_size(size_bytes: int, is_dir: bool = False) -> str:
    """将字节数格式化为人类可读字符串。"""
    if is_dir:
        return "文件夹"
    size = float(size_bytes)
    for unit in ("B", "KB", "MB", "GB", "TB"):
        if size < 1024.0 or unit == "TB":
            return f"{size:.0f} {unit}" if unit == "B" else f"{size:.1f} {unit}"
        size /= 1024.0
    return f"{size_bytes} B"
