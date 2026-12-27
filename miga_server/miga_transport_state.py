"""Durable transport settings and the per-route switch journal."""

import time

from miga_transport import MODES


class TransportConflict(Exception):
    pass


class TransportState:
    def __init__(self, db):
        self.db = db
        self.sql = db.execute
        db.executescript("""
            CREATE TABLE IF NOT EXISTS access_transport_settings(
                route TEXT PRIMARY KEY, mode TEXT NOT NULL, revision INTEGER NOT NULL DEFAULT 0,
                generation INTEGER NOT NULL DEFAULT 0, allocated INTEGER NOT NULL DEFAULT 0,
                changed REAL NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS access_transport_switches(
                request TEXT PRIMARY KEY, route TEXT NOT NULL, actor TEXT NOT NULL,
                mode TEXT NOT NULL, base_revision INTEGER NOT NULL, path TEXT NOT NULL,
                generation INTEGER NOT NULL, phase TEXT NOT NULL, updated REAL NOT NULL,
                local_barrier INTEGER NOT NULL DEFAULT 0, peer_barrier INTEGER NOT NULL DEFAULT 0,
                setting_change INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX IF NOT EXISTS access_transport_one_switch
                ON access_transport_switches(route) WHERE phase NOT IN ('cancelled','peer_committed','legacy_committed');
            CREATE TABLE IF NOT EXISTS access_transport_events(
                sequence INTEGER PRIMARY KEY, request TEXT NOT NULL, phase TEXT NOT NULL,
                recorded REAL NOT NULL, local_barrier INTEGER NOT NULL, peer_barrier INTEGER NOT NULL);
        """)

    def setting(self, route):
        row = self.sql("SELECT mode,revision,generation,changed FROM access_transport_settings WHERE route=?",
                       (route,)).fetchone()
        return dict(row) if row else dict(mode="tls", revision=0, generation=0, changed=0)

    def set_initial(self, route, mode):
        if mode not in MODES:
            raise TransportConflict("invalid_transport_mode")
        self.sql("INSERT INTO access_transport_settings(route,mode,changed) VALUES(?,?,?) "
                 "ON CONFLICT(route) DO NOTHING", (route, mode, time.time()))
        if self.setting(route)["mode"] != mode:
            raise TransportConflict("request_conflict")

    def get(self, request):
        row = self.sql("SELECT * FROM access_transport_switches WHERE request=?", (request,)).fetchone()
        return dict(row) if row else None

    def _event(self, request):
        self.sql("INSERT INTO access_transport_events(request,phase,recorded,local_barrier,peer_barrier) "
                 "SELECT request,phase,updated,local_barrier,peer_barrier FROM access_transport_switches WHERE request=?",
                 (request,))
        return self.get(request)

    def pending(self, route):
        row = self.sql("SELECT * FROM access_transport_switches WHERE route=? "
                       "AND phase NOT IN ('cancelled','peer_committed','legacy_committed')", (route,)).fetchone()
        return dict(row) if row else None

    def _check_route(self, route):
        row = self.sql("SELECT revoked,disabled,expires_at FROM access_routes WHERE id=?", (route,)).fetchone()
        if not row or row["revoked"] or row["disabled"] or (row["expires_at"] and row["expires_at"] <= time.time()):
            raise TransportConflict("access_unavailable")

    def legacy_mode(self, route, request, actor, revision, mode):
        """Persist a local preference on an authenticated, unchanged legacy path."""
        if mode not in ("auto", "tls"):
            raise TransportConflict("transport_unavailable")
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            operation = self.get(request)
            if operation:
                if ((operation["route"], operation["actor"], operation["base_revision"],
                     operation["mode"], operation["phase"]) !=
                        (route, actor, revision, mode, "legacy_committed")):
                    raise TransportConflict("request_conflict")
                return operation
            self._check_route(route)
            setting = self.setting(route)
            if setting["revision"] != revision or setting["mode"] not in ("auto", "tls"):
                raise TransportConflict("transport_revision_conflict")
            if self.pending(route):
                raise TransportConflict("transport_change_pending")
            now = time.time()
            self.sql("INSERT INTO access_transport_settings(route,mode,revision,changed) VALUES(?,?,1,?) "
                     "ON CONFLICT(route) DO UPDATE SET mode=excluded.mode,revision=revision+1,changed=excluded.changed",
                     (route, mode, now))
            self.sql("INSERT INTO access_transport_switches(request,route,actor,mode,base_revision,path,generation,"
                     "phase,updated,setting_change) VALUES(?,?,?,?,?,'tls',?,'legacy_committed',?,1)",
                     (request, route, actor, mode, revision, setting["generation"], now))
            return self._event(request)

    def prepare(self, route, request, actor, revision, mode, path, *, generation=None, setting_change=False):
        if mode not in MODES or path not in MODES[mode]:
            raise TransportConflict("invalid_transport_mode")
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            previous = self.get(request)
            if previous:
                if ((previous["route"], previous["actor"], previous["base_revision"], previous["mode"],
                     previous["path"], bool(previous["setting_change"])) !=
                    (route, actor, revision, mode, path, setting_change)
                    or (generation is not None and generation != previous["generation"])):
                    raise TransportConflict("request_conflict")
                return previous
            self._check_route(route)
            setting = self.setting(route)
            if setting["revision"] != revision or (not setting_change and setting["mode"] != mode):
                raise TransportConflict("transport_revision_conflict")
            if self.pending(route):
                raise TransportConflict("transport_change_pending")
            self.sql("INSERT INTO access_transport_settings(route,mode) VALUES(?,'tls') "
                     "ON CONFLICT(route) DO NOTHING", (route,))
            allocated = self.sql("SELECT allocated FROM access_transport_settings WHERE route=?", (route,)).fetchone()[0]
            if generation is None:
                generation = allocated + 1
            elif type(generation) is not int or not allocated < generation <= 2**63 - 1:
                raise TransportConflict("transport_generation_conflict")
            self.sql("UPDATE access_transport_settings SET allocated=? WHERE route=?", (generation, route))
            self.sql("INSERT INTO access_transport_switches(request,route,actor,mode,base_revision,path,generation,"
                     "phase,updated,setting_change) VALUES(?,?,?,?,?,?,?,'prepared',?,?)",
                     (request, route, actor, mode, revision, path, generation, time.time(), setting_change))
            return self._event(request)

    def _fetch(self, route, request):
        operation = self.get(request)
        if operation is None or operation["route"] != route:
            raise TransportConflict("transport_operation_not_found")
        return operation

    def barrier(self, route, request, *, local=False, peer=False):
        """Record a barrier only after the caller has fenced and discarded its old data."""
        if not (local or peer):
            raise ValueError("missing_transport_barrier")
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            operation = self._fetch(route, request)
            if (operation["phase"] in ("prepared", "barrier") and
                    ((local and not operation["local_barrier"]) or (peer and not operation["peer_barrier"]))):
                self._check_route(route)
                self.sql("UPDATE access_transport_switches SET local_barrier=max(local_barrier,?),"
                         "peer_barrier=max(peer_barrier,?),phase='barrier',updated=? WHERE request=?",
                         (local, peer, time.time(), request))
                return self._event(request)
            return operation

    def commit(self, route, request):
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            operation = self._fetch(route, request)
            if operation["phase"] in ("committed", "peer_committed"):
                return operation
            self._check_route(route)
            if (operation["phase"] != "barrier" or not operation["local_barrier"]
                    or not operation["peer_barrier"]):
                raise TransportConflict("transport_barrier_pending")
            result = self.sql("UPDATE access_transport_settings SET mode=?,revision=revision+?,"
                              "generation=?,changed=? WHERE route=? AND revision=? AND generation<?",
                              (operation["mode"], operation["setting_change"], operation["generation"], time.time(),
                               route, operation["base_revision"], operation["generation"]))
            if result.rowcount != 1:
                raise TransportConflict("transport_revision_conflict")
            self.sql("UPDATE access_transport_switches SET phase='committed',updated=? WHERE request=?",
                     (time.time(), request))
            return self._event(request)

    def peer_commit(self, route, request):
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            operation = self._fetch(route, request)
            self._check_route(route)
            if operation["phase"] not in ("committed", "peer_committed"):
                raise TransportConflict("transport_commit_pending")
            if operation["phase"] == "committed":
                self.sql("UPDATE access_transport_switches SET phase='peer_committed',updated=? WHERE request=?",
                         (time.time(), request))
                return self._event(request)
            return operation

    def cancel(self, route, request):
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            operation = self._fetch(route, request)
            if operation["phase"] in ("committed", "peer_committed", "legacy_committed"):
                raise TransportConflict("transport_already_committed")
            if operation["phase"] != "cancelled":
                self.sql("UPDATE access_transport_switches SET phase='cancelled',updated=? WHERE request=?",
                         (time.time(), request))
                return self._event(request)
            return operation
