"""Read some fields of every element of a game array, one row per element.

    python tools/pluck.py "{Game}.player.dicepool" basevalue modifier assigned.name "available()"
"""
import sys

from bridge import Bridge, UNIT


def main():
    if len(sys.argv) < 3:
        raise SystemExit(__doc__)
    array, fields = sys.argv[1], sys.argv[2:]
    reply = Bridge().request("pluck", array + UNIT + UNIT.join(fields))
    if reply.startswith("!"):
        raise SystemExit(reply)
    if not reply:
        print("(empty)")
        return
    for i, record in enumerate(reply.split("\x1e")):
        cells = record.split(UNIT)
        print(f"[{i}] " + "  ".join(f"{f}={c}" for f, c in zip(fields, cells)))


if __name__ == "__main__":
    main()
