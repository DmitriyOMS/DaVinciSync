"""Модель настроек: проекты, источники, назначения.

Все объекты имеют постоянные идентификаторы (uuid), к которым привязан учёт
в базе. Имена можно менять — учёт не теряется.
"""
from __future__ import annotations

import json
import os
import shutil
import uuid
from dataclasses import asdict, dataclass, field
from enum import Enum
from typing import List, Optional


def new_id() -> str:
    return uuid.uuid4().hex


class ScheduleKind(str, Enum):
    OFF = "off"
    EVERY_N_HOURS = "every_n_hours"
    DAILY = "daily"
    WEEKDAYS = "weekdays"


@dataclass
class Schedule:
    kind: ScheduleKind = ScheduleKind.OFF
    every_hours: int = 0          # для EVERY_N_HOURS
    time: str = ""                # "HH:MM" для DAILY / WEEKDAYS
    weekdays: List[int] = field(default_factory=list)  # 0=пн … 6=вс


@dataclass
class Source:
    path: str
    enabled: bool = True
    id: str = field(default_factory=new_id)

    @property
    def folder_name(self) -> str:
        """Имя папки, под которым источник попадает в назначение."""
        p = os.path.normpath(self.path).rstrip("\\/")
        name = os.path.basename(p)
        if not name:  # корень диска / шары: D:\ -> "D"
            name = p.replace(":", "").replace("\\", "").replace("/", "") or "root"
        return name


class DestKind(str, Enum):
    LOCAL = "local"       # локальная или сетевая папка
    YANDEX = "yandex"
    ONEDRIVE = "onedrive"
    GDRIVE = "gdrive"


@dataclass
class Destination:
    path: str
    kind: DestKind = DestKind.LOCAL
    enabled: bool = True
    id: str = field(default_factory=new_id)


@dataclass
class Project:
    name: str
    sources: List[Source] = field(default_factory=list)
    destinations: List[Destination] = field(default_factory=list)
    enabled: bool = True
    schedule: Schedule = field(default_factory=Schedule)
    id: str = field(default_factory=new_id)

    def duplicate(self, new_name: str) -> "Project":
        """Копия проекта: источники копируются, назначения очищаются
        (двум проектам нельзя писать в одну папку)."""
        return Project(
            name=new_name,
            sources=[Source(path=s.path, enabled=s.enabled) for s in self.sources],
            destinations=[],
            enabled=self.enabled,
            schedule=Schedule(**asdict(self.schedule)),
        )


# --------------------------------------------------------------------------
# Хранение настроек: JSON + резервная копия
# --------------------------------------------------------------------------

def _project_to_dict(p: Project) -> dict:
    d = asdict(p)
    d["schedule"]["kind"] = p.schedule.kind.value
    for dd, dest in zip(d["destinations"], p.destinations):
        dd["kind"] = dest.kind.value
    return d


def _project_from_dict(d: dict) -> Project:
    sch = d.get("schedule") or {}
    return Project(
        name=d["name"],
        id=d["id"],
        enabled=d.get("enabled", True),
        sources=[Source(**s) for s in d.get("sources", [])],
        destinations=[
            Destination(path=x["path"], kind=DestKind(x.get("kind", "local")),
                        enabled=x.get("enabled", True), id=x["id"])
            for x in d.get("destinations", [])
        ],
        schedule=Schedule(kind=ScheduleKind(sch.get("kind", "off")),
                          every_hours=sch.get("every_hours", 0),
                          time=sch.get("time", ""),
                          weekdays=list(sch.get("weekdays", []))),
    )


def save_projects(path: str, projects: List[Project]) -> None:
    """Пишет настройки атомарно и держит резервную копию предыдущей версии."""
    data = {"v": 1, "projects": [_project_to_dict(p) for p in projects]}
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
        f.flush()
        os.fsync(f.fileno())
    if os.path.exists(path):
        shutil.copy2(path, path + ".bak")
    os.replace(tmp, path)


def load_projects(path: str) -> List[Project]:
    """Читает настройки; если основной файл испорчен — берёт резервную копию."""
    for candidate in (path, path + ".bak"):
        try:
            with open(candidate, encoding="utf-8") as f:
                data = json.load(f)
            return [_project_from_dict(d) for d in data.get("projects", [])]
        except FileNotFoundError:
            continue
        except (json.JSONDecodeError, KeyError, ValueError):
            continue
    return []
