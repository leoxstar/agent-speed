#!/usr/bin/env python3
"""MiniMax Code (`mcode`) fixtures (METRICS 4.22): two SQLite databases, with hand-computed expectations.

  python3 spec/tools/mcode_fixtures.py [FIXTURES_DIR]

FIXTURES_DIR/mcode holds:
  home                 a MiniMax data folder: v2/sqlite/runtime-state.sqlite (rollback journal)
  second               a sqlite folder: runtime-state.sqlite (WAL header, no -wal file: opened immutable)
  empty                an unrelated folder with no runtime-state.sqlite: resolves to None
Scenario `one` reads [home, empty]; scenario `two` reads [home, second]. Every value is synthetic.
Expected responses are computed here from what this file writes, never by a reader.
"""
import json
import os
import sqlite3
import sys
from pathlib import Path

DAY0_MS = 1795478400000  # 2026-11-24T00:00:00Z, milliseconds


def at(h, m, s=0):
    return DAY0_MS + (h * 3600 + m * 60 + s) * 1000


SCHEMA = """
    CREATE TABLE local_runtime_sessions (
        session_id TEXT PRIMARY KEY,
        agent_name TEXT NOT NULL DEFAULT 'mavis',
        runtime TEXT NOT NULL DEFAULT 'pi-agent',
        session_type TEXT NOT NULL DEFAULT 'branch',
        status TEXT NOT NULL DEFAULT 'idle',
        parent_session_id TEXT,
        workspace_dir TEXT,
        project_workspace_dir TEXT,
        created_at_ms INTEGER NOT NULL,
        updated_at_ms INTEGER NOT NULL
    );
    CREATE TABLE local_runtime_message_rows (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        session_id TEXT NOT NULL,
        msg_id TEXT NOT NULL,
        role TEXT,
        turn_id TEXT,
        created_at_ms INTEGER NOT NULL,
        data_json TEXT NOT NULL
    );
"""


def compact(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False)


def user_row(msg_id, ts):
    return compact(dict(msg_id=msg_id, role="user", msg_content="(prompt, never read)", timestamp=ts))


def assistant_row(msg_id, ts, usage=None, model=None, finish=None, canonical=None, tools=None):
    obj = dict(msg_id=msg_id, role="assistant", msg_content="(answer, never read)", timestamp=ts)
    if usage is not None:
        obj["usage"] = usage
    if model is not None:
        obj["context_usage_telemetry"] = dict(model=model)
    if finish is not None:
        obj["finish_reason"] = finish
    if canonical is not None:
        obj["canonical_message_id"] = canonical
    if tools:
        obj["tool_calls"] = [dict(tool_name=t, tool_call_id=f"call_{i}") for i, t in enumerate(tools)]
    return compact(obj)


def usage(inp, out, read=None, write=None, req=None, dec=None):
    u = dict(input_tokens=inp, output_tokens=out)
    if read is not None:
        u["cache_read"] = read
    if write is not None:
        u["cache_write"] = write
    if req is not None:
        u["request_duration_ms"] = req
    if dec is not None:
        u["decode_duration_ms"] = dec
    return u


def response(key, agent, end, inp, cached, write, out, model, start=None, first=None):
    return dict(key=key, agentId=agent, startMs=start, endMs=end, firstMs=first, input=inp, cachedInput=cached,
                cacheWriteInput=write, cacheWrite1hInput=0, output=out, reasoning=0, model=model, provider=None,
                final=True, fast=False)


