"""Durable transport settings and the per-route switch journal."""

import time

from miga_transport import MODES


class TransportConflict(ValueError):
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
            CREATE TABLE IF NOT EXISTS access_transport_mode_requests(
                request TEXT PRIMARY KEY, route TEXT NOT NULL, actor TEXT NOT NULL, mode TEXT NOT NULL,
                base_revision INTEGER NOT NULL, switch TEXT, cancelled INTEGER NOT NULL DEFAULT 0,
                cancel_requested INTEGER NOT NULL DEFAULT 0, updated REAL NOT NULL);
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

    def promote_legacy(self, route, mode, revision):
        """Import the target's agreed preference while the caller records the cutover."""
        if mode not in ("auto", "tls"):
            raise TransportConflict("transport_unavailable")
        previous = self.sql("SELECT allocated FROM access_transport_settings WHERE route=?", (route,)).fetchone()
        if previous and previous[0] or self.pending(route) or self.pending_mode(route):
            raise TransportConflict("transport_change_pending")
        self.sql("INSERT INTO access_transport_settings(route,mode,revision,changed) VALUES(?,?,?,?) "
                 "ON CONFLICT(route) DO UPDATE SET mode=excluded.mode,revision=excluded.revision,changed=excluded.changed",
                 (route, mode, revision, time.time()))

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

    def mode_request(self, request):
        row = self.sql("SELECT * FROM access_transport_mode_requests WHERE request=?", (request,)).fetchone()
        if row is None:
            return None
        result = dict(row)
        operation = self.get(row["switch"])
        if operation:
            phase = operation["phase"]
            if row["cancel_requested"] and phase in ("prepared", "barrier"):
                phase = "cancel_pending"
            result.update(phase=phase, generation=operation["generation"],
                          local_barrier=operation["local_barrier"], peer_barrier=operation["peer_barrier"],
                          updated=operation["updated"], setting_change=1)
        else:
            result.update(phase="cancelled" if row["cancelled"] else "selecting", generation=0,
                          local_barrier=0, peer_barrier=0, setting_change=1)
        return result

    def pending_mode(self, route):
        row = self.sql("""SELECT m.request FROM access_transport_mode_requests m
                          LEFT JOIN access_transport_switches s ON s.request=m.switch
                          WHERE m.route=? AND m.cancelled=0 AND
                          (m.switch IS NULL OR s.phase NOT IN ('cancelled','peer_committed'))""", (route,)).fetchone()
        return self.mode_request(row["request"]) if row else None

    def request_mode(self, route, request, actor, revision, mode):
        if mode not in MODES:
            raise TransportConflict("invalid_transport_mode")
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            previous = self.mode_request(request)
            if previous:
                if (previous["route"], previous["actor"], previous["base_revision"], previous["mode"]) != (
                        route, actor, revision, mode):
                    raise TransportConflict("request_conflict")
                return previous
            self._check_route(route)
            if self.setting(route)["revision"] != revision:
                raise TransportConflict("transport_revision_conflict")
            if self.pending_mode(route) or self.pending(route):
                raise TransportConflict("transport_change_pending")
            self.sql("INSERT INTO access_transport_mode_requests(request,route,actor,mode,base_revision,updated) "
                     "VALUES(?,?,?,?,?,?)", (request, route, actor, mode, revision, time.time()))
            return self.mode_request(request)

    def cancel_mode(self, route, request):
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            operation = self.mode_request(request)
            if not operation or operation["route"] != route:
                raise TransportConflict("transport_operation_not_found")
            if operation["phase"] == "cancelled":
                return operation
            if operation["switch"]:
                raise TransportConflict("transport_requires_peer_cancellation")
            self.sql("UPDATE access_transport_mode_requests SET cancelled=1,updated=? WHERE request=?",
                     (time.time(), request))
            return self.mode_request(request)

    def request_cancel_mode(self, route, request):
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            operation = self.mode_request(request)
            if not operation or operation["route"] != route:
                raise TransportConflict("transport_operation_not_found")
            if operation["phase"] in ("committed", "peer_committed"):
                raise TransportConflict("transport_already_committed")
            if operation["phase"] not in ("cancelled", "cancel_pending"):
                self.sql("UPDATE access_transport_mode_requests SET cancelled=?,cancel_requested=1,updated=? "
                         "WHERE request=?", (not operation["switch"], time.time(), request))
            return self.mode_request(request)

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

    def prepare(self, route, request, actor, revision, mode, path, *, generation=None, setting_change=False,
                mode_request=None, retain=False):
        if mode not in MODES or path not in MODES[mode]:
            raise TransportConflict("invalid_transport_mode")
        with self.db:
            self.sql("BEGIN IMMEDIATE")
            if mode_request is not None:
                receipt = self.mode_request(mode_request)
                if (not setting_change or not receipt or receipt["cancel_requested"] or receipt["phase"] == "cancelled" or
                        (receipt["route"], receipt["actor"], receipt["base_revision"], receipt["mode"]) !=
                        (route, actor, revision, mode) or receipt["switch"] not in (None, request)):
                    raise TransportConflict("request_conflict")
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
            pending_mode = self.pending_mode(route)
            if pending_mode and pending_mode["request"] != mode_request:
                # An unbound request has no barrier or decision yet. Keep the
                # confirmed setting available while its candidate is prepared.
                if setting_change or pending_mode["phase"] != "selecting":
                    raise TransportConflict("transport_change_pending")
            self.sql("INSERT INTO access_transport_settings(route,mode) VALUES(?,'tls') "
                     "ON CONFLICT(route) DO NOTHING", (route,))
            allocated = self.sql("SELECT allocated FROM access_transport_settings WHERE route=?", (route,)).fetchone()[0]
            if retain:
                if not setting_change or not generation or generation != setting["generation"]:
                    raise TransportConflict("transport_generation_conflict")
            elif generation is None:
                generation = allocated + 1
            elif type(generation) is not int or not allocated < generation <= 2**63 - 1:
                raise TransportConflict("transport_generation_conflict")
            self.sql("UPDATE access_transport_settings SET allocated=max(allocated,?) WHERE route=?", (generation, route))
            self.sql("INSERT INTO access_transport_switches(request,route,actor,mode,base_revision,path,generation,"
                     "phase,updated,setting_change) VALUES(?,?,?,?,?,?,?,'prepared',?,?)",
                     (request, route, actor, mode, revision, path, generation, time.time(), setting_change))
            if mode_request is not None:
                self.sql("UPDATE access_transport_mode_requests SET switch=? WHERE request=?", (request, mode_request))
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
            if self.sql("SELECT 1 FROM access_transport_mode_requests WHERE switch=? AND cancel_requested=1",
                        (request,)).fetchone():
                raise TransportConflict("transport_cancel_pending")
            if (operation["phase"] != "barrier" or not operation["local_barrier"]
                    or not operation["peer_barrier"]):
                raise TransportConflict("transport_barrier_pending")
            result = self.sql("UPDATE access_transport_settings SET mode=?,revision=revision+?,"
                              "generation=?,changed=? WHERE route=? AND revision=? AND "
                              "(generation<? OR (generation=? AND ?=1))",
                              (operation["mode"], operation["setting_change"], operation["generation"], time.time(),
                               route, operation["base_revision"], operation["generation"],
                               operation["generation"], operation["setting_change"]))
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
