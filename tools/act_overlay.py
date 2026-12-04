"""Read ACT's live encounter table from OverlayPlugin's WebSocket server.

Usage: python -I tools/act_overlay.py [seconds]

Connects to ws://127.0.0.1:10501/ws (OverlayPlugin → Plugins → OverlayPlugin WSServer),
subscribes to CombatData and prints the most recent payload as JSON. Stdlib only.
"""
import base64, json, os, socket, struct, sys, time

HOST, PORT, PATH = "127.0.0.1", 10501, "/ws"

def connect():
    s = socket.create_connection((HOST, PORT), timeout=5)
    key = base64.b64encode(os.urandom(16)).decode()
    s.sendall((f"GET {PATH} HTTP/1.1\r\nHost: {HOST}:{PORT}\r\nUpgrade: websocket\r\n"
               f"Connection: Upgrade\r\nSec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n").encode())
    resp = b""
    while b"\r\n\r\n" not in resp:
        chunk = s.recv(4096)
        if not chunk: raise ConnectionError("handshake closed")
        resp += chunk
    if b" 101 " not in resp.split(b"\r\n", 1)[0]:
        raise ConnectionError(resp.split(b"\r\n", 1)[0].decode(errors="replace"))
    return s, resp.split(b"\r\n\r\n", 1)[1]

def send_text(s, text):
    data = text.encode(); mask = os.urandom(4)
    head = bytes([0x81])
    n = len(data)
    head += bytes([0x80 | n]) if n < 126 else (bytes([0x80 | 126]) + struct.pack(">H", n) if n < 65536 else bytes([0x80 | 127]) + struct.pack(">Q", n))
    s.sendall(head + mask + bytes(b ^ mask[i % 4] for i, b in enumerate(data)))

def frames(s, buf):
    def need(n):
        nonlocal buf
        while len(buf) < n:
            chunk = s.recv(65536)
            if not chunk: raise ConnectionError("closed")
            buf += chunk
    msg = b""
    while True:
        need(2)
        b0, b1 = buf[0], buf[1]; n = b1 & 0x7F; off = 2
        if n == 126: need(4); n = struct.unpack(">H", buf[2:4])[0]; off = 4
        elif n == 127: need(10); n = struct.unpack(">Q", buf[2:10])[0]; off = 10
        need(off + n)
        payload, buf = buf[off:off+n], buf[off+n:]
        op = b0 & 0x0F
        if op in (0x1, 0x0):
            msg += payload
            if b0 & 0x80: yield msg.decode("utf-8", "replace"); msg = b""
        elif op == 0x8: return

def latest_combat_data(seconds=5.0):
    s, rest = connect()
    send_text(s, json.dumps({"call": "subscribe", "events": ["CombatData"]}))
    s.settimeout(seconds); last = None; end = time.time() + seconds
    try:
        for m in frames(s, rest):
            d = json.loads(m)
            if d.get("type") == "CombatData": last = d
            if time.time() > end: break
    except (socket.timeout, ConnectionError):
        pass
    s.close()
    return last

if __name__ == "__main__":
    print(json.dumps(latest_combat_data(float(sys.argv[1]) if len(sys.argv) > 1 else 5.0), indent=1))
