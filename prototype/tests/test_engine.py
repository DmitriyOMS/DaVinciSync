"""Тесты ядра по правилам плана. Запуск: python -m pytest -q"""
import json
import os
import time

import pytest

from davincisync import (Answer, Database, Destination, Engine, Mode, Project, Source, Ui,
                         validate)
from davincisync import engine as eng
from davincisync import storage
from davincisync.db import MANIFEST_NAME

T0 = 1_700_000_000.0


def write(path, text, mtime):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)
    os.utime(path, (mtime, mtime))


def read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


def ls(root):
    out = []
    for cur, _, files in os.walk(root):
        for f in files:
            rel = os.path.relpath(os.path.join(cur, f), root).replace("\\", "/")
            if rel != MANIFEST_NAME:
                out.append(rel)
    return sorted(out)


class RecUi(Ui):
    def __init__(self, replace=Answer.YES, newer=Answer.NO, threshold=False):
        self.replace_ans, self.newer_ans, self.threshold_ans = replace, newer, threshold
        self.replace_calls, self.newer_calls, self.threshold_calls, self.notes = [], [], [], []

    def confirm_replace(self, rel, entries):
        self.replace_calls.append((rel, entries))
        return self.replace_ans

    def confirm_dest_newer(self, rel, entries):
        self.newer_calls.append((rel, entries))
        return self.newer_ans

    def confirm_threshold(self, source, missing, total):
        self.threshold_calls.append((source.path, missing, total))
        return self.threshold_ans

    def notify(self, title, text):
        self.notes.append(text)


@pytest.fixture
def env(tmp_path):
    src = tmp_path / "C" / "Работа"
    dst = tmp_path / "NAS" / "Архив"
    src.mkdir(parents=True)
    dst.mkdir(parents=True)
    db = Database(str(tmp_path / "state.db"))
    clock = {"t": T0 + 10_000}
    p = Project("Документы", sources=[Source(str(src))], destinations=[Destination(str(dst))])
    yield {"tmp": tmp_path, "src": str(src), "dst": str(dst), "db": db, "p": p, "clock": clock}
    db.close()


def run(env, mode=Mode.SCHEDULED, ui=None):
    env["clock"]["t"] += 60
    e = Engine(env["db"], ui or RecUi(), now=lambda: env["clock"]["t"])
    return e.run(env["p"], mode)


# ---------------------------------------------------------------- базовое

def test_copies_into_folder_named_after_source(env):
    write(os.path.join(env["src"], "отчёт.docx"), "v1", T0)
    write(os.path.join(env["src"], "Отчёты", "q4.xlsx"), "q", T0)
    os.makedirs(os.path.join(env["src"], "Пустая"))
    r = run(env)
    assert r.copied == 2
    assert ls(env["dst"]) == ["Работа/Отчёты/q4.xlsx", "Работа/отчёт.docx"]
    assert os.path.isdir(os.path.join(env["dst"], "Работа", "Пустая"))
    st = os.stat(os.path.join(env["dst"], "Работа", "отчёт.docx"))
    assert abs(st.st_mtime - T0) < 1e-3          # дата изменения сохранена


def test_second_run_does_nothing(env):
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    r = run(env)
    assert (r.copied, r.replaced, r.moved_to_old) == (0, 0, 0)


def test_newer_source_replaces_and_keeps_old(env):
    f = os.path.join(env["src"], "отчёт.docx")
    write(f, "v1", T0)
    run(env)
    write(f, "v2", T0 + 100)
    r = run(env)
    assert r.replaced == 1
    d = os.path.join(env["dst"], "Работа")
    assert read(os.path.join(d, "отчёт.docx")) == "v2"
    assert read(os.path.join(d, "отчёт_OLD.docx")) == "v1"


def test_old_rotation_keeps_three_and_drops_earliest_replaced(env):
    f = os.path.join(env["src"], "a.txt")
    for i in range(6):
        write(f, f"v{i}", T0 + i * 100)
        run(env)
    d = os.path.join(env["dst"], "Работа")
    names = sorted(n for n in os.listdir(d) if "_OLD" in n)
    assert len(names) == 3
    contents = sorted(read(os.path.join(d, n)) for n in names)
    assert contents == ["v2", "v3", "v4"]        # самые ранние замены удалены
    assert read(os.path.join(d, "a.txt")) == "v5"
    assert not [n for n in os.listdir(d) if n.startswith("~sync.")]


