"""База учёта (SQLite).

Две независимые части:
  * постоянный учёт: записанные файлы, версии _OLD со временем замены,
    журнал начатых замен, кэш контрольных сумм, подавление повторных
    уведомлений — НЕ чистится по сроку;
  * журнал операций — хранит записи за последние 30 дней.

Копия учёта по каждому назначению лежит в самом назначении в файле-манифесте,
по нему база восстанавливается, если её потеряли.
"""
from __future__ import annotations

import json
import os
import shutil
import sqlite3
import time
from dataclasses import dataclass
from typing import Dict, Iterable, List, Optional

LOG_RETENTION_DAYS = 30
MANIFEST_NAME = ".davincisync-manifest.json"

SCHEMA = """
CREATE TABLE IF NOT EXISTS tracked (
    dest_id    TEXT NOT NULL,
    rel_key    TEXT NOT NULL,      -- путь в назначении, приведённый к ключу (регистр)
    rel_path   TEXT NOT NULL,      -- путь в назначении как есть
    source_id  TEXT NOT NULL,      -- из какого источника записан
    src_mtime  REAL NOT NULL,      -- дата изменения версии, которую записали
    size       INTEGER NOT NULL,
    sha256     TEXT NOT NULL,
    PRIMARY KEY (dest_id, rel_key)
);
CREATE TABLE IF NOT EXISTS old_versions (
    dest_id     TEXT NOT NULL,
    base_key    TEXT NOT NULL,     -- ключ основного файла
    old_path    TEXT NOT NULL,     -- путь файла _OLD в назначении
    replaced_at REAL NOT NULL,     -- когда эту версию заменили
    PRIMARY KEY (dest_id, old_path)
);
CREATE TABLE IF NOT EXISTS pending (
    id        INTEGER PRIMARY KEY AUTOINCREMENT,
    dest_id   TEXT NOT NULL,
    payload   TEXT NOT NULL,       -- JSON: шаги замены
    created   REAL NOT NULL
);
CREATE TABLE IF NOT EXISTS hash_cache (
    path   TEXT NOT NULL,
    size   INTEGER NOT NULL,
    mtime  REAL NOT NULL,
    algo   TEXT NOT NULL,
    digest TEXT NOT NULL,
    PRIMARY KEY (path, algo)
);
CREATE TABLE IF NOT EXISTS notified (
    key   TEXT PRIMARY KEY,
    state TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS log (
    ts         REAL NOT NULL,
    project_id TEXT,
    level      TEXT NOT NULL,      -- info / warning / error
    code       TEXT NOT NULL,
    message    TEXT NOT NULL
);
"""


@dataclass
class Tracked:
    dest_id: str
    rel_key: str
    rel_path: str
    source_id: str
    src_mtime: float
    size: int
    sha256: str


@dataclass
class OldVersion:
    dest_id: str
    base_key: str
    old_path: str
    replaced_at: float


