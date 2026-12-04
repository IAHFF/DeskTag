"""Windows Shell 集成：真实桌面路径获取、.lnk 快捷方式创建与右键菜单注册。"""

from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path
from typing import Tuple

try:
    import winreg
except ImportError:  # pragma: no cover - 仅 Windows 可用
    winreg = None  # type: ignore[assignment]


CONTEXT_MENU_KEY_NAME = "DeskTagArchive"
CONTEXT_MENU_LABEL = "DeskTag：贴标签并归档..."
CONTEXT_MENU_ROOTS = (
    r"Software\Classes\*\shell",
    r"Software\Classes\Directory\shell",
)


def get_desktop_dir() -> Path:
    """获取当前用户真实桌面路径（兼容 OneDrive 重定向或自定义位置）。"""
    try:
        from win32com.shell import shell, shellcon  # type: ignore

        desktop = shell.SHGetFolderPath(0, shellcon.CSIDL_DESKTOPDIRECTORY, None, 0)
        if desktop and Path(desktop).exists():
            return Path(desktop)
    except Exception:
        pass

    fallback = Path.home() / "Desktop"
    return fallback


def create_shortcut(target_path: str | Path, shortcut_path: str | Path) -> Path:
    """在指定路径创建 Windows .lnk 快捷方式。"""
    target = Path(target_path).resolve()
    lnk_path = Path(shortcut_path)
    if lnk_path.suffix.lower() != ".lnk":
        lnk_path = lnk_path.with_name(lnk_path.name + ".lnk")

    try:
        import pythoncom  # type: ignore
        import win32com.client  # type: ignore

        pythoncom.CoInitialize()
        shell = None
        shortcut = None
        try:
            shell = win32com.client.Dispatch("WScript.Shell")
            shortcut = shell.CreateShortCut(str(lnk_path))
            shortcut.Targetpath = str(target)
            shortcut.WorkingDirectory = str(target if target.is_dir() else target.parent)
            shortcut.Description = f"DeskTag 归档快捷方式 -> {target}"
            shortcut.save()
        finally:
            # 必须在 CoUninitialize 之前释放 COM 对象引用，否则退出作用域释放指针时会触发 access violation
            shortcut = None
            shell = None
            pythoncom.CoUninitialize()
    except Exception as exc:
        raise RuntimeError(f"创建快捷方式失败: {exc}") from exc

    return lnk_path


def open_in_explorer(path: str | Path, select_item: bool = False) -> None:
    """在 Windows 资源管理器中打开目录，或高亮定位指定文件。"""
    target = Path(path)
    if not target.exists():
        return
    try:
        if select_item:
            subprocess.Popen(["explorer", f"/select,{target}"])
        else:
            os.startfile(str(target))  # type: ignore[attr-defined]
    except Exception:
        pass


def _build_launch_command() -> str:
    """构造右键菜单回调命令，优先使用无控制台窗口的 pythonw.exe。"""
    if getattr(sys, "frozen", False):
        return f'"{sys.executable}" --tag-files "%1"'

    exe = Path(sys.executable)
    pythonw = exe.with_name("pythonw.exe")
    launcher = pythonw if pythonw.exists() else exe
    project_root = Path(__file__).resolve().parent.parent
    entry_script = project_root / "main.py"
    return f'"{launcher}" "{entry_script}" --tag-files "%1"'


def is_context_menu_registered() -> bool:
    """检查当前用户右键菜单是否已注册 DeskTag 入口。"""
    if winreg is None:
        return False
    try:
        with winreg.OpenKey(
            winreg.HKEY_CURRENT_USER,
            f"{CONTEXT_MENU_ROOTS[0]}\\{CONTEXT_MENU_KEY_NAME}",
            0,
            winreg.KEY_READ,
        ):
            return True
    except OSError:
        return False


def register_context_menu() -> Tuple[bool, str]:
    """向 HKCU 注册文件与文件夹右键菜单（免管理员权限）。"""
    if winreg is None:
        return False, "当前环境不支持 Windows 注册表操作"

    cmd = _build_launch_command()
    try:
        for root_subkey in CONTEXT_MENU_ROOTS:
            base_key_path = f"{root_subkey}\\{CONTEXT_MENU_KEY_NAME}"
            with winreg.CreateKey(winreg.HKEY_CURRENT_USER, base_key_path) as key:
                winreg.SetValueEx(key, "", 0, winreg.REG_SZ, CONTEXT_MENU_LABEL)
                # 使用系统自带的标签/文件夹图标
                winreg.SetValueEx(key, "Icon", 0, winreg.REG_SZ, "shell32.dll,-16763")
            with winreg.CreateKey(winreg.HKEY_CURRENT_USER, f"{base_key_path}\\command") as cmd_key:
                winreg.SetValueEx(cmd_key, "", 0, winreg.REG_SZ, cmd)
        return True, "已成功注册 Windows 右键菜单（支持文件和文件夹）"
    except OSError as exc:
        return False, f"注册右键菜单失败：{exc}"


def unregister_context_menu() -> Tuple[bool, str]:
    """从 HKCU 移除 DeskTag 右键菜单项。"""
    if winreg is None:
        return False, "当前环境不支持 Windows 注册表操作"

    try:
        for root_subkey in CONTEXT_MENU_ROOTS:
            base_key_path = f"{root_subkey}\\{CONTEXT_MENU_KEY_NAME}"
            for sub in (f"{base_key_path}\\command", base_key_path):
                try:
                    winreg.DeleteKey(winreg.HKEY_CURRENT_USER, sub)
                except FileNotFoundError:
                    pass
        return True, "已移除 Windows 右键菜单"
    except OSError as exc:
        return False, f"移除右键菜单失败：{exc}"
