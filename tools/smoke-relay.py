"""Exercise the actual standalone relay package on a temporary loopback listener."""
import json
import os
from pathlib import Path
import queue
import re
import secrets
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import uuid


def main():
    executable = Path(sys.argv[1]).resolve(strict=True)
    identity, session = str(uuid.uuid4()), str(uuid.uuid4())
    agent, reader, operator = secrets.token_urlsafe(32), secrets.token_urlsafe(32), secrets.token_urlsafe(32)
    control_session = str(uuid.uuid4())
    environment = {key: value for key, value in os.environ.items()
                   if not key.startswith(("SERVERPANEL_", "ASPNETCORE_"))}
    environment.update(SERVERPANEL_RELAY_INSTANCE_ID=identity,
                       SERVERPANEL_RELAY_AGENT_TOKEN=agent,
                       SERVERPANEL_RELAY_READ_TOKEN=reader,
                       SERVERPANEL_RELAY_LISTEN_URL="http://127.0.0.1:0")
    with tempfile.TemporaryDirectory(prefix="ServerPanel.Relay.Smoke-") as directory:
        environment.update(SERVERPANEL_RELAY_CONTROL_TOKEN=operator,
                           SERVERPANEL_RELAY_CONTROL_DATABASE=str(Path(directory) / "control.db"))
        process = subprocess.Popen([str(executable)], cwd=directory, env=environment,
                                   stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                   text=True, encoding="utf-8", errors="replace")
        lines = queue.Queue()

        def collect():
            for line in process.stdout:
                lines.put(line)

        collector = threading.Thread(target=collect, daemon=True)
        collector.start()
        try:
            deadline = time.monotonic() + 30
            origin = None
            while time.monotonic() < deadline and process.poll() is None:
                try:
                    match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", lines.get(timeout=.25))
                    if match:
                        origin = match.group(1)
                        break
                except queue.Empty:
                    pass
            if not origin:
                raise RuntimeError("Relay package did not start on its temporary listener.")

            def request(path, token, payload=None):
                body = None if payload is None else json.dumps(payload).encode()
                req = urllib.request.Request(origin + path, data=body,
                                             headers={"Authorization": "Bearer " + token,
                                                      "Content-Type": "application/json"})
                try:
                    with urllib.request.urlopen(req, timeout=5) as response:
                        return response.status, response.read()
                except urllib.error.HTTPError as error:
                    return error.code, error.read()

            assert request("/api/v1/panel/info", reader)[0] == 503
            registration = {"instanceId": identity, "sessionId": session}
            assert request("/api/v1/relay/session", reader, registration)[0] == 401
            assert request("/api/v1/relay/session", agent, registration)[0] == 204
            snapshot = {"instanceId": identity, "capturedAtUtc": "2026-01-01T00:00:00Z", "hosts": [],
                        "services": [{"id": "test", "name": "Test", "category": "Other", "isRunning": False, "runtimeId": "stopped"}],
                        "controlSessionId": control_session}
            update = {**registration, "sequence": 1,
                      "info": {"protocolVersion": 1, "instanceId": identity, "version": "smoke", "capabilities": ["snapshot", "service-control"], "controlSessionId": control_session},
                      "snapshot": snapshot}
            assert request("/api/v1/relay/snapshots", agent, update)[0] == 204
            status, body = request("/api/v1/panel/snapshot", reader)
            assert status == 200 and json.loads(body)["instanceId"] == identity
            assert request("/api/v1/panel/snapshot", agent)[0] == 401
            assert request("/api/hosts", reader)[0] == 404
            command = {"requestId": str(uuid.uuid4()), "instanceId": identity, "panelSessionId": control_session,
                       "serviceId": "test", "action": "start", "expectedRuntimeId": "stopped",
                       "expiresAtUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 55)), "targetKind": "service"}
            assert request("/api/v1/panel/commands", reader, command)[0] == 401
            assert request("/api/v1/panel/commands", operator, command)[0] == 202
            assert request("/api/v1/panel/commands", operator, command)[0] == 202
            exchange = {**registration, "results": []}
            code, data = request("/api/v1/relay/control", agent, exchange)
            assert code == 200 and [entry["requestId"] for entry in json.loads(data)["requests"]] == [command["requestId"]]
            exchange["results"] = [{"request": command, "status": "Succeeded", "code": "smoke", "updatedAtUtc": "2026-01-01T00:00:00Z"}]
            assert request("/api/v1/relay/control", agent, exchange)[0] == 200
            code, data = request("/api/v1/panel/commands/" + command["requestId"], operator)
            assert code == 200 and json.loads(data)["status"] == "Succeeded"
        finally:
            if process.poll() is None:
                process.terminate()  # Only the process created by this smoke check.
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)
            collector.join(timeout=2)
            process.stdout.close()
    print("Relay package smoke passed (temporary loopback listener).")


if __name__ == "__main__":
    main()