def test_old_name_taken_by_user_file(env):
    write(os.path.join(env["src"], "Счёт.xlsx"), "v1", T0)
    write(os.path.join(env["src"], "Счёт_OLD.xlsx"), "пользовательский", T0)
    run(env)
    write(os.path.join(env["src"], "Счёт.xlsx"), "v2", T0 + 100)
    run(env)
    d = os.path.join(env["dst"], "Работа")
    assert read(os.path.join(d, "Счёт_OLD.xlsx")) == "пользовательский"
    assert read(os.path.join(d, "Счёт_OLD1.xlsx")) == "v1"
    r = run(env)                                  # пользовательский файл не «пропал»
    assert (r.copied, r.replaced) == (0, 0)


def test_old_name_without_extension(env):
    write(os.path.join(env["src"], ".gitignore"), "1", T0)
    write(os.path.join(env["src"], "Makefile"), "1", T0)
    run(env)
    write(os.path.join(env["src"], ".gitignore"), "2", T0 + 100)
    write(os.path.join(env["src"], "Makefile"), "2", T0 + 100)
    run(env)
    names = set(os.listdir(os.path.join(env["dst"], "Работа")))
    assert {".gitignore_OLD", "Makefile_OLD"} <= names


# ---------------------------------------------------------------- удаления

def test_deleted_in_source_goes_to_old(env):
    f = os.path.join(env["src"], "a.txt")
    write(f, "a", T0)
    run(env)
    os.remove(f)
    r = run(env)
    assert r.moved_to_old == 1
    assert ls(env["dst"]) == ["Работа/a_OLD.txt"]
    r = run(env)                                  # свой _OLD не превращается в _OLD_OLD
    assert r.moved_to_old == 0
    assert ls(env["dst"]) == ["Работа/a_OLD.txt"]


def test_foreign_files_untouched(env):
    write(os.path.join(env["dst"], "Работа", "чужой.txt"), "x", T0)
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    run(env)
    assert "Работа/чужой.txt" in ls(env["dst"])


def test_foreign_file_same_path_is_compared_and_adopted(env):
    write(os.path.join(env["dst"], "Работа", "a.txt"), "старый бэкап", T0)
    write(os.path.join(env["src"], "a.txt"), "новый", T0 + 100)
    r = run(env)
    assert r.replaced == 1
    d = os.path.join(env["dst"], "Работа")
    assert read(os.path.join(d, "a_OLD.txt")) == "старый бэкап"
    os.remove(os.path.join(env["src"], "a.txt"))
    r = run(env)                                  # теперь файл под учётом: удаление обрабатывается
    assert r.moved_to_old == 1


def test_manually_deleted_in_dest_is_copied_again(env):
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    os.remove(os.path.join(env["dst"], "Работа", "a.txt"))
    r = run(env)
    assert r.copied == 1


def test_empty_source_threshold_defers_deletes_but_copies_new(env):
    for i in range(60):
        write(os.path.join(env["src"], f"f{i}.txt"), str(i), T0)
    run(env)
    for i in range(60):
        os.remove(os.path.join(env["src"], f"f{i}.txt"))
    write(os.path.join(env["src"], "новый.txt"), "n", T0 + 50)
    ui = RecUi()
    r = run(env, ui=ui)
    assert r.moved_to_old == 0 and r.copied == 1
    assert any("отложен" in n for n in ui.notes)
    # при ручном запуске — вопрос; «Перенести» переносит
    ui = RecUi(threshold=True)
    r = run(env, Mode.MANUAL, ui)
    assert ui.threshold_calls and r.moved_to_old == 60


def test_threshold_not_triggered_in_small_folder(env):
    for i in range(3):
        write(os.path.join(env["src"], f"f{i}.txt"), str(i), T0)
    run(env)
    os.remove(os.path.join(env["src"], "f0.txt"))
    r = run(env)
    assert r.moved_to_old == 1


def test_unavailable_source_files_untouched(env):
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    env["p"].sources[0].path = os.path.join(env["tmp"], "нет такой")
    ui = RecUi()
    r = run(env, ui=ui)
    assert r.moved_to_old == 0
    assert ls(env["dst"]) == ["Работа/a.txt"]
    assert ui.notes
    ui2 = RecUi()
    run(env, ui=ui2)
    assert not ui2.notes                         # повторное уведомление подавлено


def test_disabled_source_treated_as_unavailable(env):
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    env["p"].sources[0].enabled = False
    r = run(env)
    assert r.moved_to_old == 0


# ---------------------------------------------------------------- «в назначении новее» и диалоги

def test_dest_newer_scheduled_skips_and_notifies(env):
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    write(os.path.join(env["dst"], "Работа", "a.txt"), "правка в назначении", T0 + 500)
    ui = RecUi()
    r = run(env, ui=ui)
    assert r.skipped == 1 and ui.notes
    assert read(os.path.join(env["dst"], "Работа", "a.txt")) == "правка в назначении"


