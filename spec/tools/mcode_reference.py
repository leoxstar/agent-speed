#!/usr/bin/env python3
"""Reference reader for MiniMax Code / mcode (METRICS 4.22): v2/sqlite/runtime-state.sqlite.

Speed, history days and pricing are left to reference.py. `collect` reads a list of locations completely (the
history rule); `since_ms` gives the startup read of `--dump-today` instead.
"""
import json
import math
import os
import sqlite3
import stat as stat_module
import sys
from collections import OrderedDict
from pathlib import Path

CAP = 10 ** 12
MAX_ROW = 32 * 1024 * 1024
INT64 = (-(2 ** 63), 2 ** 63 - 1)


def token(value):
    """A token value of METRICS 3.2."""
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return 0
    if isinstance(value, float) and math.isnan(value):
        return 0
    if isinstance(value, float) and math.isinf(value):
        return CAP if value > 0 else 0
    return max(0, min(CAP, int(value)))


def finite_ms(value):
    """A finite number truncated and saturated to Int64 (METRICS 3.6), else None."""
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    if isinstance(value, float) and not math.isfinite(value):
        return None
    return max(INT64[0], min(INT64[1], int(value)))


def loads(text):
    def refuse(name):
        raise ValueError(name)
    try:
        value = json.loads(text, parse_constant=refuse)
    except (ValueError, RecursionError, UnicodeError):
        return None
    return value if isinstance(value, dict) else None


def is_regular(path):
    try:
        return stat_module.S_ISREG(os.lstat(path).st_mode)
    except OSError:
        return False


def resolved(path):
    return os.path.realpath(path) if os.path.exists(path) else os.path.normpath(path)


def text_value(raw):
    return raw.strip() if isinstance(raw, str) and raw.strip() else None


# --- Roots ------------------------------------------------------------------------------------------------------


def automatic_data_dir(env=None, home=None):
    """The automatic MiniMax data directory (METRICS 4.22)."""
    env = os.environ if env is None else env
    home = home or os.path.expanduser("~")
    for name in ("MINIMAX_DATA_DIR", "MAVIS_DATA_DIR"):
        raw = env.get(name)
        if isinstance(raw, str) and raw.strip():
            return raw.strip()
    return os.path.join(home, ".minimax")


def automatic_database(env=None, home=None, platform=None):
    """The automatic entry's runtime-state.sqlite database (METRICS 4.22)."""
    return os.path.join(automatic_data_dir(env, home), "v2", "sqlite", "runtime-state.sqlite")


def resolve_location(path):
    """The database a user location names (None when it names none)."""
    if is_regular(path) and os.path.basename(path) == "runtime-state.sqlite":
        return path
    candidates = (
        os.path.join(path, "runtime-state.sqlite"),
        os.path.join(path, "sqlite", "runtime-state.sqlite"),
        os.path.join(path, "v2", "sqlite", "runtime-state.sqlite"),
    )
    return next((p for p in candidates if is_regular(p)), None)


def roots_of(locations, env=None, home=None, platform=None):
    """The databases of a location list (`"@auto"` = the automatic entry), each once, in list order."""
    databases = []
    seen = set()
    for location in locations:
        path = automatic_database(env, home, platform) if location == "@auto" else resolve_location(location)
        if path and is_regular(path):
            key = resolved(path)
            if key not in seen:
                seen.add(key)
                databases.append(path)
    return databases


# --- SQLite database --------------------------------------------------------------------------------------------


def open_database(path):
    with open(path, "rb") as handle:
        header = handle.read(20)
    wal = len(header) >= 20 and header[18] == 2 and header[19] == 2
    mode = "immutable=1" if wal and not os.path.exists(path + "-wal") else "mode=ro"
    return sqlite3.connect("file:%s?%s" % (path, mode), uri=True)


def columns(db, table):
    return {row[1] for row in db.execute("SELECT * FROM pragma_table_info(?)", (table,))}


