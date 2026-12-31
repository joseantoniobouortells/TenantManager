"""Status line that also saves plan usage so the orquestador can stop in time.

Claude Code sends the session data as JSON on stdin. The plan limits only
appear after the first response of the session.
"""
import json
import os
import sys
import time

data = json.load(sys.stdin)
limits = data.get("rate_limits") or {}
usage = {"updated_at": int(time.time())}
labels = []
for key, label in (("five_hour", "5 h"), ("seven_day", "semana")):
    window = limits.get(key) or {}
    if window.get("used_percentage") is not None:
        usage[key] = {"used_percentage": window["used_percentage"], "resets_at": window.get("resets_at")}
        labels.append(f"{label}: {window['used_percentage']:.0f} %")

if labels:
    target = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "usage.json")
    temporary = f"{target}.{os.getpid()}"
    with open(temporary, "w", encoding="utf-8") as file:
        json.dump(usage, file)
    os.replace(temporary, target)

print("Uso del plan · " + (" · ".join(labels) or "sin datos todavía"))
