"""Opt-in route runtime for explicitly provisioned Linux peers."""
import asyncio
import json
import os
import random
import socket
import ssl
import time
from contextlib import AsyncExitStack, asynccontextmanager
from pathlib import Path

import miga_transit as transit
from miga_paths import Paths, tls_data_context
from miga_relay import RelayPlane, Switch, control_context
from miga_transport import MODES
from miga_transport_state import TransportConflict


def profile(directory, config, mode):
    path = Path(directory) / "transport.json"
    if not path.exists():
        return None
    if path.is_symlink() or path.stat().st_mode & 0o022 or path.stat().st_size > 262144:
        raise ValueError("unsafe_transport_config")
    document = json.loads(path.read_text("utf8"))
    routes = document.get("routes", {})
    settings = routes.get(config.get("route_id"))
    if settings is None and (config.get("transport_managed") or config.get("transport_draft")):
        settings = document.get("defaults")
    if settings is None:
        return None
    if mode not in ("target", "mirror"):
        raise ValueError("invalid_role")
    modes = settings.get("modes", ["tls"])
    if not modes or not isinstance(modes, list) or any(m not in MODES for m in modes):
        raise ValueError("invalid_transport_modes")
    result = dict(settings)
    if "miga" in modes:
        helper = Path(settings.get("helper", Path(__file__).resolve().with_name("miga-transit-v3")))
        if not helper.is_absolute() or not helper.is_file() or not os.access(helper, os.X_OK):
            raise ValueError("helper_missing")
        result["helper"] = str(helper)
    if "https" in modes:
        web = settings["https"]
        if not web.get("domain") or any(c not in "abcdefghijklmnopqrstuvwxyz0123456789.-" for c in web["domain"]):
            raise ValueError("invalid_domain")
        if mode == "target":
            ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain(web["cert"], web["key"])
        if web.get("ca"):
            ssl.create_default_context(cafile=web["ca"])
    result["modes"] = modes
    if not any(m != "auto" for m in modes):
        raise ValueError("missing_transport")
    return result


def capabilities(directory):
    try:
        # Availability here describes the local installation, not the remote peer.
        p = profile(directory, {"transport_draft": True}, "mirror")
        return p["modes"] if p else []
    except (OSError, ValueError, TypeError, KeyError, AttributeError):
        return []


# All routes on the same dedicated address share one CONNECT-UDP listener.
_web = {}


@asynccontextmanager
async def ingress(ip, web):
    from miga_masque import Tickets, listen
    loop = asyncio.get_running_loop()
    key = (loop, ip)
    identity = (web["domain"], web["cert"], web["key"])
    item = _web.get(key)
    if item is None:
        tickets = Tickets()
        future = asyncio.create_task(listen_open(ip, identity, tickets, listen))
        item = _web[key] = [identity, tickets, future, 0]
    if item[0] != identity:
        raise ValueError("https_conflict")
    item[3] += 1
    try:
        await asyncio.shield(item[2])
        yield item[1]
    finally:
        item[3] -= 1
        if not item[3]:
            _web.pop(key, None)
            if not item[2].done():
                item[2].cancel()
            await asyncio.gather(item[2], return_exceptions=True)
            if not item[2].cancelled() and not item[2].exception():
                await item[2].result().aclose()


async def listen_open(ip, identity, tickets, listen):
    stack = AsyncExitStack()
    await stack.enter_async_context(listen(ip, 443, *identity, tickets))
    return stack


