import os, shutil, subprocess, sys, tempfile, time

exe = r"D:\BaiduNetdiskDownload\GTA6.CYBERLEEK\Larp\sixm-fork\target\debug\sixm-server.exe"
work = os.path.join(tempfile.gettempdir(), "sixm-console-test")
shutil.rmtree(work, ignore_errors=True)
os.makedirs(work, exist_ok=True)

proc = subprocess.Popen(
    [exe, "--bind", "127.0.0.1:30198", "--no-ambient"],
    cwd=work, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
    text=True, encoding="utf-8", errors="replace", bufsize=1,
)
time.sleep(2.5)

cmds = ["help", "maxplayers 12", "status", "bans", "ban deadbeef", "bans",
        "unban deadbeef", "kick #3", "save", "quit"]
for c in cmds:
    proc.stdin.write(c + "\n")
    proc.stdin.flush()
    time.sleep(0.35)

time.sleep(1.0)
proc.terminate()
try:
    out = proc.communicate(timeout=5)[0]
except Exception:
    proc.kill()
    out = ""
print(out)
print("--- files ---")
for name in sorted(os.listdir(work)):
    print(" ", name)
p = os.path.join(work, "bans.json")
if os.path.exists(p):
    print("--- bans.json ---")
    print(open(p, encoding="utf-8").read())
