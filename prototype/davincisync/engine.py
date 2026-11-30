"""Движок сверки и копирования (этап 1 плана).

Выполняет один проект: сканирует источники, сверяет с назначениями по учёту,
спрашивает пользователя через объект Ui (при ручном запуске) или принимает
решения по правилам расписания, и выполняет действия с записью через
временный файл в строгом порядке из пяти шагов.
"""
from __future__ import annotations

import os
import time
from dataclasses import dataclass, field
from enum import Enum
from typing import Callable, Dict, List, Optional, Tuple

from .db import MANIFEST_NAME, Database, OldVersion, Tracked
from .model import DestKind, Destination, Project, Source
from .storage import (FileInfo, LocalStorage, LockedError, SourceChangedError,
                      is_no_space, key_of, long_path, name_too_long, scan_tree)

MTIME_TOLERANCE = 2.0          # с, допуск при сравнении дат
VERIFY_ATTEMPTS = 3            # попыток записи с проверкой
OLD_KEEP = 3                   # сколько версий _OLD хранить
THRESHOLD_SHARE = 0.20         # порог пустого источника — доля...
THRESHOLD_MIN = 50             # ...и минимум файлов


class Mode(str, Enum):
    MANUAL = "manual"
    SCHEDULED = "scheduled"


class Answer(str, Enum):
    YES = "yes"
    YES_ALL = "yes_all"
    NO = "no"
    CANCEL = "cancel"


class CancelProject(Exception):
    pass


@dataclass
class DestEntry:
    """Строка в диалоге: назначение и даты версий."""
    dest_path: str
    source_mtime: float
    dest_mtime: float


class Ui:
    """Обратные вызовы интерфейса. По умолчанию — поведение без пользователя."""

    def confirm_replace(self, rel: str, entries: List[DestEntry]) -> Answer:
        return Answer.YES

    def confirm_dest_newer(self, rel: str, entries: List[DestEntry]) -> Answer:
        return Answer.NO

    def confirm_threshold(self, source: Source, missing: int, total: int) -> bool:
        return False

    def progress(self, event: str, **data) -> None:
        pass

    def notify(self, title: str, text: str) -> None:
        pass


@dataclass
class Report:
    copied: int = 0
    replaced: int = 0
    moved_to_old: int = 0
    skipped: int = 0
    errors: int = 0
    cancelled: bool = False
    warnings: List[str] = field(default_factory=list)
    error_messages: List[str] = field(default_factory=list)


# --------------------------------------------------------------------------
# Внутренние структуры
# --------------------------------------------------------------------------

@dataclass
class Candidate:
    source: Source
    abs_path: str
    info: FileInfo


class Act(str, Enum):
    COPY = "copy"              # файла нет в назначении
    REPLACE = "replace"        # в источнике новее (или чужой файл старее)
    DEST_NEWER = "dest_newer"  # в назначении новее
    DELETE = "delete"          # удалён в источнике -> в _OLD
    FORGET = "forget"          # удалён и в источнике, и в назначении -> убрать из учёта
    RENAME_CASE = "rename_case"
    ADOPT = "adopt"            # чужой файл совпадает с источником -> под учёт


@dataclass
class Action:
    act: Act
    dest: Destination
    rel: str                   # путь в назначении (как должен быть)
    key: str
    cand: Optional[Candidate] = None
    dest_info: Optional[FileInfo] = None
    tracked: Optional[Tracked] = None
    actual_rel: Optional[str] = None


