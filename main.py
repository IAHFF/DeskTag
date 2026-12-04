"""DeskTag 命令行与桌面启动脚本。"""

from __future__ import annotations

import sys

from desktag.app import run_app

if __name__ == "__main__":
    raise SystemExit(run_app())