class Agent:
    """One agent with the fields reference.py's performance rows read."""
    source = "mcode"
    tools = None

    def __init__(self, agent_id, project=None, cwd=None, subagent=False, parent_id=None):
        self.id = agent_id
        self.path = agent_id
        self.project = project
        self.cwd = cwd
        self.subagent = subagent
        self.parent_id = parent_id
        self.model = None
        self.phase = "idle"
        self.phase_since = None
        self.in_flight = None
        self.last_line = None
        self.malformed = 0
        self.responses = OrderedDict()

    @property
    def completions(self):
        return [("response", key) for key in self.responses]

    def note(self, ms):
        if ms is not None and (self.last_line is None or ms > self.last_line):
            self.last_line = ms

    def set_phase(self, phase, ms):
        if self.phase_since is not None and ms < self.phase_since:
            return
        self.phase, self.phase_since = phase, ms
        self.in_flight = ms if phase == "generating" else None

    def view(self):
        return dict(project=self.project, cwdPath=self.cwd, subagent=self.subagent, model=self.model,
                    phase=self.phase, inFlightStartMs=self.in_flight, lastLineMs=self.last_line,
                    malformedLines=self.malformed, responses=list(self.responses.values()))


def row_call(session, row_id, msg_id, role, message, end):
    effective_role = role or text_value(message.get("role"))
    if effective_role != "assistant":
        return None
    u = message.get("usage")
    if not isinstance(u, dict):
        return None
    read = token(u.get("cache_read"))
    write = token(u.get("cache_write"))
    inp = min(CAP, token(u.get("input_tokens")) + read + write)
    out = token(u.get("output_tokens"))
    if inp == 0 and out == 0:
        return None
    canonical = text_value(message.get("canonical_message_id"))
    mid = text_value(msg_id) or text_value(message.get("msg_id"))
    if canonical:
        key = "mcode:canonical:%s" % canonical
    elif mid:
        key = "mcode:msg:%s" % mid
    else:
        key = "mcode:%s:row:%d" % (session, row_id)
    req = finite_ms(u.get("request_duration_ms"))
    start = max(INT64[0], end - req) if req is not None and req > 0 else None
    dec = finite_ms(u.get("decode_duration_ms"))
    first = end - dec if start is not None and dec is not None and 0 <= dec < req else None
    telemetry = message.get("context_usage_telemetry")
    model = text_value(telemetry.get("model")) if isinstance(telemetry, dict) else None
    model = model or text_value(message.get("model"))
    return key, dict(key=key, startMs=start, endMs=end, firstMs=first, input=inp, cachedInput=read,
                     cacheWriteInput=write, cacheWrite1hInput=0, output=out, reasoning=0,
                     model=model, provider=None, final=True, fast=False)


def row_phase(role, message):
    effective_role = role or text_value(message.get("role"))
    if effective_role == "user":
        return "generating"
    if effective_role == "assistant":
        finish = text_value(message.get("finish_reason"))
        if finish == "toolUse":
            return "tools"
        if finish is None:
            tools = message.get("tool_calls")
            if isinstance(tools, list) and tools:
                return "tools"
        return "idle"
    return None


def read_database(path, claimed, owners, since_ms=None, label=lambda p: p):
    """Agents of one database. `claimed`: session ids earlier databases read; `owners`: key -> owner."""
    try:
        db = open_database(path)
        db.execute("BEGIN")
        s_cols = columns(db, "local_runtime_sessions")
        m_cols = columns(db, "local_runtime_message_rows")
        if "session_id" not in s_cols or not {"id", "session_id", "role", "created_at_ms", "data_json"} <= m_cols:
            db.rollback()
            db.close()
            return None
        ws_expr = "workspace_dir" if "workspace_dir" in s_cols else "NULL"
        pws_expr = "project_workspace_dir" if "project_workspace_dir" in s_cols else "NULL"
        parent_expr = "parent_session_id" if "parent_session_id" in s_cols else "NULL"
        sessions = OrderedDict()
        for sid, pws, ws, parent in db.execute(
            f"SELECT session_id, {pws_expr}, {ws_expr}, {parent_expr} FROM local_runtime_sessions"
        ):
            if isinstance(sid, str) and sid and sid not in claimed:
                cwd = text_value(pws) or text_value(ws)
                parent_sid = text_value(parent)
                sessions[sid] = (cwd, parent_sid)
        msg_id_expr = "msg_id" if "msg_id" in m_cols else "NULL"
        query = (
            f"SELECT id, session_id, {msg_id_expr}, role, created_at_ms, "
            f"CASE WHEN length(CAST(data_json AS BLOB)) <= {MAX_ROW} THEN data_json END, typeof(data_json) "
            "FROM local_runtime_message_rows ORDER BY id"
        )
        rows = list(db.execute(query))
        db.rollback()
        db.close()
    except sqlite3.Error:
        return None
    if since_ms is not None:
        kept = []
        for row in reversed(rows):
            ms = finite_ms(row[4])
            if ms is not None and ms < since_ms:
                break
            kept.append(row)
        rows = list(reversed(kept))
    agents = OrderedDict()
    owner = label(path)
    for row_id, sid, msg_id, role, created, text, kind in rows:
        if sid not in sessions:
            continue
        cwd, parent_sid = sessions[sid]
        agent_id = label(path) + "#" + sid
        agent = agents.get(agent_id)
        if agent is None:
            project = cwd.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1] if cwd else None
            parent_id = (label(path) + "#" + parent_sid) if parent_sid else None
            agent = agents[agent_id] = Agent(agent_id, project or sid, cwd, subagent=parent_sid is not None,
                                             parent_id=parent_id)
        ms = finite_ms(created)
        message = loads(text) if isinstance(text, str) and kind == "text" else None
        if ms is None or message is None:
            agent.malformed += 1
            agent.note(ms)
            continue
        agent.note(ms)
        call = row_call(sid, row_id, msg_id, role, message, ms)
        if call:
            key, record = call
            if owners.setdefault(key, agent_id) == agent_id:
                agent.responses[key] = dict(record, agentId=agent_id)
                if record["model"]:
                    agent.model = record["model"]
        phase = row_phase(role, message)
        if phase:
            agent.set_phase(phase, ms)
    return dict(agents=agents, sessions=list(sessions))


