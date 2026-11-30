"""Доступ к файлам: чтение источника и работа с локальным/сетевым назначением.

Облачные назначения в прототипе не реализованы (этап 7 плана): у них будет
тот же набор операций, но через API сервиса.
"""
from __future__ import annotations

import errno
import hashlib
import os
import stat
import sys
import uuid
from dataclasses import dataclass
from typing import Iterator, List, Optional, Tuple

IS_WINDOWS = sys.platform == "win32"
CHUNK = 1024 * 1024
MAX_NAME = 255


class LockedError(Exception):
    """Файл источника занят другой программой (в него могут писать)."""


class SourceChangedError(Exception):
    """Файл источника изменился во время копирования."""


def long_path(p: str) -> str:
    """Windows: префикс \\\\?\\ снимает ограничение 260 символов."""
    if not IS_WINDOWS:
        return p
    p = os.path.abspath(p)
    if p.startswith("\\\\?\\"):
        return p
    if p.startswith("\\\\"):
        return "\\\\?\\UNC\\" + p[2:]
    return "\\\\?\\" + p


def key_of(rel: str) -> str:
    """Ключ пути: Windows не различает регистр, разделитель — '/'."""
    return rel.replace("\\", "/").casefold()


def is_link_or_junction(path: str) -> bool:
    try:
        if os.path.islink(path):
            return True
        if hasattr(os.path, "isjunction") and os.path.isjunction(path):
            return True
    except OSError:
        return True
    return False


@dataclass
class FileInfo:
    rel: str        # путь внутри корня, через '/'
    size: int
    mtime: float


def scan_tree(root: str) -> Tuple[List[FileInfo], List[str], List[str]]:
    """Обход папки без захода в ссылки и точки соединения.
    Возвращает (файлы, папки, ошибки)."""
    files: List[FileInfo] = []
    dirs: List[str] = []
    errors: List[str] = []

    def onerror(e: OSError) -> None:
        errors.append(f"{e.filename}: {e.strerror}")

    for cur, dnames, fnames in os.walk(long_path(root), onerror=onerror, followlinks=False):
        rel_cur = os.path.relpath(cur, long_path(root))
        rel_cur = "" if rel_cur == "." else rel_cur.replace("\\", "/")
        keep = []
        for d in dnames:
            if is_link_or_junction(os.path.join(cur, d)):
                continue
            keep.append(d)
            dirs.append(f"{rel_cur}/{d}" if rel_cur else d)
        dnames[:] = keep
        for f in fnames:
            full = os.path.join(cur, f)
            if is_link_or_junction(full):
                continue
            try:
                st = os.stat(full)
            except OSError as e:
                errors.append(f"{full}: {e.strerror}")
                continue
            files.append(FileInfo(rel=f"{rel_cur}/{f}" if rel_cur else f,
                                  size=st.st_size, mtime=st.st_mtime))
    return files, dirs, errors


# --------------------------------------------------------------------------
# Чтение источника с запретом записи для других программ
# --------------------------------------------------------------------------

def open_source(path: str):
    """Открывает файл источника так, чтобы другие программы не могли в него
    писать, пока мы читаем. Если это невозможно — LockedError."""
    if IS_WINDOWS:
        import ctypes
        import msvcrt
        from ctypes import wintypes
        GENERIC_READ = 0x80000000
        FILE_SHARE_READ = 0x1
        OPEN_EXISTING = 3
        INVALID = wintypes.HANDLE(-1).value
        k32 = ctypes.WinDLL("kernel32", use_last_error=True)
        k32.CreateFileW.restype = wintypes.HANDLE
        h = k32.CreateFileW(long_path(path), GENERIC_READ, FILE_SHARE_READ, None,
                            OPEN_EXISTING, 0, None)
        if h == INVALID:
            err = ctypes.get_last_error()
            if err in (32, 33):  # ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
                raise LockedError(path)
            raise ctypes.WinError(err)
        fd = msvcrt.open_osfhandle(h, os.O_RDONLY | os.O_BINARY)
        return os.fdopen(fd, "rb")
    return open(path, "rb")


def file_sha256(path: str) -> str:
    h = hashlib.sha256()
    with open(long_path(path), "rb") as f:
        for chunk in iter(lambda: f.read(CHUNK), b""):
            h.update(chunk)
    return h.hexdigest()


# --------------------------------------------------------------------------
# Локальное / сетевое назначение
# --------------------------------------------------------------------------

class LocalStorage:
    def __init__(self, root: str):
        self.root = root

    def abs(self, rel: str) -> str:
        return os.path.join(self.root, *rel.split("/"))

    def available(self) -> bool:
        return os.path.isdir(long_path(self.root))

    def stat(self, rel: str) -> Optional[FileInfo]:
        try:
            st = os.stat(long_path(self.abs(rel)))
        except FileNotFoundError:
            return None
        if stat.S_ISDIR(st.st_mode):
            return None
        return FileInfo(rel=rel, size=st.st_size, mtime=st.st_mtime)

    def exists(self, rel: str) -> bool:
        return os.path.lexists(long_path(self.abs(rel)))

    def actual_rel(self, rel: str) -> Optional[str]:
        """Путь в назначении с тем регистром, который реально на диске
        (последний компонент). None — файла нет."""
        parent, _, name = rel.rpartition("/")
        try:
            names = os.listdir(long_path(self.abs(parent) if parent else self.root))
        except OSError:
            return None
        for n in names:
            if n == name:
                return rel
        for n in names:
            if n.casefold() == name.casefold():
                return f"{parent}/{n}" if parent else n
        return None

    def makedirs(self, rel: str) -> None:
        os.makedirs(long_path(self.abs(rel)), exist_ok=True)

    def rename(self, src_rel: str, dst_rel: str) -> None:
        os.replace(long_path(self.abs(src_rel)), long_path(self.abs(dst_rel)))

    def delete(self, rel: str) -> None:
        try:
            os.remove(long_path(self.abs(rel)))
        except FileNotFoundError:
            pass

    def free_bytes(self) -> int:
        import shutil
        return shutil.disk_usage(long_path(self.root)).free

    def temp_rel_for(self, rel: str) -> str:
        parent = rel.rpartition("/")[0]
        name = f"~sync.{uuid.uuid4().hex}.tmp"
        return f"{parent}/{name}" if parent else name

    def write_from_source(self, src_path: str, tmp_rel: str, src_size: int,
                          src_mtime: float) -> str:
        """Шаг 1: копирует источник во временный файл, считая сумму на лету.
        Возвращает sha256 прочитанных байтов. Проверяет, что источник не
        менялся во время чтения."""
        h = hashlib.sha256()
        dst = long_path(self.abs(tmp_rel))
        with open_source(src_path) as fin, open(dst, "wb") as fout:
            for chunk in iter(lambda: fin.read(CHUNK), b""):
                h.update(chunk)
                fout.write(chunk)
            fout.flush()
            os.fsync(fout.fileno())
        st = os.stat(long_path(src_path))
        if st.st_size != src_size or abs(st.st_mtime - src_mtime) > 1e-6:
            self.delete(tmp_rel)
            raise SourceChangedError(src_path)
        os.utime(dst, (src_mtime, src_mtime))
        return h.hexdigest()

    def hash(self, rel: str) -> str:
        return file_sha256(self.abs(rel))


def name_too_long(rel: str) -> bool:
    return any(len(part) > MAX_NAME for part in rel.split("/"))


def is_no_space(e: OSError) -> bool:
    return e.errno == errno.ENOSPC or getattr(e, "winerror", None) in (39, 112)
