import json, os, socket, subprocess, sys, tempfile, time, shutil

exe = sys.argv[1] if len(sys.argv) > 1 else r"D:\BaiduNetdiskDownload\GTA6.CYBERLEEK\Larp\sixm-fork\target\debug\sixm-server.exe"
work = os.path.join(tempfile.gettempdir(), "sixm-ctl-test")
shutil.rmtree(work, ignore_errors=True)
os.makedirs(work, exist_ok=True)

proc = subprocess.Popen(
    [exe, "--bind", "127.0.0.1:30199", "--control", "127.0.0.1:30198", "--no-ambient"],
    cwd=work, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
    text=True, encoding="utf-8", errors="replace",
)
time.sleep(2.5)
if proc.poll() is not None:
    print("server exited:", proc.returncode)
    print(proc.stdout.read())
    sys.exit(1)

token_path = os.path.join(work, "control.token")
token = open(token_path, encoding="utf-8").read().strip()
print("token file:", token_path, "->", token[:8] + "...")

def call(sock, req):
    sock.sendall((json.dumps(req) + "\n").encode())
    sock.settimeout(5)
    buf = b""
    while not buf.endswith(b"\n"):
        chunk = sock.recv(65536)
        if not chunk:
            break
        buf += chunk
    return json.loads(buf.decode())

with socket.create_connection(("127.0.0.1", 30198), timeout=5) as s:
    print("no-token ->", call(s, {"id": 0, "cmd": "status"}))

with socket.create_connection(("127.0.0.1", 30198), timeout=5) as s:
    print("status  ->", call(s, {"id": 1, "token": token, "cmd": "status"}))
    print("players ->", call(s, {"id": 2, "token": token, "cmd": "players"}))
    print("maxplayers 8 ->", call(s, {"id": 3, "token": token, "cmd": "maxplayers", "n": 8}))
    print("status again ->", call(s, {"id": 4, "token": token, "cmd": "status"}))
    key = "ab" * 32
    print("ban key ->", call(s, {"id": 5, "token": token, "cmd": "ban", "who": key, "reason": "test"}))
    print("bans ->", call(s, {"id": 6, "token": token, "cmd": "bans"}))
    print("kick #9 ->", call(s, {"id": 7, "token": token, "cmd": "kick", "who": "#9"}))
    print("world 18:30 rain ->", call(s, {"id": 8, "token": token, "cmd": "world", "time": "18:30", "weather": "rain"}))
    print("save ->", call(s, {"id": 9, "token": token, "cmd": "save"}))
    print("unban ->", call(s, {"id": 10, "token": token, "cmd": "unban", "who": key}))
    print("bans again ->", call(s, {"id": 11, "token": token, "cmd": "bans"}))
    print("bad cmd ->", call(s, {"id": 12, "token": token, "cmd": "nope"}))

proc.terminate()
try:
    out = proc.communicate(timeout=5)[0]
except Exception:
    proc.kill()
    out = ""
print("--- server log ---")
print(out[-2500:])
print("--- files ---")
for name in sorted(os.listdir(work)):
    print(" ", name)
state = os.path.join(work, "world-state.json")
if os.path.exists(state):
    print("--- world-state.json ---")
    print(open(state, encoding="utf-8").read()[:1200])