class Engine:
    def __init__(self, db: Database, ui: Optional[Ui] = None,
                 now: Callable[[], float] = time.time):
        self.db = db
        self.ui = ui or Ui()
        self.now = now

    # ======================================================================
    # Публичный вход
    # ======================================================================

    def run(self, project: Project, mode: Mode) -> Report:
        rep = Report()
        self.db.purge_log(self.now())
        self._log(project, "info", "run_start", f"Запуск проекта ({mode.value})")
        self.ui.progress("project_started", project=project.name)
        yes_all_replace = False
        yes_all_newer = False

        groups, available_sources, files_by_group, dirs_by_group = self._scan(project, mode, rep)

        dests: List[Tuple[Destination, LocalStorage]] = []
        for d in project.destinations:
            if not d.enabled:
                continue
            if d.kind != DestKind.LOCAL:
                self._warn(project, mode, rep, "dest_unavailable",
                           f"Назначение {d.path}: облака в прототипе не поддерживаются, пропущено.")
                continue
            st = LocalStorage(d.path)
            if not st.available():
                self._warn(project, mode, rep, "dest_unavailable",
                           f"Назначение {d.path} недоступно, копирование туда пропущено.")
                continue
            self._prepare_dest(project, d, st, rep)
            dests.append((d, st))

        # --- план действий по всем назначениям ---
        per_file: Dict[str, List[Action]] = {}
        for d, st in dests:
            actions = self._plan_dest(project, mode, d, st, groups, available_sources,
                                      files_by_group, rep)
            for a in actions:
                per_file.setdefault(a.key, []).append(a)
            for gname, dirs in dirs_by_group.items():
                for rd in dirs:
                    try:
                        st.makedirs(f"{gname}/{rd}")
                    except OSError:
                        pass

        if not self._check_space(project, mode, dests, per_file, rep):
            failed = {d.id for d, _ in dests if getattr(d, "_no_space", False)}
            per_file = {k: [a for a in v if a.dest.id not in failed] for k, v in per_file.items()}

        storages = {d.id: st for d, st in dests}
        failed_dests: set = set()

        try:
            for key in sorted(per_file):
                acts = [a for a in per_file[key] if a.dest.id not in failed_dests]
                if not acts:
                    continue
                # один диалог на файл для всех назначений
                repl = [a for a in acts if a.act == Act.REPLACE]
                newer = [a for a in acts if a.act == Act.DEST_NEWER]
                if repl and mode == Mode.MANUAL and not yes_all_replace:
                    ans = self.ui.confirm_replace(repl[0].rel, [self._entry(a) for a in repl])
                    if ans == Answer.CANCEL:
                        raise CancelProject()
                    if ans == Answer.YES_ALL:
                        yes_all_replace = True
                    if ans == Answer.NO:
                        for a in repl:
                            a.act = None  # пропуск
                            rep.skipped += 1
                if newer:
                    if mode == Mode.SCHEDULED:
                        for a in newer:
                            self._warn(project, mode, rep, "dest_newer",
                                       f"{a.rel}: в назначении {a.dest.path} более новая версия, пропущено.",
                                       notify_key=f"newer:{a.dest.id}:{a.key}",
                                       state=str(a.dest_info.mtime if a.dest_info else ""))
                            a.act = None
                            rep.skipped += 1
                    else:
                        if yes_all_newer:
                            ans = Answer.YES
                        else:
                            ans = self.ui.confirm_dest_newer(newer[0].rel, [self._entry(a) for a in newer])
                        if ans == Answer.CANCEL:
                            raise CancelProject()
                        if ans == Answer.YES_ALL:
                            yes_all_newer = True
                        if ans in (Answer.YES, Answer.YES_ALL):
                            for a in newer:
                                a.act = Act.REPLACE
                        else:
                            for a in newer:
                                a.act = None
                                rep.skipped += 1

                for a in acts:
                    if a.act is None:
                        continue
                    try:
                        self._execute(project, mode, a, storages[a.dest.id], rep)
                    except OSError as e:
                        failed_dests.add(a.dest.id)
                        reason = "нет места" if is_no_space(e) else (e.strerror or str(e))
                        self._error(project, mode, rep, "dest_failed",
                                    f"Назначение {a.dest.path}: {reason}. Копирование туда прекращено.")
        except CancelProject:
            rep.cancelled = True
            self._log(project, "warning", "cancelled", "Выполнение проекта отменено пользователем")

        for d, st in dests:
            self._write_manifest(d, st)
        self.db.backup()
        self.ui.progress("project_finished", project=project.name, report=rep)
        self._log(project, "info", "run_end",
                  f"Готово: скопировано {rep.copied}, заменено {rep.replaced}, в _OLD {rep.moved_to_old}, "
                  f"пропущено {rep.skipped}, ошибок {rep.errors}")
        return rep

    # ======================================================================
    # Сканирование источников и объединение одноимённых папок
    # ======================================================================

    def _scan(self, project: Project, mode: Mode, rep: Report):
        groups: Dict[str, List[Source]] = {}       # ключ имени папки -> источники по порядку
        group_name: Dict[str, str] = {}
        available: Dict[str, bool] = {}
        for s in project.sources:
            gk = s.folder_name.casefold()
            groups.setdefault(gk, []).append(s)
            group_name.setdefault(gk, s.folder_name)
            if not s.enabled:
                available[s.id] = False
                continue
            ok = os.path.isdir(long_path(s.path))
            available[s.id] = ok
            if not ok:
                self._warn(project, mode, rep, "source_unavailable",
                           f"Источник {s.path} недоступен, пропущен.",
                           notify_key=f"srcunav:{s.id}", state="down")
            else:
                self.db.clear_notified(f"srcunav:{s.id}")

        files_by_group: Dict[str, Dict[str, List[Candidate]]] = {}
        dirs_by_group: Dict[str, List[str]] = {}
        for gk, srcs in groups.items():
            files: Dict[str, List[Candidate]] = {}
            dirs: List[str] = []
            for s in srcs:
                if not available[s.id]:
                    continue
                infos, sdirs, errs = scan_tree(s.path)
                for e in errs:
                    self._warn(project, mode, rep, "scan_error", f"Не удалось прочитать: {e}")
                for fi in infos:
                    files.setdefault(key_of(fi.rel), []).append(
                        Candidate(s, os.path.join(s.path, *fi.rel.split("/")), fi))
                dirs += sdirs
            files_by_group[gk] = files
            dirs_by_group[group_name[gk]] = sorted(set(dirs))
        return ({gk: (group_name[gk], srcs) for gk, srcs in groups.items()},
                available, files_by_group, dirs_by_group)

    @staticmethod
    def _winner(cands: List[Candidate], order: List[Source]) -> Candidate:
        """Самая новая версия; при равной дате — источник выше в списке."""
        pos = {s.id: i for i, s in enumerate(order)}
        best = cands[0]
        for c in cands[1:]:
            if c.info.mtime > best.info.mtime + MTIME_TOLERANCE:
                best = c
            elif abs(c.info.mtime - best.info.mtime) <= MTIME_TOLERANCE and pos[c.source.id] < pos[best.source.id]:
                best = c
        return best

    # ======================================================================
    # Подготовка назначения: восстановление учёта и прерванных замен
    # ======================================================================

    def _prepare_dest(self, project: Project, d: Destination, st: LocalStorage, rep: Report) -> None:
        if not self.db.has_any_for_dest(d.id):
            mpath = st.abs(MANIFEST_NAME)
            if os.path.exists(long_path(mpath)):
                import json
                try:
                    with open(long_path(mpath), encoding="utf-8") as f:
                        data = json.load(f)
                    if data.get("dest_id") == d.id:
                        self.db.import_manifest(data)
                        self._log(project, "warning", "db_restored",
                                  f"Учёт назначения {d.path} восстановлен из манифеста.")
                except (OSError, ValueError, TypeError):
                    pass
        for pid, payload in self.db.pending_for(d.id):
            self._recover(d, st, pid, payload)
            self._log(project, "warning", "recovered",
                      f"Доведена прерванная замена {payload.get('target')} в {d.path}.")

    def _write_manifest(self, d: Destination, st: LocalStorage) -> None:
        import json
        data = self.db.export_manifest(d.id)
        tmp = st.abs(MANIFEST_NAME + ".tmp")
        try:
            with open(long_path(tmp), "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False)
            os.replace(long_path(tmp), long_path(st.abs(MANIFEST_NAME)))
        except OSError:
            pass

    # ======================================================================
    # План действий для одного назначения
    # ======================================================================

    def _plan_dest(self, project, mode, d, st, groups, available, files_by_group, rep) -> List[Action]:
        actions: List[Action] = []
        tracked_all = {t.rel_key: t for t in self.db.tracked_for_dest(d.id)}

        for gk, (gname, srcs) in groups.items():
            files = files_by_group.get(gk, {})
            prefix_key = key_of(gname) + "/"

            # --- файлы, которые есть в источниках ---
            for fk, cands in files.items():
                w = self._winner(cands, srcs)
                rel = f"{gname}/{w.info.rel}"
                key = prefix_key + fk
                if name_too_long(rel + "_OLD99"):
                    self._warn(project, mode, rep, "name_too_long", f"{rel}: имя слишком длинное, пропущено.")
                    rep.skipped += 1
                    continue
                tr = tracked_all.get(key)
                actual = st.actual_rel(rel)
                di = st.stat(actual) if actual else None

                if di is None:
                    actions.append(Action(Act.COPY, d, rel, key, w, None, tr))
                    continue
                if actual != rel and tr is not None and actual.casefold() == rel.casefold():
                    actions.append(Action(Act.RENAME_CASE, d, rel, key, w, di, tr, actual))
                    actual = rel  # после переименования продолжаем сравнение
                diff = w.info.mtime - di.mtime
                if abs(diff) <= MTIME_TOLERANCE and w.info.size == di.size:
                    if tr is None:
                        actions.append(Action(Act.ADOPT, d, rel, key, w, di, None, actual))
                    continue
                if diff > MTIME_TOLERANCE or (abs(diff) <= MTIME_TOLERANCE and w.info.size != di.size):
                    actions.append(Action(Act.REPLACE, d, rel, key, w, di, tr, actual))
                    continue
                # в назначении новее
                group_ids = {s.id for s in srcs}
                if tr is not None and tr.source_id in group_ids and tr.source_id != w.source.id \
                        and abs(tr.src_mtime - di.mtime) <= MTIME_TOLERANCE:
                    # объединённая группа: самую новую версию удалили в одном источнике —
                    # в назначении остаётся самая новая
                    continue
                if d.kind != DestKind.LOCAL:
                    actions.append(Action(Act.REPLACE, d, rel, key, w, di, tr, actual))  # облако: источник главный
                else:
                    actions.append(Action(Act.DEST_NEWER, d, rel, key, w, di, tr, actual))

            # --- файлы из учёта, которых нет ни в одном доступном источнике группы ---
            by_source: Dict[str, List[Tracked]] = {}
            total_by_source: Dict[str, int] = {}
            for k, t in tracked_all.items():
                if not k.startswith(prefix_key):
                    continue
                total_by_source[t.source_id] = total_by_source.get(t.source_id, 0) + 1
                if k[len(prefix_key):] in files:
                    continue
                if not available.get(t.source_id, False):
                    continue  # источник недоступен, выключен или удалён — файлы не трогаем
                by_source.setdefault(t.source_id, []).append(t)

            for sid, gone in by_source.items():
                total = total_by_source.get(sid, 0)
                src = next(s for s in srcs if s.id == sid)
                if total and len(gone) / total > THRESHOLD_SHARE and len(gone) >= THRESHOLD_MIN:
                    allow = False
                    if mode == Mode.MANUAL:
                        allow = self._threshold_answer(src, len(gone), total)
                    if not allow:
                        self._warn(project, mode, rep, "threshold",
                                   f"Источник {src.path}: {len(gone)} из {total} файлов выглядят удалёнными. "
                                   f"Перенос в _OLD отложен.",
                                   notify_key=f"thr:{d.id}:{sid}", state=str(len(gone)))
                        continue
                for t in gone:
                    actual = st.actual_rel(t.rel_path)
                    if actual is None:
                        actions.append(Action(Act.FORGET, d, t.rel_path, t.rel_key, tracked=t))
                    else:
                        actions.append(Action(Act.DELETE, d, t.rel_path, t.rel_key,
                                              dest_info=st.stat(actual), tracked=t, actual_rel=actual))
        return actions

    def _threshold_answer(self, src: Source, missing: int, total: int) -> bool:
        cache = getattr(self, "_thr_cache", None)
        if cache is None:
            cache = self._thr_cache = {}
        if src.id not in cache:
            cache[src.id] = self.ui.confirm_threshold(src, missing, total)
        return cache[src.id]

    def _check_space(self, project, mode, dests, per_file, rep) -> bool:
        ok = True
        for d, st in dests:
            need = 0
            biggest = 0
            for acts in per_file.values():
                for a in acts:
                    if a.dest.id == d.id and a.act in (Act.COPY, Act.REPLACE, Act.DEST_NEWER) and a.cand:
                        need += a.cand.info.size
                        biggest = max(biggest, a.cand.info.size)
            try:
                free = st.free_bytes()
            except OSError:
                continue
            if need + biggest > free:
                setattr(d, "_no_space", True)
                self._error(project, mode, rep, "no_space",
                            f"В назначении {d.path} не хватает места: нужно {need + biggest} байт, свободно {free}.")
                ok = False
        return ok

    # ======================================================================
    # Выполнение действий
    # ======================================================================

    def _execute(self, project, mode, a: Action, st: LocalStorage, rep: Report) -> None:
        if a.act == Act.RENAME_CASE:
            tmp = st.temp_rel_for(a.rel)
            st.rename(a.actual_rel, tmp)         # смена только регистра — через промежуточное имя
            st.rename(tmp, a.rel)
            if a.tracked:
                a.tracked.rel_path = a.rel
                self.db.put_tracked(a.tracked)
            a.actual_rel = a.rel
            self._log(project, "info", "renamed", f"{a.rel}: изменён регистр имени")
            return
        if a.act == Act.ADOPT:
            self.db.put_tracked(Tracked(a.dest.id, a.key, a.rel, a.cand.source.id,
                                        a.cand.info.mtime, a.cand.info.size, st.hash(a.actual_rel or a.rel)))
            return
        if a.act == Act.FORGET:
            self.db.drop_tracked(a.dest.id, a.key)
            return
        if a.act == Act.DELETE:
            self._move_to_old(a.dest, st, a.actual_rel or a.rel, a.key)
            self.db.drop_tracked(a.dest.id, a.key)
            rep.moved_to_old += 1
            self._log(project, "info", "deleted", f"{a.rel}: удалён в источнике, сохранён как _OLD")
            self.ui.progress("file_done", dest=a.dest.path, rel=a.rel, act="old")
            return
        if a.act in (Act.COPY, Act.REPLACE):
            self._copy_with_replace(project, mode, a, st, rep)

    def _copy_with_replace(self, project, mode, a: Action, st: LocalStorage, rep: Report) -> None:
        c = a.cand
        self.ui.progress("file_started", dest=a.dest.path, rel=a.rel, size=c.info.size)
        parent = a.rel.rpartition("/")[0]
        if parent:
            st.makedirs(parent)

        # шаги 1–2: запись во временный файл и проверка, до 3 попыток
        digest = None
        tmp = None
        for attempt in range(VERIFY_ATTEMPTS):
            tmp = st.temp_rel_for(a.rel)
            pid = self.db.begin(a.dest.id, {"step": "write", "tmp": tmp, "target": a.rel})
            try:
                src_hash = st.write_from_source(c.abs_path, tmp, c.info.size, c.info.mtime)
            except LockedError:
                self.db.end(pid)
                rep.skipped += 1
                self._warn(project, mode, rep, "locked",
                           f"{a.rel}: файл занят другой программой, пропущен.",
                           notify_key=f"locked:{c.source.id}:{a.key}", state=str(c.info.mtime))
                return
            except SourceChangedError:
                self.db.end(pid)
                rep.skipped += 1
                self._warn(project, mode, rep, "changed",
                           f"{a.rel}: файл менялся во время копирования, пропущен.")
                return
            except OSError:
                st.delete(tmp)
                self.db.end(pid)
                raise
            if self._verify(st, tmp, src_hash):
                digest = src_hash
                break
            st.delete(tmp)
            self.db.end(pid)
        if digest is None:
            self._error(project, mode, rep, "verify_failed",
                        f"{a.rel}: копия в {a.dest.path} не совпала с оригиналом после {VERIFY_ATTEMPTS} попыток. "
                        f"Неудачная копия удалена, прежняя версия не тронута.")
            return

        target = a.actual_rel or a.rel
        payload = {"step": "verified", "tmp": tmp, "target": target, "final": a.rel,
                   "base_key": a.key,
                   "tracked": {"dest_id": a.dest.id, "rel_key": a.key, "rel_path": a.rel,
                               "source_id": c.source.id, "src_mtime": c.info.mtime,
                               "size": c.info.size, "sha256": digest}}
        self.db.update_pending(pid, payload)

        had_target = a.dest_info is not None and st.exists(target)
        # шаг 3: актуальную версию — в _OLD
        old_rel = None
        if had_target:
            old_rel = self._free_old_name(a.dest.id, st, a.rel)
            st.rename(target, old_rel)
            payload.update(step="old_moved", old=old_rel, replaced_at=self.now())
            self.db.update_pending(pid, payload)
        # шаг 4: временный файл -> актуальное имя
        st.rename(tmp, a.rel)
        payload["step"] = "target_done"
        self.db.update_pending(pid, payload)
        # шаг 5: зарегистрировать _OLD и удалить лишнюю
        self._finish(a.dest, st, payload)
        self.db.end(pid)

        if had_target:
            rep.replaced += 1
            self._log(project, "info", "replaced", f"{a.rel} → {a.dest.path} (прежняя версия в {old_rel})")
        else:
            rep.copied += 1
            self._log(project, "info", "copied", f"{a.rel} → {a.dest.path}")
        self.ui.progress("file_done", dest=a.dest.path, rel=a.rel,
                         act="replace" if had_target else "copy", size=c.info.size)

    @staticmethod
    def _verify(st: LocalStorage, tmp: str, expected: str) -> bool:
        try:
            return st.hash(tmp) == expected
        except OSError:
            return False

    # ---- версии _OLD ------------------------------------------------------

    def _free_old_name(self, dest_id: str, st: LocalStorage, rel: str) -> str:
        parent, _, name = rel.rpartition("/")
        stem, dot, ext = name.rpartition(".")
        if not dot or not stem:          # нет расширения или имя вида ".gitignore"
            stem, ext, dot = name, "", ""
        known = {key_of(p) for p in self.db.all_old_paths(dest_id)}
        n = 0
        while True:
            suffix = "_OLD" if n == 0 else f"_OLD{n}"
            cand = f"{stem}{suffix}{dot}{ext}"
            cand_rel = f"{parent}/{cand}" if parent else cand
            if key_of(cand_rel) not in known and st.actual_rel(cand_rel) is None:
                return cand_rel
            n += 1

    def _move_to_old(self, d: Destination, st: LocalStorage, target: str, base_key: str) -> None:
        old_rel = self._free_old_name(d.id, st, target)
        payload = {"step": "old_moved", "target": target, "final": None, "old": old_rel,
                   "base_key": base_key, "replaced_at": self.now(), "tmp": None, "tracked": None}
        pid = self.db.begin(d.id, {"step": "delete", "target": target})
        st.rename(target, old_rel)
        self.db.update_pending(pid, payload)
        payload["step"] = "target_done"
        self._finish(d, st, payload)
        self.db.end(pid)

    def _finish(self, d: Destination, st: LocalStorage, payload: dict) -> None:
        """Шаг 5: регистрирует новую _OLD, обновляет учёт, удаляет самую старую
        версию сверх трёх (по времени замены из базы)."""
        if payload.get("old"):
            self.db.add_old(OldVersion(d.id, payload["base_key"], payload["old"], payload["replaced_at"]))
        if payload.get("tracked"):
            self.db.put_tracked(Tracked(**payload["tracked"]))
        olds = self.db.olds_for(d.id, payload["base_key"])
        while len(olds) > OLD_KEEP:
            oldest = olds.pop(0)
            st.delete(oldest.old_path)
            self.db.drop_old(d.id, oldest.old_path)

    # ---- восстановление после сбоя ---------------------------------------

    def _recover(self, d: Destination, st: LocalStorage, pid: int, p: dict) -> None:
        step = p.get("step")
        if step in ("write", "delete"):
            if p.get("tmp"):
                st.delete(p["tmp"])          # прежняя версия не тронута
        elif step == "verified":
            if st.exists(p["tmp"]):
                if st.exists(p["target"]):
                    p["old"] = self._free_old_name(d.id, st, p["final"])
                    st.rename(p["target"], p["old"])
                    p["replaced_at"] = self.now()
                st.rename(p["tmp"], p["final"])
                self._finish(d, st, p)
        elif step == "old_moved":
            if p.get("tmp") and st.exists(p["tmp"]):
                st.rename(p["tmp"], p["final"])
                self._finish(d, st, p)
            elif p.get("tmp") is None:
                self._finish(d, st, p)       # перенос удалённого в _OLD
            else:
                st.rename(p["old"], p["target"])  # временного файла нет — вернуть как было
        elif step == "target_done":
            self._finish(d, st, p)
        self.db.end(pid)

    # ======================================================================
    # Журнал и уведомления
    # ======================================================================

    def _entry(self, a: Action) -> DestEntry:
        return DestEntry(a.dest.path, a.cand.info.mtime if a.cand else 0.0,
                         a.dest_info.mtime if a.dest_info else 0.0)

    def _log(self, project: Project, level: str, code: str, msg: str) -> None:
        self.db.log(project.id, level, code, msg, ts=self.now())

    def _warn(self, project, mode, rep: Report, code: str, msg: str,
              notify_key: Optional[str] = None, state: str = "") -> None:
        rep.warnings.append(msg)
        self._log(project, "warning", code, msg)
        if mode == Mode.SCHEDULED:
            if notify_key is None or self.db.should_notify(notify_key, state):
                self.ui.notify(f"«{project.name}»: предупреждение", msg)

    def _error(self, project, mode, rep: Report, code: str, msg: str) -> None:
        rep.errors += 1
        rep.error_messages.append(msg)
        self._log(project, "error", code, msg)
        self.ui.notify(f"«{project.name}»: ошибка", msg)
