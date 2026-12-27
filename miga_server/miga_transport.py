"""Route-scoped transport selection and short-lived data authorization."""

from collections import deque
import math
import secrets
import time


MODES = {
    "auto": ("miga", "https_h3", "https_h2", "tls"),
    "miga": ("miga",),
    "https": ("https_h3", "https_h2"),
    "tls": ("tls",),
}


class ProbeWindow:
    def __init__(self):
        self.samples = deque(maxlen=20)
        self.misses = self.full_success = 0
        self.bad_since = None
        self.ready = False
        self.reason = "no_data"
        self.session = None
        self.untrusted = False

    def measure(self, now):
        samples = [(at, rtt) for at, rtt in self.samples if at > now - 25]
        if not samples or now - samples[-1][0] > 3:
            return None
        replies = sorted(rtt for _, rtt in samples if rtt is not None)
        count = len(samples)
        return dict(samples=count, window_seconds=25, age_ms=round((now - samples[-1][0]) * 1000),
                    losses=count - len(replies), loss=(count - len(replies)) / count if count >= 10 else None,
                    p50_ms=replies[math.ceil(len(replies) * .5) - 1] if count >= 10 and replies else None,
                    p95_ms=replies[math.ceil(len(replies) * .95) - 1] if count >= 10 and replies else None)

    def record(self, now, rtt, full_size, control):
        self.samples.append((now, rtt))
        if rtt is None:
            self.misses += 1
            self.full_success = 0
            if self.misses >= 3 or full_size:
                self.ready = False
                self.reason = "working_size_failed" if full_size else "probe_timeout"
        else:
            self.misses = 0
            if full_size and control:
                self.full_success += 1
                self.reason = None
                self.ready = True
        metrics = self.measure(now)
        degraded = metrics and metrics["samples"] == 20 and (
            metrics["loss"] >= .2 or (metrics["p95_ms"] is not None and metrics["p95_ms"] >= 250))
        self.bad_since = (self.bad_since if self.bad_since is not None else now) if degraded else None