# --- The source ----------------------------------------------------------------------------------------------------


def collect(locations, since_ms=None, label=lambda p: p, env=None, home=None, platform=None):
    """Every agent of a location list (METRICS 4.22), by agent id; a session an earlier database has is skipped."""
    owners, claimed, agents = {}, set(), OrderedDict()
    for path in roots_of(locations, env, home, platform):
        result = read_database(path, claimed, owners, since_ms, label)
        if result is None:
            continue
        claimed.update(result["sessions"])
        agents.update(result["agents"])
    return agents


def records(locations, since_ms=None):
    """(source, agent id, response) of every MiniMax Code response, for reference.py's history."""
    return [("mcode", agent.id, dict(r)) for agent in collect(locations, since_ms).values()
            for r in agent.responses.values()]


# --- Fixtures ------------------------------------------------------------------------------------------------------


def check_fixtures(root):
    import shutil
    import tempfile
    root = Path(root)
    expected = json.loads((root / "mcode-expected.json").read_text(encoding="utf-8"))
    failures = []
    with tempfile.TemporaryDirectory() as tmp:
        copy = Path(tmp) / "fixtures"
        shutil.copytree(root / "mcode", copy / "mcode")
        label = lambda p: os.path.relpath(p, copy)  # noqa: E731
        for location, want in expected["resolve"].items():
            database = resolve_location(str(copy / location))
            if (label(database) if database else None) != want:
                failures.append("mcode resolve %s: expected %r got %r" % (location, want, database))
        for name, scenario in expected["scenarios"].items():
            locations = [str(copy / l) for l in scenario["locations"]]
            if [label(p) for p in roots_of(locations)] != scenario["databases"]:
                failures.append("mcode %s databases: got %r" % (name, roots_of(locations)))
            agents = collect(locations, label=label)
            got = {aid: agent.view() for aid, agent in agents.items() if agent.responses}
            if set(got) != set(scenario["agents"]):
                failures.append("mcode %s agents: expected %r got %r" % (name, sorted(scenario["agents"]), sorted(got)))
            for aid, want in scenario["agents"].items():
                for field, value in want.items():
                    if got.get(aid, {}).get(field) != value:
                        failures.append("mcode %s %s %s: expected %r got %r" % (name, aid, field, value,
                                                                                  got.get(aid, {}).get(field)))
        created = sorted(str(p.relative_to(copy)) for p in copy.rglob("*")
                         if p.name.endswith(("-wal", "-shm", "-journal")))
        if created:
            failures.append("mcode: reading created %r" % created)
    return failures


if __name__ == "__main__":
    problems = check_fixtures(Path(__file__).resolve().parent.parent / "fixtures")
    print("\n".join(problems) if problems else "mcode reference matches mcode-expected.json")
    sys.exit(1 if problems else 0)