def build_database(path, sessions, rows, wal=False):
    path.parent.mkdir(parents=True, exist_ok=True)
    for suffix in ("", "-wal", "-shm", "-journal"):
        if os.path.exists(str(path) + suffix):
            os.remove(str(path) + suffix)
    db = sqlite3.connect(path)
    db.executescript(SCHEMA)
    for sid, ws, pws, parent in sessions:
        db.execute(
            "INSERT INTO local_runtime_sessions(session_id, workspace_dir, project_workspace_dir, parent_session_id, "
            "created_at_ms, updated_at_ms) VALUES (?,?,?,?,?,?)",
            (sid, ws, pws, parent, DAY0_MS, DAY0_MS),
        )
    for sid, msg_id, role, ts, payload in rows:
        db.execute(
            "INSERT INTO local_runtime_message_rows(session_id, msg_id, role, created_at_ms, data_json) "
            "VALUES (?,?,?,?,?)",
            (sid, msg_id, role, ts, payload),
        )
    db.commit()
    if wal:
        db.execute("PRAGMA journal_mode=WAL")
        db.commit()
    db.close()
    for suffix in ("-wal", "-shm"):
        assert not os.path.exists(str(path) + suffix), "a clean close removes the WAL"


def write_fixtures(root):
    root = Path(root)
    base = root / "mcode"
    db1 = Path("mcode/home/v2/sqlite/runtime-state.sqlite")
    db2 = Path("mcode/second/runtime-state.sqlite")
    (base / "empty").mkdir(parents=True, exist_ok=True)

    s_main = "mvs_main01"
    s_sub = "mvs_sub01"
    s_fork = "mvs_fork01"
    s_second = "mvs_second01"

    a_main = f"{db1}#{s_main}"
    a_sub = f"{db1}#{s_sub}"
    a_fork = f"{db1}#{s_fork}"
    a_second = f"{db2}#{s_second}"

    t1 = at(10, 0, 0)
    t2 = at(10, 0, 5)
    t3 = at(10, 0, 12)
    t4 = at(10, 0, 20)
    t5 = at(10, 1, 0)
    t6 = at(10, 2, 0)
    t7 = at(10, 3, 0)
    t8 = at(10, 4, 0)

    sessions1 = [
        (s_main, "/work/alpha-ws", "/work/alpha", None),
        (s_sub, "/work/alpha", None, s_main),
        (s_fork, "/work/alpha", None, None),
    ]
    rows1 = [
        # Main session: user prompt -> toolUse response with exact request+decode -> stop response with decode>=request -> malformed row
        (s_main, "u-1", "user", t1, user_row("u-1", t1)),
        (s_main, "a-1", "assistant", t2, assistant_row(
            "a-1", t2, usage(1000, 250, read=500, write=100, req=3000, dec=1200),
            model="MiniMax-M3.1-Flash", finish="toolUse", canonical="msg-canon-1", tools=["bash"],
        )),
        (s_main, "a-2", "assistant", t3, assistant_row(
            "a-2", t3, usage(400, 180, read=2000, req=2000, dec=2100),
            model="MiniMax-M3.1-Flash", finish="stop", canonical="msg-canon-2",
        )),
        # Zero-token aborted row (skipped from responses, updates phase to idle)
        (s_main, "a-zero", "assistant", t4, assistant_row("a-zero", t4, usage(0, 0), finish="aborted")),
        # Malformed JSON row
        (s_main, "a-bad", "assistant", t4 + 1000, "{not-json"),
        # Subagent session: no request_duration_ms, falls back to msg_id key
        (s_sub, "sub-u1", "user", t5, user_row("sub-u1", t5)),
        (s_sub, "sub-a1", "assistant", t5 + 4000, assistant_row(
            "sub-a1", t5 + 4000, usage(300, 90, read=700),
            model="MiniMax-M3", finish="toolUse",
        )),
        # Forked session: copies msg-canon-1 (deduplicated away!), then adds its own response
        (s_fork, "f-copy", "assistant", t6, assistant_row(
            "f-copy", t6, usage(1000, 250, read=500, write=100, req=3000, dec=1200),
            model="MiniMax-M3.1-Flash", finish="toolUse", canonical="msg-canon-1",
        )),
        (s_fork, "f-new", "assistant", t7, assistant_row(
            "f-new", t7, usage(200, 120, read=1000, req=1500, dec=900),
            model="MiniMax-M3.1-Flash", finish="stop", canonical="msg-canon-fork",
        )),
    ]
    build_database(root / db1, sessions1, rows1, wal=False)

    sessions2 = [
        # Duplicate session id from db1: skipped by database claiming rule
        (s_main, "/work/alpha", None, None),
        (s_second, "/work/beta", None, None),
    ]
    rows2 = [
        (s_main, "dup-a", "assistant", t8, assistant_row(
            "dup-a", t8, usage(999, 999, req=1000, dec=500), model="MiniMax-M3", finish="stop", canonical="msg-dup-s",
        )),
        # Cross-db duplicate canonical_message_id (skipped by global dedup)
        (s_second, "s2-copy", "assistant", t8, assistant_row(
            "s2-copy", t8, usage(1000, 250, read=500, write=100, req=3000, dec=1200),
            model="MiniMax-M3.1-Flash", finish="toolUse", canonical="msg-canon-1",
        )),
        (s_second, "s2-new", "assistant", t8 + 5000, assistant_row(
            "s2-new", t8 + 5000, usage(500, 300, read=1500, req=2500, dec=1500),
            model="MiniMax-M3", finish="stop", canonical="msg-canon-s2",
        )),
    ]
    build_database(root / db2, sessions2, rows2, wal=True)

    main_view = dict(
        project="alpha", cwdPath="/work/alpha", subagent=False, model="MiniMax-M3.1-Flash",
        phase="idle", inFlightStartMs=None, lastLineMs=t4 + 1000, malformedLines=1,
        responses=[
            response("mcode:canonical:msg-canon-1", a_main, t2, 1600, 500, 100, 250, "MiniMax-M3.1-Flash",
                     start=t2 - 3000, first=t2 - 1200),
            response("mcode:canonical:msg-canon-2", a_main, t3, 2400, 2000, 0, 180, "MiniMax-M3.1-Flash",
                     start=t3 - 2000, first=None),
        ],
    )
    sub_view = dict(
        project="alpha", cwdPath="/work/alpha", subagent=True, model="MiniMax-M3",
        phase="tools", inFlightStartMs=None, lastLineMs=t5 + 4000, malformedLines=0,
        responses=[
            response("mcode:msg:sub-a1", a_sub, t5 + 4000, 1000, 700, 0, 90, "MiniMax-M3",
                     start=None, first=None),
        ],
    )
    fork_view = dict(
        project="alpha", cwdPath="/work/alpha", subagent=False, model="MiniMax-M3.1-Flash",
        phase="idle", inFlightStartMs=None, lastLineMs=t7, malformedLines=0,
        responses=[
            response("mcode:canonical:msg-canon-fork", a_fork, t7, 1200, 1000, 0, 120, "MiniMax-M3.1-Flash",
                     start=t7 - 1500, first=t7 - 900),
        ],
    )
    second_view = dict(
        project="beta", cwdPath="/work/beta", subagent=False, model="MiniMax-M3",
        phase="idle", inFlightStartMs=None, lastLineMs=t8 + 5000, malformedLines=0,
        responses=[
            response("mcode:canonical:msg-canon-s2", a_second, t8 + 5000, 2000, 1500, 0, 300, "MiniMax-M3",
                     start=t8 + 5000 - 2500, first=t8 + 5000 - 1500),
        ],
    )

    expected = {
        "resolve": {
            "mcode/home": str(db1),
            "mcode/home/v2": str(db1),
            "mcode/home/v2/sqlite": str(db1),
            str(db1): str(db1),
            "mcode/second": str(db2),
            "mcode/empty": None,
        },
        "scenarios": {
            "one": {
                "locations": ["mcode/home", "mcode/empty"],
                "databases": [str(db1)],
                "agents": {a_main: main_view, a_sub: sub_view, a_fork: fork_view},
            },
            "two": {
                "locations": ["mcode/home", "mcode/second"],
                "databases": [str(db1), str(db2)],
                "agents": {a_main: main_view, a_sub: sub_view, a_fork: fork_view, a_second: second_view},
            },
        },
    }
    (root / "mcode-expected.json").write_text(json.dumps(expected, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    fixtures_dir = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parent.parent / "fixtures"
    write_fixtures(fixtures_dir)
    print(f"wrote {fixtures_dir / 'mcode'} and {fixtures_dir / 'mcode-expected.json'}")