def test_dest_newer_manual_yes_keeps_newer_as_old(env):
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    write(os.path.join(env["dst"], "Работа", "a.txt"), "правка", T0 + 500)
    ui = RecUi(newer=Answer.YES)
    run(env, Mode.MANUAL, ui)
    d = os.path.join(env["dst"], "Работа")
    assert len(ui.newer_calls) == 1
    assert read(os.path.join(d, "a.txt")) == "a"
    assert read(os.path.join(d, "a_OLD.txt")) == "правка"


def test_manual_replace_dialog_once_per_file_for_all_dests(env, tmp_path):
    dst2 = tmp_path / "Второе"
    dst2.mkdir()
    env["p"].destinations.append(Destination(str(dst2)))
    f = os.path.join(env["src"], "a.txt")
    write(f, "v1", T0)
    run(env)
    write(f, "v2", T0 + 100)
    ui = RecUi()
    r = run(env, Mode.MANUAL, ui)
    assert len(ui.replace_calls) == 1 and len(ui.replace_calls[0][1]) == 2
    assert r.replaced == 2


def test_yes_all_lasts_only_current_run(env):
    for n in "abc":
        write(os.path.join(env["src"], f"{n}.txt"), "1", T0)
    run(env)
    for n in "abc":
        write(os.path.join(env["src"], f"{n}.txt"), "2", T0 + 100)
    ui = RecUi(replace=Answer.YES_ALL)
    run(env, Mode.MANUAL, ui)
    assert len(ui.replace_calls) == 1
    for n in "abc":
        write(os.path.join(env["src"], f"{n}.txt"), "3", T0 + 200)
    ui2 = RecUi(replace=Answer.YES_ALL)
    run(env, Mode.MANUAL, ui2)
    assert len(ui2.replace_calls) == 1            # в новом запуске спрашивает снова


def test_cancel_stops_project(env):
    for n in "abc":
        write(os.path.join(env["src"], f"{n}.txt"), "1", T0)
    run(env)
    for n in "abc":
        write(os.path.join(env["src"], f"{n}.txt"), "2", T0 + 100)
    r = run(env, Mode.MANUAL, RecUi(replace=Answer.CANCEL))
    assert r.cancelled and r.replaced == 0


# ---------------------------------------------------------------- объединение одноимённых источников

@pytest.fixture
def merged(env, tmp_path):
    src2 = tmp_path / "D" / "Работа"
    src2.mkdir(parents=True)
    env["p"].sources.append(Source(str(src2)))
    env["src2"] = str(src2)
    return env


def test_merge_newest_wins_older_goes_old_once(merged):
    write(os.path.join(merged["src"], "a.txt"), "из C", T0)
    write(os.path.join(merged["src2"], "a.txt"), "из D", T0 + 100)
    write(os.path.join(merged["src"], "только_C.txt"), "c", T0)
    run(merged)
    d = os.path.join(merged["dst"], "Работа")
    assert read(os.path.join(d, "a.txt")) == "из D"
    assert "только_C.txt" in os.listdir(d)
    r = run(merged)
    assert (r.copied, r.replaced, r.moved_to_old) == (0, 0, 0)   # без «качелей»


def test_merge_newest_deleted_in_one_source_stays(merged):
    write(os.path.join(merged["src"], "a.txt"), "старее", T0)
    write(os.path.join(merged["src2"], "a.txt"), "новее", T0 + 100)
    run(merged)
    os.remove(os.path.join(merged["src2"], "a.txt"))
    ui = RecUi()
    r = run(merged, Mode.MANUAL, ui)
    assert not ui.newer_calls and r.replaced == 0 and r.moved_to_old == 0
    assert read(os.path.join(merged["dst"], "Работа", "a.txt")) == "новее"


def test_merge_equal_dates_first_source_wins(merged):
    write(os.path.join(merged["src"], "a.txt"), "C", T0)
    write(os.path.join(merged["src2"], "a.txt"), "D", T0)
    run(merged)
    assert read(os.path.join(merged["dst"], "Работа", "a.txt")) == "C"
    assert run(merged).replaced == 0


# ---------------------------------------------------------------- сбои и особые случаи

def test_verify_failure_removes_copy_keeps_previous(env, monkeypatch):
    f = os.path.join(env["src"], "a.txt")
    write(f, "v1", T0)
    run(env)
    write(f, "v2", T0 + 100)
    monkeypatch.setattr(eng.Engine, "_verify", staticmethod(lambda st, tmp, exp: False))
    ui = RecUi()
    r = run(env, ui=ui)
    assert r.errors == 1 and ui.notes
    assert ls(env["dst"]) == ["Работа/a.txt"]
    assert read(os.path.join(env["dst"], "Работа", "a.txt")) == "v1"


