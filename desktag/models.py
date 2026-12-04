"""核心数据模型定义。"""

from __future__ import annotations

from dataclasses import dataclass
from enum import Enum
from typing import Optional


class MoveMode(str, Enum):
    """贴标签后的文件处理模式。"""

    MOVE = "move"  # 直接移动到目标目录
    MOVE_AND_SHORTCUT = "move_and_shortcut"  # 移动并在桌面保留 .lnk 快捷方式


class ConflictPolicy(str, Enum):
    """目标目录存在同名文件/文件夹时的处理策略。"""

    RENAME = "rename"  # 自动重命名，例如 报告 (1).docx
    OVERWRITE = "overwrite"  # 覆盖目标
    SKIP = "skip"  # 跳过不移动


class FileCategory(str, Enum):
    """桌面项目默认分类，用于桌面浏览与快速筛选。"""

    ALL = "全部"
    FOLDER = "文件夹"
    DOCUMENT = "文档"
    IMAGE = "图片"
    MEDIA = "音视频"
    ARCHIVE = "压缩包"
    APP = "程序与快捷方式"
    OTHER = "其他"


@dataclass
class TagRule:
    """标签及其绑定的目标文件系统位置。"""

    id: Optional[int]
    name: str
    target_dir: str
    color: str = "#2563EB"
    move_mode: MoveMode = MoveMode.MOVE
    conflict_policy: ConflictPolicy = ConflictPolicy.RENAME
    sort_order: int = 0
    created_at: str = ""


@dataclass
class MoveRecord:
    """文件移动历史记录，用于审计与一键撤销。"""

    id: Optional[int]
    tag_id: Optional[int]
    tag_name: str
    item_name: str
    is_dir: bool
    source_path: str
    dest_path: str
    shortcut_path: str = ""
    created_at: str = ""
    reverted: bool = False


@dataclass
class PendingTask:
    """因文件被占用等原因暂时失败的待迁移任务。"""

    id: Optional[int]
    source_path: str
    tag_id: int
    tag_name: str
    last_error: str = ""
    retry_count: int = 0
    created_at: str = ""


@dataclass
class DesktopItem:
    """桌面上的单个文件或文件夹条目。"""

    name: str
    path: str
    is_dir: bool
    category: FileCategory
    size_bytes: int
    modified_ts: float
    extension: str
