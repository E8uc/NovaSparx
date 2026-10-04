"""Runtime check: HTTP and NovaLink cannot start asset work with valid auth."""
import base64
import hashlib
import json
import os
import socket
import struct
import subprocess
import time
import urllib.error
import urllib.request

HEAVY_ROUTES = ["resolve", "preview", "client-mesh", "inspect", "references", "texture", "warmup", "refresh"]
TOKEN = "ci-test-token-not-a-secret"


def read_exact(connection, length):
    data = bytearray()
    while len(data) < length:
        chunk = connection.recv(length - len(data))
        assert chunk, "NovaLink closed before its response completed"
        data.extend(chunk)
    return bytes(data)


def read_frame(connection):
    first, second = read_exact(connection, 2)
    assert first & 0x80, "Expected a complete bounded NovaLink frame"
    length = second & 0x7f
    if length == 126:
        length = struct.unpack("!H", read_exact(connection, 2))[0]
    elif length == 127:
        length = struct.unpack("!Q", read_exact(connection, 8))[0]
    assert length <= 10240, "NovaLink frame exceeded metadata byte budget"
    assert second & 0x80, "Client WebSocket frames must be masked"
    mask = read_exact(connection, 4)
    payload = read_exact(connection, length)
    return first & 0x0f, bytes(value ^ mask[index % 4] for index, value in enumerate(payload))


def send_request(connection, value):
    payload = json.dumps(value).encode()
    size = len(payload)
    connection.sendall(bytes([0x81, size]) + payload if size < 126 else
                       bytes([0x81, 126]) + struct.pack("!H", size) + payload)


def link_request(connection, route, method="GET"):
    request_id = method + ":" + route
    send_request(connection, {"type": "request", "id": request_id, "method": method,
                              "path": route, "query": {"path": "/Game/Test"}})
    opcode, payload = read_frame(connection)
    assert opcode == 1, (opcode, payload)
    response = json.loads(payload)
    assert response["type"] == "response" and response["id"] == request_id, response
    assert response["length"] <= 10240 and response["chunks"] <= 1, response
    body = bytearray()
    for _ in range(response["chunks"]):
        opcode, payload = read_frame(connection)
        assert opcode == 2, (opcode, payload)
        body.extend(payload)
    assert len(body) == response["length"], response
    opcode, payload = read_frame(connection)
    assert opcode == 1 and json.loads(payload) == {"type": "response_end", "id": request_id}, payload
    return response["status"], json.loads(body)


link_listener = socket.socket()
link_listener.bind(("127.0.0.1", 0))
link_listener.listen(1)
link_listener.settimeout(10)
link_port = link_listener.getsockname()[1]
env = {**os.environ, "ASPNETCORE_URLS": "http://127.0.0.1:5189",
       "NOVASPARX_SHARED_TOKEN": TOKEN, "NOVASPARX_LINK_URL": "ws://127.0.0.1:" + str(link_port)}
with open("metadata-service-test.log", "w+") as log:
    process = subprocess.Popen(["dotnet", "bin/Release/net10.0/NovaSparx.Backend.dll"], env=env, stdout=log, stderr=log)
    def request(route, method="GET", auth=True):
        headers = {"Authorization": "Bearer " + TOKEN} if auth else {}
        req = urllib.request.Request("http://127.0.0.1:5189" + route, method=method, headers=headers)
        try:
            response = urllib.request.urlopen(req, timeout=3)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            body = response.read(10241)
            assert len(body) <= 10240, route
            return response.status, json.loads(body)
    try:
        for _ in range(100):
            try:
                status, _ = request("/health", auth=False)
                if status == 200:
                    break
            except (OSError, urllib.error.URLError):
                pass
            time.sleep(.1)
        else:
            raise AssertionError("Metadata service did not start")
        for route in HEAVY_ROUTES:
            status, body = request("/v1/" + route + "?path=/Game/Test", "POST" if route in ("warmup", "refresh") else "GET")
            assert status == 410 and body["code"] == "CLIENT_PROCESSING_REQUIRED" and body["serverHeavyProcessing"] is False, (route, status, body)
        with link_listener.accept()[0] as connection:
            connection.settimeout(5)
            handshake = bytearray()
            while not handshake.endswith(b"\r\n\r\n"):
                handshake.extend(read_exact(connection, 1))
                assert len(handshake) <= 10240, "NovaLink handshake exceeded byte budget"
            headers = dict(line.split(":", 1) for line in handshake.decode().split("\r\n")[1:] if ":" in line)
            headers = {key.lower(): value.strip() for key, value in headers.items()}
            assert headers["authorization"] == "Bearer " + TOKEN, headers
            accept = base64.b64encode(hashlib.sha1((headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest())
            connection.sendall(b"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + b"\r\n\r\n")
            for route in HEAVY_ROUTES:
                for method in ("GET", "POST"):
                    status, body = link_request(connection, "///v1/" + route + "/", method)
                    assert status == 410 and body["code"] == "CLIENT_PROCESSING_REQUIRED" and body["serverHeavyProcessing"] is False, (route, method, status, body)
            status, link_health = link_request(connection, "/v1/health")
            assert status == 200 and link_health["providerReady"] is False and link_health["serverHeavyProcessing"] is False, link_health
        time.sleep(3)  # The removed warmup used to start two seconds after launch.
        _, health = request("/v1/health")
        assert health["providerReady"] is False and health["serverHeavyProcessing"] is False, health
        log.flush()
        log.seek(0)
        assert "provider warmup starting" not in log.read()
        print("Metadata-only runtime passed: HTTP and NovaLink block all eight heavy routes; provider stays unloaded; responses <=10 KiB.")
    finally:
        link_listener.close()
        process.terminate()
        try:
            process.wait(timeout=5)
        except subprocess.TimeoutExpired:
            process.kill()