def test_locked_source_file_is_skipped(env, monkeypatch):
    write(os.path.join(env["src"], "занят.pst"), "x", T0)
    write(os.path.join(env["src"], "ok.txt"), "y", T0)
    real = storage.open_source

    def fake(path):
        if path.endswith("занят.pst"):
            raise storage.LockedError(path)
        return real(path)
    monkeypatch.setattr(storage, "open_source", fake)
    r = run(env)
    assert r.copied == 1 and r.skipped == 1
    assert ls(env["dst"]) == ["Работа/ok.txt"]


def test_file_changed_during_copy_is_skipped(env, monkeypatch):
    f = os.path.join(env["src"], "log.txt")
    write(f, "x", T0)
    real = storage.open_source

    def fake(path):
        fh = real(path)
        os.utime(path, (T0 + 5, T0 + 5))        # «кто-то записал» во время чтения
        return fh
    monkeypatch.setattr(storage, "open_source", fake)
    r = run(env)
    assert r.copied == 0 and r.skipped == 1
    assert ls(env["dst"]) == []


def test_crash_after_step3_is_recovered(env, monkeypatch):
    f = os.path.join(env["src"], "отчёт.docx")
    write(f, "v1", T0)
    run(env)
    write(f, "v2", T0 + 100)
    real_rename = storage.LocalStorage.rename
    calls = {"n": 0}

    def crash(self, a, b):
        calls["n"] += 1
        real_rename(self, a, b)
        if calls["n"] == 1:                        # после шага 3 — «пропало питание»
            raise SystemExit("power loss")
    monkeypatch.setattr(storage.LocalStorage, "rename", crash)
    with pytest.raises(SystemExit):
        run(env)
    monkeypatch.setattr(storage.LocalStorage, "rename", real_rename)
    d = os.path.join(env["dst"], "Работа")
    assert not os.path.exists(os.path.join(d, "отчёт.docx"))   # окно без актуального файла
    run(env)                                                    # следующий старт доводит замену
    assert read(os.path.join(d, "отчёт.docx")) == "v2"
    assert read(os.path.join(d, "отчёт_OLD.docx")) == "v1"
    assert not [n for n in os.listdir(d) if n.startswith("~sync.")]


def test_case_only_rename(env):
    write(os.path.join(env["src"], "Report.txt"), "r", T0)
    run(env)
    os.rename(os.path.join(env["src"], "Report.txt"), os.path.join(env["src"], "report.txt"))
    r = run(env)
    assert ls(env["dst"]) == ["Работа/report.txt"]
    assert (r.copied, r.replaced, r.moved_to_old) == (0, 0, 0)


def test_database_restored_from_manifest(env, tmp_path):
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    run(env)
    env["db"].close()
    os.remove(tmp_path / "state.db")
    os.remove(str(tmp_path / "state.db") + ".bak")
    env["db"] = Database(str(tmp_path / "state.db"))
    os.remove(os.path.join(env["src"], "a.txt"))
    r = run(env)
    assert r.moved_to_old == 1                   # учёт восстановлен, удаление распознано


def test_unavailable_destination_others_continue(env, tmp_path):
    env["p"].destinations.insert(0, Destination(str(tmp_path / "выключенный NAS")))
    write(os.path.join(env["src"], "a.txt"), "a", T0)
    ui = RecUi()
    r = run(env, ui=ui)
    assert r.copied == 1 and ui.notes


def test_log_purged_after_30_days(env):
    env["db"].log("p", "info", "x", "старое", ts=env["clock"]["t"] - 31 * 86400)
    env["db"].log("p", "info", "x", "свежее", ts=env["clock"]["t"])
    run(env)
    msgs = [m for _, _, _, m in env["db"].log_entries("p")]
    assert msgs == ["свежее"]


# ---------------------------------------------------------------- проверка настройки

def test_validate_rejects_dangerous_configs(tmp_path):
    a = tmp_path / "Работа"
    (a / "Backup").mkdir(parents=True)
    (a / "Проект").mkdir()
    other = tmp_path / "NAS"
    other.mkdir()
    p1 = Project("A", sources=[Source(str(a)), Source(str(a / "Проект"))],
                 destinations=[Destination(str(a / "Backup"))])
    p2 = Project("B", sources=[], destinations=[Destination(str(a / "Backup"))])
    msgs = " ".join(e.message for e in validate([p1, p2]))
    assert "вложены" in msgs
    assert "внутри источника" in msgs
    assert "использует и проект" in msgs
    ok = Project("C", sources=[Source(str(a / "Проект"))], destinations=[Destination(str(other))])
    assert validate([ok]) == []


def test_duplicate_project_clears_destinations():
    p = Project("A", sources=[Source("C:/x")], destinations=[Destination("D:/y")])
    c = p.duplicate("A (копия)")
    assert c.destinations == [] and c.sources[0].id != p.sources[0].id and c.id != p.id
