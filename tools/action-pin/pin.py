"""Action PIN: an optional second check before an irreversible action (Shaka/SETUP.md, "Act on my direction").

The assistant asks the user for the PIN and checks it here before it sends, buys, books, pushes or purges anything.
Only a salted PBKDF2 hash is kept, in <project root>/state/action-pin/pin.json (state/ is git-ignored).

  python -B tools/action-pin/pin.py set      the user only, in their own console: asks twice, no echo; clears a lockout
  python -B tools/action-pin/pin.py check    reads one line from stdin (never an argument): ok, wrong or locked
  python -B tools/action-pin/pin.py status   set or not, locked or not, failures so far; never the hash

Three wrong PINs in a row lock it. While locked every check answers locked, even with the right PIN, until the user
runs "set" again. Exit codes: 0 ok | 2 wrong | 3 locked | 4 not set | 5 usage or input error.
The log (state/action-pin/pin.log) holds the time and the result only.

What it does not protect against. It is a guard against slips and against someone else typing at your keyboard, not
against an attacker. A short PIN can be guessed quickly by anyone who can read the hash file; an assistant that can
write files could change or remove that file; and a PIN typed into a chat stays in that chat's history, and in the
record of the command that checked it. Use a PIN you use nowhere else, never a bank or phone PIN. It adds to the user's yes and never replaces it.
"""
import getpass
import hashlib
import hmac
import json
import os
import re
import secrets
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
STATE = os.path.join(ROOT, "state", "action-pin")
PIN_FILE = os.path.join(STATE, "pin.json")
LOG_FILE = os.path.join(STATE, "pin.log")
ITERATIONS = 600000
MAX_FAILS = 3


def log(result):
    os.makedirs(STATE, exist_ok=True)
    with open(LOG_FILE, "a", encoding="ascii") as f:
        f.write("%s %s\n" % (time.strftime("%Y-%m-%d %H:%M:%S"), result))


def load():
    """None when no PIN is set; a damaged file counts as locked, never as "not set"."""
    try:
        with open(PIN_FILE, encoding="utf-8") as f:
            data = json.load(f)
        bytes.fromhex(data["salt"])
        if not (isinstance(data["hash"], str) and isinstance(data["iterations"], int) and data["iterations"] > 0):
            raise ValueError("bad fields")
        data["fails"] = int(data.get("fails", 0))
        return data
    except FileNotFoundError:
        return None
    except (OSError, ValueError, KeyError, TypeError):
        return {"locked": True, "damaged": True, "fails": 0}


def save(data):
    os.makedirs(STATE, exist_ok=True)
    tmp = PIN_FILE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f)
    os.replace(tmp, PIN_FILE)


def derive(pin, salt_hex, iterations):
    return hashlib.pbkdf2_hmac("sha256", pin.encode("ascii"), bytes.fromhex(salt_hex), iterations).hex()


def valid(pin):
    return re.fullmatch(r"[0-9]{4,8}", pin or "") is not None


def cmd_set():
    if not sys.stdin.isatty():
        print("refused: run set in your own console")
        return 5
    first = getpass.getpass("New PIN (4 to 8 digits): ")
    if not valid(first):
        print("refused: the PIN must be 4 to 8 digits")
        return 5
    if getpass.getpass("Again: ") != first:
        print("refused: the two entries differ; nothing changed")
        return 5
    salt = secrets.token_hex(16)
    save({"salt": salt, "iterations": ITERATIONS, "hash": derive(first, salt, ITERATIONS), "fails": 0,
          "locked": False, "set": time.strftime("%Y-%m-%d %H:%M:%S")})
    log("set")
    print("PIN set")
    return 0


def cmd_check():
    data = load()
    if not data:
        print("not set")
        return 4
    if data.get("locked"):
        log("locked")
        print("locked")
        return 3
    line = sys.stdin.readline().strip()
    if valid(line) and hmac.compare_digest(derive(line, data["salt"], data["iterations"]), data["hash"]):
        data["fails"] = 0
        save(data)
        log("ok")
        print("ok")
        return 0
    data["fails"] += 1
    data["locked"] = data["fails"] >= MAX_FAILS
    save(data)
    log("locked" if data["locked"] else "wrong")
    print("locked" if data["locked"] else "wrong (%d of %d)" % (data["fails"], MAX_FAILS))
    return 3 if data["locked"] else 2


def cmd_status():
    data = load()
    if not data:
        print("not set")
        return 4
    if data.get("damaged"):
        print("LOCKED: the PIN file cannot be read; run set again")
        return 3
    print("set %s, %s, failures %d" % (data.get("set", "?"), "LOCKED" if data.get("locked") else "unlocked", data["fails"]))
    return 3 if data.get("locked") else 0


def main(argv):
    if len(argv) != 1 or argv[0] not in ("set", "check", "status"):
        print("usage: pin.py set | check | status")
        return 5
    return {"set": cmd_set, "check": cmd_check, "status": cmd_status}[argv[0]]()


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