class Runtime:
    def __init__(self, config, role, options):
        self.c, self.role, self.options = config, role, options
        self.target = role == "target"
        self.controller = config["transport"]
        self.state = config["transport_state"]
        self.plane = RelayPlane(self.controller)
        self.switch = Switch(self.plane, self.state, self.policy)
        self.ip = config["target_ip"]
        port = config["target_port"]
        self.control_port, self.data_port = port + 1000, port + 2000
        self.udp_port = port + 3000
        self.resources = AsyncExitStack()
        self.paths = self.web = self.udp = None
        self.jobs = set()
        self.errors = {}
        self.stopped = False
        self.peer_paths = set()
        self.peer_probe = None
        self.control_deadline = 0
        self.allowed = set()
        for mode in options["modes"]:
            if mode != "auto":
                self.allowed.update(MODES[mode])

    def policy(self):
        revision, allowed, expires = self.c["transport_policy"]()
        return revision, bool(allowed and self.service.peer_issued and
                              self.service.writer and not self.service.peer_revoked), expires

    def spawn(self, coro):
        task = asyncio.create_task(coro)
        self.jobs.add(task)
        task.add_done_callback(self.jobs.discard)
        return task

    async def open(self):
        # Independent TLS sessions share the control listener. Legacy P stays unused.
        managed = dict(self.c, transport_plane=self.plane, target_port=self.control_port)
        self.service = await transit.serve(managed, self.role, shared_listener=True)
        self.service.transport_status = self.status
        self.service.prepare_issue = self.prepare_issue
        self.service.change_transport = self.change
        self.service.cancel_transport = self.cancel
        self.service.shutdown_runtime = self.close
        self.service.update = self.update
        self.switch.preflight = self.control
        self.switch.available = self.allowed
        self.switch.lock = asyncio.Lock()
        if "miga" in self.allowed:
            try:
                udp = self.resources.enter_context(socket.socket(socket.AF_INET, socket.SOCK_DGRAM))
                local = self.ip if self.target else self.c["entry_ip"]
                remote = self.c["mirror_ip"] if self.target else self.ip
                udp.bind((local, self.udp_port))
                udp.connect((remote, self.udp_port))
                self.udp = (self.options["helper"], udp)
            except OSError:
                self.allowed.discard("miga")
                self.errors["miga"] = "udp_conflict"
        if self.target:
            if "https_h3" in self.allowed:
                try:
                    self.web = await self.resources.enter_async_context(ingress(self.ip, self.options["https"]))
                except (OSError, ValueError, ImportError):
                    self.errors["https"] = "https_unavailable"
                    self.allowed.difference_update(MODES["https"])
            for callback, port, ctx in (
                (self.accept, self.control_port, control_context(self.c, True)),
                (self.data, self.data_port, tls_data_context(self.c, True)),
            ):
                if callback == self.data and "tls" not in self.allowed:
                    continue
                try:
                    server = await asyncio.start_server(callback, self.ip, port, ssl=ctx,
                                                        ssl_handshake_timeout=5, backlog=16)
                except OSError:
                    if callback != self.data:
                        raise
                    self.allowed.discard("tls")
                    self.errors["tls"] = "port_conflict"
                    continue
                await self.resources.enter_async_context(server)
        else:
            self.spawn(self.connect())
        return self.service

    def control(self):
        return (not self.stopped and not self.service.peer_revoked and
                self.c["transport_control"]() and self.service._allowed())

    def prepare_issue(self):
        service = self.service
        return bool(self.control() and self.paths and not self.paths.link.closed and
                    service.writer and service.local_ready and service.remote_ready and
                    time.monotonic() - service.last < transit.TIMEOUT and
                    self.control_deadline > time.monotonic() and self.peer_probe and
                    self.switch.probed(self.peer_probe))

    def status(self):
        result = self.controller.inspect()
        if not self.service._ready():
            result.update(path=None, state="no_data")
        result["failures"] = dict(self.errors)
        return result

    def accept(self, reader, writer):
        tls = writer.get_extra_info("ssl_object")
        if not self.stopped and tls and tls.selected_alpn_protocol() == "miga-service/1":
            self.spawn(self.service._link(reader, writer))
        elif self.paths or self.stopped:
            writer.close()
        else:
            self.spawn(self.session(reader, writer))

    async def data(self, reader, writer):
        if not self.paths:
            writer.close()
        else:
            await self.paths.accept_tls(reader, writer)

    async def connect(self):
        delay = .25
        while not self.stopped:
            try:
                pair = await asyncio.wait_for(asyncio.open_connection(
                    self.ip, self.control_port, ssl=control_context(self.c, False)), 5)
                delay = .25
                await self.session(*pair)
            except (OSError, ValueError, asyncio.TimeoutError):
                self.errors["control"] = "unreachable"
            await asyncio.sleep(min(30, delay * random.uniform(.8, 1.2)))
            delay = min(30, delay * 2)


    def trial(self, mode):
        if mode is not None and mode not in self.options["modes"]:
            return False
        self.controller.trial = mode
        return True

    def synchronize(self, payload):
        snapshot = payload["state"]
        ok = self.c["transport_sync_state"](snapshot["revision"], snapshot["flags"],
                                            snapshot["limit"], snapshot["expiry"])
        if ok:
            self.apply(snapshot)
        if not ok or snapshot["flags"] & 6:
            self.controller.deny("policy_denied", revoked=bool(snapshot["flags"] & 2))
        ready = next((s for s in payload["probes"] if self.switch.probed(s)), None)
        return {"state": self.c["transport_local_state"](), "ready": ready, "ok": ok}

    def apply(self, snapshot):
        flags = snapshot["flags"]
        self.service.config["disabled"] = bool(flags & 4)
        if (self.service._policy() != (snapshot["limit"], snapshot["expiry"])
                or (flags & 2 and not self.service.revoked)):
            self.service._apply(snapshot["limit"], snapshot["expiry"], bool(flags & 2))

    async def update(self, limit, expires_at, revoked):
        if not self.target:
            return False
        snapshot = self.c["transport_local_state"]()
        if (limit, expires_at, revoked) != (snapshot["limit"], snapshot["expiry"], bool(snapshot["flags"] & 2)):
            return False
        self.apply(snapshot)
        if not self.paths:
            return False
        try:
            reply = await self.paths.link.request("sync", dict(state=snapshot, probes=[]))
            peer = reply["state"]
            return bool(reply["ok"] and peer["revision"] == snapshot["revision"] and
                        (bool(peer["flags"] & 2) if revoked else
                         (peer["limit"], peer["expiry"]) == (limit, expires_at)))
        except (OSError, asyncio.TimeoutError):
            return False

    async def publish(self, paths):
        while not paths.link.closed:
            snapshot = self.c["transport_local_state"]()
            self.apply(snapshot)
            probes = [s for s in list(self.switch.candidates) if self.switch.probed(s)]
            start = time.monotonic()
            reply = await paths.link.request("sync", dict(state=snapshot, probes=probes))
            current = self.c["transport_local_state"]()
            if (reply["ok"] and snapshot == current and snapshot["revision"] == reply["state"]["revision"]
                    and not reply["state"]["flags"] & 6):
                self.peer_probe = reply["ready"]
                self.control_deadline = start + 5
            else:
                self.control_deadline = 0
                self.controller.deny("stale_policy")
            await asyncio.sleep(.25)

    def reset_session(self, payload):
        path, session, generation = payload
        candidate = self.switch.candidates.get(session)
        if (not candidate or candidate.path != path or candidate.generation != generation
                or self.paths.sessions.get(path) != session):
            return False
        if self.plane.current is candidate:
            self.controller.fence("rechecking_rights")
        candidate.close()
        return True

    async def rebuild(self, paths):
        # A policy barrier spends a session even when its UDP probes still pass.
        # Only the mirror initiates replacement, using a fresh offer and keys.
        while not paths.link.closed:
            await asyncio.sleep(.25)
            async with self.switch.lock:
                old = self.plane.current
                if (old and old.generation is not None and not self.controller.active
                        and self.control() and self.switch.refresh()
                        and not self.state.pending(self.controller.route)):
                    await paths.link.request("reset_session", [old.path, old.session, old.generation])
                    await paths.release(old.path, old.session)

    def retire(self, payload):
        path, session = payload
        paths = self.paths
        if paths.sessions.get(path) != session:
            return True
        candidate = self.switch.candidates.get(session)
        if candidate and candidate.ready():
            return False
        paths.spawn(paths.release(path, session))
        return True

    async def initiate(self, paths, path):
        if path == "miga":
            return await paths.miga()
        if path == "tls":
            return await paths.tls(self.ip, self.data_port)
        web = self.options["https"]
        return await paths.https(path, self.ip, 443, web["domain"], web.get("ca"))

    async def maintain(self, paths, path):
        delay = .5
        while not paths.link.closed:
            if not self.control() or path not in self.controller.probe_paths():
                await asyncio.sleep(.25)
                continue
            try:
                session = await self.initiate(paths, path)
                started = time.monotonic()
                while not paths.link.closed:
                    candidate = self.switch.candidates.get(session)
                    if not candidate or candidate.pipe.closed or not candidate.live():
                        break
                    if path not in self.controller.probe_paths():
                        break
                    if self.switch.probed(session):
                        self.errors.pop(path, None)
                        delay = .5
                        started = time.monotonic()
                    elif time.monotonic() - started > 3:
                        break
                    await asyncio.sleep(.25)
            except (ssl.SSLCertVerificationError, PermissionError):
                self.errors[path] = "refused"
                self.controller.report(path, "trust", session=paths.sessions.get(path))
                return
            except (OSError, asyncio.TimeoutError, ImportError, ValueError, asyncio.IncompleteReadError):
                self.errors[path] = "connection_failed"
            finally:
                session = paths.sessions.get(path)
                if session and not paths.link.closed:
                    await paths.release(path, session)
                    await paths.link.request("retire", [path, session])
            await asyncio.sleep(min(30, delay * random.uniform(.8, 1.2)))
            delay = min(30, 2 * delay)

    async def session(self, reader, writer):
        if self.paths or self.stopped:
            writer.close()
            return
        handlers = {"retire": self.retire} if self.target else {"sync": self.synchronize, "trial": self.trial,
                                                               "reset_session": self.reset_session}
        handlers["supported"] = lambda _: sorted(self.allowed)
        paths = Paths(self.switch, reader, writer, self.c, tickets=self.web, v3=self.udp, handlers=handlers)
        self.paths = paths
        try:
            self.peer_paths = self.allowed.intersection(await paths.link.request("supported", None))
            self.errors.pop("control", None)
            if self.target:
                # Let a slower first handshake compete with an already warm TCP socket.
                self.switch.first_paths = self.peer_paths
                self.switch.first_until = time.monotonic() + 1.2
                paths.spawn(self.publish(paths))
                paths.spawn(self.rebuild(paths))
            else:
                for path in MODES["auto"]:
                    if path in self.peer_paths:
                        paths.spawn(self.maintain(paths, path))
                        await asyncio.sleep(.1)
            await paths.run()
        except (OSError, asyncio.TimeoutError, asyncio.IncompleteReadError):
            self.errors["control"] = "connection_lost"
        finally:
            self.controller.fence("control_lost")
            self.control_deadline = 0
            self.peer_probe = None
            self.controller.trial = None
            await paths.close()
            self.paths = None

    async def change(self, request, actor, revision, mode):
        if not self.target or mode not in self.options["modes"]:
            raise TransportConflict("transport_unavailable")
        async with self.switch.lock:
            op = self.state.request_mode(self.controller.route, request, actor, revision, mode)
            if op["phase"] != "selecting" or not self.paths or self.paths.link.closed:
                return op
            link = self.paths.link
            if not self.peer_paths.intersection(MODES[mode]) or not await link.request("trial", mode):
                raise TransportConflict("transport_unavailable")
            self.controller.trial = mode
            for path in MODES[mode]:
                session = self.controller.windows[path].session
                if (self.switch.usable(session) and await link.request("usable", session)
                        and self.switch.usable(session)):
                    manual = dict(request=request, actor=actor, base_revision=revision, mode=mode)
                    await self.switch.change(session, manual)
                    break
            return self.state.mode_request(request)

    async def cancel(self, request):
        async with self.switch.lock:
            op = self.state.mode_request(request)
            if op and op["route"] == self.controller.route and op["phase"] in ("prepared", "barrier", "cancel_pending"):
                if not self.paths or self.paths.link.closed:
                    return op
                await self.switch.recover(self.paths.link)
            receipt = self.state.cancel_mode(self.controller.route, request)
            self.controller.trial = None
            if self.paths and not self.paths.link.closed:
                await self.paths.link.request("trial", None)
            return receipt

    async def close(self):
        if self.stopped:
            return
        self.stopped = True
        if self.paths:
            self.paths.link.close()
        tasks = list(self.jobs)
        for task in tasks:
            task.cancel()
        await asyncio.gather(*tasks, return_exceptions=True)
        await self.resources.aclose()


async def start(config, mode, profile):
    runtime = Runtime(config, mode, profile)
    try:
        return await runtime.open()
    except BaseException:
        if hasattr(runtime, "service"):
            await runtime.service.close()
        else:
            await runtime.close()
        raise