class RouteTransport:
    def __init__(self, route, boot, mode="tls", revision=0, *, generation=0,
                 clock=time.monotonic, wall=time.time):
        self.route = route
        self.boot = boot
        self.mode = mode
        self.revision = revision
        self.clock = clock
        self.wall = wall
        self.windows = {path: ProbeWindow() for path in MODES["auto"]}
        self.probes = {}
        self.active = None
        self.generation = generation
        self.selected_at = None
        self.transition_time = None
        self.local = None
        self.pending = None
        self.peer = None
        self.denied = False
        self.trust_failed = False
        self.revoked = False
        self.expired_at = None
        self.policy_floor = None
        self.wall_offset = self.wall() - self.clock()
        self.reason = "no_data"
        self.peer_contract = None

    def fence(self, reason="barrier"):
        if self.active or self.reason != reason:
            self.transition_time = self.wall()
        self.active = self.local = self.pending = self.peer = None
        self.reason = reason

    def deny(self, reason="policy_denied", *, revoked=False):
        self.fence(reason)
        self.denied = True
        self.revoked = self.revoked or revoked

    def setting(self, mode, revision):
        if mode not in MODES or revision < self.revision:
            raise ValueError("invalid_transport_revision")
        if self.active and self.active[0] not in MODES[mode]:
            self.fence("mode_changed")
        self.mode, self.revision = mode, revision

    def _clock_valid(self, now):
        offset = self.wall() - now
        if abs(offset - self.wall_offset) >= 1:
            self.wall_offset = offset
            if self.local and self.local[2] and self.local[2] <= self.wall():
                self.expired_at = self.local[2]
            self.local = self.pending = self.peer = None
            self.reason = "clock_changed"
            return False
        return True

    def refresh_local(self, policy, *, allowed, expires_at=0):
        now = self.clock()
        if expires_at and expires_at <= self.wall():
            self.expired_at = expires_at
        if self.revoked or self.expired_at == expires_at or not allowed:
            self.deny("policy_denied")
            return False
        if not self._clock_valid(now):
            return False
        if self.policy_floor is not None and policy < self.policy_floor:
            self.deny("policy_mismatch")
            return False
        self.denied = False
        self.policy_floor = policy
        self.local = (policy, now + .5, expires_at)
        return True

    def challenge(self, path, session, policy):
        now = self.clock()
        if self.active != (path, session) or self.revoked or self.trust_failed or not self._clock_valid(now):
            return None
        if self.peer and now >= self.peer[1]:
            self.peer = self.pending = None
        payload = dict(boot=self.boot, route=self.route, path=path, session=session, policy=policy,
                       generation=self.generation, nonce=secrets.token_hex(16))
        self.pending = (payload, now)
        return dict(payload)

    def confirm_peer(self, challenge):
        now = self.clock()
        if not self._clock_valid(now) or not self.pending or self.pending[0] != challenge:
            return False
        payload, sent = self.pending
        self.pending = None
        if now >= sent + 5 or self.active != (payload["path"], payload["session"]):
            return False
        if self.peer and sent >= self.peer[1]:
            self.peer = None
        elif self.peer and now >= self.peer[1]:
            # A reply to a request sent before the gate closed cannot reopen it.
            self.peer = None
            return False
        self.peer = (payload["policy"], sent + 5)
        return True

    def can_forward(self, path, session):
        now = self.clock()
        if not self._clock_valid(now) or self.revoked or self.denied or self.trust_failed:
            return False
        if self.active != (path, session) or self.local is None or self.peer is None:
            return False
        if not self.usable(path, session):
            return False
        version, deadline, expires = self.local
        if expires and expires <= self.wall():
            self.expired_at = expires
            self.deny("expired")
            return False
        if now >= self.peer[1]:
            self.peer = self.pending = None
            return False
        return now < deadline and version == self.peer[0]

    def allow_committed(self, path, session, generation):
        if self.active == (path, session) and generation == self.generation:
            return True
        if (path not in MODES[self.mode] or not session or generation <= self.generation
                or self.denied or self.revoked or self.trust_failed or not self.usable(path, session)):
            return False
        self.fence("checking_rights")
        self.generation = generation
        self.active = (path, session)
        self.transition_time = self.wall()
        self.selected_at = self.clock()
        return True

    def probe_paths(self):
        return set(MODES[self.mode]).union(MODES.get(getattr(self, "trial", None), ()))

    def start_probe(self, path, session, *, full_size=False):
        self.expire_probes()
        if path not in self.probe_paths() or not session or path in self.probes:
            return None
        probe = secrets.token_hex(16)
        self.probes[path] = (probe, session, self.clock(), full_size)
        return probe

    def finish_probe(self, path, probe, *, reply, control=False):
        current = self.probes.get(path)
        if not current or current[0] != probe:
            return False
        _, session, started, full_size = self.probes.pop(path)
        elapsed = self.clock() - started
        timely = reply and elapsed <= .8
        self.report(path, "ready" if timely else "miss", rtt=elapsed * 1000 if timely else None,
                    full_size=full_size, control=control, session=session)
        return timely

    def expire_probes(self):
        now = self.clock()
        for path, (probe, _, sent, _) in list(self.probes.items()):
            if now - sent > .8:
                self.finish_probe(path, probe, reply=False)

    def report(self, path, outcome, *, rtt=None, full_size=False, control=False, session=None):
        if path not in self.windows:
            raise ValueError("invalid_transport_path")
        if outcome == "policy":
            self.deny()
            return
        active_path = self.active is not None and self.active[0] == path
        if active_path and self.active[1] != session:
            return
        window = self.windows[path]
        if window.session != session:
            window = self.windows[path] = ProbeWindow()
            window.session = session
        if outcome == "trust":
            window.ready = False
            window.untrusted = True
            window.reason = "trust_failed"
            if self.active is None or active_path:
                self.trust_failed = True
                self.deny("trust_failed")
        elif outcome in ("network", "unsupported"):
            window.ready = False
            window.reason = outcome
        elif outcome == "miss":
            window.record(self.clock(), None, full_size, control)
        elif outcome == "ready":
            if (not window.untrusted and session and isinstance(rtt, (int, float))
                    and math.isfinite(rtt) and 0 <= rtt <= 800):
                window.record(self.clock(), rtt, full_size, control)
        else:
            raise ValueError("invalid_transport_outcome")
        if active_path and not window.ready:
            self.fence(window.reason)

    def usable(self, path, session):
        window = self.windows[path]
        return window.ready and window.session == session and window.measure(self.clock()) is not None

    def choose(self):
        self.expire_probes()
        if self.denied or self.revoked or self.trust_failed:
            return None
        paths = MODES[self.mode]
        now = self.clock()
        usable = [p for p in paths if self.usable(p, self.windows[p].session)]
        if not self.active or self.active[0] not in usable:
            return next(iter(usable), None)
        active = self.active[0]
        if now - self.selected_at < 10:
            return active
        bad_since = self.windows[active].bad_since
        current_bad = bad_since is not None and now - bad_since >= 5
        for path in usable:
            if path == active:
                continue
            window = self.windows[path]
            stats = window.measure(now)
            better = (stats["samples"] == 20 and stats["p95_ms"] is not None
                      and stats["p95_ms"] <= 200 and stats["loss"] <= .1)
            higher = paths.index(path) < paths.index(active)
            if better and ((higher and window.full_success >= 5) or (not higher and current_bad)):
                return path
        return active

    def inspect(self):
        self.expire_probes()
        now = self.clock()
        active = self.active if self.active and self.can_forward(*self.active) else None
        path = active[0] if active else None
        paths = MODES[self.mode]
        state = ("ready" if path == paths[0] else "fallback") if path else "no_data"
        return dict(mode=self.mode, revision=self.revision, path=path, generation=self.generation or None,
                    peer_contract=self.peer_contract, state=state, reason=None if path else self.reason,
                    transition_time=self.transition_time, policy_version=self.local[0] if self.local else None,
                    measurements={name: window.measure(now) for name, window in self.windows.items()})
