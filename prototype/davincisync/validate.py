"""Проверка безопасности настройки (раздел плана «Безопасность настройки»).

Пути приводятся к единому виду, затем проверяются по ВСЕМ проектам сразу:
  * назначение внутри источника и источник внутри назначения;
  * вложенные источники в одном проекте;
  * одна и та же папка под двумя путями;
  * одна и та же папка назначения в двух проектах.
"""
from __future__ import annotations

import os
import sys
from dataclasses import dataclass
from typing import List

from .model import DestKind, Project


def canonical(path: str) -> str:
    """Единый вид пути: абсолютный, ссылки раскрыты, без учёта регистра.
    На Windows здесь же подключённый сетевой диск переводится в UNC-путь
    (WNetGetUniversalName) — в прототипе не реализовано."""
    p = os.path.realpath(os.path.abspath(path))
    if sys.platform == "win32":
        p = os.path.normcase(p)
    else:
        p = p.casefold()
    return p.rstrip("\\/") or p


def _inside(child: str, parent: str) -> bool:
    if child == parent:
        return True
    return child.startswith(parent + os.sep)


@dataclass
class ConfigError:
    project: str
    message: str


def validate(projects: List[Project]) -> List[ConfigError]:
    errors: List[ConfigError] = []
    all_dests = []   # (project name, canonical dest)
    all_sources = []

    for p in projects:
        srcs = [(s, canonical(s.path)) for s in p.sources]
        dsts = [(d, canonical(d.path)) for d in p.destinations if d.kind == DestKind.LOCAL]

        for i, (a, ca) in enumerate(srcs):
            for b, cb in srcs[i + 1:]:
                if ca == cb:
                    errors.append(ConfigError(p.name, f"Источник «{a.path}» добавлен дважды (в том числе под другим путём)."))
                elif _inside(ca, cb) or _inside(cb, ca):
                    errors.append(ConfigError(p.name, f"Источники «{a.path}» и «{b.path}» вложены друг в друга."))
        for i, (a, ca) in enumerate(dsts):
            for b, cb in dsts[i + 1:]:
                if ca == cb:
                    errors.append(ConfigError(p.name, f"Назначение «{a.path}» добавлено дважды (в том числе под другим путём)."))
        all_sources += [(p.name, s.path, c) for s, c in srcs]
        all_dests += [(p.name, d.path, c) for d, c in dsts]

    for pn, dpath, cd in all_dests:
        for sn, spath, cs in all_sources:
            if _inside(cd, cs):
                errors.append(ConfigError(pn, f"Назначение «{dpath}» находится внутри источника «{spath}» (проект «{sn}»)."))
            elif _inside(cs, cd):
                errors.append(ConfigError(pn, f"Источник «{spath}» (проект «{sn}») находится внутри назначения «{dpath}»."))

    for i, (pa, da, ca) in enumerate(all_dests):
        for pb, db_, cb in all_dests[i + 1:]:
            if pa != pb and (ca == cb or _inside(ca, cb) or _inside(cb, ca)):
                errors.append(ConfigError(pa, f"Папку назначения «{da}» использует и проект «{pb}»."))
    return errors
