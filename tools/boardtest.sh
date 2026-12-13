#!/bin/sh
# Dev: one battle per character through the board's real key path, printing what was spoken and
# how long each key took. Checks the rows, a hold from each side, a drop, Escape, and the log for
# failed board requests. Restarts game and companion.
#   sh tools/boardtest.sh Warrior Thief Robot Inventor Witch Jester
cd "$(dirname "$0")/.."
export PYTHONIOENCODING=utf-8
LOG=companion/bin/Release/net9.0-windows/win-x64/diceya11y.log
for who in "$@"; do
  echo "=================== $who"
  sh tools/relaunch.sh "character=$who enemy=Frog" >/dev/null 2>&1
  sleep 4
  python tools/setf.py "{Game}.monster" hp 99 "{Game}.monster" maxhp 99 >/dev/null
  # The Robot has no dice until it calculates: Enter on its panel is the game's.
  if [ "$who" = "Robot" ]; then python tools/latency.py Right Right Confirm 2>&1 | grep -v "^$"; sleep 1.5; fi
  python tools/latency.py Up Up Up Down Down Down Down Down Down Up Up Up 2>&1 | grep -v "^$"
  echo "--- cards"
  python tools/latency.py Right Right Right Left Left Left Left 2>&1 | grep -v "^$"
  echo "--- dice first, Escape, then play"
  python tools/latency.py Down Right Left Confirm Right Left Back Confirm Confirm 2>&1 | grep -v "^$"
  sleep 2
  echo "--- card first"
  python tools/latency.py Up Confirm Right Left Confirm 2>&1 | grep -v "^$"
  sleep 2
  python tools/dev.py spoken 4
  echo "--- review list of the current item"
  python tools/dev.py review up review up review up
  grep -E "Board request failed|Exception|Drop: " "$LOG" | tail -6
done