class Database:
    def __init__(self, path: str):
        self.path = path
        self.conn = self._open(path)

    # ---- открытие, проверка целостности, резервная копия -----------------

    def _open(self, path: str) -> sqlite3.Connection:
        conn = sqlite3.connect(path)
        try:
            ok = conn.execute("PRAGMA integrity_check").fetchone()[0] == "ok"
        except sqlite3.DatabaseError:
            ok = False
        if not ok:
            conn.close()
            bak = path + ".bak"
            broken = path + ".broken-%d" % int(time.time())
            os.replace(path, broken)
            if os.path.exists(bak):
                shutil.copy2(bak, path)
            conn = sqlite3.connect(path)
        conn.executescript(SCHEMA)
        conn.commit()
        return conn

    def backup(self) -> None:
        """Резервная копия базы (вызывается после каждого запуска)."""
        dst = sqlite3.connect(self.path + ".bak")
        with dst:
            self.conn.backup(dst)
        dst.close()

    def close(self) -> None:
        self.conn.close()

    # ---- учёт записанных файлов -----------------------------------------

    def get_tracked(self, dest_id: str, rel_key: str) -> Optional[Tracked]:
        r = self.conn.execute(
            "SELECT dest_id, rel_key, rel_path, source_id, src_mtime, size, sha256 "
            "FROM tracked WHERE dest_id=? AND rel_key=?", (dest_id, rel_key)).fetchone()
        return Tracked(*r) if r else None

    def tracked_for_dest(self, dest_id: str) -> List[Tracked]:
        rows = self.conn.execute(
            "SELECT dest_id, rel_key, rel_path, source_id, src_mtime, size, sha256 "
            "FROM tracked WHERE dest_id=?", (dest_id,)).fetchall()
        return [Tracked(*r) for r in rows]

    def put_tracked(self, t: Tracked) -> None:
        self.conn.execute(
            "INSERT OR REPLACE INTO tracked VALUES (?,?,?,?,?,?,?)",
            (t.dest_id, t.rel_key, t.rel_path, t.source_id, t.src_mtime, t.size, t.sha256))
        self.conn.commit()

    def drop_tracked(self, dest_id: str, rel_key: str) -> None:
        self.conn.execute("DELETE FROM tracked WHERE dest_id=? AND rel_key=?", (dest_id, rel_key))
        self.conn.commit()

    def forget_source(self, source_id: str) -> None:
        """Источник удалён из проекта: записанные из него файлы становятся чужими."""
        self.conn.execute("DELETE FROM tracked WHERE source_id=?", (source_id,))
        self.conn.commit()

    def has_any_for_dest(self, dest_id: str) -> bool:
        return self.conn.execute(
            "SELECT 1 FROM tracked WHERE dest_id=? UNION SELECT 1 FROM old_versions WHERE dest_id=? LIMIT 1",
            (dest_id, dest_id)).fetchone() is not None

    # ---- версии _OLD -----------------------------------------------------

    def olds_for(self, dest_id: str, base_key: str) -> List[OldVersion]:
        rows = self.conn.execute(
            "SELECT dest_id, base_key, old_path, replaced_at FROM old_versions "
            "WHERE dest_id=? AND base_key=? ORDER BY replaced_at", (dest_id, base_key)).fetchall()
        return [OldVersion(*r) for r in rows]

    def all_old_paths(self, dest_id: str) -> List[str]:
        return [r[0] for r in self.conn.execute(
            "SELECT old_path FROM old_versions WHERE dest_id=?", (dest_id,))]

    def add_old(self, o: OldVersion) -> None:
        self.conn.execute("INSERT OR REPLACE INTO old_versions VALUES (?,?,?,?)",
                          (o.dest_id, o.base_key, o.old_path, o.replaced_at))
        self.conn.commit()

    def drop_old(self, dest_id: str, old_path: str) -> None:
        self.conn.execute("DELETE FROM old_versions WHERE dest_id=? AND old_path=?", (dest_id, old_path))
        self.conn.commit()

    # ---- журнал начатых замен -------------------------------------------

    def begin(self, dest_id: str, payload: dict) -> int:
        cur = self.conn.execute("INSERT INTO pending(dest_id, payload, created) VALUES (?,?,?)",
                                (dest_id, json.dumps(payload, ensure_ascii=False), time.time()))
        self.conn.commit()
        return cur.lastrowid

    def update_pending(self, pid: int, payload: dict) -> None:
        self.conn.execute("UPDATE pending SET payload=? WHERE id=?",
                          (json.dumps(payload, ensure_ascii=False), pid))
        self.conn.commit()

    def end(self, pid: int) -> None:
        self.conn.execute("DELETE FROM pending WHERE id=?", (pid,))
        self.conn.commit()

    def pending_for(self, dest_id: str) -> List[tuple]:
        return [(r[0], json.loads(r[1])) for r in self.conn.execute(
            "SELECT id, payload FROM pending WHERE dest_id=? ORDER BY id", (dest_id,))]

    # ---- кэш контрольных сумм -------------------------------------------

    def cached_hash(self, path: str, size: int, mtime: float, algo: str = "sha256") -> Optional[str]:
        r = self.conn.execute(
            "SELECT digest FROM hash_cache WHERE path=? AND algo=? AND size=? AND mtime=?",
            (path, algo, size, mtime)).fetchone()
        return r[0] if r else None

    def put_hash(self, path: str, size: int, mtime: float, digest: str, algo: str = "sha256") -> None:
        self.conn.execute("INSERT OR REPLACE INTO hash_cache VALUES (?,?,?,?,?)",
                          (path, size, mtime, algo, digest))
        self.conn.commit()

    # ---- подавление повторных уведомлений -------------------------------

    def should_notify(self, key: str, state: str) -> bool:
        """True, если по этому ключу ситуация новая или изменилась."""
        r = self.conn.execute("SELECT state FROM notified WHERE key=?", (key,)).fetchone()
        if r and r[0] == state:
            return False
        self.conn.execute("INSERT OR REPLACE INTO notified VALUES (?,?)", (key, state))
        self.conn.commit()
        return True

    def clear_notified(self, key: str) -> None:
        self.conn.execute("DELETE FROM notified WHERE key=?", (key,))
        self.conn.commit()

    # ---- журнал операций (30 дней) ---------------------------------------

    def log(self, project_id: Optional[str], level: str, code: str, message: str,
            ts: Optional[float] = None) -> None:
        self.conn.execute("INSERT INTO log VALUES (?,?,?,?,?)",
                          (ts if ts is not None else time.time(), project_id, level, code, message))
        self.conn.commit()

    def purge_log(self, now: Optional[float] = None) -> int:
        now = now if now is not None else time.time()
        cur = self.conn.execute("DELETE FROM log WHERE ts < ?", (now - LOG_RETENTION_DAYS * 86400,))
        self.conn.commit()
        return cur.rowcount

    def log_entries(self, project_id: Optional[str] = None) -> List[tuple]:
        if project_id:
            q = self.conn.execute("SELECT ts, level, code, message FROM log WHERE project_id=? ORDER BY ts",
                                  (project_id,))
        else:
            q = self.conn.execute("SELECT ts, level, code, message FROM log ORDER BY ts")
        return q.fetchall()

    # ---- манифест в назначении ------------------------------------------

    def export_manifest(self, dest_id: str) -> dict:
        return {
            "v": 1,
            "dest_id": dest_id,
            "tracked": [t.__dict__ for t in self.tracked_for_dest(dest_id)],
            "olds": [o.__dict__ for o in (OldVersion(*r) for r in self.conn.execute(
                "SELECT dest_id, base_key, old_path, replaced_at FROM old_versions WHERE dest_id=?",
                (dest_id,)))],
        }

    def import_manifest(self, data: dict) -> None:
        for t in data.get("tracked", []):
            self.put_tracked(Tracked(**t))
        for o in data.get("olds", []):
            self.add_old(OldVersion(**o))
